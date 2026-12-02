using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.Unidentified;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfUnidentifiedStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IUnidentifiedStore
{
    public async Task<UnidentifiedRegisterResult> RegisterAsync(
        RegisterUnidentifiedRequest request,
        CancellationToken cancellationToken = default)
    {
        UnidentifiedValidation.ValidateRegister(request);
        var operationKey = request.OperationKey.Trim();
        var fingerprint = Fingerprint(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The sequence row is the first lock, so registrations queue on it and
        // each reads the one before it (pattern CaseIdentityAllocator).
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [UnidentifiedSequences] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = 1",
            cancellationToken);

        var byOperation = await context.Set<UnidentifiedItemEntity>().SingleOrDefaultAsync(
            item => item.RegistrationOperationKey == operationKey, cancellationToken);
        if (byOperation is not null)
        {
            EnsureRegistrationReplay(byOperation, request);
            return new(Map(byOperation), true);
        }

        var originKind = request.Origin.Kind.ToString();
        var existing = await context.Set<UnidentifiedItemEntity>().SingleOrDefaultAsync(
            item => item.OriginKind == originKind && item.OriginId == request.Origin.Id,
            cancellationToken);
        if (existing is not null)
        {
            if (!string.Equals(existing.RegistrationFingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new UnidentifiedOperationConflictException();
            }

            return new(Map(existing), true);
        }

        var sequence = await context.Set<UnidentifiedSequenceEntity>().SingleOrDefaultAsync(
            item => item.Id == 1, cancellationToken);
        if (sequence is null)
        {
            sequence = new UnidentifiedSequenceEntity { Id = 1, LastAllocatedSequence = 0 };
            context.Set<UnidentifiedSequenceEntity>().Add(sequence);
        }

        var allocated = checked(++sequence.LastAllocatedSequence);
        var entity = new UnidentifiedItemEntity
        {
            Id = Guid.NewGuid(),
            Sequence = allocated,
            Reference = UnidentifiedReferenceFormat.Create(allocated),
            OriginKind = originKind,
            OriginId = request.Origin.Id,
            ReasonCode = request.ReasonCode.ToString(),
            SafeDetail = request.SafeDetail.Trim(),
            State = UnidentifiedState.Open.ToString(),
            CreatedAtUtc = request.CreatedAtUtc,
            CreatedByActorKind = request.Actor.Kind.ToString(),
            CreatedByActorSubjectId = request.Actor.SubjectId,
            CreatedByActorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role)),
            RegistrationOperationKey = operationKey,
            RegistrationFingerprint = fingerprint,
            FileKind = request.FileKind,
            SourceAssetId = request.SourceAssetId,
            SourceMessageId = request.SourceMessageId
                ?? await SourceMessageIdAsync(context, request.Origin, cancellationToken),
            Version = 0
        };
        context.Set<UnidentifiedItemEntity>().Add(entity);
        context.Set<UnidentifiedHistoryEntity>().Add(new UnidentifiedHistoryEntity
        {
            Id = Guid.NewGuid(),
            UnidentifiedItemId = entity.Id,
            PreviousState = UnidentifiedState.Open.ToString(),
            NewState = UnidentifiedState.Open.ToString(),
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = entity.CreatedByActorRolesJson,
            OccurredAtUtc = request.CreatedAtUtc,
            // SafeDetail (up to UnidentifiedValidation.MaximumDetailLength = 1000
            // chars) can exceed the narrower History.Reason column
            // (UnidentifiedValidation.MaximumReasonLength = 500); truncate rather
            // than let an otherwise-valid registration fail at SaveChangesAsync.
            Reason = TruncateForHistory(request.SafeDetail.Trim()),
            OperationKey = operationKey
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(Map(entity), false);
    }

    public async Task<UnidentifiedResolveResult> ResolveAsync(
        ResolveUnidentifiedRequest request,
        CancellationToken cancellationToken = default)
    {
        UnidentifiedValidation.ValidateResolve(request);
        var operationKey = request.OperationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var locked = await LockItemAsync(context, request.UnidentifiedItemId, cancellationToken);

        var replay = await context.Set<UnidentifiedHistoryEntity>().SingleOrDefaultAsync(
            item => item.OperationKey == operationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.UnidentifiedItemId != request.UnidentifiedItemId
                || !string.Equals(replay.Reason, request.Reason.Trim(), StringComparison.Ordinal)
                || !string.Equals(replay.TargetKind, request.TargetKind.ToString(), StringComparison.Ordinal)
                || !string.Equals(replay.TargetId, request.TargetId.Trim(), StringComparison.Ordinal)
                || !string.Equals(replay.TargetReference, request.TargetReference?.Trim(), StringComparison.Ordinal))
            {
                throw new UnidentifiedOperationConflictException();
            }

            return new(Map(locked!), Map(replay), true);
        }

        var entity = locked ?? throw new KeyNotFoundException("The Unidentified item does not exist.");
        if (entity.Version != request.ExpectedVersion || entity.State != UnidentifiedState.Open.ToString())
        {
            throw new UnidentifiedVersionConflictException();
        }

        entity.State = UnidentifiedState.Resolved.ToString();
        entity.ResolvedAtUtc = request.ResolvedAtUtc;
        entity.ResolvedByActorKind = request.Actor.Kind.ToString();
        entity.ResolvedByActorSubjectId = request.Actor.SubjectId;
        entity.ResolvedByActorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role));
        entity.ResolutionReason = request.Reason.Trim();
        entity.ResolutionTargetKind = request.TargetKind.ToString();
        entity.ResolutionTargetId = request.TargetId.Trim();
        entity.ResolutionTargetReference = request.TargetReference?.Trim();
        entity.Version++;
        var history = new UnidentifiedHistoryEntity
        {
            Id = Guid.NewGuid(),
            UnidentifiedItemId = entity.Id,
            PreviousState = UnidentifiedState.Open.ToString(),
            NewState = UnidentifiedState.Resolved.ToString(),
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = entity.ResolvedByActorRolesJson,
            OccurredAtUtc = request.ResolvedAtUtc,
            Reason = request.Reason.Trim(),
            OperationKey = operationKey,
            TargetKind = request.TargetKind.ToString(),
            TargetId = request.TargetId.Trim(),
            TargetReference = request.TargetReference?.Trim()
        };
        context.Set<UnidentifiedHistoryEntity>().Add(history);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(Map(entity), Map(history), false);
    }

    public async Task<UnidentifiedReopenResult> ReopenAsync(
        ReopenUnidentifiedRequest request,
        CancellationToken cancellationToken = default)
    {
        UnidentifiedValidation.ValidateReopen(request);
        var operationKey = request.OperationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var locked = await LockItemAsync(context, request.UnidentifiedItemId, cancellationToken);

        var replay = await context.Set<UnidentifiedHistoryEntity>().SingleOrDefaultAsync(
            item => item.OperationKey == operationKey, cancellationToken);
        if (replay is not null)
        {
            if (replay.UnidentifiedItemId != request.UnidentifiedItemId
                || replay.PreviousState != UnidentifiedState.Resolved.ToString()
                || replay.NewState != UnidentifiedState.Open.ToString()
                || !string.Equals(replay.Reason, request.Reason.Trim(), StringComparison.Ordinal))
            {
                throw new UnidentifiedOperationConflictException();
            }

            // The state this reopen produced, not the row as it stands now. A
            // later re-resolve or reopen may have moved the item on, and a
            // stale caller replaying the reopen must not be handed that newer
            // version to build its next key from: it would consume the key the
            // fresher pass needs. The expected version is the one the reopen
            // applied at, so the reopen left the item one past it, open, with
            // every resolution field cleared.
            var reopenedState = Map(locked!) with
            {
                State = UnidentifiedState.Open,
                ResolvedAtUtc = null,
                ResolvedBy = null,
                ResolutionReason = null,
                ResolutionTargetKind = null,
                ResolutionTargetId = null,
                ResolutionTargetReference = null,
                Version = request.ExpectedVersion + 1
            };
            return new(reopenedState, Map(replay), true);
        }

        var entity = locked ?? throw new KeyNotFoundException("The Unidentified item does not exist.");
        if (entity.Version != request.ExpectedVersion || entity.State != UnidentifiedState.Resolved.ToString())
        {
            throw new UnidentifiedVersionConflictException();
        }

        entity.State = UnidentifiedState.Open.ToString();
        entity.ResolvedAtUtc = null;
        entity.ResolvedByActorKind = null;
        entity.ResolvedByActorSubjectId = null;
        entity.ResolvedByActorRolesJson = null;
        entity.ResolutionReason = null;
        entity.ResolutionTargetKind = null;
        entity.ResolutionTargetId = null;
        entity.ResolutionTargetReference = null;
        // The recheck watermark belongs to the resolution being withdrawn, not
        // to the item: the next resolution is reconciled from scratch.
        entity.ReconciledAssociationVersion = null;
        entity.Version++;
        var history = new UnidentifiedHistoryEntity
        {
            Id = Guid.NewGuid(),
            UnidentifiedItemId = entity.Id,
            PreviousState = UnidentifiedState.Resolved.ToString(),
            NewState = UnidentifiedState.Open.ToString(),
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role)),
            OccurredAtUtc = request.ReopenedAtUtc,
            Reason = request.Reason.Trim(),
            OperationKey = operationKey
        };
        context.Set<UnidentifiedHistoryEntity>().Add(history);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(Map(entity), Map(history), false);
    }

    public async Task<UnidentifiedItem?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<UnidentifiedItemEntity>().AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<UnidentifiedItem?> GetByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        var sequence = UnidentifiedReferenceFormat.Parse(reference);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<UnidentifiedItemEntity>().AsNoTracking().SingleOrDefaultAsync(item => item.Sequence == sequence, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<UnidentifiedItem?> GetByOriginAsync(
        UnidentifiedOrigin origin,
        CancellationToken cancellationToken = default)
    {
        UnidentifiedOrigin.Validate(origin);
        var originKind = origin.Kind.ToString();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<UnidentifiedItemEntity>().AsNoTracking().SingleOrDefaultAsync(
            item => item.OriginKind == originKind && item.OriginId == origin.Id, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<IReadOnlyList<UnidentifiedItem>> ListAsync(UnidentifiedState? state = UnidentifiedState.Open, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = context.Set<UnidentifiedItemEntity>().AsNoTracking().AsQueryable();
        if (state is not null)
        {
            query = query.Where(item => item.State == state.Value.ToString());
        }

        var rows = await query.OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.Sequence).ToArrayAsync(cancellationToken);
        return rows.Select(Map).ToArray();
    }

    public async Task<IReadOnlyList<UnidentifiedItem>> ListOldestAsync(
        UnidentifiedState state,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var code = state.ToString();
        var rows = await context.Set<UnidentifiedItemEntity>().AsNoTracking()
            .Where(item => item.State == code)
            .OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.Sequence)
            .Take(limit)
            .ToArrayAsync(cancellationToken);
        return rows.Select(Map).ToArray();
    }

    public async Task<IReadOnlyList<UnidentifiedItem>> ListResolutionsToRecheckAsync(
        int maximum,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var resolved = UnidentifiedState.Resolved.ToString();
        var receipt = UnidentifiedOriginKind.Receipt.ToString();
        var submissionGroup = UnidentifiedOriginKind.SubmissionGroup.ToString();
        var automation = ActorKind.Automation.ToString();
        var automationSubject = ReconcileUnidentifiedDestinations.AutomationActorId;

        // As with ListQueueAsync, the origin is polymorphic and carries no
        // modelled foreign key, so the receipt's manual association is joined
        // directly on the origin id. Only the association can move an
        // automation resolution's destination without the receipt's own
        // processing pass seeing it, so only rows with an association are ever
        // candidates.
        //
        // The association's own version, not its timestamps, decides freshness.
        // A recheck that finds the destination unchanged writes no resolution,
        // so a timestamp compared against ResolvedAtUtc would never advance and
        // would re-select the row on every pass for ever; and being the oldest
        // resolutions, such rows would hold the head of this bounded
        // oldest-first page and starve every later stale resolution of its
        // recheck in silence. The version is monotonic per receipt, moves on
        // every link, unlink and relink, and needs no clock.
        var receiptRows = await (
            from item in context.Set<UnidentifiedItemEntity>().AsNoTracking()
            join association in context.Set<IntakeManualAssociationEntity>().AsNoTracking()
                on item.OriginId equals association.IntakeReceiptId
            where item.State == resolved
                && item.OriginKind == receipt
                && item.ResolvedByActorKind == automation
                && item.ResolvedByActorSubjectId == automationSubject
                && (item.ReconciledAssociationVersion == null
                    || item.ReconciledAssociationVersion != association.Version)
            orderby item.ResolvedAtUtc, item.Sequence
            select item)
            .Take(maximum)
            .ToArrayAsync(cancellationToken);

        // Group membership is complete and immutable once its one
        // submission-level decision can settle. Summing every member's manual
        // association version gives this polymorphic origin the same monotonic
        // freshness watermark as a receipt: a link, reverse or relink raises
        // one member's version, while an absent association contributes zero.
        var groupAssociationVersions =
            from member in context.IntakeSubmissionGroupMembers.AsNoTracking()
            join work in context.IntakeWorkItems.AsNoTracking()
                on member.StagedReceiptId equals work.StagedReceiptId
            join association in context.IntakeManualAssociations.AsNoTracking()
                on work.ProcessedReceiptId equals (Guid?)association.IntakeReceiptId into associations
            from association in associations.DefaultIfEmpty()
            group association by member.GroupId into grouped
            select new
            {
                GroupId = grouped.Key,
                Version = grouped.Sum(association => association == null ? 0L : association.Version)
            };

        var groupRows = await (
            from item in context.Set<UnidentifiedItemEntity>().AsNoTracking()
            join aggregate in groupAssociationVersions
                on item.OriginId equals aggregate.GroupId
            where item.State == resolved
                && item.OriginKind == submissionGroup
                && item.ResolvedByActorKind == automation
                && item.ResolvedByActorSubjectId == automationSubject
                && (item.ReconciledAssociationVersion == null
                    || item.ReconciledAssociationVersion != aggregate.Version)
            orderby item.ResolvedAtUtc, item.Sequence
            select item)
            .Take(maximum)
            .ToArrayAsync(cancellationToken);

        return receiptRows
            .Concat(groupRows)
            .OrderBy(item => item.ResolvedAtUtc)
            .ThenBy(item => item.Sequence)
            .Take(maximum)
            .Select(Map)
            .ToArray();
    }

    public async Task MarkResolutionRecheckedAsync(
        Guid unidentifiedItemId,
        long associationVersion,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var resolved = UnidentifiedState.Resolved.ToString();
        // Scoped to the still-resolved item and written without the concurrency
        // token: this is freshness bookkeeping about a resolution, not a
        // transition of the item, so it neither takes a version nor resurrects a
        // watermark onto a resolution that has since been reopened.
        await context.Set<UnidentifiedItemEntity>()
            .Where(item => item.Id == unidentifiedItemId && item.State == resolved)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(
                    item => item.ReconciledAssociationVersion, associationVersion),
                cancellationToken);
    }

    public async Task<IReadOnlyList<UnidentifiedQueueRow>> ListQueueAsync(
        UnidentifiedMediaKind? mediaKind,
        CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadQueueRowsAsync(
            context,
            OpenQueue(context, mediaKind, newestFirst: false),
            cancellationToken);
    }

    public async Task<IReadOnlyList<UnidentifiedQueueRow>> ListQueueWindowAsync(
        UnidentifiedMediaKind? mediaKind,
        int skip,
        int take,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await ReadQueueRowsAsync(
            context,
            OpenQueue(context, mediaKind, newestFirst: true).Skip(skip).Take(take),
            cancellationToken);
    }

    /// <summary>
    /// The open items with their origins, optionally narrowed to one media
    /// kind, in (CreatedAtUtc, Sequence) order: the one owner of the open
    /// filter and of the queue's order, oldest first or newest first.
    /// </summary>
    private static IOrderedQueryable<UnidentifiedQueueJoin> OpenQueue(
        PegasusDbContext context,
        UnidentifiedMediaKind? mediaKind,
        bool newestFirst)
    {
        var openState = UnidentifiedState.Open.ToString();

        var joined = JoinOrigins(
            context,
            context.Set<UnidentifiedItemEntity>().AsNoTracking().Where(item => item.State == openState));
        if (mediaKind is { } requested)
        {
            joined = joined.Where(MediaKindPredicate(requested));
        }

        return newestFirst
            ? joined.OrderByDescending(row => row.Item.CreatedAtUtc).ThenByDescending(row => row.Item.Sequence)
            : joined.OrderBy(row => row.Item.CreatedAtUtc).ThenBy(row => row.Item.Sequence);
    }

    public async Task<int> CountOpenAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<UnidentifiedItemEntity>()
            .AsNoTracking()
            .CountAsync(item => item.State == nameof(UnidentifiedState.Open), cancellationToken);
    }

    public async Task<DateTimeOffset?> OldestOpenReceivedAtUtcAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<UnidentifiedItemEntity>()
            .AsNoTracking()
            .Where(item => item.State == nameof(UnidentifiedState.Open))
            .MinAsync(item => (DateTimeOffset?)item.CreatedAtUtc, cancellationToken);
    }

    public async Task<IReadOnlyList<UnidentifiedQueueRow>> ListClosedQueueAsync(
        UnidentifiedMediaKind? mediaKind,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var resolvedState = UnidentifiedState.Resolved.ToString();
        var closedKind = UnidentifiedResolutionTargetKind.Closed.ToString();

        var joined = JoinOrigins(
            context,
            context.Set<UnidentifiedItemEntity>().AsNoTracking()
                .Where(item => item.State == resolvedState && item.ResolutionTargetKind == closedKind));
        if (mediaKind is { } requested)
        {
            joined = joined.Where(MediaKindPredicate(requested));
        }

        return await ReadQueueRowsAsync(
            context,
            joined
                .OrderByDescending(row => row.Item.ResolvedAtUtc)
                .ThenByDescending(row => row.Item.Sequence)
                .Take(limit),
            cancellationToken);
    }

    public async Task<KeysetPage<UnidentifiedQueueRow>> ListQueueByCursorAsync(
        UnidentifiedMediaKind? mediaKind,
        KeysetPosition? after,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var openState = UnidentifiedState.Open.ToString();

        var items = context.Set<UnidentifiedItemEntity>().AsNoTracking()
            .Where(item => item.State == openState);
        if (after is { } position)
        {
            // The composite keyset predicate, written out rather than as a
            // tuple comparison: SQL Server translates this form, and it is the
            // whole of the stability guarantee - a row equal on the timestamp
            // is included only when its id is strictly greater, so no row is
            // skipped or repeated when the queue changes under the reader.
            items = items.Where(item =>
                item.CreatedAtUtc > position.SortKey
                || (item.CreatedAtUtc == position.SortKey && item.Id.CompareTo(position.Id) > 0));
        }

        // The media kind is derived from two of the origin receipt's own
        // columns, so the filter runs in the DATABASE beside the keyset bound,
        // the order and the Take. That matters for correctness, not speed: a
        // filter applied after a bounded fetch window would let a page come
        // back short while rows remained, and the continuation would then be
        // minted from the last MATCHING row and silently drop the rest of the
        // queue - the precise failure the keyset predicate above exists to
        // prevent. With the filter in SQL, every row returned matched, so the
        // last row returned is always the correct next position.
        var joined = JoinOrigins(context, items);

        if (mediaKind is { } requested)
        {
            joined = joined.Where(MediaKindPredicate(requested));
        }

        // One extra row beyond the page: its presence is what says another page
        // exists, without a second count query that could disagree with it.
        var rows = await ReadQueueRowsAsync(
            context,
            joined
                .OrderBy(row => row.Item.CreatedAtUtc)
                .ThenBy(row => row.Item.Id)
                .Take(limit + 1),
            cancellationToken);

        var hasMore = rows.Count > limit;
        var page = rows.Take(limit).ToArray();
        var next = hasMore && page.Length > 0
            ? new KeysetPosition(page[^1].ReceivedAtUtc, page[^1].Id)
            : null;
        return new(page, next);
    }

    /// <summary>
    /// <see cref="UnidentifiedMediaKindPolicy"/> as a translatable predicate
    /// over the origin receipt's own columns, so the queue can be filtered
    /// where it is ordered and bounded.
    ///
    /// This mirrors the policy rather than calling it — the policy is C# and
    /// runs on materialised rows — so the two could in principle drift. They are
    /// held together by test: the three filtered pages must partition the
    /// unfiltered queue exactly, and each row's mapped kind (which DOES come
    /// from the policy) must equal the kind it was filtered by. A change to the
    /// policy that is not made here fails that test rather than quietly
    /// returning the wrong rows.
    ///
    /// The image test spells each letter as a character class rather than using
    /// <c>StartsWith("image/")</c>: the policy compares with
    /// <see cref="StringComparison.OrdinalIgnoreCase"/>, and a plain SQL
    /// <c>LIKE</c> follows the database collation, so a case-sensitive
    /// collation would disagree with the policy on <c>IMAGE/JPEG</c>. The
    /// character classes are case-insensitive whatever the collation is.
    /// </summary>
    private static Expression<Func<UnidentifiedQueueJoin, bool>> MediaKindPredicate(
        UnidentifiedMediaKind mediaKind)
    {
        var mailbox = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.Mailbox);
        return mediaKind switch
        {
            // A mailbox-channel receipt is a received e-mail, whatever its
            // content type happens to be.
            UnidentifiedMediaKind.Email => row =>
                row.Receipt != null && row.Receipt.SourceChannel == mailbox,

            // A row with no origin receipt has no channel or content type to
            // classify, and the policy's no-receipt fallback is Image.
            UnidentifiedMediaKind.Image => row =>
                row.Receipt == null
                || (row.Receipt.SourceChannel != mailbox
                    && EF.Functions.Like(row.Receipt.MediaType, ImageMediaTypePattern)),

            UnidentifiedMediaKind.Document => row =>
                row.Receipt != null
                && row.Receipt.SourceChannel != mailbox
                && !EF.Functions.Like(row.Receipt.MediaType, ImageMediaTypePattern),

            _ => throw new ArgumentOutOfRangeException(
                nameof(mediaKind),
                $"Unknown Unidentified media kind '{(int)mediaKind}'.")
        };
    }

    /// <summary>
    /// The join shape the media-kind predicate is written against. Named rather
    /// than anonymous only so the predicate can be a typed expression the
    /// provider translates.
    /// </summary>
    private sealed class UnidentifiedQueueJoin
    {
        public required UnidentifiedItemEntity Item { get; init; }

        public IntakeReceiptEntity? Receipt { get; init; }

        public IntakeMailRouteDecisionEntity? Route { get; init; }
    }

    /// <summary>
    /// Each item with its origin receipt and that receipt's mail route.
    /// No foreign key is modelled between an Unidentified item and its origin
    /// receipt (the origin can be a receipt or, for the grouped-VRM-conflict
    /// case, a submission group), so these are plain left joins rather than
    /// navigation properties. The route shares the receipt's key.
    /// </summary>
    private static IQueryable<UnidentifiedQueueJoin> JoinOrigins(
        PegasusDbContext context,
        IQueryable<UnidentifiedItemEntity> items) =>
        from item in items
        join receipt in context.Set<IntakeReceiptEntity>().AsNoTracking()
            on item.OriginId equals receipt.Id into receiptGroup
        from receipt in receiptGroup.DefaultIfEmpty()
        join route in context.Set<IntakeMailRouteDecisionEntity>().AsNoTracking()
            on item.OriginId equals route.IntakeReceiptId into routeGroup
        from route in routeGroup.DefaultIfEmpty()
        select new UnidentifiedQueueJoin { Item = item, Receipt = receipt, Route = route };

    /// <summary>
    /// The queue rows, already ordered and bounded, read as the few columns
    /// <see cref="MapQueueRow"/> uses and never the whole receipt with its
    /// JSON columns. The e-mail subject lives in the evidence JSON, so that
    /// column is read for an e-mail row only.
    /// </summary>
    private static async Task<IReadOnlyList<UnidentifiedQueueRow>> ReadQueueRowsAsync(
        PegasusDbContext context,
        IQueryable<UnidentifiedQueueJoin> ordered,
        CancellationToken cancellationToken)
    {
        var mailbox = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.Mailbox);
        var reopened = UnidentifiedState.Open.ToString();
        var history = context.Set<UnidentifiedHistoryEntity>().AsNoTracking();
        var rows = await ordered
            .Select(row => new QueueRowSource(
                row.Item.Id,
                row.Item.Reference,
                row.Item.CreatedAtUtc,
                row.Item.ReasonCode,
                row.Item.ResolutionReason,
                row.Receipt == null ? null : row.Receipt.SourceChannel,
                row.Receipt == null ? null : row.Receipt.MediaType,
                row.Receipt == null ? null : row.Receipt.SourceFileName,
                row.Receipt == null || row.Receipt.SourceChannel != mailbox
                    ? null
                    : row.Receipt.EvidenceJson,
                row.Route == null ? null : row.Route.EffectiveSenderAddress,
                history
                    .Where(entry => entry.UnidentifiedItemId == row.Item.Id && entry.NewState == reopened)
                    .Max(entry => (DateTimeOffset?)entry.OccurredAtUtc)))
            .ToArrayAsync(cancellationToken);
        return rows.Select(MapQueueRow).ToArray();
    }

    /// <summary>
    /// What a queue row needs of the item and its origin receipt. The
    /// receipt columns are null when the origin has no receipt.
    /// </summary>
    private sealed record QueueRowSource(
        Guid Id,
        string Reference,
        DateTimeOffset CreatedAtUtc,
        string ReasonCode,
        string? ResolutionReason,
        string? SourceChannel,
        string? MediaType,
        string? SourceFileName,
        string? EvidenceJson,
        string? EffectiveSenderAddress,
        DateTimeOffset? OpenedAtUtc);

    /// <summary>
    /// <c>image/</c> with every letter as a two-case character class, so the
    /// SQL <c>LIKE</c> is case-insensitive independently of the database
    /// collation and therefore agrees with the policy's OrdinalIgnoreCase.
    /// </summary>
    private const string ImageMediaTypePattern = "[Ii][Mm][Aa][Gg][Ee]/%";

    private static UnidentifiedQueueRow MapQueueRow(QueueRowSource row)
    {
        // The nullable overload owns the no-receipt fallback (a
        // submission-group origin with nothing to classify against); this
        // mapper carries no business judgement of its own.
        var mediaKind = UnidentifiedMediaKindPolicy.Classify(
            row.SourceChannel is null ? null : EfIntakeReceiptStore.ParseSourceChannel(row.SourceChannel),
            row.MediaType);

        string? fileName = null;
        string? emailSubject = null;
        string? emailSender = null;
        if (row.SourceChannel is not null)
        {
            if (mediaKind == UnidentifiedMediaKind.Email)
            {
                emailSubject = row.EvidenceJson is null
                    ? null
                    : EfIntakeReceiptStore.ReadSubject(row.EvidenceJson);
                emailSender = row.EffectiveSenderAddress;
            }
            else
            {
                fileName = row.SourceFileName;
            }
        }

        return new(
            row.Id,
            row.Reference,
            mediaKind,
            fileName,
            emailSubject,
            emailSender,
            row.CreatedAtUtc,
            Enum.Parse<UnidentifiedReasonCode>(row.ReasonCode),
            row.ResolutionReason)
        {
            OpenedAtUtc = row.OpenedAtUtc
        };
    }

    public async Task<IReadOnlyList<UnidentifiedHistoryEntry>> HistoryAsync(Guid unidentifiedItemId, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.Set<UnidentifiedHistoryEntity>().AsNoTracking()
            .Where(item => item.UnidentifiedItemId == unidentifiedItemId)
            .OrderBy(item => item.OccurredAtUtc).ThenBy(item => item.Id)
            .ToArrayAsync(cancellationToken);
        return rows.Select(Map).ToArray();
    }

    private static void EnsureRegistrationReplay(UnidentifiedItemEntity entity, RegisterUnidentifiedRequest request)
    {
        if (!string.Equals(entity.RegistrationFingerprint, Fingerprint(request), StringComparison.Ordinal))
        {
            throw new UnidentifiedOperationConflictException();
        }
    }

    /// <summary>
    /// The item, read <c>UPDLOCK, HOLDLOCK</c> as the transaction's first
    /// statement, before the operation-key probe. Parallel resolves
    /// or reopens of one item, such as the members of one grouped upload each
    /// reconciling its item, queue on its row: the later one's probe then finds
    /// the earlier one's history row and replays it, instead of failing on the
    /// version or on the unique key. A replay's history row names the item
    /// through its foreign key, so a replay always finds it here.
    /// </summary>
    private static Task<UnidentifiedItemEntity?> LockItemAsync(
        PegasusDbContext context,
        Guid itemId,
        CancellationToken cancellationToken) =>
        context.Set<UnidentifiedItemEntity>()
            .FromSqlInterpolated($"SELECT * FROM [UnidentifiedItems] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {itemId}")
            .SingleOrDefaultAsync(cancellationToken);

    private static string TruncateForHistory(string reason) =>
        reason.Length > UnidentifiedValidation.MaximumReasonLength
            ? reason[..UnidentifiedValidation.MaximumReasonLength]
            : reason;

    /// <summary>
    /// The retained e-mail behind a mailbox receipt, so the record can offer Open
    /// message. Read here rather than asked of every registering caller: the
    /// receipt and the retained message share the mailbox receipt token.
    /// </summary>
    private static async Task<Guid?> SourceMessageIdAsync(
        PegasusDbContext context,
        UnidentifiedOrigin origin,
        CancellationToken cancellationToken)
    {
        if (origin.Kind != UnidentifiedOriginKind.Receipt)
        {
            return null;
        }

        return await (
            from receipt in context.IntakeReceipts.AsNoTracking()
            where receipt.Id == origin.Id && receipt.SourceChannel == "mailbox"
            join message in context.RetainedMailboxMessages.AsNoTracking()
                on receipt.ExternalReceiptToken equals message.ExternalReceiptToken
            select (Guid?)message.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static string Fingerprint(RegisterUnidentifiedRequest request)
    {
        var value = string.Join('|', request.Origin.Kind, request.Origin.Id, request.ReasonCode, request.SafeDetail.Trim(), request.Actor.Kind, request.Actor.SubjectId);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private static UnidentifiedItem Map(UnidentifiedItemEntity entity) => new(
        entity.Id,
        entity.Sequence,
        entity.Reference,
        new(Enum.Parse<UnidentifiedOriginKind>(entity.OriginKind), entity.OriginId),
        Enum.Parse<UnidentifiedReasonCode>(entity.ReasonCode),
        entity.SafeDetail,
        Enum.Parse<UnidentifiedState>(entity.State),
        entity.CreatedAtUtc,
        entity.ResolvedAtUtc,
        MapActor(entity.CreatedByActorKind, entity.CreatedByActorSubjectId, entity.CreatedByActorRolesJson),
        entity.ResolvedByActorKind is null ? null : MapActor(entity.ResolvedByActorKind, entity.ResolvedByActorSubjectId!, entity.ResolvedByActorRolesJson ?? "[]"),
        entity.ResolutionReason,
        entity.ResolutionTargetKind is null ? null : Enum.Parse<UnidentifiedResolutionTargetKind>(entity.ResolutionTargetKind),
        entity.ResolutionTargetId,
        entity.ResolutionTargetReference,
        entity.Version)
    {
        FileKind = entity.FileKind,
        SourceMessageId = entity.SourceMessageId,
        SourceAssetId = entity.SourceAssetId
    };

    private static UnidentifiedHistoryEntry Map(UnidentifiedHistoryEntity entity) => new(
        entity.Id,
        entity.UnidentifiedItemId,
        Enum.Parse<UnidentifiedState>(entity.PreviousState),
        Enum.Parse<UnidentifiedState>(entity.NewState),
        MapActor(entity.ActorKind, entity.ActorSubjectId, entity.ActorRolesJson),
        entity.OccurredAtUtc,
        entity.Reason,
        entity.OperationKey,
        entity.TargetKind is null ? null : Enum.Parse<UnidentifiedResolutionTargetKind>(entity.TargetKind),
        entity.TargetId,
        entity.TargetReference);

    private static ActionActor MapActor(string kind, string subjectId, string rolesJson)
    {
        var actorKind = Enum.Parse<ActorKind>(kind);
        return actorKind switch
        {
            ActorKind.Staff when Guid.TryParse(subjectId, out var id) => ActionActor.Staff(
                id,
                JsonSerializer.Deserialize<StaffRole[]>(rolesJson) ?? [StaffRole.User]),
            ActorKind.Automation => ActionActor.Automation(subjectId),
            _ => ActionActor.SystemWorker(subjectId)
        };
    }
}
