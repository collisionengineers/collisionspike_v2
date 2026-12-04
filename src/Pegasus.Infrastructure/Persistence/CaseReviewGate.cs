using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The configuration a Case is judged by on its way into Review, and the
/// facts that judgement reads, for every store that writes or reads the
/// gate: the office's Workflow configuration with the Case's Principal's own
/// requirements laid over it (<see cref="CaseWorkflowConfiguration.ForPrincipal"/>).
/// A Principal with no requirements of its own is judged exactly as before,
/// by the office configuration itself and the stored facts alone.
/// </summary>
internal static class CaseReviewGate
{
    /// <summary>The configuration for a Case of <paramref name="principalId"/>, read in the caller's transaction.</summary>
    internal static async Task<CaseWorkflowConfiguration> ReadAsync(
        PegasusDbContext context, Guid principalId, CancellationToken cancellationToken)
    {
        var office = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
        return office.ForPrincipal(PrincipalWorkflow.FromStoredText(
            await HeldWorkflowJsonAsync(context, principalId, cancellationToken)));
    }

    /// <summary>
    /// A Principal's stored workflow, read with a shared lock the caller's
    /// transaction keeps: within one save, the Review gate and the rules read
    /// the same revision, and a Principal's save lands wholly before or after.
    /// A second read in the same command is the first one's.
    /// </summary>
    internal static async Task<string?> HeldWorkflowJsonAsync(
        PegasusDbContext context, Guid principalId, CancellationToken cancellationToken)
    {
        if (context.HeldWorkflowJson.TryGet(context, principalId, out var held))
        {
            return held;
        }

        var stored = await (context.Database.IsSqlServer()
                ? context.Principals.FromSqlInterpolated(
                    $"SELECT * FROM [Principals] WITH (HOLDLOCK) WHERE [Id] = {principalId}")
                : context.Principals.Where(item => item.Id == principalId))
            .AsNoTracking()
            .Select(item => item.WorkflowJson)
            .SingleOrDefaultAsync(cancellationToken);
        context.HeldWorkflowJson.Remember(context, principalId, stored);
        return stored;
    }

    /// <summary>
    /// <see cref="HeldWorkflowJsonAsync"/> for the Case of <paramref name="workflow"/>,
    /// in one read when its Case is not loaded.
    /// </summary>
    internal static async Task<string?> HeldWorkflowJsonForCaseAsync(
        PegasusDbContext context, CaseWorkflowEntity workflow, CancellationToken cancellationToken)
    {
        if (workflow.Case is { } loaded)
        {
            return await HeldWorkflowJsonAsync(context, loaded.PrincipalId, cancellationToken);
        }

        var caseId = workflow.CaseId;
        var row = await (context.Database.IsSqlServer()
                ? context.Principals.FromSqlInterpolated(
                    $"SELECT * FROM [Principals] WITH (HOLDLOCK) WHERE [Id] = (SELECT [PrincipalId] FROM [Cases] WHERE [Id] = {caseId})")
                : context.Principals.Where(item => context.Cases.Any(owner => owner.Id == caseId && owner.PrincipalId == item.Id)))
            .AsNoTracking()
            .Select(item => new { item.Id, item.WorkflowJson })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        if (context.HeldWorkflowJson.TryGet(context, row.Id, out var held))
        {
            return held;
        }

        context.HeldWorkflowJson.Remember(context, row.Id, row.WorkflowJson);
        return row.WorkflowJson;
    }

