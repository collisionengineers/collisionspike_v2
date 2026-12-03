using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Chat-to-contact links. A link is never deleted: staff end one by
/// dismissing it. Every change writes its history in the same transaction,
/// and a decision moves a link only from the version the caller read.
/// </summary>
internal sealed class EfWhatsAppContactLinks(
    IDbContextFactory<PegasusDbContext> contextFactory) : IWhatsAppContactLinks
{
    private const string AggregateType = "whatsapp_chat_contact_link";
    private const string PolicyVersion = "whatsapp-chat-contact-links/v1";
    private static readonly ActionActor Suggester = ActionActor.SystemWorker("whatsapp-link-suggester");

    public async Task<WhatsAppLinkingInput> ReadLinkingInputAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var chats = await context.Set<WhatsAppChatEntity>()
            .AsNoTracking()
            .Select(item => new { item.Id, item.ChatJid, item.DisplayName, item.IsGroup, item.CounterpartyPhoneNormalized })
            .ToListAsync(cancellationToken);
        var participants = await context.Set<WhatsAppGroupParticipantEntity>()
            .AsNoTracking()
            .Select(item => new { item.ChatId, item.ParticipantJid, item.PhoneNormalized })
            .ToListAsync(cancellationToken);
        // Most chats and members are known by an @lid id; the reader reports the number it maps to separately.
        var phoneByLid = await context.Set<WhatsAppIdentityMappingEntity>()
            .AsNoTracking()
            .Where(item => item.NormalizedUkPhone != null)
            .Select(item => new { item.LidJid, Phone = item.NormalizedUkPhone! })
            .ToDictionaryAsync(item => item.LidJid, item => item.Phone, StringComparer.Ordinal, cancellationToken);
        var organizations = await context.Set<OrganizationEntity>()
            .AsNoTracking()
            .Select(item => new { item.Id, item.Name, item.Telephone, item.Role, item.Active })
            .ToListAsync(cancellationToken);
        var links = await context.Set<WhatsAppChatContactLinkEntity>()
            .AsNoTracking()
            .Select(item => new { item.ChatId, item.OrganizationId, item.State })
            .ToListAsync(cancellationToken);

        var phonesByChat = participants
            .Select(item => (item.ChatId, Phone: item.PhoneNormalized ?? (phoneByLid.TryGetValue(item.ParticipantJid, out var mapped) ? mapped : null)))
            .Where(item => !string.IsNullOrWhiteSpace(item.Phone))
            .GroupBy(item => item.ChatId)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Phone!).ToList());
        var roleByOrganization = organizations
            .Select(item => (item.Id, Role: TryParseRole(item.Role)))
            .Where(item => item.Role is not null)
            .ToDictionary(item => item.Id, item => item.Role!.Value);

        var confirmed = links.Where(item => item.State == WhatsAppLinkStates.Confirmed).ToList();
        return new WhatsAppLinkingInput(
            [.. chats.Select(item => new WhatsAppChatFacts(
                item.Id,
                item.DisplayName,
                item.IsGroup,
                item.CounterpartyPhoneNormalized ?? (phoneByLid.TryGetValue(item.ChatJid, out var counterparty) ? counterparty : null),
                phonesByChat.TryGetValue(item.Id, out var phones) ? phones : []))],
            [.. organizations
                .Where(item => item.Active && roleByOrganization.ContainsKey(item.Id))
                .Select(item => new WhatsAppContactFacts(
                    item.Id, item.Name, item.Telephone, roleByOrganization[item.Id]))],
            links.Select(item => (item.ChatId, item.OrganizationId)).ToHashSet(),
            confirmed
                .Where(item => roleByOrganization.ContainsKey(item.OrganizationId))
                .GroupBy(item => item.ChatId)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlySet<ContactRole>)group
                        .Select(item => roleByOrganization[item.OrganizationId])
                        .ToHashSet()),
            confirmed
                .Where(item => phonesByChat.ContainsKey(item.ChatId))
                .GroupBy(item => item.OrganizationId)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlySet<string>)group
                        .SelectMany(item => phonesByChat[item.ChatId])
                        .ToHashSet(StringComparer.Ordinal)));
    }

    public async Task<IReadOnlyDictionary<Guid, long>> ReadLinkVersionsAsync(
        Guid chatId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<WhatsAppChatContactLinkEntity>()
            .AsNoTracking()
            .Where(item => item.ChatId == chatId)
            .ToDictionaryAsync(item => item.OrganizationId, item => item.Version, cancellationToken);
    }

    public Task<int> AddSuggestionsAsync(
        IReadOnlyList<WhatsAppSuggestion> suggestions,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => AddSuggestionsOnceAsync(suggestions, nowUtc, token),
            cancellationToken);

    private async Task<int> AddSuggestionsOnceAsync(
        IReadOnlyList<WhatsAppSuggestion> suggestions,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var chatIds = suggestions.Select(item => item.ChatId).Distinct().ToList();
        var existing = (await context.Set<WhatsAppChatContactLinkEntity>()
                .AsNoTracking()
                .Where(item => chatIds.Contains(item.ChatId))
                .Select(item => new { item.ChatId, item.OrganizationId })
                .ToListAsync(cancellationToken))
            .Select(item => (item.ChatId, item.OrganizationId))
            .ToHashSet();

        var added = 0;
        foreach (var suggestion in suggestions)
        {
            if (!existing.Add((suggestion.ChatId, suggestion.OrganizationId)))
            {
                continue;
            }

            var link = new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = suggestion.ChatId,
                OrganizationId = suggestion.OrganizationId,
                State = WhatsAppLinkStates.Suggested,
                EvidenceKind = suggestion.EvidenceKind,
                EvidenceSummary = WhatsAppIngestPolicy.Clip(suggestion.EvidenceSummary, 500),
                CreatedAtUtc = nowUtc,
                OperationKey = $"whatsapp-suggestion:{suggestion.ChatId:N}:{suggestion.OrganizationId:N}",
                Version = 1
            };
            context.Set<WhatsAppChatContactLinkEntity>().Add(link);
            EfOrganizationAdministration.AddHistory(
                context,
                AggregateType,
                link.Id,
                "whatsapp_link_suggested",
                Suggester,
                link.OperationKey,
                nowUtc,
                null,
                null,
                ToHistory(link),
                PolicyVersion);
            added++;
        }

        if (added > 0)
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        return added;
    }

    public Task<WhatsAppLinkDecisionResult> DecideAsync(
        WhatsAppLinkDecision decision,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => DecideOnceAsync(decision, nowUtc, token),
            cancellationToken);

    private async Task<WhatsAppLinkDecisionResult> DecideOnceAsync(
        WhatsAppLinkDecision decision,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        // The chat's row is the first lock, so two decisions on one chat (two
        // confirmations of one type) run one after the other.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [WhatsAppChats] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {decision.ChatId}",
            cancellationToken);
        if (!await context.Set<WhatsAppChatEntity>().AnyAsync(item => item.Id == decision.ChatId, cancellationToken))
        {
            throw new WhatsAppLinkException(WhatsAppLinkError.ChatNotFound);
        }

        var contact = await context.Set<OrganizationEntity>()
            .AsNoTracking()
            .Where(item => item.Id == decision.OrganizationId)
            .Select(item => new { item.Active, item.Role })
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new WhatsAppLinkException(WhatsAppLinkError.ContactNotFound);
        var link = await context.Set<WhatsAppChatContactLinkEntity>()
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.ChatId == decision.ChatId && item.OrganizationId == decision.OrganizationId,
                cancellationToken);

        if (link is null && decision.Action != WhatsAppLinkAction.Confirm)
        {
            throw new WhatsAppLinkException(WhatsAppLinkError.LinkNotFound);
        }

        // The same decision sent again settles to the same answer; the same
        // key for a different one is a mistake.
        if (link is not null && string.Equals(link.OperationKey, decision.OperationKey, StringComparison.Ordinal))
        {
            var settled = decision.Action switch
            {
                WhatsAppLinkAction.Confirm => link.State == WhatsAppLinkStates.Confirmed
                    && (decision.Note is null || NoteOf(decision.Note) == link.RelationshipNote),
                WhatsAppLinkAction.Dismiss or WhatsAppLinkAction.Unlink => link.State == WhatsAppLinkStates.Dismissed,
                _ => decision.Note is not null && NoteOf(decision.Note) == link.RelationshipNote
            };
            return settled
                ? new(link.Id, link.State, link.Version, true)
                : throw new WhatsAppLinkException(WhatsAppLinkError.OperationConflict);
        }

        var next = WhatsAppLinkRules.Next(link?.State, decision.Action)
            ?? throw new WhatsAppLinkException(WhatsAppLinkError.InvalidTransition);

        if (link is not null && decision.ExpectedVersion != link.Version)
        {
            throw new WhatsAppLinkException(WhatsAppLinkError.StaleVersion);
        }

        if (decision.Action == WhatsAppLinkAction.Confirm)
        {
            if (!contact.Active)
            {
                throw new WhatsAppLinkException(WhatsAppLinkError.ContactNotFound);
            }

            var sameType = await context.Set<WhatsAppChatContactLinkEntity>()
                .AsNoTracking()
                .Where(item => item.ChatId == decision.ChatId
                    && item.OrganizationId != decision.OrganizationId
                    && item.State == WhatsAppLinkStates.Confirmed)
                .Join(
                    context.Set<OrganizationEntity>().Where(item => item.Role == contact.Role),
                    item => item.OrganizationId,
                    organization => organization.Id,
                    (item, organization) => item.Id)
                .AnyAsync(cancellationToken);
            if (sameType)
            {
                throw new WhatsAppLinkException(WhatsAppLinkError.RoleAlreadyLinked);
            }
        }

        var note = decision.Note is null ? link?.RelationshipNote : NoteOf(decision.Note);
        var decidedBy = decision.Actor.SubjectId;
        WhatsAppChatContactLinkEntity after;
        if (link is null)
        {
            after = new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(),
                ChatId = decision.ChatId,
                OrganizationId = decision.OrganizationId,
                State = next,
                EvidenceKind = WhatsAppLinkEvidence.Staff,
                RelationshipNote = note,
                DecidedByActor = decidedBy,
                DecidedAtUtc = nowUtc,
                CreatedAtUtc = nowUtc,
                OperationKey = decision.OperationKey,
                Version = 1
            };
            context.Set<WhatsAppChatContactLinkEntity>().Add(after);
        }
        else
        {
            var version = link.Version + 1;
            var changed = await context.Set<WhatsAppChatContactLinkEntity>()
                .Where(item => item.Id == link.Id && item.Version == link.Version)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(item => item.State, next)
                        .SetProperty(item => item.RelationshipNote, note)
                        .SetProperty(item => item.DecidedByActor, decidedBy)
                        .SetProperty(item => item.DecidedAtUtc, nowUtc)
                        .SetProperty(item => item.OperationKey, decision.OperationKey)
                        .SetProperty(item => item.Version, version),
                    cancellationToken);
            if (changed == 0)
            {
                // Another decision moved the link since it was read; the retry
                // reads it again and answers with the stale version.
                throw new DbUpdateConcurrencyException("The link changed.");
            }

            after = new WhatsAppChatContactLinkEntity
            {
                Id = link.Id,
                ChatId = link.ChatId,
                OrganizationId = link.OrganizationId,
                State = next,
                EvidenceKind = link.EvidenceKind,
                RelationshipNote = note,
                OperationKey = decision.OperationKey,
                Version = version
            };
        }

        EfOrganizationAdministration.AddHistory(
            context,
            AggregateType,
            after.Id,
            EventKindOf(decision.Action),
            decision.Actor,
            decision.OperationKey,
            nowUtc,
            null,
            link is null ? null : ToHistory(link),
            ToHistory(after),
            PolicyVersion);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(after.Id, after.State, after.Version, false);
    }

    private static string? NoteOf(string note) => note.Length == 0 ? null : note;

    private static string EventKindOf(WhatsAppLinkAction action) => action switch
    {
        WhatsAppLinkAction.Confirm => "whatsapp_link_confirmed",
        WhatsAppLinkAction.Dismiss => "whatsapp_link_dismissed",
        WhatsAppLinkAction.Unlink => "whatsapp_link_unlinked",
        _ => "whatsapp_link_note_changed"
    };

    private static ContactRole? TryParseRole(string role) => role switch
    {
        "principal" => ContactRole.Principal,
        "claim_source" => ContactRole.ClaimSource,
        "repairer" => ContactRole.Repairer,
        _ => null
    };

    private static LinkHistory ToHistory(WhatsAppChatContactLinkEntity link) =>
        new(link.ChatId, link.OrganizationId, link.State, link.EvidenceKind, link.RelationshipNote, link.Version);

    private sealed record LinkHistory(
        Guid ChatId,
        Guid OrganizationId,
        string State,
        string EvidenceKind,
        string? RelationshipNote,
        long Version);
}
