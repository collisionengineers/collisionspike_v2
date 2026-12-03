using System.Data.SqlTypes;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

public sealed class EfTriageStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    IEnumerable<IPrincipalCaseMatchPolicy> caseMatchPolicies,
    TimeProvider? timeProvider = null,
    TriagePairingSweepCursor? sweepCursor = null) : ITriageStore, ITriagePrincipalGate
{
    private readonly IReadOnlyList<IPrincipalCaseMatchPolicy> _caseMatchPolicies = caseMatchPolicies.ToArray();
    private const string AutomaticLinkEvent = "triage_case_linked";
    private const int PairingPageSize = 50;

    public async Task<IReadOnlyList<TriageCaseLinkCandidate>> ListAutomaticLinkCandidatesAsync(
        Guid? triageCaseId, Guid? instructionCaseId, int maximumItems, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumItems);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var result = new List<TriageCaseLinkCandidate>();
        // Only a Triage of the accepted Case's Principal can link to it (the
        // candidate check requires the target's Principal to match), so the
        // others are never evaluated. The unscoped worker sweep stays open.
        Guid? instructionPrincipalId = null;
        if (instructionCaseId is { } instructionId)
        {
            instructionPrincipalId = await context.Cases.AsNoTracking()
                .Where(item => item.Id == instructionId)
                .Select(item => (Guid?)item.PrincipalId)
                .SingleOrDefaultAsync(cancellationToken);
            if (instructionPrincipalId is null)
            {
                return result;
            }
        }
        // Only the unscoped sweep continues from where the last one stopped;
        // a scoped call looks at every Triage that could link.
        var cursor = triageCaseId is null && instructionCaseId is null ? sweepCursor : null;
        var after = cursor?.After;
        while (result.Count < maximumItems)
        {
            // The output cap follows dynamic matching. An old unknown/nonmatch
            // must not occupy a recovery slot forever. Pages run oldest first
            // by (CreatedAtUtc, CaseId).
            var pageQuery = context.Triage.AsNoTracking()
                .Where(item => item.LinkedInstructionCaseId == null
                    && item.OriginReceiptId != null && item.State != "cancelled"
                    && (triageCaseId == null || item.CaseId == triageCaseId)
                    && !context.TriageHistory.Any(history => history.TriageCaseId == item.CaseId
                        && (history.EventType == "triage_case_unlinked"
                            || (history.EventType == "triage_case_linked" && history.ActorKind != "SystemWorker"))));
            if (instructionPrincipalId is { } principalFilter)
            {
                pageQuery = pageQuery.Where(item => context.Cases.Any(
                    triageCase => triageCase.Id == item.CaseId && triageCase.PrincipalId == principalFilter));
            }
            if (after is { } position)
            {
                var afterCreated = position.CreatedAtUtc;
                var afterId = position.CaseId;
                pageQuery = pageQuery.Where(item => item.CreatedAtUtc > afterCreated
                    || (item.CreatedAtUtc == afterCreated && item.CaseId > afterId));
            }
            var page = await ReadPairingPageAsync(context, pageQuery, cancellationToken);
            if (page.Count == 0)
            {
                break;
            }
            var candidates = await FindPageCandidatesAsync(context, page, cancellationToken);
            foreach (var row in page)
            {
                after = new(row.Triage.CreatedAtUtc, row.Triage.CaseId);
                if (candidates.TryGetValue(row.Triage.CaseId, out var candidate)
                    && (instructionCaseId is null || candidate.InstructionCaseId == instructionCaseId))
                {
                    result.Add(candidate);
                    if (result.Count == maximumItems)
                    {
                        break;
                    }
                }
            }
        }
        if (cursor is not null)
        {
            // Stopped at its last candidate: the next sweep continues after
            // it. Reached the end of the listing: the next starts again.
            cursor.After = result.Count == maximumItems ? after : null;
        }
        return result;
    }

    /// <summary>
    /// One page of Triage Cases with what the gate reads about each origin,
    /// in one statement whatever the page holds. The receipt is not read
    /// whole: its evidence, field and OCR columns are unbounded JSON.
    /// </summary>
    private static async Task<List<PairingPageRow>> ReadPairingPageAsync(
        PegasusDbContext context, IQueryable<TriageEntity> pageQuery, CancellationToken cancellationToken) =>
        await (from triage in pageQuery.OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.CaseId).Take(PairingPageSize)
               from receipt in context.IntakeReceipts
                   .Where(item => item.Id == triage.OriginReceiptId).DefaultIfEmpty()
               from draft in context.InstructionDrafts
                   .Where(item => item.IntakeReceiptId == triage.OriginReceiptId).DefaultIfEmpty()
               from evaluation in context.IntakeEvaluations
                   .Where(item => item.Id == triage.EvaluationRevisionId
                       && item.ProcessedReceiptId == triage.OriginReceiptId).DefaultIfEmpty()
               orderby triage.CreatedAtUtc, triage.CaseId
               select new PairingPageRow(
                   triage,
                   new OriginEvidence(
                       triage.Case.PrincipalId,
                       triage.Case.Principal.IsActive ? triage.Case.Principal.Code : null,
                       receipt.SourceChannel, receipt.ExternalReceiptToken, receipt.SourceHash,
                       draft != null, draft.SuggestedPrincipalCode,
                       new CaseMatchSourceData(
                           draft.ClaimNumber, draft.VehicleRegistration, draft.ClaimantName, draft.DateOfIncident),
                       evaluation != null,
                       context.IntakeEvaluations.Any(later => later.StagedReceiptId == evaluation.StagedReceiptId
                           && later.Revision > evaluation.Revision))))
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The link candidate of each Triage of the page that has one, by Triage
    /// Case id: the gate for every row, then one read of the match index for
    /// the rows through it, then one read of the Cases they matched.
    /// </summary>
    private async Task<Dictionary<Guid, TriageCaseLinkCandidate>> FindPageCandidatesAsync(
        PegasusDbContext context, IReadOnlyList<PairingPageRow> page, CancellationToken cancellationToken)
    {
        var candidates = new Dictionary<Guid, TriageCaseLinkCandidate>();
        var gated = new List<(PairingPageRow Row, IPrincipalCaseMatchPolicy Policy)>();
        foreach (var row in page)
        {
            if (SelectPolicy(_caseMatchPolicies, row.Triage, row.Origin) is { } policy)
            {
                gated.Add((row, policy));
            }
        }
        if (gated.Count == 0)
        {
            return candidates;
        }

        // The keys the match queries with, as TriageCasePairing.MatchAsync
        // derives them: the Triage's accepted registration stands in for the
        // draft's.
        var wanted = new List<(string PrincipalCode, CaseMatchIndexKeys Keys)>();
        foreach (var (row, policy) in gated)
        {
            wanted.Add((policy.PrincipalCode, policy.DeriveIndexKeys(
                row.Origin.DraftSource with { VehicleRegistration = row.Triage.NormalizedVehicleRegistration })));
        }
        var snapshot = await CaseMatchIndexSnapshot.ReadAsync(context, wanted, cancellationToken);
        var matches = new List<(PairingPageRow Row, IPrincipalCaseMatchPolicy Policy, Guid TargetId)>();
        foreach (var (row, policy) in gated)
        {
            if (await TriageCasePairing.MatchAsync(policy, snapshot, row.Triage.NormalizedVehicleRegistration,
                    row.Origin.DraftSource, cancellationToken) is { } targetId)
            {
                matches.Add((row, policy, targetId));
            }
        }
        if (matches.Count == 0)
        {
            return candidates;
        }

        var targetIds = matches.Select(item => item.TargetId).Distinct().ToArray();
        var targets = (await context.CaseWorkflows.AsNoTracking()
                .Where(workflow => targetIds.Contains(workflow.CaseId))
                .Select(workflow => new LinkTarget(
                    workflow.CaseId, workflow.Case.PrincipalId, workflow.Version, workflow.State,
                    workflow.ReportSentEvidenceId != null,
                    workflow.ArchivedAtUtc, workflow.EditLeaseHolderKind, workflow.EditLeaseExpiresAtUtc))
                .ToListAsync(cancellationToken))
            .ToDictionary(target => target.CaseId);
        foreach (var (row, policy, targetId) in matches)
        {
            if (LinkCandidate(row.Triage, row.Origin, policy, targets.GetValueOrDefault(targetId)) is { } candidate)
            {
                candidates[row.Triage.CaseId] = candidate;
            }
        }
        return candidates;
    }

    public async Task<bool> LinkAutomaticallyAsync(
        TriageCaseLinkCandidate candidate, ActionActor actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        StaffAuthorization.Require(actor, StaffAccessRight.ExecuteSystemWork);
        var operationKey = $"triage-auto-link:{candidate.CaseId:N}:{candidate.TriageVersion}";
        var requestHash = Hash($"{AutomaticLinkEvent}|{candidate.CaseId:N}|{candidate.TriageVersion}|{candidate.InstructionCaseId:N}|{candidate.InstructionCaseVersion}|{candidate.MatchPolicyKey}|{candidate.MatchPolicyVersion}|{actor.Kind}|{actor.SubjectId}");
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Serializable: the link is decided on the one Case the match index
        // answers among every Case of the Principal, and no one row covers them.
        await using var transaction = await context.Database.BeginSerializableAsync(cancellationToken);
        if (await FindReplayAsync(context, operationKey, cancellationToken) is { } replay)
        {
            EnsureReplay(replay, AutomaticLinkEvent, requestHash, candidate.CaseId);
            return false;
        }

        var triage = await LoadForMutationAsync(context, candidate.CaseId, candidate.TriageVersion, cancellationToken);
        // Every origin, principal, competing candidate and replacement lookup
        // below uses this transaction's context, not a preflight connection.
        var current = await FindAutomaticLinkCandidateAsync(context, triage, cancellationToken);
        if (current is null || current.InstructionCaseId != candidate.InstructionCaseId
            || current.MatchPolicyKey != candidate.MatchPolicyKey
            || current.MatchPolicyVersion != candidate.MatchPolicyVersion)
        {
            return false;
        }
        var workflow = await context.CaseWorkflows.SingleAsync(
            item => item.CaseId == candidate.InstructionCaseId, cancellationToken);
        CaseMutationGuard.RequireVersion(workflow, candidate.InstructionCaseVersion);

        var reason = $"Automatically linked by accepted principal and current typed Case identity ({current.MatchPolicyKey} v{current.MatchPolicyVersion}).";
        var beforeCaseVersion = workflow.Version;
        triage.LinkedInstructionCaseId = candidate.InstructionCaseId;
        CaseMutationGuard.Advance(workflow);
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(), CaseId = workflow.CaseId, Workflow = workflow,
            EventType = AutomaticLinkEvent, OperationKey = operationKey, RequestHash = requestHash,
            ActorKind = actor.Kind.ToString(), ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles), Reason = reason,
            OccurredAtUtc = UtcNow(), BeforeVersion = beforeCaseVersion, AfterVersion = workflow.Version
        });
        AppendHistory(context, triage, AutomaticLinkEvent, actor, operationKey, reason, requestHash);
        await FillFromCurrentFindingAsync(
            context, workflow, triage.CaseId, operationKey, UtcNow(), cancellationToken);
        await CombineWithInstructionCaseAsync(context, triage, workflow.CaseId, actor, requestHash, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// A link combines the Triage Case with its instruction Case, in
    /// the link's own transaction: it closes the Triage
    /// (<see cref="TriageLifecycleRules.ClosureOnInstructionLink"/>) and queues
    /// the copy of its files onto the Case (<see cref="TriageCaseFilesPolicy"/>).
    /// The finding fills the Case through <see cref="FillFromCurrentFindingAsync"/>.
    /// </summary>
    private async Task CombineWithInstructionCaseAsync(
        PegasusDbContext context,
        TriageEntity triage,
        Guid instructionCaseId,
        ActionActor actor,
        string requestHash,
        CancellationToken cancellationToken)
    {
        var reference = await context.Cases.AsNoTracking()
            .Where(item => item.Id == instructionCaseId)
            .Select(item => item.Reference)
            .SingleAsync(cancellationToken);
        var hasFinding = await context.TriageFindings.AsNoTracking()
            .AnyAsync(item => item.TriageCaseId == triage.CaseId, cancellationToken);
        if (TriageLifecycleRules.ClosureOnInstructionLink(ParseState(triage.State), hasFinding, reference)
            is { } closure)
        {
            triage.State = ToCode(closure.State);
            AppendHistory(context, triage, StateEventType(closure.State), actor,
                $"triage-link-close:{triage.CaseId:N}:{triage.Version}", closure.Reason, requestHash);
        }

        context.ExternalWorkItems.Add(new ExternalWorkItemEntity
        {
            Id = Guid.NewGuid(),
            CaseId = instructionCaseId,
            SourceCaseId = triage.CaseId,
            Kind = ExternalWorkKinds.CopyTriageCaseFiles,
            OperationKey = $"triage-case-files:{triage.CaseId:N}:{triage.Version}",
            State = ExternalWorkStatePersistence.Pending,
            DueAtUtc = UtcNow()
        });
    }

    /// <summary>
    /// A Triage linked with a finding fills the Case's empty findings from its
    /// current one, the finding no later one supersedes
    /// (<see cref="TriageFindingFill"/>).
    /// </summary>
    private static async Task FillFromCurrentFindingAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid triageCaseId,
        string operationKey,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var finding = await context.TriageFindings.AsNoTracking()
            .Where(item => item.TriageCaseId == triageCaseId
                && !context.TriageFindings.Any(later => later.SupersedesFindingId == item.Id))
            .OrderByDescending(item => item.RecordedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (finding is null)
        {
            return;
        }

        await TriageFindingFillWriter.ApplyAsync(
            context,
            workflow,
            finding.Roadworthiness is null ? null : ParseRoadworthiness(finding.Roadworthiness),
            finding.Assessment is null ? null : ParseAssessment(finding.Assessment),
            operationKey,
            now,
            cancellationToken);
    }

    /// <summary>
    /// The link transaction's own read of one Triage Case against its Case:
    /// the same gate and the same candidate as a sweep page decides, from
    /// reads made under the transaction's isolation.
    /// </summary>
    private async Task<TriageCaseLinkCandidate?> FindAutomaticLinkCandidateAsync(
        PegasusDbContext context, TriageEntity triage, CancellationToken cancellationToken)
    {
        // Automatic association matches the route evidence the Triage Case was
        // opened from; a Triage Case created directly by staff has none.
        if (triage.LinkedInstructionCaseId is not null || triage.OriginReceiptId is null
            || ParseState(triage.State) == TriageState.Cancelled
            || await context.TriageHistory.AnyAsync(history => history.TriageCaseId == triage.CaseId
                && (history.EventType == "triage_case_unlinked"
                    || (history.EventType == "triage_case_linked" && history.ActorKind != "SystemWorker")), cancellationToken))
        {
            return null;
        }
        var principalId = await context.Cases.AsNoTracking()
            .Where(item => item.Id == triage.CaseId)
            .Select(item => item.PrincipalId)
            .SingleAsync(cancellationToken);
        var principal = await context.Principals.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == principalId && item.IsActive, cancellationToken);
        var receipt = await context.IntakeReceipts.AsNoTracking().Include(item => item.InstructionDraft)
            .SingleOrDefaultAsync(item => item.Id == triage.OriginReceiptId, cancellationToken);
        var evaluation = await context.IntakeEvaluations.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == triage.EvaluationRevisionId && item.ProcessedReceiptId == triage.OriginReceiptId,
            cancellationToken);
        var draft = receipt?.InstructionDraft;
        var origin = new OriginEvidence(
            principalId, principal?.Code,
            receipt?.SourceChannel, receipt?.ExternalReceiptToken, receipt?.SourceHash,
            draft is not null, draft?.SuggestedPrincipalCode,
            new CaseMatchSourceData(draft?.ClaimNumber, draft?.VehicleRegistration, draft?.ClaimantName, draft?.DateOfIncident),
            evaluation is not null,
            evaluation is not null
                && await context.IntakeEvaluations.AnyAsync(item => item.StagedReceiptId == evaluation.StagedReceiptId
                    && item.Revision > evaluation.Revision, cancellationToken));
        if (SelectPolicy(_caseMatchPolicies, triage, origin) is not { } policy)
        {
            return null;
        }
        var targetId = await TriageCasePairing.MatchAsync(policy, new EfCaseMatchIndex(context),
            triage.NormalizedVehicleRegistration, origin.DraftSource, cancellationToken);
        if (targetId is null)
        {
            return null;
        }
        var target = await context.Cases.AsNoTracking().SingleOrDefaultAsync(item => item.Id == targetId, cancellationToken);
        var workflow = await context.CaseWorkflows.AsNoTracking().SingleOrDefaultAsync(
            item => item.CaseId == targetId, cancellationToken);
        return LinkCandidate(triage, origin, policy, target is null || workflow is null
            ? null
            : new LinkTarget(
                target.Id, target.PrincipalId, workflow.Version, workflow.State,
                workflow.ReportSentEvidenceId != null,
                workflow.ArchivedAtUtc, workflow.EditLeaseHolderKind, workflow.EditLeaseExpiresAtUtc));
    }

    /// <summary>
    /// What the gate reads about the origin of a Triage Case: its Case's
    /// Principal (the code only while that Principal is active), the receipt it
    /// was opened from with the instruction draft, and the evaluation it
    /// recorded. The draft's source data is what the match queries with.
    /// </summary>
    private sealed record OriginEvidence(
        Guid PrincipalId,
        string? ActivePrincipalCode,
        string? ReceiptSourceChannel,
        string? ReceiptExternalReceiptToken,
        string? ReceiptSourceHash,
        bool HasDraft,
        string? DraftPrincipalCode,
        CaseMatchSourceData DraftSource,
        bool HasEvaluation,
        bool HasLaterRevision);

    private sealed record PairingPageRow(TriageEntity Triage, OriginEvidence Origin);

    private sealed record LinkTarget(
        Guid CaseId, Guid PrincipalId, long WorkflowVersion, string State, bool HasReportSentEvidence,
        DateTimeOffset? ArchivedAtUtc, string? LeaseHolderKind, DateTimeOffset? LeaseExpiresAtUtc);

    /// <summary>
    /// The one gate an automatic link passes before its match is read: an
    /// active Principal; an origin receipt with a draft that carries the
    /// Triage Case's channel, token and hash and names the Principal; the
    /// evaluation the Triage Case recorded, with no later revision of its
    /// staged receipt. Returns the Principal's case-match policy, or null
    /// when the Triage Case cannot link.
    /// </summary>
    private static IPrincipalCaseMatchPolicy? SelectPolicy(
        IReadOnlyList<IPrincipalCaseMatchPolicy> policies, TriageEntity triage, OriginEvidence origin)
    {
        if (origin.ActivePrincipalCode is not { } principalCode || !origin.HasDraft || !origin.HasEvaluation
            || origin.ReceiptSourceChannel != triage.SourceChannel
            || origin.ReceiptExternalReceiptToken != triage.ExternalReceiptToken
            || !string.Equals(origin.ReceiptSourceHash, triage.SourceHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(origin.DraftPrincipalCode, principalCode, StringComparison.OrdinalIgnoreCase)
            || origin.HasLaterRevision)
        {
            return null;
        }
        return policies.SingleOrDefault(item =>
            string.Equals(item.PrincipalCode, principalCode, StringComparison.OrdinalIgnoreCase));
    }

    // A Created-in-error redirect cannot replace the known customer with
    // the replacement's customer, even if its typed keys also match.
    private TriageCaseLinkCandidate? LinkCandidate(
        TriageEntity triage, OriginEvidence origin, IPrincipalCaseMatchPolicy policy, LinkTarget? target) =>
        target is not null && target.PrincipalId == origin.PrincipalId
            && TriageCasePairing.CanLinkTarget(Enum.Parse<CaseLifecycleState>(target.State),
                target.HasReportSentEvidence, target.ArchivedAtUtc is not null,
                CaseMutationGuard.RetainedHolderKind(target.LeaseHolderKind),
                target.LeaseExpiresAtUtc, UtcNow())
            ? new(triage.CaseId, triage.Version, target.CaseId, target.WorkflowVersion, policy.PolicyKey, policy.PolicyVersion)
            : null;

    /// <summary>
    /// Opens a Triage Case from accepted route evidence. The Case number comes
    /// from the same Principal-lineage and year sequence every Case uses, and a
    /// creation that loses a concurrency race first looks for its own committed
    /// replay, then tries again.
    /// </summary>
    public async Task<TriageRecord> CreateAsync(
        CreateTriageFromIntakeRequest request,
        CancellationToken cancellationToken)
    {
        ValidateCreate(request);
        var operationKey = request.OperationKey.Trim();
        var actor = request.Actor;
        var vrm = request.NormalizedVehicleRegistration.Trim().ToUpperInvariant();
        var sourceChannel = EfIntakeReceiptStore.ToCode(request.Origin.SourceIdentity.Channel);
        var sourceToken = request.Origin.SourceIdentity.ExternalReceiptToken.Trim();
        var sourceHash = request.Origin.SourceHash.ToLowerInvariant();
        var acceptedMatch = request.AcceptedMatchEvidence;
        var matcherKey = acceptedMatch.MatcherKey!.Trim();
        var matchSignal = acceptedMatch.Signal.Trim();
        var requestHash = Hash(
            $"create|{request.Origin.ReceiptId:N}|{sourceChannel}|{sourceToken}|{sourceHash}|{request.Origin.EvaluationRevisionId:N}|{vrm}|{acceptedMatch.Source}|{acceptedMatch.Strength}|{acceptedMatch.Finding}|{matcherKey}|{acceptedMatch.MatcherVersion}|{matchSignal}|{acceptedMatch.Detail.Trim()}|{actor.Kind}|{actor.SubjectId}");

        // The replay probe runs before the transaction, holding nothing: a
        // retry of a committed creation returns its original reference without
        // ever reaching the sequence, so a replay can never consume a number.
        var committed = await FindCommittedCreationAsync(operationKey, requestHash, cancellationToken);
        if (committed is not null)
        {
            return committed;
        }

        var origin = new TriageCaseOrigin(
            request.Origin.ReceiptId,
            sourceChannel,
            sourceToken,
            sourceHash,
            request.Origin.EvaluationRevisionId);
        return await StoreConcurrencyRetry.ExecuteAsync(
            token => CreateOnceAsync(
                request, origin, vrm, operationKey, requestHash,
                $"Created from accepted Triage matcher {matcherKey} v{acceptedMatch.MatcherVersion} ({matchSignal})",
                token),
            cancellationToken,
            findCommitted: token => FindCommittedCreationAsync(operationKey, requestHash, token));
    }

    private async Task<TriageRecord?> FindCommittedCreationAsync(
        string operationKey,
        string requestHash,
        CancellationToken cancellationToken)
    {
        await using var probeContext = await contextFactory.CreateDbContextAsync(cancellationToken);
        var committed = await FindReplayAsync(probeContext, operationKey, cancellationToken);
        if (committed is null)
        {
            return null;
        }

        EnsureReplay(committed, TriageCaseRows.CreatedEventType, requestHash);
        return await MapReplayAsync(probeContext, committed, cancellationToken);
    }

    private async Task<TriageRecord> CreateOnceAsync(
        CreateTriageFromIntakeRequest request,
        TriageCaseOrigin origin,
        string vrm,
        string operationKey,
        string requestHash,
        string reason,
        CancellationToken cancellationToken)
    {
        var actor = request.Actor;
        var acceptedMatch = request.AcceptedMatchEvidence;
        var sourceChannel = origin.SourceChannel;
        var sourceToken = origin.ExternalReceiptToken;
        var sourceHash = origin.SourceHash;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        // The Triage Case takes the receipt's established Principal, and its
        // number is allocated first, so the Case sequence row is this
        // transaction's first lock; a replay or refusal below releases it.
        var principalId = await ResolveEstablishedPrincipalAsync(
            context,
            request.Origin.ReceiptId,
            cancellationToken);
        var principal = principalId is { } establishedPrincipalId
            ? await context.Principals.SingleAsync(item => item.Id == establishedPrincipalId, cancellationToken)
            : null;
        var now = UtcNow();
        var allocated = principal is null
            ? null
            : await CaseIdentityAllocator.AllocateAsync(
                context, principal, CaseType.Triage, registration: null, now, cancellationToken);

        // Re-probed under the sequence lock, because a creation with this
        // operation key may have committed between the probe above and this
        // lock. The number just taken is discarded with the transaction.
        var replay = await FindReplayAsync(context, operationKey, cancellationToken);
        if (replay is not null)
        {
            EnsureReplay(replay, TriageCaseRows.CreatedEventType, requestHash);
            return await MapReplayAsync(context, replay, cancellationToken);
        }

        var existing = await context.Triage.AsNoTracking()
            .Include(item => item.Case)
            .SingleOrDefaultAsync(
                item => item.OriginReceiptId == request.Origin.ReceiptId
                    || (item.SourceChannel == sourceChannel && item.ExternalReceiptToken == sourceToken),
                cancellationToken);
        if (existing is not null)
        {
            if (existing.OriginReceiptId != request.Origin.ReceiptId
                || existing.SourceChannel != sourceChannel
                || existing.ExternalReceiptToken != sourceToken
                || !string.Equals(existing.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new IntakeSourceIdentityConflictException();
            }

            return Map(existing);
        }

        var receipt = await context.IntakeReceipts.AsNoTracking().SingleOrDefaultAsync(
            item => item.Id == request.Origin.ReceiptId,
            cancellationToken) ?? throw new InvalidOperationException("The originating intake receipt does not exist.");
        if (receipt.SourceChannel != sourceChannel
            || receipt.ExternalReceiptToken != sourceToken
            || !string.Equals(receipt.SourceHash, sourceHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new IntakeSourceIdentityConflictException();
        }

        var retainedAcceptedMatches = EfIntakeReceiptStore.DeserializeEvidence(receipt.EvidenceJson)
            .Where(evidence => evidence.Finding == IntakeEvidenceFinding.AcceptedTriageMatch)
            .ToArray();
        if (retainedAcceptedMatches.Length != 1
            || retainedAcceptedMatches[0] != acceptedMatch)
        {
            throw new InvalidOperationException(
                "The accepted Triage-match evidence is not retained uniquely on the originating intake receipt.");
        }

        var evaluationExists = await context.IntakeEvaluations.AsNoTracking().AnyAsync(
            item => item.Id == request.Origin.EvaluationRevisionId
                && item.ProcessedReceiptId == request.Origin.ReceiptId,
            cancellationToken);
        if (!evaluationExists)
        {
            throw new InvalidOperationException("The creating intake evaluation revision does not exist for the receipt.");
        }

        // The backstop of the Principal gate: a request whose Principal is not
        // established is never classified into a Triage Case.
        if (principal is null || allocated is null)
        {
            throw new InvalidOperationException(
                "The originating intake receipt has no established Principal.");
        }

        var entity = TriageCaseRows.Add(
            context,
            principal,
            allocated,
            origin,
            vrm,
            actor,
            operationKey,
            reason,
            requestHash,
            now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(entity);
    }

    /// <inheritdoc />
    public async Task<Guid?> GetEstablishedPrincipalIdAsync(
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        if (receiptId == Guid.Empty)
        {
            return null;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // A receipt that already opened its Triage Case keeps that Case's
        // Principal, so a redelivery replays the Triage even after the
        // Principal is deactivated.
        var openedPrincipalId = await context.Triage.AsNoTracking()
            .Where(item => item.OriginReceiptId == receiptId)
            .Select(item => (Guid?)item.Case.PrincipalId)
            .SingleOrDefaultAsync(cancellationToken);
        return openedPrincipalId
            ?? await ResolveEstablishedPrincipalAsync(context, receiptId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> ThreadHoldsCaseOrTriageAsync(
        Guid receiptId,
        CancellationToken cancellationToken)
    {
        var mailbox = EfIntakeReceiptStore.ToCode(IntakeSourceChannel.Mailbox);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var thread = await (
                from receipt in context.IntakeReceipts.AsNoTracking()
                where receipt.Id == receiptId
                    && receipt.SourceChannel == mailbox
                    && !context.Triage.Any(item => item.OriginReceiptId == receiptId)
                from message in context.RetainedMailboxMessages
                    .Where(item => item.ExternalReceiptToken == receipt.ExternalReceiptToken)
                select new { message.MailboxId, message.ConversationIdentity, receipt.ExternalReceiptToken })
            .SingleOrDefaultAsync(cancellationToken);
        if (thread is null || string.IsNullOrWhiteSpace(thread.ConversationIdentity))
        {
            return false;
        }

        // One statement over the other receipts of the thread. A Triage's
        // origin message is linked by the Triage itself, not by an
        // association row, so both are asked.
        var linked = CurrentIntakeAssociations.LinkedReceiptIds(context);
        var ownToken = thread.ExternalReceiptToken;
        return await CurrentIntakeAssociations
            .ThreadReceipts(context, thread.MailboxId, thread.ConversationIdentity)
            .AsNoTracking()
            .AnyAsync(
                receipt => receipt.ExternalReceiptToken != ownToken
                    && (context.Triage.Any(item => item.OriginReceiptId == receipt.Id)
                        || linked.Contains(receipt.Id)),
                cancellationToken);
    }

    /// <summary>
    /// The principal the receipt already established
    /// (<see cref="EstablishedIntakePrincipal"/>): the originating instruction
    /// draft's suggested principal code, else the accepted mail route's when
    /// the instruction profile selection neither conflicts with it nor is
    /// ambiguous. It is accepted only when it resolves to exactly one
    /// active principal. Anything else, such as no route, an unknown code or
    /// a deactivated principal, leaves the receipt without one, and it is not
    /// classified into a Triage Case. Nothing is inferred from the vehicle
    /// registration or from a later linked Case.
    /// </summary>
    private static async Task<Guid?> ResolveEstablishedPrincipalAsync(
        PegasusDbContext context,
        Guid originReceiptId,
        CancellationToken cancellationToken)
    {
        var suggestedCode = await context.InstructionDrafts.AsNoTracking()
            .Where(draft => draft.IntakeReceiptId == originReceiptId)
            .Select(draft => draft.SuggestedPrincipalCode)
            .SingleOrDefaultAsync(cancellationToken);
        var code = string.IsNullOrWhiteSpace(suggestedCode)
            ? await AcceptedRoutePrincipalAsync(context, originReceiptId, cancellationToken)
            : suggestedCode.Trim();
        if (code is null)
        {
            return null;
        }

        var candidates = await context.Principals.AsNoTracking()
            .Where(principal => principal.Code == code && principal.IsActive)
            .Select(principal => principal.Id)
            .Take(2)
            .ToArrayAsync(cancellationToken);
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static async Task<string?> AcceptedRoutePrincipalAsync(
        PegasusDbContext context,
        Guid originReceiptId,
        CancellationToken cancellationToken)
    {
        const string accepted = "accepted";
        var route = await context.IntakeMailRouteDecisions.AsNoTracking()
            .Where(decision => decision.IntakeReceiptId == originReceiptId
                && decision.Disposition == accepted
                && decision.PrincipalCode != null)
            .Select(decision => new { decision.PrincipalCode, decision.IntakeReceipt.EvidenceJson })
            .SingleOrDefaultAsync(cancellationToken);
        return route is null
            || EstablishedIntakePrincipal.SelectionConflicts(EfIntakeReceiptStore.DeserializeEvidence(route.EvidenceJson))
                ? null
                : EstablishedIntakePrincipal.Normalize(route.PrincipalCode);
    }

    public async Task<TriageRecord> AssignAsync(AssignTriageRequest request, CancellationToken cancellationToken)
    {
        const string assignmentReason = "Engineer assignment updated.";
        ValidateMutation(request.CaseId, request.ExpectedVersion, request.Actor, request.OperationKey, assignmentReason);
        if (request.AssigneeId == Guid.Empty)
        {
            throw new ArgumentException("A valid assignee is required.", nameof(request));
        }

        return await MutateAsync(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            assignmentReason,
            request.EditLeaseToken,
            "triage_assigned",
            Hash($"assign|{request.CaseId:N}|{request.ExpectedVersion}|{request.AssigneeId:N}|{request.Actor.Kind}|{request.Actor.SubjectId}"),
            item =>
            {
                if (item.AssigneeId == request.AssigneeId)
                {
                    throw new InvalidOperationException("The Triage record is already assigned to that staff member.");
                }
                item.AssigneeId = request.AssigneeId;
            },
            cancellationToken);
    }

    public Task<TriageRecord> UnassignAsync(TriageMutationRequest request, CancellationToken cancellationToken) =>
        MutateStateNeutralAsync(request, "triage_unassigned", item => item.AssigneeId = null, cancellationToken);

    public Task<TriageRecord> RecordFindingAsync(
        RecordTriageFindingRequest request,
        CancellationToken cancellationToken) => RecordFindingAsync(request, false, cancellationToken);

    public Task<TriageRecord> SupersedeFindingAsync(
        RecordTriageFindingRequest request,
        CancellationToken cancellationToken) => RecordFindingAsync(request, true, cancellationToken);

    public Task<TriageOperationReplay?> ProbeRecordFindingReplayAsync(
        RecordTriageFindingRequest request,
        CancellationToken cancellationToken) =>
        ProbeFindingReplayAsync(request, superseding: false, cancellationToken);

    public Task<TriageOperationReplay?> ProbeSupersedeFindingReplayAsync(
        RecordTriageFindingRequest request,
        CancellationToken cancellationToken) =>
        ProbeFindingReplayAsync(request, superseding: true, cancellationToken);

    public async Task<TriageOperationReplay?> ProbeStateChangeReplayAsync(
        TriageMutationRequest request,
        TriageState targetState,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMutation(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason);
        ValidateState(targetState);
        return await ProbeReplayAsync(
            request.CaseId,
            request.OperationKey,
            StateEventType(targetState),
            StateRequestHash(request, targetState),
            cancellationToken);
    }

    public Task<TriageOperationReplay?> ProbeLinkResponseEvidenceReplayAsync(
        TriageResponseEvidenceLinkRequest request,
        CancellationToken cancellationToken)
    {
        ValidateResponseEvidenceMutation(request);
        return ProbeReplayAsync(
            request.CaseId,
            request.OperationKey,
            "triage_response_linked",
            LinkResponseRequestHash(request),
            cancellationToken);
    }

    public Task<TriageOperationReplay?> ProbeUnlinkResponseEvidenceReplayAsync(
        TriageResponseEvidenceUnlinkRequest request,
        CancellationToken cancellationToken)
    {
        ValidateResponseEvidenceMutation(request);
        return ProbeReplayAsync(
            request.CaseId,
            request.OperationKey,
            "triage_response_unlinked",
            UnlinkResponseRequestHash(request),
            cancellationToken);
    }


    public Task<TriageOperationReplay?> ProbeAddNoteReplayAsync(
        AddTriageNoteRequest request,
        CancellationToken cancellationToken)
    {
        TriageLifecycleRules.ValidateNote(request);
        return ProbeReplayAsync(
            request.CaseId,
            request.OperationKey,
            TriageNotes.EventType,
            NoteRequestHash(request),
            cancellationToken);
    }

    /// <summary>
    /// Appends one operator note as an entry in the same history every state
    /// change writes.
    /// </summary>
    /// <remarks>
    /// The note changes no state, so the entry carries the current state,
    /// assignee and case link forward unchanged; it still takes the next
    /// version, because the history's before/after versions are what make a
    /// retry recognisable and an entry's place in the sequence unambiguous.
    /// The note text is the entry's reason: there is no second note store and
    /// no editable note record.
    /// </remarks>
    public Task<TriageRecord> AddNoteAsync(
        AddTriageNoteRequest request,
        CancellationToken cancellationToken)
    {
        TriageLifecycleRules.ValidateNote(request);
        return MutateAsync(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Note,
            request.EditLeaseToken,
            TriageNotes.EventType,
            NoteRequestHash(request),
            static _ => { },
            cancellationToken);
    }

    /// <summary>
    /// A note system work writes (<see
    /// cref="AddTriageNote.ExecuteForSystemAsync"/>): the same note entry <see
    /// cref="AddNoteAsync"/> appends, with no edit scope, and at the Triage's
    /// current version, as an edit-scope takeover's entry is, so a member of staff's
    /// open edit stands. The Triage row is locked first, so a completion or
    /// cancellation committing at the same moment is seen and the note is not
    /// written to it.
    /// </summary>
    public async Task<bool> AddSystemNoteAsync(
        Guid triageCaseId,
        ActionActor actor,
        string operationKey,
        string note,
        CancellationToken cancellationToken)
    {
        TriageLifecycleRules.ValidateSystemNote(triageCaseId, actor, operationKey, note);
        operationKey = operationKey.Trim();
        var requestHash = Hash($"system-note|{triageCaseId:N}|{actor.Kind}|{actor.SubjectId}|{note}");
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [Triage] WITH (UPDLOCK, HOLDLOCK) WHERE [CaseId] = {triageCaseId}",
            cancellationToken);
        if (await FindReplayAsync(context, operationKey, cancellationToken) is { } replay)
        {
            EnsureReplay(replay, TriageNotes.EventType, requestHash, triageCaseId);
            return false;
        }

        var triage = await context.Triage
            .SingleOrDefaultAsync(item => item.CaseId == triageCaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Triage '{triageCaseId}' does not exist.");
        if (!TriageLifecycleRules.ActiveStates.Contains(ParseState(triage.State)))
        {
            // A completed or cancelled Triage takes no note.
            return false;
        }

        AppendHistory(
            context,
            triage,
            TriageNotes.EventType,
            actor,
            operationKey,
            note,
            requestHash,
            beforeVersion: triage.Version);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static string NoteRequestHash(AddTriageNoteRequest request) =>
        Hash($"note|{request.CaseId:N}|{request.ExpectedVersion}|{request.Actor.Kind}|{request.Actor.SubjectId}|{request.Note.Trim()}");

    public async Task LinkResponseEvidenceAsync(
        TriageResponseEvidenceLinkRequest request,
        CancellationToken cancellationToken)
    {
        ValidateResponseEvidenceMutation(request);
        var requestHash = LinkResponseRequestHash(request);
        var operationKey = request.OperationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var replay = await FindReplayAsync(context, operationKey, cancellationToken);
        if (replay is not null)
        {
            EnsureReplay(replay, "triage_response_linked", requestHash, request.CaseId);
            return;
        }

        var triage = await LoadForMutationAsync(
            context,
            request.CaseId,
            request.ExpectedVersion,
            cancellationToken);
        await RequireEditScopeAsync(context, triage, request.ExpectedVersion, request.Actor,
            request.EditLeaseToken, cancellationToken);
        var sent = await context.SentEmailEvidence
            .Include(item => item.Response)
            .SingleOrDefaultAsync(item => item.Id == request.SentEvidenceId, cancellationToken)
            ?? throw new InvalidOperationException("The Sent evidence does not exist.");
        if (sent.TriageCaseId != triage.CaseId)
        {
            throw new InvalidOperationException(
                "The selected Sent evidence does not belong to this Triage.");
        }
        if (await context.TriageResponseEvidenceLinks.AnyAsync(
                item => item.TriageCaseId == triage.CaseId,
                cancellationToken))
        {
            throw new TriageResponseEvidenceAlreadyLinkedException(triage.CaseId);
        }

        var outcome = await context.ApprovedSentPollOutcomes.SingleOrDefaultAsync(
            item => item.Id == request.PollOutcomeId,
            cancellationToken)
            ?? throw new InvalidOperationException("The approved Sent poll outcome does not exist.");
        var inReplyToIdentities = DeserializeInReplyToIdentities(outcome);
        if (!inReplyToIdentities.Contains(sent.MessageIdentity, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "The selected poll outcome is not an exact reply to the selected Triage Sent evidence.");
        }
        if (outcome.SentAtUtc < sent.SentAtUtc)
        {
            throw new InvalidOperationException(
                "Response evidence cannot predate the selected Sent evidence.");
        }

        if (sent.Response is { } retainedResponse)
        {
            EnsureRetainedResponseOutcome(
                outcome,
                retainedResponse,
                sent,
                inReplyToIdentities);
        }
        else
        {
            EnsureSelectableResponseOutcome(outcome, sent);
            if (await context.EmailResponseEvidence.AnyAsync(
                    item => item.MessageIdentity == outcome.InternetMessageIdentity,
                    cancellationToken))
            {
                throw new InvalidOperationException(
                    "The response message identity is already recorded by another operation.");
            }

            context.EmailResponseEvidence.Add(new()
            {
                Id = outcome.Id,
                SentEvidenceId = sent.Id,
                SentEvidence = sent,
                PollOutcomeId = outcome.Id,
                MailboxId = outcome.MailboxId,
                MailboxAddress = outcome.MailboxAddress,
                SentFolderIdentity = outcome.SentFolderIdentity!,
                ImmutableItemIdentity = outcome.ImmutableItemIdentity!,
                MessageIdentity = outcome.InternetMessageIdentity!,
                ConversationIdentity = outcome.ConversationIdentity!,
                ReplyChainIdentity = outcome.ReplyChainIdentity!,
                InReplyToIdentitiesJson = JsonSerializer.Serialize(inReplyToIdentities),
                SourceOccurrenceIdentity = outcome.SourceOccurrenceIdentity,
                SourceSha256 = outcome.SourceSha256,
                MimeSha256 = outcome.MimeSha256!,
                SentAtUtc = outcome.SentAtUtc!.Value,
                DiscoveredAtUtc = outcome.RecordedAtUtc,
                Actor = request.Actor.SubjectId,
                OperationKey = operationKey,
                RequestHash = requestHash
            });
            sent.Version++;
            outcome.RelatedEvidenceId = sent.Id;
            outcome.OutcomeKind = nameof(SentEvidencePollOutcomeKind.TriageResponseRecorded);
        }

        context.TriageResponseEvidenceLinks.Add(new()
        {
            TriageCaseId = triage.CaseId,
            Triage = triage,
            SentEvidenceId = sent.Id,
            SentEvidence = sent,
            Actor = request.Actor.SubjectId,
            OperationKey = operationKey,
            Reason = request.Reason.Trim(),
            LinkedAtUtc = UtcNow()
        });
        AppendHistory(
            context,
            triage,
            "triage_response_linked",
            request.Actor,
            operationKey,
            request.Reason.Trim(),
            requestHash);
        EfEditScopeStore.Complete(context, EditScopeKind.Triage, triage.CaseId, triage.Version);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            await using var verification =
                await contextFactory.CreateDbContextAsync(CancellationToken.None);
            var committedReplay = await FindReplayAsync(
                verification,
                operationKey,
                CancellationToken.None);
            if (committedReplay is not null)
            {
                EnsureReplay(
                    committedReplay,
                    "triage_response_linked",
                    requestHash,
                    request.CaseId);
                return;
            }

            if (await verification.TriageResponseEvidenceLinks.AsNoTracking().AnyAsync(
                    item => item.TriageCaseId == request.CaseId,
                    CancellationToken.None))
            {
                throw new TriageResponseEvidenceAlreadyLinkedException(
                    request.CaseId,
                    exception);
            }

            throw;
        }
    }

    public async Task UnlinkResponseEvidenceAsync(
        TriageResponseEvidenceUnlinkRequest request,
        CancellationToken cancellationToken)
    {
        ValidateResponseEvidenceMutation(request);
        var requestHash = UnlinkResponseRequestHash(request);
        var operationKey = request.OperationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var replay = await FindReplayAsync(context, operationKey, cancellationToken);
        if (replay is not null)
        {
            EnsureReplay(replay, "triage_response_unlinked", requestHash, request.CaseId);
            return;
        }

        var triage = await LoadForMutationAsync(
            context,
            request.CaseId,
            request.ExpectedVersion,
            cancellationToken);
        await RequireEditScopeAsync(context, triage, request.ExpectedVersion, request.Actor,
            request.EditLeaseToken, cancellationToken);
        var link = await context.TriageResponseEvidenceLinks.SingleOrDefaultAsync(
            item => item.TriageCaseId == triage.CaseId && item.SentEvidenceId == request.SentEvidenceId,
            cancellationToken) ?? throw new InvalidOperationException("The response evidence is not linked.");
        context.TriageResponseEvidenceLinks.Remove(link);
        AppendHistory(
            context,
            triage,
            "triage_response_unlinked",
            request.Actor,
            operationKey,
            request.Reason.Trim(),
            requestHash);
        EfEditScopeStore.Complete(context, EditScopeKind.Triage, triage.CaseId, triage.Version);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task<TriageRecord> ChangeStateAsync(
        TriageMutationRequest request,
        TriageState targetState,
        CancellationToken cancellationToken)
    {
        ValidateState(targetState);
        return MutateAsync(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason,
            request.EditLeaseToken,
            StateEventType(targetState),
            StateRequestHash(request, targetState),
            item => item.State = ToCode(targetState),
            cancellationToken);
    }

    public Task LinkCaseAsync(TriageCaseLinkRequest request, CancellationToken cancellationToken) =>
        ChangeCaseLinkAsync(request, true, cancellationToken);

    public Task UnlinkCaseAsync(TriageCaseLinkRequest request, CancellationToken cancellationToken) =>
        ChangeCaseLinkAsync(request, false, cancellationToken);


    public async Task<TriageSummary?> GetByOriginReceiptAsync(
        Guid originReceiptId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await TriageWithDraftQuery(context, item => item.OriginReceiptId == originReceiptId)
            .SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToSummary(row);
    }

    public async Task<IReadOnlyList<TriageSummary>> ListAsync(
        IReadOnlyCollection<TriageState>? states,
        CancellationToken cancellationToken)
    {
        var stateCodes = ToCodes(states);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await TriageWithDraftQuery(
            context,
            stateCodes is null ? null : item => stateCodes.Contains(item.State)).ToListAsync(cancellationToken);
        // The same newest-first order the keyset page uses, so the two read
        // paths cannot disagree about what "the next row" is.
        return NewestFirst(rows).Select(ToSummary).ToArray();
    }

    public async Task<IReadOnlyList<TriageSummary>> ListWindowAsync(
        IReadOnlyCollection<TriageState>? states,
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        var stateCodes = ToCodes(states);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Filter, order and window on the Triage entity before the join and
        // the history MAX, so only the page's rows pay for them.
        var triage = context.Triage.AsNoTracking();
        if (stateCodes is not null)
        {
            triage = triage.Where(item => stateCodes.Contains(item.State));
        }
        var window = triage
            .OrderByDescending(item => item.CreatedAtUtc)
            .ThenByDescending(item => item.CaseId)
            .Skip(skip)
            .Take(take);
        var rows = await ProjectWithDraft(context, window).ToListAsync(cancellationToken);
        return NewestFirst(rows).Select(ToSummary).ToArray();
    }

    public async Task<int> CountAsync(
        IReadOnlyCollection<TriageState>? states,
        CancellationToken cancellationToken)
    {
        var stateCodes = ToCodes(states);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var triage = context.Triage.AsNoTracking();
        return await (stateCodes is null ? triage : triage.Where(item => stateCodes.Contains(item.State)))
            .CountAsync(cancellationToken);
    }

    /// <summary>The persisted codes of <paramref name="states"/>, or null for every state.</summary>
    private static string[]? ToCodes(IReadOnlyCollection<TriageState>? states)
    {
        if (states is null)
        {
            return null;
        }

        if (states.Any(state => !Enum.IsDefined(state)))
        {
            throw new ArgumentOutOfRangeException(nameof(states));
        }

        return states.Distinct().Select(ToCode).ToArray();
    }

    /// <summary>
    /// The keyset page. Both the order and the continuation bound are expressed
    /// in SQL over the <c>(State, CreatedAtUtc)</c> index rather than in memory,
    /// so a later page never materialises the rows before it and a Triage
    /// created between two requests never shifts a page boundary. One extra row
    /// is read to learn whether a next page exists without a second count.
    /// </summary>
    /// <remarks>
    /// The position the caller carries is the pair the order is defined by —
    /// the instant and the Triage Case identity. The database orders and
    /// bounds <c>uniqueidentifier</c> by its own rule, which is not the one
    /// <see cref="Guid.CompareTo(Guid)"/> defines, so every in-memory
    /// re-ordering uses <see cref="SqlGuid"/>, which compares the same way the
    /// database does. A cursor naming a Triage Case that is not there is
    /// rejected.
    /// </remarks>
    public async Task<TriageListSlice> ListPageAsync(
        TriageState? state,
        TriageListPosition? after,
        int limit,
        CancellationToken cancellationToken)
    {
        if (state is not null && !Enum.IsDefined(state.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        if (after is { } position && position.CaseId == Guid.Empty)
        {
            throw new ArgumentException(
                "A keyset position requires a Triage identity.",
                nameof(after));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var stateCode = state is null ? null : ToCode(state.Value);
        // The filter, the keyset bound, the order and the limit are all
        // expressed on the Triage entity itself, before the instruction-draft
        // join and the projection: EF cannot order by a member of a
        // constructed row type, and the database must do the paging anyway.
        var triage = context.Triage.AsNoTracking();
        if (stateCode is not null)
        {
            triage = triage.Where(item => item.State == stateCode);
        }
        if (after is { } cursor)
        {
            var afterCaseId = cursor.CaseId;
            if (!await context.Triage.AsNoTracking().AnyAsync(
                    item => item.CaseId == afterCaseId, cancellationToken))
            {
                throw new CursorRejectedException(
                    "The cursor names a Triage that is no longer listed.");
            }
            var afterCreatedAtUtc = cursor.CreatedAtUtc;
            // Strictly after the position in the newest-first order: an older
            // row, or the same instant with a lower Case identity.
            triage = triage.Where(item =>
                item.CreatedAtUtc < afterCreatedAtUtc
                || (item.CreatedAtUtc == afterCreatedAtUtc && item.CaseId < afterCaseId));
        }

        var bounded = triage
            .OrderByDescending(item => item.CreatedAtUtc)
            .ThenByDescending(item => item.CaseId)
            .Take(limit + 1);
        var rows = await ProjectWithDraft(context, bounded).ToListAsync(cancellationToken);
        var hasMore = rows.Count > limit;
        // The join above may not preserve the bounded query's order, so the
        // page is put back in order here. It is at most `limit` rows and the
        // database has already chosen which ones they are.
        var page = NewestFirst(rows).Take(limit).Select(ToSummary).ToArray();
        var next = hasMore && page.Length > 0
            ? new TriageListPosition(page[^1].CreatedAtUtc, page[^1].CaseId)
            : null;
        return new(page, next);
    }

    /// <summary>
    /// The one query behind both Triage read paths: Triage joined with its
    /// Case (reference and Principal) and left-joined with its originating
    /// <c>InstructionDraft</c> (a Triage Case need not carry one) so the row
    /// already carries what the queue rows need — no per-row lookup. <paramref name="triagePredicate"/> filters
    /// the Triage side before the join/projection: EF Core cannot translate
    /// a filter applied after a <c>Select</c> into a named record type (only
    /// into an anonymous type), so filtering happens here, not by the caller
    /// composing <c>.Where</c> on the returned query.
    /// </summary>
    private static IQueryable<TriageWithDraftRow> TriageWithDraftQuery(
        PegasusDbContext context,
        Expression<Func<TriageEntity, bool>>? triagePredicate = null)
    {
        var triage = context.Triage.AsNoTracking();
        if (triagePredicate is not null)
        {
            triage = triage.Where(triagePredicate);
        }

        return ProjectWithDraft(context, triage);
    }

    /// <summary>
    /// The LEFT JOIN and projection alone, over whatever Triage query the
    /// caller has already filtered, ordered and bounded. Split out so the
    /// keyset page can do all of that on entity columns — EF cannot translate
    /// an order by a member of the constructed row.
    /// </summary>
    private static IQueryable<TriageWithDraftRow> ProjectWithDraft(
        PegasusDbContext context,
        IQueryable<TriageEntity> triage) =>
        from item in triage
        join caseRow in context.Cases.AsNoTracking()
            on item.CaseId equals caseRow.Id
        join principal in context.Principals.AsNoTracking()
            on caseRow.PrincipalId equals principal.Id
        join draft in context.InstructionDrafts.AsNoTracking()
            on item.OriginReceiptId equals (Guid?)draft.IntakeReceiptId into drafts
        from draft in drafts.DefaultIfEmpty()
        select new TriageWithDraftRow(
            item,
            caseRow.Reference,
            caseRow.PrincipalId,
            principal.Code,
            draft == null ? null : draft.ClaimNumber,
            context.TriageHistory
                .Where(history => history.TriageCaseId == item.CaseId
                    && history.EventType.StartsWith(StateEventPrefix))
                .Max(history => (DateTimeOffset?)history.OccurredAtUtc));

    /// <summary>
    /// The newest-first order, tied by <see cref="SqlGuid"/> so it matches the
    /// database's <c>uniqueidentifier</c> order that chose the rows.
    /// </summary>
    private static IOrderedEnumerable<TriageWithDraftRow> NewestFirst(IEnumerable<TriageWithDraftRow> rows) =>
        rows.OrderByDescending(row => row.Item.CreatedAtUtc)
            .ThenByDescending(row => new SqlGuid(row.Item.CaseId));

    private static TriageSummary ToSummary(TriageWithDraftRow row) => new(
        row.Item.CaseId,
        row.Item.NormalizedVehicleRegistration,
        ParseState(row.Item.State),
        row.Item.AssigneeId,
        row.Item.LinkedInstructionCaseId,
        row.Item.CreatedAtUtc,
        row.Item.Version,
        row.Reference,
        row.PrincipalCode,
        row.ClaimNumber,
        row.PrincipalId)
    {
        StateEnteredAtUtc = row.StateEnteredAtUtc
    };

    private sealed record TriageWithDraftRow(
        TriageEntity Item,
        string Reference,
        Guid PrincipalId,
        string PrincipalCode,
        string? ClaimNumber,
        DateTimeOffset? StateEnteredAtUtc);

    public async Task<TriageRecord?> GetRecordAsync(Guid caseId, CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A Triage identity is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Triage.AsNoTracking()
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<TriageRecord?> GetRecordByOriginOperationAsync(
        Guid originReceiptId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Triage.AsNoTracking()
            .Include(item => item.Case)
            .SingleOrDefaultAsync(
                item => item.OriginReceiptId == originReceiptId
                    && item.History.Any(entry => entry.OperationKey == operationKey),
                cancellationToken);
        return entity is null ? null : Map(entity);
    }

    public async Task<TriageDetail?> GetAsync(Guid caseId, CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A Triage identity is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Triage.AsNoTracking()
            .Include(item => item.Case).ThenInclude(item => item.Principal).ThenInclude(item => item.Organization)
            .Include(item => item.Findings)
            .Include(item => item.ResponseEvidenceLinks)
            .Include(item => item.History)
            // Three sibling collections joined in one query multiply into
            // their cross product; each is read on its own instead.
            .AsSplitQuery()
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        // The Triage Case's files are its standard Case documents, read by the
        // same projection the Case record's Files section uses.
        var documents = await EfCaseQueryStore.ReadDocumentsAsync(context, caseId, cancellationToken);
        var correspondence = await EfCaseQueryStore.ReadCorrespondenceEmailsAsync(
            context, caseId, cancellationToken, entity.OriginReceiptId);
        var sentOutcomeReplyVersion = await context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            .Where(item => item.ContextId == caseId
                && item.Purpose == StaffMailPurpose.TriageOutcomeReply
                && item.State == StaffMailState.Sent)
            .MaxAsync(item => (long?)item.ContextVersion, cancellationToken);
        var claimantName = entity.OriginReceiptId is { } originReceiptId
            ? await context.InstructionDrafts.AsNoTracking()
                .Where(item => item.IntakeReceiptId == originReceiptId)
                .Select(item => item.ClaimantName)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        return new TriageDetail(
            Map(entity),
            entity.CreatedAtUtc,
            entity.Findings.OrderBy(item => item.RecordedAtUtc).ThenBy(item => item.Id).Select(Map).ToArray(),
            entity.ResponseEvidenceLinks.OrderBy(item => item.LinkedAtUtc).ThenBy(item => item.SentEvidenceId).Select(Map).ToArray(),
            entity.History.OrderBy(item => item.AfterVersion).ThenBy(item => item.Id).Select(Map).ToArray(),
            Array.Empty<TriageResponseEvidenceCandidate>(),
            entity.Case.Principal.Code,
            entity.Case.Principal.Organization.NotesOnEveryCase)
        {
            ClaimantName = claimantName,
            Documents = documents,
            Correspondence = correspondence,
            SentOutcomeReplyVersion = sentOutcomeReplyVersion,
            CustodyState = EfCaseQueryStore.ParseCustodyState(entity.Case.CustodyState),
            CustodyFolderRemoteId = entity.Case.CustodyRootRemoteId
        };
    }

    public async Task<IReadOnlyList<TriageSentEvidenceReference>> ListSentEvidenceReferencesAsync(
        Guid caseId,
        int maximumResults,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A Triage identity is required.", nameof(caseId));
        }
        if (maximumResults is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maximumResults),
                "Between one and 100 Sent-evidence references can be requested.");
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.SentEmailEvidence
            .AsNoTracking()
            .Where(item => item.TriageCaseId == caseId)
            .OrderByDescending(item => item.SentAtUtc)
            .ThenBy(item => item.Id)
            .Take(maximumResults)
            .Select(item => new TriageSentEvidenceReference(item.Id, item.MessageIdentity))
            .ToArrayAsync(cancellationToken);
    }

    private async Task<TriageOperationReplay?> ProbeFindingReplayAsync(
        RecordTriageFindingRequest request,
        bool superseding,
        CancellationToken cancellationToken)
    {
        ValidateFindingMutation(request, superseding);
        var eventType = FindingEventType(superseding);
        return await ProbeReplayAsync(
            request.CaseId,
            request.OperationKey,
            eventType,
            FindingRequestHash(request, eventType),
            cancellationToken);
    }

    private async Task<TriageRecord> RecordFindingAsync(
        RecordTriageFindingRequest request,
        bool superseding,
        CancellationToken cancellationToken)
    {
        ValidateFindingMutation(request, superseding);
        var eventType = FindingEventType(superseding);
        var requestHash = FindingRequestHash(request, eventType);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var replay = await FindReplayAsync(context, request.OperationKey.Trim(), cancellationToken);
        if (replay is not null)
        {
            EnsureReplay(replay, eventType, requestHash, request.CaseId);
            return await MapReplayAsync(context, replay, cancellationToken);
        }

        var triage = await LoadForMutationAsync(
            context,
            request.CaseId,
            request.ExpectedVersion,
            cancellationToken);
        await RequireEditScopeAsync(context, triage, request.ExpectedVersion, request.Actor,
            request.EditLeaseToken, cancellationToken);
        if (superseding)
        {
            var priorExists = await context.TriageFindings.AnyAsync(
                item => item.Id == request.SupersedesFindingId && item.TriageCaseId == triage.CaseId,
                cancellationToken);
            var alreadySuperseded = await context.TriageFindings.AnyAsync(
                item => item.SupersedesFindingId == request.SupersedesFindingId,
                cancellationToken);
            if (!priorExists || alreadySuperseded)
            {
                throw new InvalidOperationException("The prior finding does not exist or has already been superseded.");
            }
        }
        if (superseding)
        {
            var responseLinks = await context.TriageResponseEvidenceLinks
                .Where(item => item.TriageCaseId == triage.CaseId)
                .ToListAsync(cancellationToken);
            context.TriageResponseEvidenceLinks.RemoveRange(responseLinks);
        }

        var recordedAtUtc = UtcNow();
        context.TriageFindings.Add(new()
        {
            Id = Guid.NewGuid(),
            TriageCaseId = triage.CaseId,
            Triage = triage,
            Roadworthiness = request.Roadworthiness is null ? null : ToCode(request.Roadworthiness.Value),
            Assessment = request.Assessment is null ? null : ToCode(request.Assessment.Value),
            SupersedesFindingId = request.SupersedesFindingId,
            Actor = request.Actor.SubjectId,
            OperationKey = request.OperationKey.Trim(),
            Reason = request.Reason.Trim(),
            RecordedAtUtc = recordedAtUtc
        });
        // A linked Triage's first finding fills the Case's empty findings as
        // system work beside the editor's session; a superseding one changes
        // nothing on the Case (TriageFindingFill).
        if (!superseding && triage.LinkedInstructionCaseId is { } linkedCaseId)
        {
            var linkedWorkflow = await context.CaseWorkflows.SingleAsync(
                item => item.CaseId == linkedCaseId, cancellationToken);
            await TriageFindingFillWriter.ApplyAsync(
                context,
                linkedWorkflow,
                request.Roadworthiness,
                request.Assessment,
                request.OperationKey.Trim(),
                recordedAtUtc,
                cancellationToken);
        }
        triage.State = ToCode(TriageState.FindingRecorded);
        AppendHistory(context, triage, eventType, request.Actor, request.OperationKey.Trim(), request.Reason.Trim(), requestHash);
        EfEditScopeStore.Complete(context, EditScopeKind.Triage, triage.CaseId, triage.Version);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(triage);
    }

    private async Task<TriageRecord> MutateStateNeutralAsync(
        TriageMutationRequest request,
        string eventType,
        Action<TriageEntity> mutation,
        CancellationToken cancellationToken)
    {
        ValidateMutation(request.CaseId, request.ExpectedVersion, request.Actor, request.OperationKey, request.Reason);
        return await MutateAsync(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason,
            request.EditLeaseToken,
            eventType,
            Hash($"{eventType}|{request.CaseId:N}|{request.ExpectedVersion}|{request.Actor.Kind}|{request.Actor.SubjectId}|{request.Reason.Trim()}"),
            mutation,
            cancellationToken);
    }

    private async Task<TriageRecord> MutateAsync(
        Guid triageId,
        long expectedVersion,
        ActionActor actor,
        string operationKey,
        string reason,
        string editLeaseToken,
        string eventType,
        string requestHash,
        Action<TriageEntity> mutation,
        CancellationToken cancellationToken)
    {
        ValidateMutation(triageId, expectedVersion, actor, operationKey, reason);
        operationKey = operationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        var replay = await FindReplayAsync(context, operationKey, cancellationToken);
        if (replay is not null)
        {
            EnsureReplay(replay, eventType, requestHash, triageId);
            return await MapReplayAsync(context, replay, cancellationToken);
        }

        var triage = await LoadForMutationAsync(
            context,
            triageId,
            expectedVersion,
            cancellationToken);
        await RequireEditScopeAsync(context, triage, expectedVersion, actor, editLeaseToken, cancellationToken);
        if (eventType == "triage_unassigned" && triage.AssigneeId is null)
        {
            throw new InvalidOperationException("The Triage record is not assigned.");
        }
        mutation(triage);
        AppendHistory(context, triage, eventType, actor, operationKey, reason.Trim(), requestHash);
        EfEditScopeStore.Complete(context, EditScopeKind.Triage, triage.CaseId, triage.Version);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Map(triage);
    }

    private async Task ChangeCaseLinkAsync(
        TriageCaseLinkRequest request,
        bool linking,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMutation(
            request.CaseId,
            request.ExpectedTriageVersion,
            request.Actor,
            request.OperationKey,
            request.Reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CaseEditLeaseToken);
        if (request.InstructionCaseId == Guid.Empty || request.ExpectedCaseVersion < 0)
        {
            throw new ArgumentException(
                "A valid case and expected case workflow version are required.",
                nameof(request));
        }

        var eventType = linking ? "triage_case_linked" : "triage_case_unlinked";
        var actorRolesJson = JsonSerializer.Serialize(request.Actor.Roles.OrderBy(role => role));
        var requestHash = Hash(
            $"{eventType}|{request.CaseId:N}|{request.ExpectedTriageVersion}|{request.InstructionCaseId:N}|{request.ExpectedCaseVersion}|{request.Actor.Kind}|{request.Actor.SubjectId}|{actorRolesJson}|{request.Reason.Trim()}");
        var operationKey = request.OperationKey.Trim();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(
            context, request.InstructionCaseId, cancellationToken);

        var replay = await FindReplayAsync(context, operationKey, cancellationToken);
        if (replay is not null)
        {
            EnsureReplay(replay, eventType, requestHash, request.CaseId);
            return;
        }

        if (await context.CaseWorkflowEvents.AsNoTracking().AnyAsync(
                item => item.OperationKey == operationKey,
                cancellationToken)
            || await context.CaseHistory.AsNoTracking().AnyAsync(
                item => item.OperationKey == operationKey,
                cancellationToken))
        {
            throw new TriageOperationConflictException(request.CaseId, operationKey);
        }

        var triage = await LoadForMutationAsync(
            context,
            request.CaseId,
            request.ExpectedTriageVersion,
            cancellationToken);
        await RequireEditScopeAsync(context, triage, request.ExpectedTriageVersion, request.Actor,
            request.EditLeaseToken, cancellationToken);
        var workflow = await context.CaseWorkflows.SingleOrDefaultAsync(
            item => item.CaseId == request.InstructionCaseId,
            cancellationToken)
            ?? throw new InvalidOperationException("The case workflow does not exist.");
        var now = UtcNow();
        CaseMutationGuard.Require(
            workflow,
            request.Actor,
            request.ExpectedCaseVersion,
            request.CaseEditLeaseToken,
            now);

        if (linking)
        {
            if (triage.LinkedInstructionCaseId is not null)
            {
                throw new InvalidOperationException("The Triage record is already linked to a case.");
            }

            triage.LinkedInstructionCaseId = workflow.CaseId;
        }
        else
        {
            if (triage.LinkedInstructionCaseId != workflow.CaseId)
            {
                throw new InvalidOperationException(
                    "The Triage record is not linked to the specified case.");
            }

            triage.LinkedInstructionCaseId = null;
        }

        var beforeCaseVersion = workflow.Version;
        CaseMutationGuard.Complete(workflow);
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = eventType,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = request.Actor.Kind.ToString(),
            ViaConnector = request.Actor.ViaConnector,
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = actorRolesJson,
            Reason = request.Reason.Trim(),
            OccurredAtUtc = now,
            BeforeVersion = beforeCaseVersion,
            AfterVersion = workflow.Version
        });
        AppendHistory(
            context,
            triage,
            eventType,
            request.Actor,
            operationKey,
            request.Reason.Trim(),
            requestHash);
        if (linking)
        {
            await FillFromCurrentFindingAsync(
                context, workflow, triage.CaseId, operationKey, now, cancellationToken);
            await CombineWithInstructionCaseAsync(
                context, triage, workflow.CaseId, request.Actor, requestHash, cancellationToken);
        }
        EfEditScopeStore.Complete(context, EditScopeKind.Triage, triage.CaseId, triage.Version);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<TriageEntity> LoadForMutationAsync(
        PegasusDbContext context,
        Guid id,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        var triage = await context.Triage
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == id, cancellationToken)
            ?? throw new KeyNotFoundException($"Triage '{id}' does not exist.");
        EnsureVersion(triage, expectedVersion);
        return triage;
    }

    private async Task RequireEditScopeAsync(
        PegasusDbContext context,
        TriageEntity triage,
        long expectedVersion,
        ActionActor actor,
        string? editLeaseToken,
        CancellationToken cancellationToken) =>
        await EfEditScopeStore.RequireAsync(
            context,
            EditScopeKind.Triage,
            triage.CaseId,
            triage.Version,
            expectedVersion,
            actor,
            editLeaseToken,
            UtcNow(),
            cancellationToken);

    private async Task<TriageOperationReplay?> ProbeReplayAsync(
        Guid triageId,
        string operationKey,
        string eventType,
        string requestHash,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var replay = await FindReplayAsync(context, operationKey.Trim(), cancellationToken);
        if (replay is null)
        {
            return null;
        }

        EnsureReplay(replay, eventType, requestHash, triageId);
        return new(await MapReplayAsync(context, replay, cancellationToken));
    }

    private static string FindingEventType(bool superseding) =>
        superseding ? "triage_finding_superseded" : "triage_finding_recorded";

    private static string FindingRequestHash(
        RecordTriageFindingRequest request,
        string eventType) =>
        Hash($"{eventType}|{request.CaseId:N}|{request.ExpectedVersion}|{request.Roadworthiness}|{request.Assessment}|{request.SupersedesFindingId:N}|{request.Actor.Kind}|{request.Actor.SubjectId}|{request.Reason.Trim()}");

    private const string StateEventPrefix = "triage_state_";

    private static string StateEventType(TriageState targetState) =>
        StateEventPrefix + ToCode(targetState);

    private static string StateRequestHash(
        TriageMutationRequest request,
        TriageState targetState) =>
        Hash($"state|{request.CaseId:N}|{request.ExpectedVersion}|{ToCode(targetState)}|{request.Actor.Kind}|{request.Actor.SubjectId}|{request.Reason.Trim()}");

    private static Task<TriageHistoryEntity?> FindReplayAsync(
        PegasusDbContext context,
        string operationKey,
        CancellationToken cancellationToken) => context.TriageHistory.AsNoTracking().SingleOrDefaultAsync(
            item => item.OperationKey == operationKey,
            cancellationToken);

    private static void EnsureReplay(
        TriageHistoryEntity replay,
        string eventType,
        string requestHash,
        Guid? requestedCaseId = null)
    {
        if (replay.EventType != eventType
            || replay.RequestHash != requestHash
            || (requestedCaseId is not null && replay.TriageCaseId != requestedCaseId))
        {
            throw new TriageOperationConflictException(replay.TriageCaseId, replay.OperationKey);
        }
    }

    private static async Task<TriageRecord> MapReplayAsync(
        PegasusDbContext context,
        TriageHistoryEntity replay,
        CancellationToken cancellationToken)
    {
        var entity = await context.Triage.AsNoTracking()
            .Include(item => item.Case)
            .SingleAsync(item => item.CaseId == replay.TriageCaseId, cancellationToken);
        return Map(entity) with
        {
            State = ParseState(replay.AfterState),
            AssigneeId = replay.AfterAssigneeId,
            LinkedInstructionCaseId = replay.AfterLinkedInstructionCaseId,
            Version = replay.AfterVersion
        };
    }

    private void AppendHistory(
        PegasusDbContext context,
        TriageEntity triage,
        string eventType,
        ActionActor actor,
        string operationKey,
        string reason,
        string requestHash,
        long? beforeVersion = null)
    {
        var before = beforeVersion ?? triage.Version;
        if (beforeVersion is null)
        {
            triage.Version++;
        }
        context.TriageHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            TriageCaseId = triage.CaseId,
            Triage = triage,
            EventType = eventType,
            Actor = actor.SubjectId,
            ActorKind = actor.Kind.ToString(),
            ViaConnector = actor.ViaConnector,
            Reason = reason,
            OperationKey = operationKey,
            RequestHash = requestHash,
            OccurredAtUtc = UtcNow(),
            BeforeVersion = before,
            AfterVersion = triage.Version,
            AfterState = triage.State,
            AfterAssigneeId = triage.AssigneeId,
            AfterLinkedInstructionCaseId = triage.LinkedInstructionCaseId
        });
    }


    private static void EnsureVersion(TriageEntity triage, long expectedVersion)
    {
        if (triage.Version != expectedVersion)
        {
            throw new TriageVersionConflictException(triage.CaseId, expectedVersion, triage.Version);
        }
    }

    private static void ValidateCreate(CreateTriageFromIntakeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        TriageLifecycleRules.ValidateCreate(request);
        ArgumentNullException.ThrowIfNull(request.Origin);
        ArgumentNullException.ThrowIfNull(request.Origin.SourceIdentity);
        ValidateIdentityAndOperation(request.Origin.ReceiptId, request.Actor, request.OperationKey);
        if (request.Origin.EvaluationRevisionId == Guid.Empty)
        {
            throw new ArgumentException("A creating evaluation revision is required.", nameof(request));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Origin.SourceIdentity.ExternalReceiptToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.NormalizedVehicleRegistration);
        ValidateSha256(request.Origin.SourceHash, nameof(request));
        if (request.Origin.SourceIdentity.ExternalReceiptToken.Trim().Length > 200
            || request.NormalizedVehicleRegistration.Trim().Length > 20)
        {
            throw new ArgumentException("Triage origin or vehicle registration exceeds its storage limit.", nameof(request));
        }
    }

    private static void ValidateFindingMutation(
        RecordTriageFindingRequest request,
        bool superseding)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMutation(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason);
        if (request.Roadworthiness is null && request.Assessment is null)
        {
            throw new ArgumentException(
                "A Triage finding must record Roadworthiness, Assessment, or both.",
                nameof(request));
        }

        if ((request.Roadworthiness is { } roadworthiness && !Enum.IsDefined(roadworthiness))
            || (request.Assessment is { } assessment && !Enum.IsDefined(assessment)))
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }

        if (superseding != (request.SupersedesFindingId is not null))
        {
            throw new ArgumentException(
                "Finding supersession must identify exactly one prior finding.",
                nameof(request));
        }
    }

    private static void ValidateState(TriageState targetState)
    {
        if (!Enum.IsDefined(targetState))
        {
            throw new ArgumentOutOfRangeException(nameof(targetState));
        }
    }

    private static void ValidateResponseEvidenceMutation(
        TriageResponseEvidenceLinkRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMutation(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason);
        if (request.PollOutcomeId == Guid.Empty || request.SentEvidenceId == Guid.Empty)
        {
            throw new ArgumentException(
                "A valid poll outcome and Sent-evidence identity are required.",
                nameof(request));
        }
    }

    private static void ValidateResponseEvidenceMutation(
        TriageResponseEvidenceUnlinkRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateMutation(
            request.CaseId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey,
            request.Reason);
        if (request.SentEvidenceId == Guid.Empty)
        {
            throw new ArgumentException(
                "A valid Sent-evidence identity is required.",
                nameof(request));
        }
    }

    private static string LinkResponseRequestHash(
        TriageResponseEvidenceLinkRequest request) =>
        Hash(
            $"link_response|{request.CaseId:N}|{request.ExpectedVersion}|{request.PollOutcomeId:N}|{request.SentEvidenceId:N}|{request.Actor.Kind}|{request.Actor.SubjectId}|{request.Reason.Trim()}");

    private static string UnlinkResponseRequestHash(
        TriageResponseEvidenceUnlinkRequest request) =>
        Hash(
            $"unlink_response|{request.CaseId:N}|{request.ExpectedVersion}|{request.SentEvidenceId:N}|{request.Actor.Kind}|{request.Actor.SubjectId}|{request.Reason.Trim()}");

    private static string[] DeserializeInReplyToIdentities(
        ApprovedSentPollOutcomeEntity outcome)
    {
        try
        {
            var identities = JsonSerializer.Deserialize<string[]>(
                outcome.InReplyToIdentitiesJson!);
            if (identities is null
                || identities.Length is < 1 or > 100
                || identities.Any(identity =>
                    string.IsNullOrWhiteSpace(identity)
                    || identity.Length > 500
                    || identity.Any(char.IsControl)))
            {
                throw new InvalidDataException(
                    "The selected poll outcome has invalid exact reply-chain identities.");
            }

            return identities;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The selected poll outcome has invalid exact reply-chain identities.",
                exception);
        }
    }

    private static void EnsureSelectableResponseOutcome(
        ApprovedSentPollOutcomeEntity outcome,
        SentEmailEvidenceEntity sentEvidence)
    {
        if (outcome.RelatedEvidenceId is not null
            || outcome.ObservationKind != nameof(ApprovedSentItemObservationKind.Discovered)
            || outcome.OutcomeKind is not (
                nameof(SentEvidencePollOutcomeKind.Unmatched)
                or nameof(SentEvidencePollOutcomeKind.Ambiguous))
            || string.IsNullOrWhiteSpace(outcome.MailboxId)
            || string.IsNullOrWhiteSpace(outcome.MailboxAddress)
            || string.IsNullOrWhiteSpace(outcome.SentFolderIdentity)
            || string.IsNullOrWhiteSpace(outcome.ImmutableItemIdentity)
            || string.IsNullOrWhiteSpace(outcome.InternetMessageIdentity)
            || string.IsNullOrWhiteSpace(outcome.ConversationIdentity)
            || string.IsNullOrWhiteSpace(outcome.ReplyChainIdentity)
            || string.IsNullOrWhiteSpace(outcome.InReplyToIdentitiesJson)
            || string.IsNullOrWhiteSpace(outcome.SourceOccurrenceIdentity)
            || string.IsNullOrWhiteSpace(outcome.SourceSha256)
            || string.IsNullOrWhiteSpace(outcome.MimeSha256)
            || outcome.SentAtUtc is null)
        {
            throw new InvalidOperationException(
                "The selected poll outcome is not an unlinked exact-reply candidate.");
        }

        if (outcome.SentAtUtc < sentEvidence.SentAtUtc)
        {
            throw new InvalidOperationException(
                "The selected poll outcome predates the selected Sent evidence.");
        }
    }

    private static void EnsureRetainedResponseOutcome(
        ApprovedSentPollOutcomeEntity outcome,
        EmailResponseEvidenceEntity retainedResponse,
        SentEmailEvidenceEntity sentEvidence,
        IReadOnlyList<string> inReplyToIdentities)
    {
        string[] retainedInReplyToIdentities;
        try
        {
            retainedInReplyToIdentities =
                JsonSerializer.Deserialize<string[]>(retainedResponse.InReplyToIdentitiesJson)
                ?? throw new InvalidDataException(
                    "The retained response evidence has no exact reply-chain identities.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The retained response evidence has invalid exact reply-chain identities.",
                exception);
        }

        if (outcome.Id != retainedResponse.PollOutcomeId
            || retainedResponse.Id != outcome.Id
            || retainedResponse.SentEvidenceId != sentEvidence.Id
            || outcome.RelatedEvidenceId != sentEvidence.Id
            || outcome.ObservationKind != nameof(ApprovedSentItemObservationKind.Discovered)
            || outcome.OutcomeKind != nameof(SentEvidencePollOutcomeKind.TriageResponseRecorded)
            || !string.Equals(
                outcome.MailboxId,
                retainedResponse.MailboxId,
                StringComparison.Ordinal)
            || !string.Equals(
                outcome.MailboxAddress,
                retainedResponse.MailboxAddress,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                outcome.SentFolderIdentity,
                retainedResponse.SentFolderIdentity,
                StringComparison.Ordinal)
            || !string.Equals(
                outcome.ImmutableItemIdentity,
                retainedResponse.ImmutableItemIdentity,
                StringComparison.Ordinal)
            || !string.Equals(
                outcome.InternetMessageIdentity,
                retainedResponse.MessageIdentity,
                StringComparison.Ordinal)
            || !string.Equals(
                outcome.ConversationIdentity,
                retainedResponse.ConversationIdentity,
                StringComparison.Ordinal)
            || !string.Equals(
                outcome.ReplyChainIdentity,
                retainedResponse.ReplyChainIdentity,
                StringComparison.Ordinal)
            || !inReplyToIdentities.SequenceEqual(
                retainedInReplyToIdentities,
                StringComparer.Ordinal)
            || !string.Equals(
                outcome.SourceOccurrenceIdentity,
                retainedResponse.SourceOccurrenceIdentity,
                StringComparison.Ordinal)
            || !string.Equals(
                outcome.SourceSha256,
                retainedResponse.SourceSha256,
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                outcome.MimeSha256,
                retainedResponse.MimeSha256,
                StringComparison.OrdinalIgnoreCase)
            || outcome.SentAtUtc != retainedResponse.SentAtUtc
            || outcome.RecordedAtUtc != retainedResponse.DiscoveredAtUtc)
        {
            throw new InvalidOperationException(
                "The selected poll outcome does not identify the retained exact response evidence.");
        }
    }

    private static void ValidateMutation(
        Guid triageId,
        long expectedVersion,
        ActionActor actor,
        string operationKey,
        string reason)
    {
        ValidateIdentityAndOperation(triageId, actor, operationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (expectedVersion < 0 || reason.Trim().Length > 500)
        {
            throw new ArgumentException("A valid expected version and bounded reason are required.");
        }
    }


    private static void ValidateIdentityAndOperation(Guid id, ActionActor actor, string operationKey)
    {
        ValidateIdentity(id, actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        if (operationKey.Trim().Length > 100)
        {
            throw new ArgumentException("The operation key cannot exceed 100 characters.", nameof(operationKey));
        }
    }

    private static void ValidateIdentity(Guid id, ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (id == Guid.Empty || actor.SubjectId.Length > 200)
        {
            throw new ArgumentException("A valid identity and bounded actor are required.");
        }
    }


    private static void ValidateSha256(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length != 64 || value.Any(item => !char.IsAsciiHexDigit(item)))
        {
            throw new ArgumentException("A SHA-256 value must contain 64 hexadecimal characters.", parameterName);
        }
    }

    private DateTimeOffset UtcNow() => timeProvider?.GetUtcNow() ?? TimeProvider.System.GetUtcNow();

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// The Triage Case as a record; <paramref name="entity"/> carries its
    /// Case, which owns the reference and the Principal.
    /// </summary>
    private static TriageRecord Map(TriageEntity entity) => new(
        entity.CaseId,
        MapOrigin(entity),
        entity.NormalizedVehicleRegistration,
        ParseState(entity.State),
        entity.AssigneeId,
        entity.LinkedInstructionCaseId,
        entity.Version,
        entity.Case.Reference,
        entity.Case.PrincipalId);

    private static TriageOrigin? MapOrigin(TriageEntity entity) =>
        entity.OriginReceiptId is { } receiptId
            ? new(
                receiptId,
                new(
                    EfIntakeReceiptStore.ParseSourceChannel(entity.SourceChannel
                        ?? throw new InvalidDataException("A Triage origin has no source channel.")),
                    entity.ExternalReceiptToken
                        ?? throw new InvalidDataException("A Triage origin has no source receipt token.")),
                entity.SourceHash ?? throw new InvalidDataException("A Triage origin has no source hash."),
                entity.EvaluationRevisionId
                    ?? throw new InvalidDataException("A Triage origin has no evaluation revision."))
            : null;

    private static TriageFinding Map(TriageFindingEntity entity) => new(
        entity.Id,
        entity.TriageCaseId,
        entity.Roadworthiness is null ? null : ParseRoadworthiness(entity.Roadworthiness),
        entity.Assessment is null ? null : ParseAssessment(entity.Assessment),
        entity.SupersedesFindingId,
        entity.Actor,
        entity.OperationKey,
        entity.Reason,
        entity.RecordedAtUtc);

    private static TriageResponseEvidenceLink Map(TriageResponseEvidenceLinkEntity entity) => new(
        entity.TriageCaseId,
        entity.SentEvidenceId,
        entity.Actor,
        entity.OperationKey,
        entity.Reason,
        entity.LinkedAtUtc);

    private static TriageHistoryEntry Map(TriageHistoryEntity entity) => new(
        entity.Id,
        entity.TriageCaseId,
        entity.EventType,
        entity.Actor,
        entity.ActorKind,
        entity.Reason,
        entity.OperationKey,
        entity.OccurredAtUtc,
        entity.BeforeVersion,
        entity.AfterVersion,
        ParseState(entity.AfterState),
        entity.AfterAssigneeId,
        entity.AfterLinkedInstructionCaseId)
    {
        ViaConnector = entity.ViaConnector
    };

    internal static string ToCode(TriageState value) => value switch
    {
        TriageState.Open => "open",
        TriageState.AwaitingInformation => "awaiting_information",
        TriageState.FindingRecorded => "finding_recorded",
        TriageState.Completed => "completed",
        TriageState.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    internal static TriageState ParseState(string value) => value switch
    {
        "open" => TriageState.Open,
        "awaiting_information" => TriageState.AwaitingInformation,
        "finding_recorded" => TriageState.FindingRecorded,
        "completed" => TriageState.Completed,
        "cancelled" => TriageState.Cancelled,
        _ => throw new InvalidDataException($"Unknown persisted Triage state '{value}'.")
    };

    private static string ToCode(RoadworthinessFinding value) => value switch
    {
        RoadworthinessFinding.Roadworthy => "roadworthy",
        RoadworthinessFinding.Unroadworthy => "unroadworthy",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    internal static RoadworthinessFinding ParseRoadworthiness(string value) => value switch
    {
        "roadworthy" => RoadworthinessFinding.Roadworthy,
        "unroadworthy" => RoadworthinessFinding.Unroadworthy,
        _ => throw new InvalidDataException($"Unknown persisted Roadworthiness finding '{value}'.")
    };

    private static string ToCode(AssessmentFinding value) => value switch
    {
        AssessmentFinding.Repairable => "repairable",
        AssessmentFinding.TotalLoss => "total_loss",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    internal static AssessmentFinding ParseAssessment(string value) => value switch
    {
        "repairable" => AssessmentFinding.Repairable,
        "total_loss" => AssessmentFinding.TotalLoss,
        _ => throw new InvalidDataException($"Unknown persisted Assessment finding '{value}'.")
    };
}