    /// <summary>The configuration for a Case, by its id, read in the caller's transaction.</summary>
    internal static async Task<CaseWorkflowConfiguration> ReadForCaseAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken)
    {
        var principalId = await context.Cases.AsNoTracking()
            .Where(item => item.Id == caseId)
            .Select(item => item.PrincipalId)
            .SingleAsync(cancellationToken);
        return await ReadAsync(context, principalId, cancellationToken);
    }

    /// <summary>The configuration for a Case of a Principal already loaded, for a reader.</summary>
    internal static CaseWorkflowConfiguration For(CaseWorkflowConfiguration office, PrincipalEntity principal)
    {
        ArgumentNullException.ThrowIfNull(office);
        ArgumentNullException.ThrowIfNull(principal);
        return office.ForPrincipal(PrincipalWorkflow.FromStoredText(principal.WorkflowJson));
    }

    /// <summary>
    /// The configuration a writer judges a Case of a Principal already loaded
    /// by, and the revision its save's rules then read. A Principal loaded
    /// with no workflow is judged by the standard and its save runs no rule;
    /// one loaded with a workflow is read again under the held lock.
    /// </summary>
    internal static async Task<CaseWorkflowConfiguration> ForSaveAsync(
        PegasusDbContext context,
        CaseWorkflowConfiguration office,
        PrincipalEntity principal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(office);
        ArgumentNullException.ThrowIfNull(principal);
        // A revision this command already holds comes first.
        if (context.HeldWorkflowJson.TryGet(context, principal.Id, out var held))
        {
            return office.ForPrincipal(PrincipalWorkflow.FromStoredText(held));
        }

        if (principal.WorkflowJson is null)
        {
            context.HeldWorkflowJson.RememberIfFirst(context, principal.Id, null);
            return For(office, principal);
        }

        return office.ForPrincipal(PrincipalWorkflow.FromStoredText(
            await HeldWorkflowJsonAsync(context, principal.Id, cancellationToken)));
    }

    /// <summary>
    /// Every Principal with requirements of its own, each with its
    /// configuration. The Principal table is small and few carry a workflow;
    /// the set-based readers filter by Principal with these.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<Guid, CaseWorkflowConfiguration>> ReadCustomisedAsync(
        PegasusDbContext context, CaseWorkflowConfiguration office, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(office);
        var rows = await context.Principals.AsNoTracking()
            .Where(item => item.WorkflowJson != null)
            .Select(item => new { item.Id, item.WorkflowJson })
            .ToListAsync(cancellationToken);
        var customised = new Dictionary<Guid, CaseWorkflowConfiguration>();
        foreach (var row in rows)
        {
            var configuration = office.ForPrincipal(PrincipalWorkflow.FromStoredText(row.WorkflowJson));
            if (configuration.Principal is not null)
            {
                customised[row.Id] = configuration;
            }
        }

        return customised;
    }

    /// <summary>
    /// The customised Principals, and those among them whose instruction gate
    /// is relaxed (switched off or with items waived) or whose images are not
    /// required: what a set-based reader filters by, before each candidate is
    /// judged on its own facts under the Case lock.
    /// </summary>
    internal static PrincipalSwitches Switches(IReadOnlyDictionary<Guid, CaseWorkflowConfiguration> customised)
    {
        ArgumentNullException.ThrowIfNull(customised);
        return new(
            [.. customised.Keys],
            [.. customised.Where(pair => !pair.Value.RequireInstructions || pair.Value.Principal!.WaivedFields.Count > 0)
                .Select(pair => pair.Key)],
            [.. customised.Where(pair => !pair.Value.RequireImages).Select(pair => pair.Key)],
            [.. customised.Where(pair => pair.Value.Principal!.RequireInspectionDate).Select(pair => pair.Key)],
            [.. customised.Where(pair => pair.Value.Principal!.RequireInHireTold).Select(pair => pair.Key)]);
    }

    internal sealed record PrincipalSwitches(
        List<Guid> Customised,
        List<Guid> InstructionsLoose,
        List<Guid> ImagesNotRequired,
        List<Guid> InspectionDateRequired,
        List<Guid> InHireRequired);

    /// <summary>
    /// The Cases of the customised Principals that could meet their
    /// requirements on the switches and the extras alone: what a set-based
    /// reader asks of a candidate before judging it under the Case lock.
    /// </summary>
    internal static IQueryable<CaseWorkflowEntity> MayMeetOwnRequirements(
        PegasusDbContext context, IQueryable<CaseWorkflowEntity> workflows, PrincipalSwitches switches)
    {
        ArgumentNullException.ThrowIfNull(switches);
        var cleared = CaseDataFieldValues.ClearedValue;
        return workflows.Where(workflow => switches.Customised.Contains(workflow.Case.PrincipalId)
            && (workflow.Case.InstructionComplete || switches.InstructionsLoose.Contains(workflow.Case.PrincipalId))
            && (workflow.Case.ImagesComplete || switches.ImagesNotRequired.Contains(workflow.Case.PrincipalId))
            && (!switches.InspectionDateRequired.Contains(workflow.Case.PrincipalId)
                || context.CaseDataFields.Any(field => field.WorkId == workflow.CaseId
                    && field.FieldName == CaseDataFieldNames.InspectionDate
                    && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact)
                    && field.Value != cleared))
            && (!switches.InHireRequired.Contains(workflow.Case.PrincipalId)
                || context.CaseDataFields.Any(field => field.WorkId == workflow.CaseId
                    && field.FieldName == CaseDataFieldNames.InHire
                    && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact)
                    && field.Value != cleared)));
    }

    /// <summary>
    /// Reads candidates a page at a time, a bounded number of pages a run,
    /// moving each it can. From no <paramref name="start"/> it reads from the
    /// beginning, as the standard's readers always have. From a
    /// <paramref name="start"/> (where the last run stopped) it reads on and
    /// then round from the beginning as far as that start, so a candidate
    /// that fails under the lock never keeps those after it waiting: every
    /// candidate is reached within (candidates / (pages × limit)) + 1 runs.
    /// Returns what it moved and where it stopped; null once it read them all.
    /// </summary>
    internal static async Task<(int Moved, Guid? StoppedAfter)> ReadOnAsync(
        Func<Guid?, Guid?, CancellationToken, Task<IReadOnlyList<Guid>>> read,
        Func<Guid, CancellationToken, Task<bool>> move,
        Guid? start,
        int pages,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(move);
        var moved = 0;
        var after = start;
        Guid? until = null;
        for (var page = 0; page < pages; page++)
        {
            var candidates = await read(after, until, cancellationToken);
            foreach (var caseId in candidates)
            {
                if (await StoreConcurrencyRetry.ExecuteAsync(token => move(caseId, token), cancellationToken))
                {
                    moved++;
                }
            }

            if (candidates.Count < limit)
            {
                if (start is null || until is not null)
                {
                    return (moved, null);
                }

                after = null;
                until = start;
                continue;
            }

            after = candidates[^1];
        }

        return (moved, after);
    }

    /// <summary>Where a run that reads on stopped, for the next run in this process.</summary>
    internal sealed class Cursor
    {
        private readonly Lock _gate = new();
        private Guid? _value;

        internal Guid? Value
        {
            get { lock (_gate) { return _value; } }
            set { lock (_gate) { _value = value; } }
        }
    }

    /// <summary>
    /// The stored facts, with the Case's current facts beside them when the
    /// configuration is a Principal's own: the standard never reads them.
    /// </summary>
    internal static CaseCompleteness Facts(CaseDataSnapshotEntity snapshot, CaseWorkflowConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(configuration);
        var stored = new CaseCompleteness(snapshot.Work.Case.InstructionComplete, snapshot.Work.Case.ImagesComplete);
        return configuration.Principal is null ? stored : stored with { Current = CurrentFacts(snapshot) };
    }

    /// <summary>
    /// While the instruction is incomplete, the items the Case's data lacks
    /// that its Principal still asks for, by their field labels: none where
    /// the Principal does not require Instructions, and no item it waived.
    /// </summary>
    internal static IReadOnlyList<string> MissingInstructionItems(CaseDataSnapshotEntity snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var caseEntity = snapshot.Work.Case;
        if (caseEntity.InstructionComplete)
        {
            return [];
        }

        var missing = CaseInstructionCompleteness.Missing(snapshot);
        if (caseEntity.Principal.WorkflowJson is null)
        {
            return missing;
        }

        var workflow = PrincipalWorkflow.FromStoredText(caseEntity.Principal.WorkflowJson);
        if (workflow.SettingFor(PrincipalRequirement.Instructions) == PrincipalRequirementSetting.NotRequired)
        {
            return [];
        }

        var waived = PrincipalReviewRequirements.From(workflow).WaivedFields;
        return
        [
            .. missing.Where(label => !InstructionDraftFields.All.Any(field =>
                string.Equals(field.Label, label, StringComparison.Ordinal) && waived.Contains(field.CaseDataFieldName)))
        ];
    }

    /// <summary>The Case's current facts, as its accepted data holds them.</summary>
    internal static CaseRequirementFacts CurrentFacts(CaseDataSnapshotEntity snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return CaseRequirementFacts.From(
            CaseDataFieldWriter.ReadEditable(snapshot),
            snapshot.Work.Case.Principal.ReferenceScheme == PrincipalReferenceSchemes.Registration);
    }

    /// <summary>
    /// Whether a Case that does not meet its requirements stays where it is
    /// rather than going back to Not ready: one already in Review under a
    /// Principal's own requirements, or admitted under them before the
    /// Principal returned to the standard (its recorded policy says so),
    /// keeps the admission it was given, so a requirement tightened or reset
    /// afterwards, or an unrelated save, never demotes it. A Case only ever
    /// judged by the standard keeps today's behaviour.
    /// </summary>
    internal static bool KeepsAdmission(
        CaseWorkflowConfiguration configuration, string state, string? recordedPolicyKey) =>
        state == nameof(CaseLifecycleState.Review)
        && (configuration.Principal is not null || CaseWorkflowConfiguration.IsPrincipalPolicyKey(recordedPolicyKey));

    /// <summary>
    /// Records the judgement as the work's policy, and says whether a Case
    /// that fails it keeps its admission. A kept admission keeps the policy
    /// it was given, so the evidence of it outlives the next save, a hold
    /// and its release included.
    /// </summary>
    internal static bool Record(
        CaseDataSnapshotEntity snapshot, CaseCompletenessEvaluation evaluation,
        CaseWorkflowConfiguration configuration, string state)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(evaluation);
        // Past Not ready (on hold from Review, say) the evidence of an
        // admission is kept too, so releasing the hold finds it.
        var keeps = !evaluation.SatisfiesPolicy
            && state != nameof(CaseLifecycleState.NotReady)
            && (configuration.Principal is not null
                || CaseWorkflowConfiguration.IsPrincipalPolicyKey(snapshot.CompletenessPolicyKey));
        if (!keeps)
        {
            snapshot.CompletenessPolicyKey = evaluation.PolicyKey;
            snapshot.CompletenessPolicyVersion = evaluation.PolicyVersion;
            snapshot.CompletenessPolicySatisfied = evaluation.SatisfiesPolicy;
        }

        return keeps;
    }
}
