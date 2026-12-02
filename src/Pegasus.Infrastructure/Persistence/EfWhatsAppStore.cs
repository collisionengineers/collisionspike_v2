using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Pegasus's WhatsApp tables. A batch is applied in one save, so it lands
/// whole or not at all; two requests racing to create the same chat or
/// message settle by applying the batch again over the winner's rows.
/// </summary>
internal sealed class EfWhatsAppStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppStore
{
    private const string ConfirmedLinkState = "Confirmed";
    internal const string UndecidedDisposition = "Undecided";
    private const int RequestedMediaPerAnswer = 100;
    private static readonly JsonSerializerOptions ReactionJson = new(JsonSerializerDefaults.Web);

    public async Task<WhatsAppApplyResult> ApplyBatchAsync(
        WhatsAppIngestBatch batch,
        WhatsAppOwnNumbers ownNumbers,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(ownNumbers);
        for (var attempt = 0; ; attempt++)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            try
            {
                var result = await ApplyAsync(context, batch, ownNumbers, nowUtc, cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                return result;
            }
            catch (DbUpdateException exception)
                when (attempt < 2
                    && (exception is DbUpdateConcurrencyException
                        || exception.GetBaseException() is SqlException { Number: 2601 or 2627 }))
            {
                // A request racing this one created or changed the same row first;
                // apply again over it.
            }
        }
    }

    private static async Task<WhatsAppApplyResult> ApplyAsync(
        PegasusDbContext context,
        WhatsAppIngestBatch batch,
        WhatsAppOwnNumbers ownNumbers,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var identities = LastWins(batch.Identities, item => item.LidJid!);
        var chatInputs = LastWins(batch.Chats, item => item.ChatJid!);
        var rosters = LastWins(batch.Participants, item => item.GroupChatJid!);
        var messageInputs = LastWins(batch.Messages, item => item.ProviderMessageId!);
        var receiptInputs = (batch.Receipts ?? [])
            .GroupBy(item => (item.ProviderMessageId, item.ReceiverJid))
            .Select(group => group.Last())
            .ToList();

        await ApplyIdentitiesAsync(context, identities, nowUtc, cancellationToken);

        var chatJids = chatInputs.Select(item => item.ChatJid!)
            .Concat(rosters.Select(item => item.GroupChatJid!))
            .Concat(messageInputs.Select(item => item.ChatJid!))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var chats = chatJids.Count == 0
            ? new Dictionary<string, WhatsAppChatEntity>(StringComparer.Ordinal)
            : await context.Set<WhatsAppChatEntity>()
                .Where(item => chatJids.Contains(item.ChatJid))
                .ToDictionaryAsync(item => item.ChatJid, StringComparer.Ordinal, cancellationToken);
        WhatsAppChatEntity ChatOf(string jid)
        {
            if (!chats.TryGetValue(jid, out var chat))
            {
                // A message or roster can name a chat the directory has not sent yet.
                chat = new WhatsAppChatEntity
                {
                    Id = Guid.NewGuid(),
                    ChatJid = jid,
                    DisplayName = jid,
                    IsGroup = jid.EndsWith("@g.us", StringComparison.Ordinal),
                    UpdatedAtUtc = nowUtc,
                    Version = 1
                };
                chats[jid] = chat;
                context.Set<WhatsAppChatEntity>().Add(chat);
            }

            return chat;
        }

        foreach (var input in chatInputs)
        {
            ApplyChat(ChatOf(input.ChatJid!), input);
        }

        foreach (var roster in rosters)
        {
            await ApplyRosterAsync(context, ChatOf(roster.GroupChatJid!), roster, cancellationToken);
        }

        var messageIds = messageInputs.Select(item => item.ProviderMessageId!)
            .Concat(receiptInputs.Select(item => item.ProviderMessageId!))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var messages = messageIds.Count == 0
            ? new Dictionary<string, RetainedWhatsAppMessageEntity>(StringComparer.Ordinal)
            : await context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => messageIds.Contains(item.ProviderMessageId))
                .ToDictionaryAsync(item => item.ProviderMessageId, StringComparer.Ordinal, cancellationToken);
        var accepted = 0;
        foreach (var input in messageInputs)
        {
            var chat = ChatOf(input.ChatJid!);
            if (!messages.TryGetValue(input.ProviderMessageId!, out var message))
            {
                message = new RetainedWhatsAppMessageEntity
                {
                    Id = Guid.NewGuid(),
                    ChatId = chat.Id,
                    ProviderMessageId = input.ProviderMessageId!,
                    MessageType = input.MessageType!,
                    TriageDisposition = UndecidedDisposition,
                    RetainedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc,
                    Version = 1
                };
                context.Set<RetainedWhatsAppMessageEntity>().Add(message);
                messages[message.ProviderMessageId] = message;
                accepted++;
            }

            ApplyMessage(message, input, ownNumbers);
        }

