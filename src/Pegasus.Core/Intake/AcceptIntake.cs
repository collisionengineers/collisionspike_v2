using System.Diagnostics;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Intake;

/// <summary>
/// Validates the caller-independent acceptance boundary before the persistence implementation
/// executes its single case, intake-link, history and custody-outbox transaction.
/// </summary>
public sealed class AcceptIntake(
    ICaseAcceptanceStore acceptanceStore,
    ICaseWorkflowConfiguration configuration,
    IPrincipalInspectionModeStore inspectionModeStore,
    ICommittedExternalWorkPublisher committedExternalWorkPublisher,
    ITriageCasePairing triageCasePairing,
    IImageIntakeCasePairing? imageIntakeCasePairing = null,
    IReadOriginalReport? originalReport = null,
    RecordedOriginalReportReading? recordedReading = null) : IAcceptIntake
{
    public async Task<CaseAcceptanceOutcome> ExecuteAsync(
        AcceptIntakeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(acceptanceStore);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(request.Completeness);
        ArgumentNullException.ThrowIfNull(request.Actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PrincipalCode);
        if (request.Actor.Kind is not (ActorKind.Staff or ActorKind.Automation or ActorKind.SystemWorker))
        {
            throw new ArgumentException(
                "Intake acceptance requires a staff, Automation or system-worker actor.",
                nameof(request));
        }
        if (request.ReceiptId == Guid.Empty)
        {
            throw new ArgumentException("An intake receipt is required for case acceptance.", nameof(request));
        }

        if (request.ExpectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The expected intake version cannot be negative.");
        }

        if (!Enum.IsDefined(request.CaseType) || request.CaseType == CaseType.Triage)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The case type is invalid.");
        }

        var principalCode = CasePrincipalCode.Normalize(request.PrincipalCode);
        if (request.StandaloneAuditEvidenceId == Guid.Empty)
        {
            throw new ArgumentException(
                "The standalone Audit evidence identity is invalid.",
                nameof(request));
        }
        if (request.CaseType != CaseType.Audit && request.StandaloneAuditEvidenceId is not null)
        {
            throw new ArgumentException(
                "Standalone Audit evidence can be linked only to a standalone Audit case.",
                nameof(request));
        }
        if (request.AllocationAttemptId.HasValue != request.AllocationCompletedAtUtc.HasValue
            || request.AllocationAttemptId == Guid.Empty)
        {
            throw new ArgumentException(
                "Allocation outcome identity and completion time must be supplied together.",
                nameof(request));
        }

        var workflowConfiguration = await configuration.GetCurrentAsync(cancellationToken);
        // The command states the instruction and image facts only; the
        // vehicle gate is the accepted data's, which the acceptance store
        // reads inside its own transaction.
        var completenessEvaluation = CaseCompletenessPolicy.EvaluateAcceptanceCommand(
            request.Completeness,
            workflowConfiguration,
            CaseVehicleGate.Open);
        var principalInspectionMode = await inspectionModeStore.GetForPrincipalAsync(
                principalCode,
                cancellationToken)
            ?? CaseInspectionMode.PhysicalAddress;

        var acceptance = new CaseAcceptanceRequest(
            request.ReceiptId,
            request.ExpectedVersion,
            request.Actor,
            request.OperationKey.Trim(),
            request.CaseType,
            principalCode,
            request.Completeness,
            completenessEvaluation,
            workflowConfiguration,
            principalInspectionMode,
            request.StandaloneAuditEvidenceId,
            request.AcceptedInspectionDeadline,
            request.AllocationAttemptId,
            request.AllocationCompletedAtUtc,
            // A standalone Audit's original report is read before the
            // acceptance transaction opens, so the Case is created with its
            // Original report cells filled (v28 P51) and a slow or unreadable
            // report never holds that transaction or refuses the Case.
            request.StandaloneAuditEvidenceId is { } evidenceId
                ? await ReadingAsync(request.ReceiptId, evidenceId, cancellationToken)
                : null);

        var outcome = await acceptanceStore.AcceptAsync(acceptance, cancellationToken);
        _ = CaseInitialWorkflowState.From(outcome.InitialState);
        if (!outcome.IsDuplicate)
        {
            await committedExternalWorkPublisher.PublishAsync(
                outcome.CustodyWorkId,
                cancellationToken);
            // The acceptance transaction also enqueued the automatic vehicle
            // lookup for an unambiguous registration. Publishing
            // it here is what makes DVLA/MOT evidence arrive with the Case
            // instead of on the next reconciliation sweep; the
            // sweep stays as the recovery path for a lost publication.
            if (outcome.VehicleLookupWorkId is { } vehicleLookupWorkId)
            {
                await committedExternalWorkPublisher.PublishAsync(
                    vehicleLookupWorkId,
                    cancellationToken);
            }
        }
        if (imageIntakeCasePairing is not null)
        {
            try
            {
                var pairing = await imageIntakeCasePairing.PairAcceptedCaseAsync(
                    outcome.Identity.CaseId,
                    cancellationToken);
                Activity.Current?.SetTag("image_intake.pairing_failures", pairing.Failures);
                Activity.Current?.SetTag("image_intake.failure_type", pairing.FirstFailure);
            }
            catch (Exception exception) when (IntakeExceptionPolicy.IsRecoverable(exception))
            {
                // Acceptance already committed. Pending image state remains
                // available to the existing timer; do not conceal its cause.
                Activity.Current?.SetTag("image_intake.failure_type", exception.GetType().Name);
                Activity.Current?.SetStatus(ActivityStatusCode.Error, "image_pairing_failed");
            }
        }

        var triagePairing = await triageCasePairing.PairAcceptedCaseAsync(
            outcome.Identity.CaseId, cancellationToken);
        Activity.Current?.SetTag("triage.pairing_failures", triagePairing.Failures);
        Activity.Current?.SetTag("triage.failure_type", triagePairing.FirstFailure);
        return outcome;
    }

    /// <summary>
    /// The reading that seeds a standalone Audit: the one intake recorded of
    /// the same report, and only when none was recorded the report itself,
    /// read once (operator, 11 October 2026).
    /// </summary>
    private async Task<OriginalReportReading?> ReadingAsync(
        Guid receiptId,
        Guid evidenceId,
        CancellationToken cancellationToken)
    {
        if (recordedReading is not null
            && await recordedReading.FindAsync(receiptId, evidenceId, cancellationToken) is { } recorded)
        {
            return recorded;
        }

        return originalReport is null
            ? null
            : await originalReport.ForIntakeAsync(receiptId, evidenceId, cancellationToken);
    }
}
