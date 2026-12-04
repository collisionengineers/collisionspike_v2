using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The garage authorisation milestone of a Garage authorisation and invoice
/// Audit: the two staff acts, the automatic hold its initial report's send
/// places, and the reconciliation that moves a Case on when a file has ended
/// its wait.
/// </summary>
public sealed partial class EfCaseWorkflowStore : IGarageAuthorisationStore, IGarageWaitStore
{
    private static readonly ActionActor GarageWaitActor = ActionActor.SystemWorker("garage-wait");

    /// <summary>The pages of candidates one reconciliation run reads.</summary>
    private const int GarageWaitPagesPerRun = 4;

    public Task<CaseWorkflowRecord> AuthoriseGarageAsync(
        AuthoriseGarageRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(request, GarageAuthorisationPolicy.AuthorisedEventType, (context, workflow, now) =>
        {
            // The Case stays With Engineer: its next report is the initial one.
            workflow.GarageAuthorisedAtUtc = now;
            return Task.CompletedTask;
        },
        cancellationToken,
        refuseAsync: async (context, workflow, token) =>
            GarageAuthorisationPolicy.RequireCanAuthorise(
                StateOf(workflow),
                workflow.AssignedEngineerId,
                await CaseGarage.ReadAsync(context, workflow.Case, workflow.GarageAuthorisedAtUtc, token)));

    public Task<CaseWorkflowRecord> UndoGarageAuthorisationAsync(
        UndoGarageAuthorisationRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(request, GarageAuthorisationPolicy.UndoneEventType, async (context, workflow, now) =>
        {
            workflow.GarageAuthorisedAtUtc = null;
            // An initial report was made because the garage was authorised.
            await EfCaseReportGenerationStore.MarkInitialStaleAsync(
                context,
                workflow.CaseId,
                Pegasus.Core.Reports.CaseReportStaleReasons.SourceDocumentsChanged,
                now,
                cancellationToken);
        },
        cancellationToken,
        refuseAsync: async (context, workflow, token) =>
            GarageAuthorisationPolicy.RequireCanUndo(
                StateOf(workflow),
                workflow.ArchivedAtUtc is not null,
                await CaseGarage.ReadAsync(context, workflow.Case, workflow.GarageAuthorisedAtUtc, token)));

    public Task<bool> HoldForRepairInvoiceAsync(Guid sendOperationId, CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(
            token => HoldForRepairInvoiceOnceAsync(sendOperationId, token), cancellationToken);

    /// <summary>
    /// The accepted initial send's History line, then the automatic hold,
    /// under the Case's workflow lock in one save. Like the Sent evidence's
    /// link they are the send's consequence, not an edit: they take no lease
    /// and each advances the version under whoever is editing. Each event's
    /// actor is the sender, as the send recorded them, and its operation key
    /// is the send's, so a replay or the second caller finds it and writes it
    /// no more; a hold staff have since released is not placed again. The line
    /// is written whether or not the policy places a hold. Returns whether
    /// this call held the Case.
    /// </summary>
    private async Task<bool> HoldForRepairInvoiceOnceAsync(Guid sendOperationId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var send = await context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            .Where(item => item.Id == sendOperationId)
            .Select(item => new
            {
                item.Purpose,
                item.State,
                item.ContextId,
                item.SecondContextId,
                item.ActorKind,
                item.ActorSubjectId,
                item.ViaConnector
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (send is null || send.Purpose != StaffMailPurpose.CaseReport)
        {
            return false;
        }

        // The initial report the send carried, and so its Case.
        var caseId = await context.Set<CaseReportGenerationEntity>().AsNoTracking()
            .Where(item => (item.Id == send.ContextId || item.Id == send.SecondContextId) && item.IsInitial)
            .Select(item => (Guid?)item.CaseId)
            .FirstOrDefaultAsync(cancellationToken);
        if (caseId is not { } heldCaseId)
        {
            return false;
        }

        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(context, heldCaseId, cancellationToken);
        var holdKey = $"repair-invoice-hold:{sendOperationId:N}";
        var sentKey = $"initial-report-sent:{sendOperationId:N}";
        var recordedKeys = await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == heldCaseId
                && (item.OperationKey == holdKey || item.OperationKey == sentKey))
            .Select(item => item.OperationKey)
            .ToListAsync(cancellationToken);
        var workflow = await WorkflowQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.CaseId == heldCaseId, cancellationToken);
        if (workflow is null)
        {
            return false;
        }

        var records = !recordedKeys.Contains(sentKey)
            && send.State is StaffMailState.Submitted or StaffMailState.Sent;
        var holds = !recordedKeys.Contains(holdKey)
            && GarageAuthorisationPolicy.HoldsForRepairInvoice(
                send.Purpose,
                send.State,
                initialReport: true,
                StateOf(workflow),
                workflow.ArchivedAtUtc is not null,
                await CaseGarage.ReadAsync(context, workflow.Case, workflow.GarageAuthorisedAtUtc, cancellationToken));
        if (!records && !holds)
        {
            return false;
        }

        var now = timeProvider.GetUtcNow();
        // The Automation Actor holds no staff roles, so only a staff send reads them.
        IReadOnlyCollection<StaffRole> roles = send.ActorKind == ActorKind.Staff
            ? await EfStaffMailSendStore.PreparedRolesAsync(context, sendOperationId, cancellationToken)
            : [];
        if (records)
        {
            var unsentJson = JsonSerializer.Serialize(HistoryValue(workflow));
            var unsentVersion = workflow.Version;
            CaseMutationGuard.Advance(workflow);
            AddEvent(
                context,
                workflow,
                send.ActorKind,
                send.ActorSubjectId,
                roles,
                send.ViaConnector,
                sentKey,
                GarageAuthorisationPolicy.InitialReportSentReason,
                Hash($"{GarageAuthorisationPolicy.InitialReportSentEventType}|{heldCaseId:D}|{sendOperationId:N}"),
                GarageAuthorisationPolicy.InitialReportSentEventType,
                unsentVersion,
                workflow.Version,
                // History lists newest first: the send's line precedes the hold.
                now.AddTicks(-1),
                unsentJson,
                JsonSerializer.Serialize(HistoryValue(workflow)));
        }

        if (holds)
        {
            var beforeJson = JsonSerializer.Serialize(HistoryValue(workflow));
            var beforeVersion = workflow.Version;
            PlaceHold(workflow, now, reviewOn: null, GarageAuthorisationPolicy.AwaitingRepairInvoice);
            workflow.HoldAwaitsRepairInvoice = true;
            workflow.StateEnteredAtUtc = now;
            CaseMutationGuard.Advance(workflow);
            AddEvent(
                context,
                workflow,
                send.ActorKind,
                send.ActorSubjectId,
                roles,
                send.ViaConnector,
                holdKey,
                GarageAuthorisationPolicy.AwaitingRepairInvoice,
                Hash($"{CaseHeldEventType}|{heldCaseId:D}|{sendOperationId:N}"),
                CaseHeldEventType,
                beforeVersion,
                workflow.Version,
                now,
                beforeJson,
                JsonSerializer.Serialize(HistoryValue(workflow)));
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return holds;
    }

    public async Task<int> ReconcileAsync(int limit, CancellationToken cancellationToken)
    {
        // A candidate its lock then leaves alone (its mileage is still
        // missing, say) is passed over, so it never keeps the Cases after it
        // from their turn: a run reads on, a bounded number of pages.
        var (moved, _) = await CaseReviewGate.ReadOnAsync(
            (after, until, token) => ReadGarageAsync(customised: false, after, until, limit, token),
            ReconcileOnceAsync,
            start: null,
            GarageWaitPagesPerRun,
            limit,
            cancellationToken);
        // A Principal's own requirements leave Cases that fail under the
        // lock; those are read on from where the last run stopped.
        var (customisedMoved, stopped) = await CaseReviewGate.ReadOnAsync(
            (after, until, token) => ReadGarageAsync(customised: true, after, until, limit, token),
            ReconcileOnceAsync,
            GarageCursor.Value,
            GarageWaitPagesPerRun,
            limit,
            cancellationToken);
        GarageCursor.Value = stopped;
        return moved + customisedMoved;
    }

    /// <summary>Where the last run over the customised Principals' Garage audits stopped.</summary>
    private static readonly CaseReviewGate.Cursor GarageCursor = new();

    private async Task<IReadOnlyList<Guid>> ReadGarageAsync(
        bool customised, Guid? after, Guid? until, int limit, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await CaseGarage.CandidatesAsync(
            context, timeProvider.GetUtcNow(), customised, after, until, limit, cancellationToken);
    }

    /// <summary>
    /// One Case, under its workflow lock, from the facts as they stand now: a
    /// candidate that has since moved, been archived or been opened for
    /// editing is left alone.
    /// </summary>
    private async Task<bool> ReconcileOnceAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        var workflow = await WorkflowQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        if (workflow is null
            || workflow.EditLeaseExpiresAtUtc > now
            || !await EndGarageWaitAsync(context, workflow, GarageWaitActor, null, now, cancellationToken))
        {
            return false;
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// The same move when a staged upload's External estimate or Repair
    /// invoice is filed in custody, under the Case's workflow lock and inside
    /// the filing's transaction: the upload moves the Case when its file is
    /// filed, not on the next sweep. A Case somebody is editing is
    /// left to the sweep, so the session's version does not move under it.
    /// </summary>
    internal static async Task EndGarageWaitOnFilingAsync(
        PegasusDbContext context,
        Guid caseId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var workflow = await WorkflowQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (workflow is not null
            && !(workflow.EditLeaseExpiresAtUtc > now)
            && await EndGarageWaitAsync(context, workflow, GarageWaitActor, null, now, cancellationToken))
        {
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Moves a Garage authorisation and invoice Audit on when its stored facts
    /// end its wait, and records the move as a line of its own in the Case's
    /// history: the one decision the Worker's sweep and the staff acts that
    /// file the fact share. A confirmed Repair invoice releases the automatic
    /// hold and returns the Case to With Engineer; a confirmed External
    /// estimate lets a complete Not ready Case with no Engineer into Review.
    /// The upload and Change type move the Case in the same save; the sweep
    /// moves it for every other route a file arrives by. Facts are read from
    /// the database, so the caller saves its own write first, inside the same
    /// transaction.
    /// </summary>
    /// <param name="workflow">The tracked workflow, with its Case, under the workflow lock.</param>
    /// <param name="actor">Who made the move: the member of staff whose act ended the wait, or the sweep.</param>
    /// <param name="sharedFromVersion">
    /// The version an upload started at when the move shares the one version
    /// an upload takes, as an image's completion does; null when the move
    /// takes a version of its own.
    /// </param>
    /// <returns>Whether the Case moved.</returns>
    internal static async Task<bool> EndGarageWaitAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        long? sharedFromVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // Any other Case is not this owner's, and costs no read.
        var awaitsInvoice = workflow.State == nameof(CaseLifecycleState.Held) && workflow.HoldAwaitsRepairInvoice;
        if (workflow.ArchivedAtUtc is not null
            || !(awaitsInvoice || workflow.State == nameof(CaseLifecycleState.NotReady))
            || !CaseGarage.Applies(workflow.Case))
        {
            return false;
        }

        var beforeJson = JsonSerializer.Serialize(HistoryValue(workflow));
        string eventType;
        string reason;
        if (awaitsInvoice)
        {
            var garage = await CaseGarage.ReadAsync(
                context, workflow.Case, workflow.GarageAuthorisedAtUtc, cancellationToken);
            if (!GarageAuthorisationPolicy.InvoiceReleasesHold(
                    CaseLifecycleState.Held, workflow.HoldAwaitsRepairInvoice, garage))
            {
                return false;
            }

            // The hold is lifted as Release Hold lifts it, back to With
            // Engineer with its Engineer.
            LiftHold(workflow, now);
            (eventType, reason) = (
                GarageAuthorisationPolicy.ReturnedEventType,
                GarageAuthorisationPolicy.RepairInvoiceFiledReason);
        }
        else if (await MoveOnFromNotReadyAsync(context, workflow, now, cancellationToken))
        {
            (eventType, reason) = (
                GarageAuthorisationPolicy.RequirementsCompletedEventType,
                GarageAuthorisationPolicy.ExternalEstimateFiledReason);
        }
        else
        {
            return false;
        }

        workflow.StateEnteredAtUtc = now;
        long beforeVersion;
        if (sharedFromVersion is { } shared)
        {
            beforeVersion = shared;
        }
        else
        {
            beforeVersion = workflow.Version;
            CaseMutationGuard.Advance(workflow);
        }

        var afterJson = JsonSerializer.Serialize(HistoryValue(workflow));
        AddEvent(
            context,
            workflow,
            actor,
            $"garage-wait:{beforeVersion}",
            reason,
            Hash($"{eventType}|{workflow.CaseId:D}|{beforeVersion}"),
            eventType,
            beforeVersion,
            workflow.Version,
            now,
            beforeJson,
            afterJson);
        return true;
    }

    /// <summary>
    /// Applies a Not ready Case's stored facts to its state, writing no
    /// history: a Case with no Engineer that lacks nothing enters Review.
    /// Readiness is asked before anything is written, so a Case still missing
    /// its mileage, say, keeps its chase as it stands.
    /// </summary>
    /// <returns>Whether the Case entered Review.</returns>
    internal static async Task<bool> MoveOnFromNotReadyAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (workflow.AssignedEngineerId is not null)
        {
            return false;
        }

        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workflow.CaseId, cancellationToken);
        if (snapshot is null)
        {
            return false;
        }

        var garage = await CaseGarage.ReadAsync(
            context, workflow.Case, workflow.GarageAuthorisedAtUtc, cancellationToken);
        var configuration = await CaseReviewGate.ReadAsync(context, workflow.Case.PrincipalId, cancellationToken);
        var ready = CaseCompletenessPolicy.Evaluate(
            CaseReviewGate.Facts(snapshot, configuration),
            configuration,
            CaseInstructionCompleteness.VehicleGate(snapshot, CaseLifecycleState.NotReady, garage));
        if (!ready.SatisfiesPolicy)
        {
            return false;
        }

        await CaseInstructionCompleteness.ApplyReadinessAsync(
            context, workflow, snapshot, now, cancellationToken);
        return workflow.State == nameof(CaseLifecycleState.Review);
    }
}
