using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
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

    private static readonly (string FieldName, string Role)[] CaseContactFields =
    [
        (CaseDataFieldNames.ClaimSourceId, "claim_source"),
        (CaseDataFieldNames.RepairerId, "repairer")
    ];

    public async Task<IReadOnlyList<WhatsAppCaseContact>> ListCaseContactsAsync(
        Guid caseId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var principal = await (
                from kase in context.Cases
                join principalRecord in context.Principals on kase.PrincipalId equals principalRecord.Id
                join organization in context.Organizations on principalRecord.OrganizationId equals organization.Id
                where kase.Id == caseId
                select new { organization.Id, organization.Name })
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        if (principal is null)
        {
            return [];
        }

        var contacts = new List<WhatsAppCaseContact> { new(principal.Id, principal.Name, "principal") };
        var workIds = CaseWorkScope.SelectedIds(context, caseId, CaseWorkSelector.Current);
        var fields = await context.CaseDataFields
            .AsNoTracking()
            .Where(field => workIds.Contains(field.WorkId)
                && (field.FieldName == CaseDataFieldNames.ClaimSourceId
                    || field.FieldName == CaseDataFieldNames.RepairerId))
            .ToListAsync(cancellationToken);
        foreach (var (fieldName, role) in CaseContactFields)
        {
            if (CaseDataFieldValues.Accepted(fields, fieldName) is { } value
                && Guid.TryParseExact(value, "D", out var organizationId))
            {
                var name = await context.Organizations
                    .AsNoTracking()
                    .Where(organization => organization.Id == organizationId)
                    .Select(organization => organization.Name)
                    .SingleOrDefaultAsync(cancellationToken);
                if (name is not null)
                {
                    contacts.Add(new(organizationId, name, role));
                }
            }
        }

        var ids = contacts.Select(contact => contact.OrganizationId).ToList();
        var confirmed = await context.Set<WhatsAppChatContactLinkEntity>()
            .AsNoTracking()
            .Where(link => ids.Contains(link.OrganizationId) && link.State == WhatsAppLinkStates.Confirmed)
            .Select(link => link.OrganizationId)
            .Distinct()
            .ToListAsync(cancellationToken);
        return [.. contacts.Where(contact => confirmed.Contains(contact.OrganizationId))];
    }

    public async Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
        Guid organizationId,
        WhatsAppContactFeedFilter filter,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var chats = context.Set<WhatsAppChatContactLinkEntity>()
            .Where(link => link.OrganizationId == organizationId && link.State == WhatsAppLinkStates.Confirmed)
            .Select(link => link.ChatId);
        var messages = context.Set<RetainedWhatsAppMessageEntity>().Where(message => chats.Contains(message.ChatId));
        if (filter.SinceUtc is { } since)
        {
            messages = messages.Where(message => message.TimestampUtc >= since);
        }

        if (filter.Text is { } text)
        {
            // A registration is read without its spaces and hyphens on both sides.
            var compact = text.Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal);
            messages = messages.Where(message =>
                (message.Body != null && message.Body.Contains(text))
                || (message.Caption != null && message.Caption.Contains(text))
                || (message.FileName != null && message.FileName.Contains(text))
                || (compact != ""
                    && message.FreshRegistrationsJson != null
                    && message.FreshRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(compact))
                || (compact != ""
                    && message.QuotedRegistrationsJson != null
                    && message.QuotedRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(compact)));
        }

        if (filter.Registration is { } registration)
        {
            // The registration is read without its spaces and hyphens,
            // against what the message's text named and what it quoted; the column's collation ignores case.
            var plate = registration.Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal)
                .ToUpperInvariant();
            messages = messages.Where(message =>
                plate != ""
                && ((message.FreshRegistrationsJson != null
                        && message.FreshRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(plate))
                    || (message.QuotedRegistrationsJson != null
                        && message.QuotedRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(plate))));
        }

        if (filter.NotOnCaseId is { } notOnCase)
        {
            messages = messages.Where(message => !context.Set<WhatsAppMessageCaseLinkEntity>().Any(
                link => link.MessageId == message.Id && link.CaseId == notOnCase && link.UnlinkedAtUtc == null));
        }

        return await PageAsync(context, messages, page, cancellationToken);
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

    public async Task<byte[]?> FindThumbnailAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.Id == messageId && message.RevokedAtUtc == null)
            .Select(message => message.Thumbnail)
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<WhatsAppChatPage> ListChatsAsync(
        WhatsAppChatQuery query,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var messages = context.Set<RetainedWhatsAppMessageEntity>();
        var links = context.Set<WhatsAppMessageCaseLinkEntity>();
        var contactLinks = context.Set<WhatsAppChatContactLinkEntity>();
        var chats = context.Set<WhatsAppChatEntity>().AsQueryable();
        chats = query.Scope switch
        {
            WhatsAppChatScope.Groups => chats.Where(chat => chat.IsGroup),
            WhatsAppChatScope.Direct => chats.Where(chat => !chat.IsGroup),
            WhatsAppChatScope.SuggestedLinks => chats.Where(chat => contactLinks.Any(
                link => link.ChatId == chat.Id && link.State == WhatsAppLinkStates.Suggested)),
            WhatsAppChatScope.NeedsCase => chats.Where(chat => messages.Any(
                message => message.ChatId == chat.Id
                    && message.RevokedAtUtc == null
                    && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                    && !links.Any(link => link.MessageId == message.Id))),
            // A chat marked unread without an unread message reads -1.
            WhatsAppChatScope.Unread => chats.Where(chat => chat.UnreadCount != 0),
            _ => chats
        };
        var organizations = context.Set<OrganizationEntity>();
        IQueryable<WhatsAppChatEntity> ConfirmedRole(string role) => chats.Where(chat => contactLinks.Any(
            link => link.ChatId == chat.Id
                && link.State == WhatsAppLinkStates.Confirmed
                && organizations.Any(organization => organization.Id == link.OrganizationId && organization.Role == role)));
        chats = query.Contact switch
        {
            WhatsAppContactFilter.Principal => ConfirmedRole("principal"),
            WhatsAppContactFilter.ClaimSource => ConfirmedRole("claim_source"),
            WhatsAppContactFilter.Repairer => ConfirmedRole("repairer"),
            WhatsAppContactFilter.Suggested => chats.Where(chat =>
                contactLinks.Any(link => link.ChatId == chat.Id && link.State == WhatsAppLinkStates.Suggested)
                && !contactLinks.Any(link => link.ChatId == chat.Id && link.State == WhatsAppLinkStates.Confirmed)),
            WhatsAppContactFilter.NoContact => chats.Where(chat => !contactLinks.Any(
                link => link.ChatId == chat.Id
                    && (link.State == WhatsAppLinkStates.Suggested || link.State == WhatsAppLinkStates.Confirmed))),
            _ => chats
        };
        if (query.AuditSeedCategory is { } category)
        {
            if (!string.Equals(category, WhatsAppAuditCategories.All, StringComparison.Ordinal))
            {
                chats = chats.Where(chat => chat.AuditSeedCategory == category);
            }
        }
        else
        {
            // A chat the audit called private or CE internal shows only when its category is asked for.
            chats = chats.Where(chat => chat.AuditSeedCategory == null
                || (chat.AuditSeedCategory != WhatsAppAuditCategories.Private
                    && chat.AuditSeedCategory != WhatsAppAuditCategories.CeInternal));
        }

        if (query.Search is { } text)
        {
            // A registration is read without its spaces and hyphens on both sides.
            var plate = text.Replace(" ", string.Empty, StringComparison.Ordinal)
                .Replace("-", string.Empty, StringComparison.Ordinal);
            var phone = PhoneDigits(text);
            var members = context.Set<WhatsAppGroupParticipantEntity>();
            var identities = context.Set<WhatsAppIdentityMappingEntity>();
            chats = chats.Where(chat => chat.DisplayName.Contains(text)
                || messages.Any(message => message.ChatId == chat.Id
                    && ((message.Body != null && message.Body.Contains(text))
                        || (message.Caption != null && message.Caption.Contains(text))
                        || (message.FileName != null && message.FileName.Contains(text))
                        || (plate != ""
                            && ((message.FreshRegistrationsJson != null
                                    && message.FreshRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(plate))
                                || (message.QuotedRegistrationsJson != null
                                    && message.QuotedRegistrationsJson.Replace(" ", "").Replace("-", "").Contains(plate))))))
                || contactLinks.Any(link => link.ChatId == chat.Id
                    && link.State != WhatsAppLinkStates.Dismissed
                    && organizations.Any(organization => organization.Id == link.OrganizationId
                        && organization.Name.Contains(text)))
                || (phone != ""
                    && ((chat.CounterpartyPhoneNormalized != null && chat.CounterpartyPhoneNormalized.Contains(phone))
                        || members.Any(member => member.ChatId == chat.Id
                            && member.PhoneNormalized != null
                            && member.PhoneNormalized.Contains(phone))
                        // A chat or member known by an @lid id has the number the reader mapped it to.
                        || identities.Any(identity => identity.NormalizedUkPhone != null
                            && identity.NormalizedUkPhone.Contains(phone)
                            && (identity.LidJid == chat.ChatJid
                                || members.Any(member => member.ChatId == chat.Id
                                    && member.ParticipantJid == identity.LidJid))))));
        }

        var total = await chats.CountAsync(cancellationToken);
        var rows = await chats
            .OrderByDescending(chat => chat.LastActivityUtc)
            .ThenBy(chat => chat.Id)
            .Skip(query.Skip)
            .Take(query.Take)
            .Select(chat => new
            {
                chat.Id,
                chat.DisplayName,
                chat.IsGroup,
                chat.MemberCount,
                chat.LastActivityUtc,
                chat.UnreadCount,
                MessageCount = messages.Count(message => message.ChatId == chat.Id),
                NeedsCaseCount = messages.Count(message => message.ChatId == chat.Id
                    && message.RevokedAtUtc == null
                    && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                    && !links.Any(link => link.MessageId == message.Id)),
                Last = messages
                    .Where(message => message.ChatId == chat.Id)
                    .OrderByDescending(message => message.TimestampUtc)
                    .ThenByDescending(message => message.Id)
                    .Select(message => new
                    {
                        message.TimestampUtc,
                        message.FromMe,
                        Text = message.Body ?? message.Caption ?? message.FileName
                    })
                    .FirstOrDefault()
            })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return new([], total);
        }

        var contacts = await ContactChipsAsync(context, [.. rows.Select(row => row.Id)], cancellationToken);
        return new(
        [
            .. rows.Select(row => new WhatsAppChatRow(
                row.Id,
                row.DisplayName,
                row.IsGroup,
                row.MemberCount,
                row.LastActivityUtc,
                row.UnreadCount,
                row.MessageCount,
                row.NeedsCaseCount,
                Clip(row.Last?.Text),
                row.Last?.FromMe,
                row.Last?.TimestampUtc,
                contacts[row.Id].ToList()))
        ], total);
    }

    public async Task<IReadOnlyList<WhatsAppContactChat>> ListContactChatsAsync(
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await (
                from link in context.Set<WhatsAppChatContactLinkEntity>()
                join chat in context.Set<WhatsAppChatEntity>() on link.ChatId equals chat.Id
                where link.OrganizationId == organizationId && link.State != WhatsAppLinkStates.Dismissed
                select new WhatsAppContactChat(
                    chat.Id,
                    chat.DisplayName,
                    chat.IsGroup,
                    chat.MemberCount,
                    chat.LastActivityUtc,
                    link.State,
                    link.EvidenceKind,
                    link.EvidenceSummary,
                    link.Version))
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        return
        [
            .. rows
                .OrderBy(row => row.State == WhatsAppLinkStates.Confirmed ? -1 : WhatsAppLinkEvidence.Rank(row.EvidenceKind!, row.EvidenceSummary))
                .ThenByDescending(row => row.LastActivityUtc)
                .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
        ];
    }

    public async Task<IReadOnlyList<WhatsAppContactChat>> FindChatsForContactAsync(
        Guid organizationId,
        string text,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var own = context.Set<WhatsAppChatContactLinkEntity>().Where(link => link.OrganizationId == organizationId);
        return await (
                from chat in context.Set<WhatsAppChatEntity>()
                join item in own on chat.Id equals item.ChatId into links
                from link in links.DefaultIfEmpty()
                where chat.DisplayName.Contains(text)
                    && (link == null || link.State != WhatsAppLinkStates.Confirmed)
                    && (chat.AuditSeedCategory == null
                        || (chat.AuditSeedCategory != WhatsAppAuditCategories.Private
                            && chat.AuditSeedCategory != WhatsAppAuditCategories.CeInternal))
                orderby chat.LastActivityUtc descending, chat.Id
                select new WhatsAppContactChat(
                    chat.Id,
                    chat.DisplayName,
                    chat.IsGroup,
                    chat.MemberCount,
                    chat.LastActivityUtc,
                    link == null ? null : link.State,
                    link == null ? null : link.EvidenceKind,
                    link == null ? null : link.EvidenceSummary,
                    link == null ? (long?)null : link.Version))
            .AsNoTracking()
            .Take(WhatsAppContactChat.MaximumFound)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, int>> CountConfirmedChatsAsync(
        IReadOnlyList<Guid> organizationIds,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<WhatsAppChatContactLinkEntity>()
            .AsNoTracking()
            .Where(link => link.State == WhatsAppLinkStates.Confirmed && organizationIds.Contains(link.OrganizationId))
            .GroupBy(link => link.OrganizationId)
            .Select(group => new { group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Key, item => item.Count, cancellationToken);
    }

    public async Task<WhatsAppChatHeader?> ReadChatAsync(Guid chatId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var messages = context.Set<RetainedWhatsAppMessageEntity>();
        var links = context.Set<WhatsAppMessageCaseLinkEntity>();
        var chat = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Where(item => item.Id == chatId)
            .Select(item => new
            {
                item.Id,
                item.DisplayName,
                item.IsGroup,
                item.MemberCount,
                item.LastActivityUtc,
                item.UnreadCount,
                item.GroupDescription,
                item.AuditSeedCategory,
                item.AutoIngestImagesOverride,
                item.Version,
                MessageCount = messages.Count(message => message.ChatId == item.Id),
                NeedsCaseCount = messages.Count(message => message.ChatId == item.Id
                    && message.RevokedAtUtc == null
                    && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                    && !links.Any(link => link.MessageId == message.Id))
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (chat is null)
        {
            return null;
        }

        var members = await context.Set<WhatsAppGroupParticipantEntity>()
            .AsNoTracking()
            .Where(item => item.ChatId == chatId)
            .OrderBy(item => item.DisplayName)
            .ThenBy(item => item.ParticipantJid)
            .Select(item => new WhatsAppMemberRow(
                item.ParticipantJid, item.DisplayName, item.PhoneNormalized, item.IsAdmin || item.IsSuperAdmin))
            .ToListAsync(cancellationToken);
        var contacts = await ContactChipsAsync(context, [chatId], cancellationToken);
        return new(
            new WhatsAppChatRow(
                chat.Id,
                chat.DisplayName,
                chat.IsGroup,
                chat.MemberCount,
                chat.LastActivityUtc,
                chat.UnreadCount,
                chat.MessageCount,
                chat.NeedsCaseCount,
                null,
                null,
                null,
                contacts[chatId].ToList()),
            chat.Version,
            chat.GroupDescription,
            chat.AuditSeedCategory,
            chat.AutoIngestImagesOverride,
            members);
    }

    public async Task<IReadOnlyList<WhatsAppThreadMessage>> ListThreadAsync(
        Guid chatId,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await PageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message => message.ChatId == chatId),
            page,
            cancellationToken);
        return await WithReceiptsAsync(context, rows, cancellationToken);
    }

    public async Task<WhatsAppMessageWindow?> ReadWindowAsync(
        Guid messageId,
        int before,
        int after,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var target = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.Id == messageId)
            .Select(message => new { message.Id, message.ChatId, message.TimestampUtc })
            .SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return null;
        }

        var chatId = target.ChatId;
        var at = target.TimestampUtc;
        var targetId = target.Id;
        // The database orders and compares the ids, as a page does.
        var earlier = before <= 0
            ? new List<Guid>()
            : await context.Set<RetainedWhatsAppMessageEntity>()
                .AsNoTracking()
                .Where(message => message.ChatId == chatId
                    && (message.TimestampUtc < at
                        || (message.TimestampUtc == at && message.Id.CompareTo(targetId) < 0)))
                .OrderByDescending(message => message.TimestampUtc)
                .ThenByDescending(message => message.Id)
                .Select(message => message.Id)
                .Take(before)
                .ToListAsync(cancellationToken);
        var later = after <= 0
            ? new List<Guid>()
            : await context.Set<RetainedWhatsAppMessageEntity>()
                .AsNoTracking()
                .Where(message => message.ChatId == chatId
                    && (message.TimestampUtc > at
                        || (message.TimestampUtc == at && message.Id.CompareTo(targetId) > 0)))
                .OrderBy(message => message.TimestampUtc)
                .ThenBy(message => message.Id)
                .Select(message => message.Id)
                .Take(after)
                .ToListAsync(cancellationToken);
        var ids = new List<Guid>(earlier.Count + later.Count + 1);
        ids.AddRange(earlier);
        ids.Add(targetId);
        ids.AddRange(later);
        var rows = await PageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message => ids.Contains(message.Id)),
            new WhatsAppPage(null, null, ids.Count),
            cancellationToken);
        var threaded = await WithReceiptsAsync(context, rows, cancellationToken);
        return rows.Count == 0
            ? null
            : new WhatsAppMessageWindow(chatId, rows[0].ChatName, targetId, [.. Enumerable.Reverse(threaded)]);
    }

    private static async Task<IReadOnlyList<WhatsAppThreadMessage>> WithReceiptsAsync(
        PegasusDbContext context,
        IReadOnlyList<WhatsAppMessageRow> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
        {
            return [];
        }

        var outbound = rows.Where(row => row.FromMe).Select(row => row.MessageId).ToList();
        var receipts = outbound.Count == 0
            ? Array.Empty<WhatsAppMessageReceiptEntity>().ToLookup(item => item.MessageId)
            : (await context.Set<WhatsAppMessageReceiptEntity>()
                    .AsNoTracking()
                    .Where(item => outbound.Contains(item.MessageId))
                    .OrderBy(item => item.ReceiverJid)
                    .ToListAsync(cancellationToken))
                .ToLookup(item => item.MessageId);
        return
        [
            .. rows.Select(row => new WhatsAppThreadMessage(
                row,
                [
                    .. receipts[row.MessageId].Select(item => new WhatsAppReceiptRow(
                        item.ReceiverJid, item.ReceiverDisplayName, item.DeliveredAtUtc, item.ReadAtUtc, item.PlayedAtUtc))
                ]))
        ];
    }

    public async Task<IReadOnlyList<WhatsAppMessageRow>> SearchMessagesAsync(
        string text,
        WhatsAppPage page,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await PageAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>().Where(message =>
                (message.Body != null && message.Body.Contains(text))
                || (message.Caption != null && message.Caption.Contains(text))
                || (message.FileName != null && message.FileName.Contains(text))),
            page,
            cancellationToken);
    }

    /// <summary>The suggested and confirmed contacts of each chat, confirmed first.</summary>
    private static async Task<ILookup<Guid, WhatsAppContactChip>> ContactChipsAsync(
        PegasusDbContext context,
        IReadOnlyList<Guid> chatIds,
        CancellationToken cancellationToken) =>
        (await (
                from link in context.Set<WhatsAppChatContactLinkEntity>()
                join organization in context.Set<OrganizationEntity>() on link.OrganizationId equals organization.Id
                where chatIds.Contains(link.ChatId) && link.State != WhatsAppLinkStates.Dismissed
                select new
                {
                    link.ChatId,
                    Chip = new WhatsAppContactChip(
                        link.Id,
                        link.OrganizationId,
                        organization.Name,
                        organization.Role,
                        link.State,
                        link.EvidenceKind,
                        link.EvidenceSummary,
                        link.RelationshipNote,
                        link.Version)
                })
            .AsNoTracking()
            .ToListAsync(cancellationToken))
        // Confirmed first, then the best evidenced suggestion, then by name.
        .OrderBy(item => item.Chip.State == WhatsAppLinkStates.Confirmed ? 0 : 1)
        .ThenBy(item => WhatsAppLinkEvidence.Rank(item.Chip.EvidenceKind, item.Chip.EvidenceSummary))
        .ThenBy(item => item.Chip.ContactName, StringComparer.OrdinalIgnoreCase)
        .ToLookup(item => item.ChatId, item => item.Chip);

    /// <summary>
    /// The digits a phone number is looked for by, without the country code
    /// or the leading 0 a stored number may or may not carry; empty when the
    /// text is not a phone number.
    /// </summary>
    private static string PhoneDigits(string text)
    {
        if (!text.All(character => char.IsAsciiDigit(character) || character is ' ' or '+' or '-' or '(' or ')' or '.'))
        {
            return string.Empty;
        }

        var digits = WhatsAppIngestPolicy.NormalizePhone(text);
        return digits.StartsWith("44", StringComparison.Ordinal) ? digits[2..] : digits;
    }

    private static string? Clip(string? text) =>
        text is { Length: > LastMessageTextLength } ? text[..LastMessageTextLength] : text;

    private const int LastMessageTextLength = 200;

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
        // The database orders and compares the ids; the rows are kept in the
        // order it returns them, so the position the next page starts from is
        // the one this page ended on.
        var rows = await (
                from message in messages
                join chat in context.Set<WhatsAppChatEntity>() on message.ChatId equals chat.Id
                where !hasPosition
                    || message.TimestampUtc < beforeAt
                    || (message.TimestampUtc == beforeAt && message.Id.CompareTo(beforeId) < 0)
                orderby message.TimestampUtc descending, message.Id descending
                select new
                {
                    // What a row shows, without the picture's bytes: they are read one at a time when opened.
                    Message = new RetainedWhatsAppMessageEntity
                    {
                        Id = message.Id,
                        ChatId = message.ChatId,
                        ProviderMessageId = message.ProviderMessageId,
                        FromMe = message.FromMe,
                        IsCollisionEngineersSender = message.IsCollisionEngineersSender,
                        SenderDisplayName = message.SenderDisplayName,
                        SenderPhoneNormalized = message.SenderPhoneNormalized,
                        TimestampUtc = message.TimestampUtc,
                        MessageType = message.MessageType,
                        Body = message.Body,
                        Caption = message.Caption,
                        FileName = message.FileName,
                        MimeType = message.MimeType,
                        FileSize = message.FileSize,
                        FileHash = message.FileHash,
                        IsMediaLocallyCachedOnHost = message.IsMediaLocallyCachedOnHost,
                        StagedBlobKey = message.StagedBlobKey,
                        LocationText = message.LocationText,
                        Latitude = message.Latitude,
                        Longitude = message.Longitude,
                        PollName = message.PollName,
                        EventName = message.EventName,
                        QuotedStanzaId = message.QuotedStanzaId,
                        QuotedBody = message.QuotedBody,
                        ReactionsJson = message.ReactionsJson,
                        FreshRegistrationsJson = message.FreshRegistrationsJson,
                        QuotedRegistrationsJson = message.QuotedRegistrationsJson,
                        RevokedAtUtc = message.RevokedAtUtc,
                        LatestEditTimestampUtc = message.LatestEditTimestampUtc,
                        AckStatus = message.AckStatus,
                        TriageDisposition = message.TriageDisposition
                    },
                    HasThumbnail = message.Thumbnail != null,
                    chat.DisplayName,
                    chat.IsGroup,
                    chat.AutoIngestImagesOverride,
                    Confirmed = context.Set<WhatsAppChatContactLinkEntity>()
                        .Any(link => link.ChatId == chat.Id && link.State == WhatsAppLinkStates.Confirmed)
                })
            .Take(page.Take)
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
                        link.LinkedByActor,
                        link.PromotedCaseDocumentId,
                        link.CaseManualChaseId,
                        link.CaseQueryId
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
                    item.LinkedByActor == EfWhatsAppCaseAssociationStore.SystemActorId,
                    item.PromotedCaseDocumentId,
                    item.CaseManualChaseId,
                    item.CaseQueryId));
        var ended = (await (
                    from link in context.Set<WhatsAppMessageCaseLinkEntity>()
                    join kase in context.Cases on link.CaseId equals kase.Id
                    where ids.Contains(link.MessageId) && link.UnlinkedAtUtc != null
                    orderby link.UnlinkedAtUtc
                    select new { link.MessageId, link.CaseId, kase.Reference, link.UnlinkedAtUtc, link.UnlinkReason })
                .AsNoTracking()
                .ToListAsync(cancellationToken))
            .ToLookup(
                item => item.MessageId,
                item => new WhatsAppEndedLink(item.CaseId, item.Reference, item.UnlinkedAtUtc!.Value, item.UnlinkReason));

        return
        [
            .. rows
                .Select(row => RowOf(
                    row.Message,
                    row.HasThumbnail,
                    row.DisplayName,
                    row.IsGroup,
                    chips[row.Message.Id].ToList(),
                    ended[row.Message.Id].ToList(),
                    row.Confirmed,
                    row.AutoIngestImagesOverride))
        ];
    }

    private static WhatsAppMessageRow RowOf(
        RetainedWhatsAppMessageEntity message,
        bool hasThumbnail,
        string chatName,
        bool chatIsGroup,
        List<WhatsAppCaseChip> cases,
        IReadOnlyList<WhatsAppEndedLink> endedLinks,
        bool chatHasConfirmedContact,
        bool? chatCollectsFiles)
    {
        var revoked = message.RevokedAtUtc is not null;
        return new(
            message.Id,
            message.ProviderMessageId,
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
            cases.Count > 0 && EfWhatsAppStore.LinkAsksForFile(message),
            revoked,
            message.LatestEditTimestampUtc,
            message.AckStatus,
            message.QuotedBody,
            message.QuotedStanzaId,
            ListOf(message.FreshRegistrationsJson),
            ListOf(message.QuotedRegistrationsJson),
            ReactionsOf(message.ReactionsJson),
            cases,
            endedLinks,
            chatHasConfirmedContact,
            chatCollectsFiles)
        {
            HasThumbnail = !revoked && hasThumbnail,
            LocationText = revoked ? null : message.LocationText,
            Latitude = revoked ? null : message.Latitude,
            Longitude = revoked ? null : message.Longitude,
            PollName = revoked ? null : message.PollName,
            EventName = revoked ? null : message.EventName
        };
    }

    private static readonly JsonSerializerOptions ReactionJson = new(JsonSerializerDefaults.Web);

    private static List<WhatsAppReactionView> ReactionsOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<WhatsAppReactionView>>(json, ReactionJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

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
