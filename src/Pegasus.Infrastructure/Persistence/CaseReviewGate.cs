using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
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
        var stored = await context.Principals.AsNoTracking()
            .Where(item => item.Id == principalId)
            .Select(item => item.WorkflowJson)
            .SingleOrDefaultAsync(cancellationToken);
        return office.ForPrincipal(PrincipalWorkflow.FromStoredText(stored));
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

    /// <summary>The configuration for a Case of a Principal already loaded.</summary>
    internal static CaseWorkflowConfiguration For(CaseWorkflowConfiguration office, PrincipalEntity principal)
    {
        ArgumentNullException.ThrowIfNull(office);
        ArgumentNullException.ThrowIfNull(principal);
        return office.ForPrincipal(PrincipalWorkflow.FromStoredText(principal.WorkflowJson));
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
            [.. customised.Where(pair => !pair.Value.RequireImages).Select(pair => pair.Key)]);
    }

    internal sealed record PrincipalSwitches(
        List<Guid> Customised,
        List<Guid> InstructionsLoose,
        List<Guid> ImagesNotRequired);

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
    /// Principal's own requirements keeps the admission it was given, so a
    /// requirement tightened afterwards, or an unrelated save, never demotes
    /// it. The standard keeps today's behaviour.
    /// </summary>
    internal static bool KeepsAdmission(CaseWorkflowConfiguration configuration, string state) =>
        configuration.Principal is not null && state == nameof(CaseLifecycleState.Review);
}
