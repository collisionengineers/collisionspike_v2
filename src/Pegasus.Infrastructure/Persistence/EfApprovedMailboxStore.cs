using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// One Incoming mailbox row exactly as stored, identities possibly absent.
/// </summary>
internal sealed record ApprovedIntakeMailboxCandidate(
    Guid Id,
    string Address,
    string? MailboxIdentity,
    string? InboxFolderIdentity,
    DateTimeOffset? ActivatedAtUtc,
    long Generation);

public sealed class EfApprovedMailboxStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider,
    IMemoryCache cache) : IApprovedMailboxStore, IApprovedIntakeMailboxes
{
    private const string AggregateType = "approved_mailbox";
    private const string EventKind = "approved_mailbox_updated";

    /// <summary>
    /// The raw estate view: only Incoming rows that are activated and fully
    /// identified. Rows still awaiting their tenant identities are absent, so the
    /// caller cannot poll a mailbox nobody has identified. Ordered by address so a tick
    /// visits the estate in the same order every time.
    /// </summary>
    public async Task<IReadOnlyList<ApprovedIntakeMailbox>> ListPollableAsync(
        CancellationToken cancellationToken)
    {
        var candidates = await ListInboundIntakeCandidatesAsync(cancellationToken);
        return candidates
            .Where(item => item.MailboxIdentity is not null
                && item.InboxFolderIdentity is not null
                && item.ActivatedAtUtc is not null)
            .Select(item => new ApprovedIntakeMailbox(
                item.Id,
                item.MailboxIdentity!,
                item.Address,
                item.InboxFolderIdentity!,
                item.ActivatedAtUtc!.Value,
                item.Generation))
            .ToArray();
    }

    public async Task<ApprovedIntakeMailbox?> GetPollableAsync(
        Guid approvedMailboxId,
        CancellationToken cancellationToken)
    {
        if (approvedMailboxId == Guid.Empty)
        {
            return null;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var candidate = await context.Set<ApprovedMailboxEntity>()
            .AsNoTracking()
            .Where(item => item.Id == approvedMailboxId && item.AllowIncoming)
            .Select(item => new ApprovedIntakeMailboxCandidate(
                item.Id,
                item.Address,
                item.MailboxIdentity,
                item.InboxFolderIdentity,
                item.ActivatedAtUtc,
                item.MailboxGeneration))
            .SingleOrDefaultAsync(cancellationToken);
        return candidate is { MailboxIdentity: not null, InboxFolderIdentity: not null, ActivatedAtUtc: not null }
            ? new(candidate.Id, candidate.MailboxIdentity, candidate.Address, candidate.InboxFolderIdentity, candidate.ActivatedAtUtc.Value, candidate.Generation)
            : null;
    }

    /// <summary>
    /// Every Incoming row. Ordered by address, so a recovery tick visits the estate
    /// in the same order every time.
    /// </summary>
    internal async Task<IReadOnlyList<ApprovedIntakeMailboxCandidate>>
        ListInboundIntakeCandidatesAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<ApprovedMailboxEntity>()
            .AsNoTracking()
            .Where(item => item.AllowIncoming)
            .OrderBy(item => item.Address)
            .ThenBy(item => item.Id)
            .Select(item => new ApprovedIntakeMailboxCandidate(
                item.Id,
                item.Address,
                item.MailboxIdentity,
                item.InboxFolderIdentity,
                item.ActivatedAtUtc,
                item.MailboxGeneration))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ApprovedMailbox>> ListAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = await context.Set<ApprovedMailboxEntity>()
            .AsNoTracking()
            .OrderBy(item => item.Address)
            .ThenBy(item => item.Id)
            .ToListAsync(cancellationToken);
        return entities.Select(Map).ToArray();
    }

    public async Task<bool> IsApprovedAsync(
        string mailboxAddress,
        ApprovedMailboxRouteScope routeScope,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(routeScope))
        {
            return false;
        }

        string normalizedAddress;
        try
        {
            normalizedAddress = ApprovedMailboxAddress.Normalize(mailboxAddress);
        }
        catch (ArgumentException)
        {
            return false;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<ApprovedMailboxEntity>()
            .AsNoTracking()
            .AnyAsync(
                item => item.Address == normalizedAddress
                    && (routeScope == ApprovedMailboxRouteScope.Incoming && item.AllowIncoming
                        || routeScope == ApprovedMailboxRouteScope.Outgoing && item.AllowOutgoing),
                cancellationToken);
    }

    public async Task<ApprovedMailbox> UpdateAsync(
        UpdateApprovedMailboxRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // A mailbox has no concurrency token, so its row is the first lock.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ApprovedMailboxes] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {request.MailboxId}",
            cancellationToken);

        var replay = await context.ActionHistory
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.AggregateType == AggregateType
                    && item.CorrelationId == request.OperationKey,
                cancellationToken);
        if (replay is not null)
        {
            var replayed = Replay(request, replay);
            await transaction.CommitAsync(cancellationToken);
            return replayed;
        }

        var entity = await context.Set<ApprovedMailboxEntity>()
            .SingleOrDefaultAsync(item => item.Id == request.MailboxId, cancellationToken);
        MailboxSnapshot? before = null;
        if (request.ExpectedVersion == 0)
        {
            if (entity is not null)
            {
                throw new ApprovedMailboxUpdateException(
                    ApprovedMailboxUpdateError.VersionConflict);
            }

            entity = new ApprovedMailboxEntity
            {
                Id = request.MailboxId,
                Address = request.Address,
                MailboxIdentity = request.MailboxIdentity,
                InboxFolderIdentity = request.InboxFolderIdentity,
                SentFolderIdentity = request.SentFolderIdentity,
                ActivatedAtUtc = timeProvider.GetUtcNow(),
                MailboxGeneration = 1,
                Version = 1
            };
            context.Set<ApprovedMailboxEntity>().Add(entity);
        }
        else
        {
            if (entity is null)
            {
                throw new ApprovedMailboxUpdateException(ApprovedMailboxUpdateError.NotFound);
            }
            if (entity.Version != request.ExpectedVersion)
            {
                throw new ApprovedMailboxUpdateException(
                    ApprovedMailboxUpdateError.VersionConflict);
            }

            before = Snapshot(entity);
            if (entity.ActivatedAtUtc is null)
            {
                entity.ActivatedAtUtc = timeProvider.GetUtcNow();
                entity.MailboxGeneration = checked(entity.MailboxGeneration + 1);
            }
            if (before.IdentityIsBound
                && (!string.Equals(entity.Address, request.Address, StringComparison.Ordinal)
                    || IsDifferentIdentity(entity.MailboxIdentity, request.MailboxIdentity)
                    || IsDifferentIdentity(entity.InboxFolderIdentity, request.InboxFolderIdentity)
                    || IsDifferentIdentity(entity.SentFolderIdentity, request.SentFolderIdentity)))
            {
                throw new ApprovedMailboxUpdateException(
                    ApprovedMailboxUpdateError.MailboxIdentityImmutable);
            }

            entity.MailboxIdentity = request.MailboxIdentity ?? entity.MailboxIdentity;
            entity.InboxFolderIdentity = request.InboxFolderIdentity ?? entity.InboxFolderIdentity;
            entity.SentFolderIdentity = request.SentFolderIdentity ?? entity.SentFolderIdentity;
            entity.Address = request.Address;
            entity.Version = checked(entity.Version + 1);
        }

        if (await context.Set<ApprovedMailboxEntity>()
            .AsNoTracking()
            .AnyAsync(
                item => item.Address == request.Address && item.Id != request.MailboxId,
                cancellationToken))
        {
            throw new ApprovedMailboxUpdateException(ApprovedMailboxUpdateError.DuplicateAddress);
        }

        var mailboxIdentity = entity.MailboxIdentity;
        if (mailboxIdentity is not null
            && await context.Set<ApprovedMailboxEntity>()
                .AsNoTracking()
                .AnyAsync(
                    item => item.MailboxIdentity == mailboxIdentity
                        && item.Id != request.MailboxId,
                    cancellationToken))
        {
            throw new ApprovedMailboxUpdateException(
                ApprovedMailboxUpdateError.DuplicateMailboxIdentity);
        }

        entity.AllowIncoming =
            request.RouteScopes.Contains(ApprovedMailboxRouteScope.Incoming);
        entity.AllowOutgoing =
            request.RouteScopes.Contains(ApprovedMailboxRouteScope.Outgoing);
        if (before is not null && before.Generation != entity.MailboxGeneration)
        {
            var boundary = entity.ActivatedAtUtc
                ?? throw new InvalidOperationException("An active mailbox generation requires a start boundary.");
            var inboxState = await context.ApprovedInboxPollStates.SingleOrDefaultAsync(
                item => item.ApprovedMailboxId == entity.Id,
                cancellationToken);
            if (inboxState is not null)
            {
                inboxState.Generation = entity.MailboxGeneration;
                // A wipe cutoff is never lowered.
                if (inboxState.StartBoundaryUtc < boundary)
                {
                    inboxState.StartBoundaryUtc = boundary;
                }
                inboxState.ActivatedAtUtc = boundary;
                inboxState.Cursor = null;
                inboxState.DueAtUtc = boundary;
                inboxState.LeaseToken = null;
                inboxState.LeaseExpiresAtUtc = null;
                inboxState.LastCompletedAtUtc = null;
                inboxState.LastFailureCode = null;
                inboxState.PendingWakeAtUtc = null;
            }
            if (entity.MailboxIdentity is { } graphMailboxId)
            {
                var sentState = await context.ApprovedSentPollStates.SingleOrDefaultAsync(
                    item => item.MailboxId == graphMailboxId,
                    cancellationToken);
                if (sentState is not null)
                {
                    sentState.Generation = entity.MailboxGeneration;
                    if (sentState.StartBoundaryUtc < boundary)
                    {
                        sentState.StartBoundaryUtc = boundary;
                    }
                    sentState.Cursor = null;
                    sentState.DueAtUtc = boundary;
                    sentState.LeaseToken = null;
                    sentState.LeaseExpiresAtUtc = null;
                    sentState.LastCompletedAtUtc = null;
                    sentState.LastFailureCode = null;
                }
            }
        }
        else if (before is not null)
        {
            await StartSwitchedOnRoutesAsync(context, entity, before, cancellationToken);
            await StopSwitchedOffRoutesAsync(context, entity, before, cancellationToken);
        }
        var after = Snapshot(entity);
        context.ActionHistory.Add(new ActionHistoryEntity
        {
            Id = Guid.NewGuid(),
            AggregateType = AggregateType,
            AggregateId = entity.Id.ToString("D"),
            EventKind = EventKind,
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                request.Actor.Roles.OrderBy(role => role).Select(role => role.ToString())),
            OccurredAtUtc = timeProvider.GetUtcNow(),
            Outcome = "succeeded",
            CorrelationId = request.OperationKey,
            BeforeJson = before is null ? null : JsonSerializer.Serialize(before),
            AfterJson = JsonSerializer.Serialize(after),
            PolicyVersion = $"approved-mailbox/{entity.Id:D}/v{entity.Version}"
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // The Inbox's mailbox list says whether each mailbox is polled.
        EfRetainedMailboxMessageStore.EvictMailboxList(cache);
        return Map(entity);
    }

    /// <summary>
    /// A Used-for edit starts a fresh cycle only for the route it switches on,
    /// at the time of the edit, so Pegasus takes up the mailbox from then.
    /// The route left as it was keeps its cursor, boundary and activation, and
    /// the generation stays: staff sends and their Sent evidence are fenced to
    /// it, and a switched-off Outgoing route already refuses to send.
    /// </summary>
    private async Task StartSwitchedOnRoutesAsync(
        PegasusDbContext context,
        ApprovedMailboxEntity entity,
        MailboxSnapshot before,
        CancellationToken cancellationToken)
    {
        var nowUtc = timeProvider.GetUtcNow();
        if (entity.AllowIncoming
            && !before.RouteScopes.Contains(ApprovedMailboxRouteScope.Incoming)
            && entity is
            {
                MailboxIdentity: { } inboxMailboxId,
                InboxFolderIdentity: { } inboxFolderIdentity,
                ActivatedAtUtc: { } activatedAtUtc
            })
        {
            var inboxState = await context.ApprovedInboxPollStates.SingleOrDefaultAsync(
                item => item.ApprovedMailboxId == entity.Id,
                cancellationToken);
            if (inboxState is null)
            {
                inboxState = new()
                {
                    ApprovedMailboxId = entity.Id,
                    MailboxAddress = entity.Address,
                    ScopeFingerprint = string.Empty
                };
                context.ApprovedInboxPollStates.Add(inboxState);
            }
            // The claim rebinds a state whose scope or generation differs, so
            // both are stamped here and this boundary stands.
            inboxState.MailboxAddress = entity.Address;
            inboxState.ScopeFingerprint = EfApprovedInboxPollStore.ScopeFingerprint(
                inboxMailboxId,
                inboxFolderIdentity);
            inboxState.Generation = entity.MailboxGeneration;
            inboxState.ActivatedAtUtc = activatedAtUtc;
            // A wipe cutoff is never lowered.
            if (inboxState.StartBoundaryUtc < nowUtc)
            {
                inboxState.StartBoundaryUtc = nowUtc;
            }
            inboxState.Cursor = null;
            inboxState.DueAtUtc = nowUtc;
            inboxState.LeaseToken = null;
            inboxState.LeaseExpiresAtUtc = null;
            inboxState.LastCompletedAtUtc = null;
            inboxState.LastFailureCode = null;
            inboxState.PendingWakeAtUtc = null;
        }

        if (entity.AllowOutgoing
            && !before.RouteScopes.Contains(ApprovedMailboxRouteScope.Outgoing)
            && entity is
            {
                MailboxIdentity: { } sentMailboxId,
                SentFolderIdentity: { } sentFolderIdentity
            })
        {
            var sentState = await context.ApprovedSentPollStates.SingleOrDefaultAsync(
                item => item.MailboxId == sentMailboxId,
                cancellationToken);
            if (sentState is null)
            {
                sentState = new()
                {
                    MailboxId = sentMailboxId,
                    MailboxAddress = entity.Address,
                    SentFolderIdentity = sentFolderIdentity,
                    ScopeFingerprint = string.Empty
                };
                context.ApprovedSentPollStates.Add(sentState);
            }
            sentState.MailboxAddress = entity.Address;
            sentState.SentFolderIdentity = sentFolderIdentity;
            sentState.ScopeFingerprint = EfSentEvidencePollStore.ScopeFingerprint(
                sentMailboxId,
                sentFolderIdentity);
            sentState.Generation = entity.MailboxGeneration;
            if (sentState.StartBoundaryUtc < nowUtc)
            {
                sentState.StartBoundaryUtc = nowUtc;
            }
            sentState.Cursor = null;
            sentState.DueAtUtc = nowUtc;
            sentState.LeaseToken = null;
            sentState.LeaseExpiresAtUtc = null;
            sentState.LastCompletedAtUtc = null;
            sentState.LastFailureCode = null;
        }
    }

    /// <summary>
    /// An unticked use does nothing, so its poll state stops reporting: the last
    /// poll, its failure, the lease and a waiting wake are cleared. The cursor
    /// and boundary stay until the box is ticked again.
    /// </summary>
    private static async Task StopSwitchedOffRoutesAsync(
        PegasusDbContext context,
        ApprovedMailboxEntity entity,
        MailboxSnapshot before,
        CancellationToken cancellationToken)
    {
        if (!entity.AllowIncoming
            && before.RouteScopes.Contains(ApprovedMailboxRouteScope.Incoming)
            && await context.ApprovedInboxPollStates.SingleOrDefaultAsync(
                item => item.ApprovedMailboxId == entity.Id,
                cancellationToken) is { } inboxState)
        {
            inboxState.LeaseToken = null;
            inboxState.LeaseExpiresAtUtc = null;
            inboxState.LastCompletedAtUtc = null;
            inboxState.LastFailureCode = null;
            inboxState.PendingWakeAtUtc = null;
        }

        if (!entity.AllowOutgoing
            && before.RouteScopes.Contains(ApprovedMailboxRouteScope.Outgoing)
            && entity.MailboxIdentity is { } sentMailboxId
            && await context.ApprovedSentPollStates.SingleOrDefaultAsync(
                item => item.MailboxId == sentMailboxId,
                cancellationToken) is { } sentState)
        {
            sentState.LeaseToken = null;
            sentState.LeaseExpiresAtUtc = null;
            sentState.LastCompletedAtUtc = null;
            sentState.LastFailureCode = null;
        }
    }

    private static ApprovedMailbox Replay(
        UpdateApprovedMailboxRequest request,
        ActionHistoryEntity history)
    {
        if (history.AggregateId != request.MailboxId.ToString("D")
            || history.EventKind != EventKind
            || history.ActorKind != request.Actor.Kind.ToString()
            || history.ActorSubjectId != request.Actor.SubjectId
            || history.AfterJson is null)
        {
            throw new ApprovedMailboxUpdateException(
                ApprovedMailboxUpdateError.OperationConflict);
        }

        var snapshot = JsonSerializer.Deserialize<MailboxSnapshot>(history.AfterJson);
        var expectedResultVersion = checked(request.ExpectedVersion + 1);
        var requestedRoutes = request.RouteScopes.OrderBy(scope => scope).ToArray();
        if (snapshot is null
            || snapshot.Id != request.MailboxId
            || snapshot.Address != request.Address
            || snapshot.Version != expectedResultVersion
            // The recorded identities are part of what the operation did, so a replay
            // that presents different ones is a different operation, not a repeat.
            || !IdentityMatchesReplay(snapshot.MailboxIdentity, request.MailboxIdentity)
            || !IdentityMatchesReplay(snapshot.InboxFolderIdentity, request.InboxFolderIdentity)
            || !IdentityMatchesReplay(snapshot.SentFolderIdentity, request.SentFolderIdentity)
            || !snapshot.RouteScopes.OrderBy(scope => scope).SequenceEqual(requestedRoutes))
        {
            throw new ApprovedMailboxUpdateException(
                ApprovedMailboxUpdateError.OperationConflict);
        }

        return Map(snapshot);
    }

    /// <summary>
    /// A replayed request may omit an identity the recorded operation had already bound,
    /// exactly as a live update may; a differing non-null value is a conflict.
    /// </summary>
    private static bool IdentityMatchesReplay(string? recorded, string? presented) =>
        presented is null || string.Equals(recorded, presented, StringComparison.Ordinal);

    /// <summary>An id is fixed once saved; one never saved can still be filled.</summary>
    private static bool IsDifferentIdentity(string? current, string? requested) =>
        current is not null
        && requested is not null
        && !string.Equals(current, requested, StringComparison.Ordinal);

    private static MailboxSnapshot Snapshot(ApprovedMailboxEntity entity) => new(
        entity.Id,
        entity.Address,
        Routes(entity),
        entity.MailboxIdentity,
        entity.InboxFolderIdentity,
        entity.SentFolderIdentity,
        entity.ActivatedAtUtc,
        entity.MailboxGeneration,
        entity.Version);

    private static ApprovedMailbox Map(ApprovedMailboxEntity entity) => Map(Snapshot(entity));

    private static ApprovedMailbox Map(MailboxSnapshot snapshot) => new(
        snapshot.Id,
        snapshot.Address,
        snapshot.RouteScopes,
        snapshot.MailboxIdentity,
        snapshot.InboxFolderIdentity,
        snapshot.SentFolderIdentity,
        snapshot.IdentityIsBound,
        snapshot.ActivatedAtUtc,
        snapshot.Version,
        snapshot.Generation);

    private static ApprovedMailboxRouteScope[] Routes(ApprovedMailboxEntity entity)
    {
        var routes = new List<ApprovedMailboxRouteScope>(2);
        if (entity.AllowIncoming)
        {
            routes.Add(ApprovedMailboxRouteScope.Incoming);
        }
        if (entity.AllowOutgoing)
        {
            routes.Add(ApprovedMailboxRouteScope.Outgoing);
        }
        return routes.ToArray();
    }

    private sealed record MailboxSnapshot(
        Guid Id,
        string Address,
        IReadOnlyList<ApprovedMailboxRouteScope> RouteScopes,
        string? MailboxIdentity,
        string? InboxFolderIdentity,
        string? SentFolderIdentity,
        DateTimeOffset? ActivatedAtUtc,
        long Generation,
        int Version)
    {
        public bool IdentityIsBound => MailboxIdentity is not null;
    }
}
