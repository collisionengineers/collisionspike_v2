using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Not ready Cases a Workflow configuration save left with nothing
/// missing, moved into Review by the Worker.
/// </summary>
public sealed partial class EfCaseWorkflowStore : IRelaxedRequirementStore
{
    private static readonly ActionActor RelaxedRequirementActor = ActionActor.SystemWorker("workflow-configuration");

    /// <summary>The history line's words are its event's own label, printed once.</summary>
    private const string RelaxedRequirementReason = "Workflow configuration updated";

    /// <summary>The pages of candidates one run reads.</summary>
    private const int RelaxedRequirementPagesPerRun = 4;

    /// <summary>Where the last run over the customised Principals' Cases stopped.</summary>
    private static readonly CaseReviewGate.Cursor RelaxedCursor = new();

    async Task<int> IRelaxedRequirementStore.MoveOnAsync(int limit, CancellationToken cancellationToken)
    {
        // The standard's Cases, from the beginning every run, as before.
        var (moved, _) = await CaseReviewGate.ReadOnAsync(
            (after, until, token) => ReadRelaxedAsync(customised: false, after, until, limit, token),
            MoveOnRelaxedOnceAsync,
            start: null,
            RelaxedRequirementPagesPerRun,
            limit,
            cancellationToken);
        // A Principal's own requirements leave Cases that fail under the lock
        // (an item it still needs, an In hire not yet told): those are read
        // on from where the last run stopped, so none waits behind them.
        var (customisedMoved, stopped) = await CaseReviewGate.ReadOnAsync(
            (after, until, token) => ReadRelaxedAsync(customised: true, after, until, limit, token),
            MoveOnRelaxedOnceAsync,
            RelaxedCursor.Value,
            RelaxedRequirementPagesPerRun,
            limit,
            cancellationToken);
        RelaxedCursor.Value = stopped;
        return moved + customisedMoved;
    }

    private async Task<IReadOnlyList<Guid>> ReadRelaxedAsync(
        bool customised, Guid? after, Guid? until, int limit, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await RelaxedRequirementCandidatesAsync(
            context, timeProvider.GetUtcNow(), customised, after, until, limit, cancellationToken);
    }

    /// <summary>
    /// The Not ready Cases with no Engineer whose last readiness check failed
    /// and whose stored facts now meet the configured requirements and the
    /// vehicle gate. A Case that met its requirements and was then returned to
    /// Not ready by staff is not one: its last check passed. A Garage
    /// authorisation and invoice Audit whose instruction and images are
    /// complete is the garage reconciliation's; any other also needs its
    /// External estimate. A Case somebody is editing
    /// is left for the next run, so the session's version does not move under it.
    /// </summary>
    private static async Task<IReadOnlyList<Guid>> RelaxedRequirementCandidatesAsync(
        PegasusDbContext context,
        DateTimeOffset nowUtc,
        bool customised,
        Guid? after,
        Guid? until,
        int limit,
        CancellationToken cancellationToken)
    {
        var configuration = await EfWorkflowConfigurationStore.ReadAsync(context, cancellationToken);
        var (instructions, images) = (configuration.RequireInstructions, configuration.RequireImages);
        // A Principal with requirements of its own is filtered by its own
        // switches; the move itself is judged under the Case lock by the same
        // configuration every other reader uses.
        var switches = CaseReviewGate.Switches(await CaseReviewGate.ReadCustomisedAsync(context, configuration, cancellationToken));
        if (customised && switches.Customised.Count == 0)
        {
            return [];
        }

        var afterId = after ?? Guid.Empty;
        var untilId = until ?? Guid.Empty;
        var notReady = nameof(CaseLifecycleState.NotReady);
        var audit = CaseTypeCodes.ToCode(CaseType.Audit);
        var estimates = CaseGarage.Confirmed(context, DocumentSemanticRole.ExternalEstimate);
        var workflows = context.CaseWorkflows.AsNoTracking();
        workflows = customised
            ? CaseReviewGate.MayMeetOwnRequirements(context, workflows, switches)
            : workflows.Where(workflow => !switches.Customised.Contains(workflow.Case.PrincipalId)
                && (workflow.Case.InstructionComplete || !instructions)
                && (workflow.Case.ImagesComplete || !images));
        return await workflows
            .Where(workflow => workflow.State == notReady
                && workflow.ArchivedAtUtc == null
                && workflow.AssignedEngineerId == null
                && (after == null || workflow.CaseId.CompareTo(afterId) > 0)
                && (until == null || workflow.CaseId.CompareTo(untilId) <= 0)
                && (workflow.EditLeaseExpiresAtUtc == null || workflow.EditLeaseExpiresAtUtc <= nowUtc)
                && (workflow.Case.Type != audit
                    || workflow.Case.AuditWorkflow != PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode
                    || (!(workflow.Case.InstructionComplete && workflow.Case.ImagesComplete)
                        && estimates.Any(estimate => estimate.CaseId == workflow.CaseId)))
                && context.Set<CaseDataSnapshotEntity>().Any(snapshot =>
                    snapshot.WorkId == workflow.CaseId && !snapshot.CompletenessPolicySatisfied)
                && context.CaseDataFields.Any(field =>
                    field.WorkId == workflow.CaseId
                    && field.FieldName == CaseDataFieldNames.VehicleRegistration
                    && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact))
                && context.CaseDataFields.Any(field =>
                    field.WorkId == workflow.CaseId
                    && field.FieldName == CaseDataFieldNames.VehicleMileage
                    && (field.ValueKind == CaseDataCodes.Confirmed || field.ValueKind == CaseDataCodes.Fact))
                && !context.CaseDataFields.Any(field =>
                    field.WorkId == workflow.CaseId
                    && (field.FieldName == CaseDataFieldNames.VehicleRegistration
                        || field.FieldName == CaseDataFieldNames.VehicleMileage)
                    && field.ValueKind == CaseDataCodes.Confirmed
                    && field.Value == CaseDataFieldValues.ClearedValue))
            .OrderBy(workflow => workflow.CaseId)
            .Select(workflow => workflow.CaseId)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// One Case, under its workflow lock and in its own transaction, from the
    /// facts as they stand now. The readiness owner decides.
    /// </summary>
    private async Task<bool> MoveOnRelaxedOnceAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        var workflow = await WorkflowQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (workflow is null
            || workflow.State != nameof(CaseLifecycleState.NotReady)
            || workflow.ArchivedAtUtc is not null
            || workflow.AssignedEngineerId is not null
            || workflow.EditLeaseExpiresAtUtc > now
            || (CaseGarage.Applies(workflow.Case)
                && workflow.Case.InstructionComplete
                && workflow.Case.ImagesComplete)
            || await context.Set<CaseDataSnapshotEntity>().AnyAsync(
                snapshot => snapshot.WorkId == caseId && snapshot.CompletenessPolicySatisfied, cancellationToken))
        {
            return false;
        }

        var beforeJson = JsonSerializer.Serialize(HistoryValue(workflow));
        if (!await MoveOnFromNotReadyAsync(context, workflow, now, cancellationToken))
        {
            return false;
        }

        var beforeVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        AddEvent(
            context,
            workflow,
            RelaxedRequirementActor,
            $"relaxed-requirement:{beforeVersion}",
            RelaxedRequirementReason,
            Hash($"{IRelaxedRequirementStore.MovedEventType}|{caseId:D}|{beforeVersion}"),
            IRelaxedRequirementStore.MovedEventType,
            beforeVersion,
            workflow.Version,
            now,
            beforeJson,
            JsonSerializer.Serialize(HistoryValue(workflow)));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