        // The files the office PC has cached are flagged first, on messages
        // this batch adds as well as on stored ones, so the count and the
        // version below see them.
        await ApplyCachedMediaAsync(context, batch.MediaCached, cancellationToken);

        // What changed on rows that were already stored, counted before the
        // receipts are applied.
        context.ChangeTracker.DetectChanges();
        var updated = 0;
        foreach (var entry in context.ChangeTracker.Entries()
                     .Where(item => item.State == EntityState.Modified)
                     .ToList())
        {
            switch (entry.Entity)
            {
                case RetainedWhatsAppMessageEntity message:
                    message.Version++;
                    message.UpdatedAtUtc = nowUtc;
                    updated++;
                    break;
                case WhatsAppChatEntity chat:
                    chat.Version++;
                    chat.UpdatedAtUtc = nowUtc;
                    break;
            }
        }

        await ApplyReceiptsAsync(context, receiptInputs, messages, cancellationToken);
        return new(accepted, updated);
    }

    private static async Task ApplyIdentitiesAsync(
        PegasusDbContext context,
        List<WhatsAppIdentityInput> inputs,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (inputs.Count == 0)
        {
            return;
        }

        var lids = inputs.Select(item => item.LidJid!).ToList();
        var existing = await context.Set<WhatsAppIdentityMappingEntity>()
            .Where(item => lids.Contains(item.LidJid))
            .ToDictionaryAsync(item => item.LidJid, StringComparer.Ordinal, cancellationToken);
        foreach (var input in inputs)
        {
            if (!existing.TryGetValue(input.LidJid!, out var identity))
            {
                identity = new WhatsAppIdentityMappingEntity { LidJid = input.LidJid! };
                context.Set<WhatsAppIdentityMappingEntity>().Add(identity);
            }

            identity.PhoneJid = WhatsAppIngestPolicy.Clip(input.PhoneJid, WhatsAppIngestPolicy.JidLength);
            identity.NormalizedUkPhone = WhatsAppIngestPolicy.Clip(input.NormalizedUkPhone, WhatsAppIngestPolicy.PhoneLength);
            identity.DisplayName = WhatsAppIngestPolicy.Clip(input.DisplayName, WhatsAppIngestPolicy.DisplayNameLength);
            identity.PushName = WhatsAppIngestPolicy.Clip(input.PushName, WhatsAppIngestPolicy.DisplayNameLength);
            identity.VerifiedBusinessName = WhatsAppIngestPolicy.Clip(input.VerifiedBusinessName, WhatsAppIngestPolicy.DisplayNameLength);
            identity.IsAddressBookContact = input.IsAddressBookContact;
            identity.UpdatedAtUtc = nowUtc;
        }
    }

    /// <summary>
    /// The reader's facts about the chat. The staff-owned fields (the image
    /// override and the audit category) are never touched here.
    /// </summary>
    private static void ApplyChat(WhatsAppChatEntity chat, WhatsAppChatInput input)
    {
        chat.DisplayName = WhatsAppIngestPolicy.Clip(input.DisplayName, WhatsAppIngestPolicy.DisplayNameLength)
            ?? WhatsAppIngestPolicy.Clip(input.GroupSubject, WhatsAppIngestPolicy.DisplayNameLength)
            ?? chat.DisplayName;
        chat.IsGroup = input.IsGroup;
        chat.CounterpartyPhoneNormalized = WhatsAppIngestPolicy.Clip(input.CounterpartyPhoneNormalized, WhatsAppIngestPolicy.PhoneLength);
        chat.GroupDescription = WhatsAppIngestPolicy.Clip(input.GroupDescription, WhatsAppIngestPolicy.GroupDescriptionLength);
        chat.GroupOwnerJid = WhatsAppIngestPolicy.Clip(input.GroupOwnerJid, WhatsAppIngestPolicy.JidLength);
        chat.MemberCount = input.MemberCount;
        chat.IsAnnounceOnly = input.IsAnnounceOnly;
        chat.LastActivityUtc = input.LastActivityUtc ?? chat.LastActivityUtc;
        chat.UnreadCount = input.UnreadCount;
        chat.UnreadMentionCount = input.UnreadMentionCount;
        chat.LastChatOpenedUtc = input.LastChatOpenedUtc ?? chat.LastChatOpenedUtc;
        chat.IsArchived = input.IsArchived;
        chat.IsMuted = input.IsMuted;
    }

    private static async Task ApplyRosterAsync(
        PegasusDbContext context,
        WhatsAppChatEntity chat,
        WhatsAppRosterInput roster,
        CancellationToken cancellationToken)
    {
        var members = LastWins(roster.Members, item => item.ParticipantJid!);
        var current = await context.Set<WhatsAppGroupParticipantEntity>()
            .Where(item => item.ChatId == chat.Id)
            .ToDictionaryAsync(item => item.ParticipantJid, StringComparer.Ordinal, cancellationToken);
        foreach (var input in members)
        {
            if (!current.TryGetValue(input.ParticipantJid!, out var participant))
            {
                participant = new WhatsAppGroupParticipantEntity
                {
                    ChatId = chat.Id,
                    ParticipantJid = input.ParticipantJid!
                };
                context.Set<WhatsAppGroupParticipantEntity>().Add(participant);
            }

            participant.DisplayName = WhatsAppIngestPolicy.Clip(input.DisplayName, WhatsAppIngestPolicy.DisplayNameLength);
            participant.PhoneNormalized = WhatsAppIngestPolicy.Clip(input.PhoneNormalized, WhatsAppIngestPolicy.PhoneLength);
            participant.IsAdmin = input.IsAdmin;
            participant.IsSuperAdmin = input.IsSuperAdmin;
        }

        if (roster.ReplaceRoster)
        {
            var kept = members.Select(item => item.ParticipantJid!).ToHashSet(StringComparer.Ordinal);
            context.Set<WhatsAppGroupParticipantEntity>()
                .RemoveRange(current.Values.Where(item => !kept.Contains(item.ParticipantJid)));
        }
    }

    /// <summary>
    /// Everything the reader says about a message. A revocation and an edit
    /// time are never cleared by a later batch, a file once cached on the
    /// office PC stays marked, and reactions, registrations and an inline
    /// picture it leaves out stay.
    /// </summary>
    private static void ApplyMessage(
        RetainedWhatsAppMessageEntity message,
        WhatsAppMessageInput input,
        WhatsAppOwnNumbers ownNumbers)
    {
        message.RowId = input.RowId;
        message.FromMe = input.FromMe;
        message.IsCollisionEngineersSender = ownNumbers.IsCollisionEngineers(input.FromMe, input.SenderPhoneNormalized);
        message.AuthorJid = WhatsAppIngestPolicy.Clip(input.AuthorJid, WhatsAppIngestPolicy.JidLength);
        message.SenderDisplayName = WhatsAppIngestPolicy.Clip(input.SenderDisplayName, WhatsAppIngestPolicy.DisplayNameLength);
        message.SenderPhoneNormalized = WhatsAppIngestPolicy.Clip(input.SenderPhoneNormalized, WhatsAppIngestPolicy.PhoneLength);
        message.TimestampUtc = input.TimestampUtc;
        message.MessageType = WhatsAppIngestPolicy.Clip(input.MessageType, WhatsAppIngestPolicy.MessageTypeLength) ?? message.MessageType;
        message.Subtype = WhatsAppIngestPolicy.Clip(input.Subtype, WhatsAppIngestPolicy.SubtypeLength);
        message.AckStatus = input.AckStatus;
        message.IsUnreadInChat = input.IsUnreadInChat;
        message.Body = input.Body;
        message.Caption = input.Caption;
        message.FileName = WhatsAppIngestPolicy.Clip(input.FileName, WhatsAppIngestPolicy.FileNameLength);
        message.MimeType = WhatsAppIngestPolicy.Clip(input.MimeType, WhatsAppIngestPolicy.MimeTypeLength);
        message.FileSize = input.FileSize;
        message.FileHash = WhatsAppIngestPolicy.Clip(input.FileHash, WhatsAppIngestPolicy.FileHashLength);
        message.IsMediaLocallyCachedOnHost = input.IsMediaLocallyCached || message.IsMediaLocallyCachedOnHost;
        // Set only when it differs, so the same batch sent again changes nothing.
        if (WhatsAppIngestPolicy.Thumbnail(input.InlineThumbnailBase64) is { } thumbnail
            && !thumbnail.AsSpan().SequenceEqual(message.Thumbnail))
        {
            message.Thumbnail = thumbnail;
        }

        message.LocationText = WhatsAppIngestPolicy.Clip(input.LocationText, WhatsAppIngestPolicy.LocationTextLength);
        message.Latitude = input.Latitude;
        message.Longitude = input.Longitude;
        message.PollName = WhatsAppIngestPolicy.Clip(input.PollName, WhatsAppIngestPolicy.DisplayNameLength);
        message.EventName = WhatsAppIngestPolicy.Clip(input.EventName, WhatsAppIngestPolicy.DisplayNameLength);
        message.ParentAlbumMessageKey = WhatsAppIngestPolicy.Clip(input.ParentAlbumMessageKey, WhatsAppIngestPolicy.AlbumKeyLength);
        message.QuotedStanzaId = WhatsAppIngestPolicy.Clip(input.QuotedStanzaId, WhatsAppIngestPolicy.ProviderMessageIdLength);
        message.QuotedParticipantJid = WhatsAppIngestPolicy.Clip(input.QuotedParticipantJid, WhatsAppIngestPolicy.JidLength);
        message.QuotedBody = WhatsAppIngestPolicy.Clip(input.QuotedBody, WhatsAppIngestPolicy.QuotedBodyLength);
        // A list the reader leaves out (null) is one it does not know in this
        // batch, so the stored one stays; a list it sends, empty or not, replaces it.
        if (input.FreshRegistrations is not null)
        {
            message.FreshRegistrationsJson = WhatsAppIngestPolicy.JsonList(input.FreshRegistrations, WhatsAppIngestPolicy.RegistrationsLength);
        }

        if (input.QuotedRegistrations is not null)
        {
            message.QuotedRegistrationsJson = WhatsAppIngestPolicy.JsonList(input.QuotedRegistrations, WhatsAppIngestPolicy.RegistrationsLength);
        }

        if (input.Reactions is not null)
        {
            message.ReactionsJson = input.Reactions.Count > 0
                ? JsonSerializer.Serialize(input.Reactions, ReactionJson)
                : null;
        }
        message.LatestEditTimestampUtc = input.LatestEditTimestampUtc ?? message.LatestEditTimestampUtc;
        message.RevokedAtUtc = input.RevokedAtUtc ?? message.RevokedAtUtc;
    }

    private static async Task ApplyReceiptsAsync(
        PegasusDbContext context,
        List<WhatsAppReceiptInput> inputs,
        Dictionary<string, RetainedWhatsAppMessageEntity> messages,
        CancellationToken cancellationToken)
    {
        var known = inputs.Where(item => messages.ContainsKey(item.ProviderMessageId!)).ToList();
        if (known.Count == 0)
        {
            return;
        }

        var messageIds = known.Select(item => messages[item.ProviderMessageId!].Id).Distinct().ToList();
        var existing = (await context.Set<WhatsAppMessageReceiptEntity>()
                .Where(item => messageIds.Contains(item.MessageId))
                .ToListAsync(cancellationToken))
            .ToDictionary(item => (item.MessageId, item.ReceiverJid));
        foreach (var input in known)
        {
            var messageId = messages[input.ProviderMessageId!].Id;
            if (!existing.TryGetValue((messageId, input.ReceiverJid!), out var receipt))
            {
                receipt = new WhatsAppMessageReceiptEntity
                {
                    MessageId = messageId,
                    ReceiverJid = input.ReceiverJid!
                };
                context.Set<WhatsAppMessageReceiptEntity>().Add(receipt);
            }

            // A name the reader does not know in this batch leaves the one it gave before.
            receipt.ReceiverDisplayName = WhatsAppIngestPolicy.Clip(input.ReceiverDisplayName, WhatsAppIngestPolicy.DisplayNameLength)
                ?? receipt.ReceiverDisplayName;
            receipt.DeliveredAtUtc = input.DeliveredAtUtc ?? receipt.DeliveredAtUtc;
            receipt.ReadAtUtc = input.ReadAtUtc ?? receipt.ReadAtUtc;
            receipt.PlayedAtUtc = input.PlayedAtUtc ?? receipt.PlayedAtUtc;
        }
    }

    private static async Task ApplyCachedMediaAsync(
        PegasusDbContext context,
        IReadOnlyList<WhatsAppMediaCachedInput>? cached,
        CancellationToken cancellationToken)
    {
        var hashes = (cached ?? [])
            .Select(item => item.FileHash)
            .Where(hash => !string.IsNullOrWhiteSpace(hash))
            .Select(hash => hash!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (hashes.Count == 0)
        {
            return;
        }

        foreach (var tracked in context.ChangeTracker.Entries<RetainedWhatsAppMessageEntity>()
                     .Select(entry => entry.Entity)
                     .Where(item => item.FileHash != null
                         && hashes.Contains(item.FileHash)
                         && !item.IsMediaLocallyCachedOnHost)
                     .ToList())
        {
            tracked.IsMediaLocallyCachedOnHost = true;
        }

        var uncached = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(item => item.FileHash != null
                && hashes.Contains(item.FileHash)
                && !item.IsMediaLocallyCachedOnHost)
            .ToListAsync(cancellationToken);
        foreach (var message in uncached)
        {
            message.IsMediaLocallyCachedOnHost = true;
        }
    }

    public async Task<WhatsAppBridgeInstructions> GetInstructionsAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var configuration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
        var eligible = await EligibleChats(context, configuration.WhatsAppAutoIngestLinkedChatImages)
            .OrderBy(item => item.ChatJid)
            .Select(item => item.ChatJid)
            .ToListAsync(cancellationToken);
        var links = context.Set<WhatsAppMessageCaseLinkEntity>();
        var types = StageWhatsAppMedia.AllowedTypes;
        var never = StageWhatsAppMedia.NeverRequestedMessageTypes;
        // The files staff asked for, then those of messages that stand linked to a Case.
        var requested = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.StagedBlobKey == null
                && item.FileHash != null
                && item.IsMediaLocallyCachedOnHost
                && ((item.MediaFetchRequested
                        && !never.Contains(item.MessageType)
                        && (item.MimeType == null || types.Contains(item.MimeType))
                        && (item.FileSize == null || item.FileSize <= StageWhatsAppMedia.MaximumBytes))
                    || (item.RevokedAtUtc == null
                        && item.MimeType != null
                        && types.Contains(item.MimeType)
                        && (item.FileSize == null || item.FileSize <= StageWhatsAppMedia.MaximumBytes)
                        && links.Any(link => link.MessageId == item.Id && link.UnlinkedAtUtc == null))))
            .OrderByDescending(item => item.MediaFetchRequested)
            .ThenBy(item => item.TimestampUtc)
            .ThenBy(item => item.Id)
            .Take(RequestedMediaPerAnswer)
            .Select(item => new { item.ProviderMessageId, item.FileHash })
            .ToListAsync(cancellationToken);
        return new(
            configuration.WhatsAppRetentionDays,
            eligible,
            [.. requested.Select(item => new WhatsAppRequestedMedia(item.ProviderMessageId, item.FileHash!))]);
    }

    /// <summary>
    /// Whether a message that stands linked to a Case asks for its file by
    /// that: the office PC has it, Pegasus does not, and Pegasus takes it.
    /// </summary>
    internal static bool LinkAsksForFile(RetainedWhatsAppMessageEntity message) =>
        message.StagedBlobKey is null
        && message.FileHash is not null
        && message.IsMediaLocallyCachedOnHost
        && message.RevokedAtUtc is null
        && message.MimeType is { } type
        && StageWhatsAppMedia.AllowedTypes.Contains(type, StringComparer.OrdinalIgnoreCase)
        && message.FileSize is not > StageWhatsAppMedia.MaximumBytes;

    /// <summary>
    /// The chats whose files Pegasus wants: where staff set the override on,
    /// and, with no override and the setting on, where a contact link is
    /// confirmed.
    /// </summary>
    internal static IQueryable<WhatsAppChatEntity> EligibleChats(PegasusDbContext context, bool autoIngestLinkedChats) =>
        context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(chat => chat.AutoIngestImagesOverride == true
                || (chat.AutoIngestImagesOverride == null
                    && autoIngestLinkedChats
                    && context.Set<WhatsAppChatContactLinkEntity>()
                        .Any(link => link.ChatId == chat.Id && link.State == ConfirmedLinkState)));

    public async Task<WhatsAppMediaTarget?> FindMediaTargetAsync(
        string providerMessageId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var message = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.ProviderMessageId == providerMessageId)
            .Select(item => new
            {
                item.ChatId,
                Requested = item.MediaFetchRequested
                    || (item.RevokedAtUtc == null
                        && context.Set<WhatsAppMessageCaseLinkEntity>()
                            .Any(link => link.MessageId == item.Id && link.UnlinkedAtUtc == null)),
                item.FileHash
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return null;
        }

        var configuration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
        var wanted = await EligibleChats(context, configuration.WhatsAppAutoIngestLinkedChatImages)
            .AnyAsync(item => item.Id == message.ChatId, cancellationToken);
        return new(wanted, message.Requested, message.FileHash);
    }

    public async Task<bool> RecordStagedMediaAsync(
        string providerMessageId,
        string storageKey,
        string sha256,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            var message = await context.Set<RetainedWhatsAppMessageEntity>()
                .SingleOrDefaultAsync(item => item.ProviderMessageId == providerMessageId, cancellationToken);
            if (message is null)
            {
                return false;
            }

            if (message.StagedBlobKey == storageKey && message.StagedBlobSha256 == sha256)
            {
                return true;
            }

            message.StagedBlobKey = storageKey;
            message.StagedBlobSha256 = sha256;
            message.UpdatedAtUtc = nowUtc;
            message.Version++;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 2)
            {
                // The message changed since it was read (a batch updated it); read it again.
            }
        }
    }

    public async Task<int> GetRetentionDaysAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return (await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken)).WhatsAppRetentionDays;
    }

    public async Task<WhatsAppPurgeResult> PurgeExpiredAsync(
        DateTimeOffset cutoffUtc,
        int maximumMessages,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumMessages);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var candidates = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.TimestampUtc < cutoffUtc
                && item.IntakeReceiptId == null
                && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == item.Id))
            .OrderBy(item => item.TimestampUtc)
            .ThenBy(item => item.Id)
            .Take(maximumMessages)
            .Select(item => new { item.Id, item.StagedBlobKey })
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
        {
            return new(0, []);
        }

        // The conditions are asked again at the delete, so a message linked
        // since the read stays.
        var ids = candidates.Select(item => item.Id).ToList();
        var deleted = await context.Set<RetainedWhatsAppMessageEntity>()
            .Where(item => ids.Contains(item.Id)
                && item.IntakeReceiptId == null
                && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == item.Id))
            .ExecuteDeleteAsync(cancellationToken);

        var keys = candidates
            .Select(item => item.StagedBlobKey)
            .Where(key => WhatsAppMediaKeys.IsKey(key))
            .Select(key => key!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (keys.Count == 0)
        {
            return new(deleted, []);
        }

        var stillNamed = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.StagedBlobKey != null && keys.Contains(item.StagedBlobKey))
            .Select(item => item.StagedBlobKey!)
            .Distinct()
            .ToListAsync(cancellationToken);
        return new(deleted, [.. keys.Except(stillNamed, StringComparer.Ordinal)]);
    }

    /// <summary>The batch's items by key, the last of two with one key winning.</summary>
    private static List<T> LastWins<T>(IReadOnlyList<T>? items, Func<T, string> key) =>
        (items ?? [])
            .GroupBy(key, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToList();
}
