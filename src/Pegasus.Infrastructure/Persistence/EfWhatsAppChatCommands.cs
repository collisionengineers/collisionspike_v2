using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What staff change on the WhatsApp directory and on a message's file:
/// asking the office PC for a file, and setting whether one chat's files are
/// received. Each leaves its history entry in the same transaction.
/// </summary>
internal sealed class EfWhatsAppChatCommands(IDbContextFactory<PegasusDbContext> contextFactory)
    : IWhatsAppMediaRequests, IWhatsAppChatFileIntake
{
    private const string MessageAggregate = "whatsapp_message";
    private const string ChatAggregate = "whatsapp_chat";
    private const string MediaRequestedEvent = "whatsapp_media_requested";
    private const string CollectionEvent = "whatsapp_chat_file_collection_set";
    private const string PolicyVersion = "whatsapp-chat-commands/v1";

    public Task<WhatsAppMediaRequestOutcome> RequestAsync(
        ActionActor actor,
        Guid messageId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => RequestOnceAsync(actor, messageId, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppMediaRequestOutcome> RequestOnceAsync(
        ActionActor actor,
        Guid messageId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var message = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.Id == messageId)
            .Select(item => new
            {
                item.Version,
                item.RevokedAtUtc,
                item.IsMediaLocallyCachedOnHost,
                item.FileHash,
                item.StagedBlobKey,
                item.MessageType,
                item.MimeType,
                item.FileSize,
                item.MediaFetchRequested
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return WhatsAppMediaRequestOutcome.MessageNotFound;
        }

        if (message.RevokedAtUtc is not null
            || !message.IsMediaLocallyCachedOnHost
            || message.FileHash is null
            || message.StagedBlobKey is not null
            || !StageWhatsAppMedia.CanBeRequested(message.MessageType, message.MimeType, message.FileSize))
        {
            return WhatsAppMediaRequestOutcome.NotRequestable;
        }

        if (message.MediaFetchRequested)
        {
            return WhatsAppMediaRequestOutcome.AlreadyRequested;
        }

        var version = message.Version + 1;
        var changed = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(item => item.Id == messageId && item.Version == message.Version)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.MediaFetchRequested, true)
                    .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                    .SetProperty(item => item.Version, version),
                cancellationToken);
        if (changed == 0)
        {
            // The message changed since it was read; the retry reads it again.
            throw new DbUpdateConcurrencyException("The message changed.");
        }

        EfOrganizationAdministration.AddHistory(
            context,
            MessageAggregate,
            messageId,
            MediaRequestedEvent,
            actor,
            $"whatsapp-media-request:{messageId:N}",
            nowUtc,
            null,
            new MediaHistory(false),
            new MediaHistory(true),
            PolicyVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return WhatsAppMediaRequestOutcome.Requested;
    }

    public Task<WhatsAppChatFileIntakeResult> SetAsync(
        WhatsAppChatFileIntakeChange change,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => SetOnceAsync(change, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppChatFileIntakeResult> SetOnceAsync(
        WhatsAppChatFileIntakeChange change,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [WhatsAppChats] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {change.ChatId}",
            cancellationToken);
        var chat = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(item => item.Id == change.ChatId)
            .Select(item => new { item.Version, item.AutoIngestImagesOverride })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WhatsAppLinkException(WhatsAppLinkError.ChatNotFound);

        // The same change sent again settles to the same answer; the same key
        // for a different one is a mistake.
        var replay = await context.ActionHistory
            .AsNoTracking()
            .Where(item => item.AggregateType == ChatAggregate && item.CorrelationId == change.OperationKey)
            .Select(item => new { item.AggregateId, item.EventKind, item.AfterJson })
            .SingleOrDefaultAsync(cancellationToken);
        if (replay is not null)
        {
            var settled = replay.AggregateId == change.ChatId.ToString("D")
                && replay.EventKind == CollectionEvent
                && TryReadCollect(replay.AfterJson, out var recorded)
                && recorded == change.Collect;
            return settled
                ? new(chat.AutoIngestImagesOverride, chat.Version, true)
                : throw new WhatsAppLinkException(WhatsAppLinkError.OperationConflict);
        }

        if (chat.Version != change.ExpectedVersion)
        {
            throw new WhatsAppLinkException(WhatsAppLinkError.StaleVersion);
        }

        var version = chat.Version + 1;
        var changed = await context.Set<WhatsAppChatEntity>()
            .Where(item => item.Id == change.ChatId && item.Version == chat.Version)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(item => item.AutoIngestImagesOverride, change.Collect)
                    .SetProperty(item => item.UpdatedAtUtc, nowUtc)
                    .SetProperty(item => item.Version, version),
                cancellationToken);
        if (changed == 0)
        {
            throw new DbUpdateConcurrencyException("The chat changed.");
        }

        EfOrganizationAdministration.AddHistory(
            context,
            ChatAggregate,
            change.ChatId,
            CollectionEvent,
            change.Actor,
            change.OperationKey,
            nowUtc,
            null,
            new CollectionHistory(chat.AutoIngestImagesOverride),
            new CollectionHistory(change.Collect),
            PolicyVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(change.Collect, version, false);
    }

    private static bool TryReadCollect(string? json, out bool? collect)
    {
        collect = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // A cleared setting may be written as null or left out.
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, nameof(CollectionHistory.Collect), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                collect = property.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null
                };
                return true;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record MediaHistory(bool Requested);

    private sealed record CollectionHistory(bool? Collect);
}
