using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What the Case page and the WhatsApp page read of the retained messages.
/// Every read is one page of at most 100 messages, newest first, and one
/// more read for the Case chips of that page.
/// </summary>
internal sealed class EfWhatsAppReads(IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppReads
{
    public async Task<int> CountForCaseAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<WhatsAppMessageCaseLinkEntity>()
            .AsNoTracking()
            .CountAsync(link => link.CaseId == caseId && link.UnlinkedAtUtc == null, cancellationToken);
    }

    public async Task<IReadOnlyList<WhatsAppMessageRow>> ListForCaseAsync(
        Guid caseId,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var linked = context.Set<WhatsAppMessageCaseLinkEntity>()
            .Where(link => link.CaseId == caseId && link.UnlinkedAtUtc == null)
            .Select(link => link.MessageId);
        return await PageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message => linked.Contains(message.Id)),
            page,
            cancellationToken);
    }

    public async Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
        Guid organizationId,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var chats = context.Set<WhatsAppChatContactLinkEntity>()
            .Where(link => link.OrganizationId == organizationId && link.State == WhatsAppLinkStates.Confirmed)
            .Select(link => link.ChatId);
        return await PageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message => chats.Contains(message.ChatId)),
            page,
            cancellationToken);
    }

    public async Task<WhatsAppMediaReference?> FindMediaAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.Id == messageId
                && message.RevokedAtUtc == null
                && message.StagedBlobKey != null)
            .Select(message => new { message.StagedBlobKey, message.MimeType, message.FileName })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : new(row.StagedBlobKey!, row.MimeType, row.FileName);
    }

    /// <summary>
    /// One page of <paramref name="messages"/>, newest first and after the
    /// page's position, with the Cases each message stands linked to.
    /// </summary>
    internal static async Task<IReadOnlyList<WhatsAppMessageRow>> PageAsync(
        PegasusDbContext context,
        IQueryable<RetainedWhatsAppMessageEntity> messages,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        var hasPosition = page.BeforeUtc is not null && page.BeforeId is not null;
        var beforeAt = page.BeforeUtc ?? DateTimeOffset.MaxValue;
        var beforeId = page.BeforeId ?? Guid.Empty;
        var rows = await (
                from message in messages
                where !hasPosition
                    || message.TimestampUtc < beforeAt
                    || (message.TimestampUtc == beforeAt && message.Id.CompareTo(beforeId) < 0)
                orderby message.TimestampUtc descending, message.Id descending
                select message)
            .Take(page.Take)
            .Join(
                context.Set<WhatsAppChatEntity>(),
                message => message.ChatId,
                chat => chat.Id,
                (message, chat) => new { Message = message, chat.DisplayName, chat.IsGroup })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(row => row.Message.Id).ToList();
        var chips = (await (
                    from link in context.Set<WhatsAppMessageCaseLinkEntity>()
                    join kase in context.Cases on link.CaseId equals kase.Id
                    where ids.Contains(link.MessageId) && link.UnlinkedAtUtc == null
                    orderby link.LinkedAtUtc
                    select new
                    {
                        link.MessageId,
                        link.Id,
                        link.CaseId,
                        kase.Reference,
                        link.LinkReason,
                        link.LinkedAtUtc,
                        link.LinkedByActor
                    })
                .AsNoTracking()
                .ToListAsync(cancellationToken))
            .ToLookup(
                item => item.MessageId,
                item => new WhatsAppCaseChip(
                    item.Id,
                    item.CaseId,
                    item.Reference,
                    item.LinkReason,
                    item.LinkedAtUtc,
                    item.LinkedByActor == EfWhatsAppCaseAssociationStore.SystemActorId));

        return
        [
            .. rows
                .OrderByDescending(row => row.Message.TimestampUtc)
                .ThenByDescending(row => row.Message.Id)
                .Select(row => RowOf(row.Message, row.DisplayName, row.IsGroup, chips[row.Message.Id].ToList()))
        ];
    }

    private static WhatsAppMessageRow RowOf(
        RetainedWhatsAppMessageEntity message,
        string chatName,
        bool chatIsGroup,
        IReadOnlyList<WhatsAppCaseChip> cases) =>
        new(
            message.Id,
            message.ChatId,
            chatName,
            chatIsGroup,
            message.FromMe,
            message.IsCollisionEngineersSender,
            message.SenderDisplayName,
            message.SenderPhoneNormalized,
            message.TimestampUtc,
            message.MessageType,
            message.Body,
            message.Caption,
            message.FileName,
            message.MimeType,
            message.FileSize,
            message.FileHash is not null || message.FileName is not null,
            message.StagedBlobKey is not null,
            message.IsMediaLocallyCachedOnHost,
            message.RevokedAtUtc is not null,
            message.LatestEditTimestampUtc,
            message.AckStatus,
            message.QuotedBody,
            ListOf(message.FreshRegistrationsJson),
            ListOf(message.QuotedRegistrationsJson),
            cases);

    /// <summary>The strings of a stored JSON list; none when it is empty or unreadable.</summary>
    internal static IReadOnlyList<string> ListOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
