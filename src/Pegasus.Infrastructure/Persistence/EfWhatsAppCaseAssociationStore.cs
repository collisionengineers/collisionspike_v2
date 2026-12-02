using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// WhatsApp messages' links to Cases. A link that ends stays as a row, so a
/// message staff unlinked is never linked again by the sweep. The sweep's
/// reads and the staff writes mirror the mail association: a Case takes a
/// link while it has an open workflow or is a Triage Case.
/// </summary>
internal sealed class EfWhatsAppCaseAssociationStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppCaseAssociationStore
{
    internal const string SystemActorId = "whatsapp-association";
    private const string DefaultManualReason = "staff";
    private const string PolicyVersion = "whatsapp-case-association/v1";
    private static readonly ActionActor SystemActor = ActionActor.SystemWorker(SystemActorId);

    public async Task<IReadOnlyList<WhatsAppAssociationPosition>> ListUnlinkedAsync(
        WhatsAppAssociationPosition? after,
        int maximum,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var hasAfter = after is not null;
        var afterAt = after?.TimestampUtc ?? DateTimeOffset.MinValue;
        var afterId = after?.MessageId ?? Guid.Empty;
        var rows = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => message.RevokedAtUtc == null
                && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                && (!hasAfter
                    || message.TimestampUtc > afterAt
                    || (message.TimestampUtc == afterAt && message.Id.CompareTo(afterId) > 0))
                && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == message.Id))
            .OrderBy(message => message.TimestampUtc)
            .ThenBy(message => message.Id)
            .Take(maximum)
            .Select(message => new { message.TimestampUtc, message.Id })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(row => new WhatsAppAssociationPosition(row.TimestampUtc, row.Id))];
    }

    public async Task<IReadOnlyList<WhatsAppAssociationPosition>> ListRetainedSinceAsync(
        DateTimeOffset? sinceUtc,
        int maximum,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var hasSince = sinceUtc is not null;
        var since = sinceUtc ?? DateTimeOffset.MinValue;
        var rows = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(message => (!hasSince || message.RetainedAtUtc >= since)
                && message.RevokedAtUtc == null
                && message.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == message.Id))
            .OrderByDescending(message => message.RetainedAtUtc)
            .ThenByDescending(message => message.TimestampUtc)
            .ThenByDescending(message => message.Id)
            .Take(maximum)
            .Select(message => new { message.TimestampUtc, message.Id })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(row => new WhatsAppAssociationPosition(row.TimestampUtc, row.Id))];
    }

    public async Task<WhatsAppAssociationEvidence?> ReadEvidenceAsync(
        Guid messageId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var message = await context.Set<RetainedWhatsAppMessageEntity>()
            .AsNoTracking()
            .Where(item => item.Id == messageId
                && item.RevokedAtUtc == null
                && item.TriageDisposition == EfWhatsAppStore.UndecidedDisposition
                && !context.Set<WhatsAppMessageCaseLinkEntity>().Any(link => link.MessageId == item.Id))
            .Select(item => new
            {
                item.Id,
                item.ChatId,
                item.FromMe,
                IsGroup = context.Set<WhatsAppChatEntity>().Any(chat => chat.Id == item.ChatId && chat.IsGroup),
                item.AuthorJid,
                item.TimestampUtc,
                item.QuotedStanzaId,
                item.ParentAlbumMessageKey,
                item.Body,
                item.Caption,
                item.FileName
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (message is null)
        {
            return null;
        }

        // The reader quotes the bare stanza id; a stored message's id is
        // "{fromMe}_{chatJid}_{stanzaId}" with the author's jid after it in a group.
        var stanzaId = message.QuotedStanzaId?.Trim();
        var stanzaSuffix = "_" + stanzaId;
        var stanzaMiddle = stanzaSuffix + "_";
        var quoted = string.IsNullOrEmpty(stanzaId)
            ? []
            : await LinkedCaseIdsAsync(
                context,
                context.Set<RetainedWhatsAppMessageEntity>()
                    .Where(item => item.ChatId == message.ChatId
                        && (item.ProviderMessageId == stanzaId
                            || item.ProviderMessageId.EndsWith(stanzaSuffix)
                            || item.ProviderMessageId.Contains(stanzaMiddle)))
                    .Select(item => item.Id),
                cancellationToken);

        var burstFrom = message.TimestampUtc.AddSeconds(-WhatsAppCaseAssociationPolicy.BurstSeconds);
        var burstTo = message.TimestampUtc.AddSeconds(WhatsAppCaseAssociationPolicy.BurstSeconds);
        var album = message.ParentAlbumMessageKey;
        var author = message.AuthorJid;
        var fromMe = message.FromMe;
        // In a group, an inbound message with no author could be anyone's.
        var canBurst = !message.IsGroup || fromMe || author != null;
        var siblings = await LinkedCaseIdsAsync(
            context,
            context.Set<RetainedWhatsAppMessageEntity>()
                .Where(item => item.ChatId == message.ChatId
                    && item.Id != message.Id
                    && ((album != null && item.ParentAlbumMessageKey == album)
                        || (canBurst
                            && item.FromMe == fromMe
                            && item.AuthorJid == author
                            && item.TimestampUtc >= burstFrom
                            && item.TimestampUtc <= burstTo)))
                .Select(item => item.Id),
            cancellationToken);

        // The message's own words: a Case's reference or a claim reference
        // they name, and the one registration they name.
        var claimTokens = MailClaimReferenceTokens.Extract(message.Body, message.Caption, message.FileName);
        var (claimCaseIds, matchedClaimTokens) = await EfIntakeMutationStore.ClaimReferenceCaseIdsAsync(
            context, claimTokens, cancellationToken);
        var tokens = claimTokens.ToArray();
        var referenced = tokens.Length == 0
            ? []
            : await context.Cases
                .AsNoTracking()
                .Where(item => tokens.Contains(item.Reference)
                    && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.Id
                            && workflow.ArchivedAtUtc == null)
                        || context.Triage.Any(triage => triage.CaseId == item.Id)))
                .Select(item => new { item.Id, item.Reference })
                .ToListAsync(cancellationToken);
        var referenceCaseIds = claimCaseIds.Concat(referenced.Select(item => item.Id)).Distinct().ToArray();

        var text = string.Join('\n', new[] { message.Body, message.Caption, message.FileName }
            .Where(part => !string.IsNullOrWhiteSpace(part)));
        var registrationCaseIds = MessageRegistrationExtractor.Extract(
                text,
                matchedClaimTokens.Concat(referenced.Select(item => item.Reference))) is [var registration]
            ? RegistrationCaseNarrower.Narrow(
                await EfIntakeMutationStore.RegistrationCandidatesAsync(context, registration, cancellationToken),
                null)
            : [];

        // Every set is cut once to the Cases that can take a link, because the
        // policy cannot tell the difference.
        var linkable = await LinkableCaseIdsAsync(
            context,
            [.. quoted, .. siblings, .. referenceCaseIds, .. registrationCaseIds],
            cancellationToken);
        return new(
            message.Id,
            [.. quoted.Where(linkable.Contains)],
            [.. siblings.Where(linkable.Contains)],
            [.. referenceCaseIds.Where(linkable.Contains)],
            [.. registrationCaseIds.Where(linkable.Contains)]);
    }

    public Task<bool> LinkAutomaticallyAsync(
        Guid messageId,
        WhatsAppAssociationTarget target,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => LinkAutomaticallyOnceAsync(messageId, target, nowUtc, token),
            cancellationToken);

    private async Task<bool> LinkAutomaticallyOnceAsync(
        Guid messageId,
        WhatsAppAssociationTarget target,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        // Another run or staff may have linked or unlinked it since it was read.
        if (!await context.Set<RetainedWhatsAppMessageEntity>()
                .AnyAsync(item => item.Id == messageId && item.RevokedAtUtc == null, cancellationToken)
            || await context.Set<WhatsAppMessageCaseLinkEntity>()
                .AnyAsync(item => item.MessageId == messageId, cancellationToken)
            || !(await LinkableCaseIdsAsync(context, [target.CaseId], cancellationToken)).Contains(target.CaseId))
        {
            return false;
        }

        var operationKey = $"whatsapp-association:{messageId:N}";
        context.Set<WhatsAppMessageCaseLinkEntity>().Add(new()
        {
            Id = Guid.NewGuid(),
            MessageId = messageId,
            CaseId = target.CaseId,
            LinkedByActor = SystemActorId,
            LinkedAtUtc = nowUtc,
            LinkReason = target.Reason,
            PolicyKey = WhatsAppCaseAssociationPolicy.PolicyKey,
            PolicyVersion = WhatsAppCaseAssociationPolicy.PolicyVersion,
            OperationKey = operationKey
        });
        EfOrganizationAdministration.AddHistory(
            context,
            "case",
            target.CaseId,
            "whatsapp_message_linked",
            SystemActor,
            operationKey,
            nowUtc,
            target.Reason,
            null,
            new LinkHistory([messageId], target.Reason),
            PolicyVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public Task<WhatsAppLinkMessagesResult> LinkAsync(
        WhatsAppManualCaseLink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => LinkOnceAsync(request, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppLinkMessagesResult> LinkOnceAsync(
        WhatsAppManualCaseLink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        if (!(await LinkableCaseIdsAsync(context, [request.CaseId], cancellationToken)).Contains(request.CaseId))
        {
            throw new WhatsAppCaseLinkException(
                await context.Cases.AnyAsync(item => item.Id == request.CaseId, cancellationToken)
                    ? WhatsAppCaseLinkError.CaseNotLinkable
                    : WhatsAppCaseLinkError.CaseNotFound);
        }

        var messageIds = request.MessageIds.ToArray();
        if (await context.Set<RetainedWhatsAppMessageEntity>()
                .CountAsync(item => messageIds.Contains(item.Id), cancellationToken) != messageIds.Length)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.MessageNotFound);
        }

        // A message already on the Case is left alone, and so is one this
        // request linked before and staff have since unlinked.
        var keys = messageIds.ToDictionary(id => id, id => $"{request.OperationKey}:{id:N}");
        var keyValues = keys.Values.ToArray();
        var onCase = await context.Set<WhatsAppMessageCaseLinkEntity>()
            .AsNoTracking()
            .Where(item => item.CaseId == request.CaseId
                && ((item.UnlinkedAtUtc == null && messageIds.Contains(item.MessageId))
                    || keyValues.Contains(item.OperationKey)))
            .Select(item => new { item.MessageId })
            .ToListAsync(cancellationToken);
        var settled = onCase.Select(item => item.MessageId).ToHashSet();

        var linked = new List<Guid>();
        foreach (var messageId in messageIds.Where(id => !settled.Contains(id)))
        {
            context.Set<WhatsAppMessageCaseLinkEntity>().Add(new()
            {
                Id = Guid.NewGuid(),
                MessageId = messageId,
                CaseId = request.CaseId,
                LinkedByActor = request.Actor.SubjectId,
                LinkedAtUtc = nowUtc,
                LinkReason = request.Reason ?? DefaultManualReason,
                OperationKey = keys[messageId]
            });
            linked.Add(messageId);
        }

        if (linked.Count > 0)
        {
            EfOrganizationAdministration.AddHistory(
                context,
                "case",
                request.CaseId,
                "whatsapp_message_linked",
                request.Actor,
                request.OperationKey,
                nowUtc,
                request.Reason,
                null,
                new LinkHistory(linked, request.Reason ?? DefaultManualReason),
                PolicyVersion);
            await context.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new(linked.Count, messageIds.Length - linked.Count);
    }

    public Task<WhatsAppUnlinkResult> UnlinkAsync(
        WhatsAppManualCaseUnlink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => UnlinkOnceAsync(request, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppUnlinkResult> UnlinkOnceAsync(
        WhatsAppManualCaseUnlink request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        var link = await context.Set<WhatsAppMessageCaseLinkEntity>()
            .SingleOrDefaultAsync(
                item => item.CaseId == request.CaseId
                    && item.MessageId == request.MessageId
                    && item.UnlinkedAtUtc == null,
                cancellationToken);
        if (link is null)
        {
            // The same request sent again has already done it.
            var caseKey = request.CaseId.ToString("D");
            if (await context.ActionHistory.AnyAsync(
                    item => item.AggregateType == "case"
                        && item.AggregateId == caseKey
                        && item.EventKind == "whatsapp_message_unlinked"
                        && item.CorrelationId == request.OperationKey,
                    cancellationToken))
            {
                return new(true);
            }

            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
        }

        link.UnlinkedAtUtc = nowUtc;
        link.UnlinkedByActor = request.Actor.SubjectId;
        link.UnlinkReason = request.Reason;
        EfOrganizationAdministration.AddHistory(
            context,
            "case",
            request.CaseId,
            "whatsapp_message_unlinked",
            request.Actor,
            request.OperationKey,
            nowUtc,
            request.Reason,
            new LinkHistory([request.MessageId], link.LinkReason),
            new LinkHistory([request.MessageId], request.Reason ?? DefaultManualReason),
            PolicyVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(false);
    }

    /// <summary>The Cases the given messages stand linked to now.</summary>
    private static async Task<Guid[]> LinkedCaseIdsAsync(
        PegasusDbContext context,
        IQueryable<Guid> messageIds,
        CancellationToken cancellationToken) =>
        await context.Set<WhatsAppMessageCaseLinkEntity>()
            .AsNoTracking()
            .Where(link => link.UnlinkedAtUtc == null && messageIds.Contains(link.MessageId))
            .Select(link => link.CaseId)
            .Distinct()
            .ToArrayAsync(cancellationToken);

    /// <summary>
    /// Of the given Cases, those that can take a link: one with an open
    /// workflow, or a Triage Case (a reply links to a Triage as it links to a
    /// Case).
    /// </summary>
    private static async Task<HashSet<Guid>> LinkableCaseIdsAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> caseIds,
        CancellationToken cancellationToken)
    {
        var candidates = caseIds.Distinct().ToArray();
        if (candidates.Length == 0)
        {
            return [];
        }

        return (await context.Cases
                .AsNoTracking()
                .Where(item => candidates.Contains(item.Id)
                    && (context.CaseWorkflows.Any(workflow => workflow.CaseId == item.Id
                            && workflow.ArchivedAtUtc == null)
                        || context.Triage.Any(triage => triage.CaseId == item.Id)))
                .Select(item => item.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
    }

    private sealed record LinkHistory(IReadOnlyList<Guid> MessageIds, string Reason);
}
