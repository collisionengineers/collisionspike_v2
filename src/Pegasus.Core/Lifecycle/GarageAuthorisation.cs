using Pegasus.Core.Cases;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Lifecycle;

/// <summary>
/// The one owner of the garage authorisation milestone on a Garage
/// authorisation and invoice Audit. The Engineer authorises the garage
/// outside Pegasus and marks it done here; the Case stays With Engineer and
/// its next report is the initial report. Sending that report puts the Case
/// on hold for the repairer's invoice, and a confirmed Repair invoice
/// releases the hold and returns the Case to With Engineer. A total loss or
/// cash in lieu Outcome waives both the authorisation and the invoice. The
/// page, its handler, the Automation tool and the store all ask these rules.
/// </summary>
public static class GarageAuthorisationPolicy
{
    /// <summary>The history reason Mark done records; the act takes none from staff.</summary>
    public const string HistoryReason = "Garage authorised.";

    /// <summary>
    /// The reason of the automatic hold the initial report's send places while
    /// the Case waits for the repairer's invoice.
    /// </summary>
    public const string AwaitingRepairInvoice = "Awaiting repair invoice";

    // The two refusals and the three history reasons below are worded as
    // the operator kept them.
    public const string AuthoriseNotOffered = "Authorise garage is not offered on this Case.";
    public const string UndoNotOffered = "Undo garage authorisation is not offered on this Case.";

    public const string AuthorisedEventType = "garage_authorised";
    public const string UndoneEventType = "garage_authorisation_undone";

    /// <summary>
    /// The History line an initial report's accepted send records, once per
    /// send, and its reason.
    /// </summary>
    public const string InitialReportSentEventType = "initial_report_sent";
    public const string InitialReportSentReason = "Initial report sent.";

    /// <summary>
    /// The event the reconciliation records when a confirmed Repair invoice
    /// releases the automatic hold and returns the Case to With Engineer.
    /// </summary>
    public const string ReturnedEventType = "garage_wait_ended";

    /// <summary>The event it records when the garage's estimate completes the Case's requirements.</summary>
    public const string RequirementsCompletedEventType = "garage_estimate_completed_requirements";

    // The history reasons of those two events: what was filed.
    public const string RepairInvoiceFiledReason = "A confirmed Repair invoice was filed.";
    public const string ExternalEstimateFiledReason = "A confirmed External estimate was filed.";

    /// <summary>Whether the Case is a standalone Audit on the Garage authorisation and invoice workflow.</summary>
    public static bool Applies(CaseType caseType, AuditWorkflowKind auditWorkflow) =>
        caseType == CaseType.Audit && auditWorkflow == AuditWorkflowKind.GarageAuthorisationAndInvoice;

    /// <summary>
    /// Whether the recorded Outcome waives the authorisation and the repair
    /// invoice: a total loss or a cash in lieu has no repair to authorise or
    /// to invoice.
    /// </summary>
    public static bool IsWaived(string? outcomeCode) =>
        outcomeCode is "total_loss" or "cash_in_lieu";

    /// <summary>
    /// Authorise garage is offered while such an Audit is With Engineer with
    /// an Engineer, its garage is not yet authorised and its Outcome does not
    /// waive it.
    /// </summary>
    public static bool CanAuthorise(
        CaseLifecycleState state,
        Guid? assignedEngineerId,
        CaseGarageFacts garage) =>
        garage is { Applies: true, Authorised: false, Waived: false }
        && state == CaseLifecycleState.ReportPreparation
        && assignedEngineerId is not null;

    public static void RequireCanAuthorise(
        CaseLifecycleState state,
        Guid? assignedEngineerId,
        CaseGarageFacts garage)
    {
        if (!CanAuthorise(state, assignedEngineerId, garage))
        {
            throw new InvalidOperationException(AuthoriseNotOffered);
        }
    }

    /// <summary>
    /// Undo garage authorisation is offered on such an Audit once its garage
    /// is authorised, while the Case is open and not held.
    /// </summary>
    public static bool CanUndo(CaseLifecycleState state, bool isArchived, CaseGarageFacts garage) =>
        garage is { Applies: true, Authorised: true }
        && !isArchived
        && state is CaseLifecycleState.NotReady
            or CaseLifecycleState.Review
            or CaseLifecycleState.ReportPreparation
            or CaseLifecycleState.ReportSent;

    public static void RequireCanUndo(CaseLifecycleState state, bool isArchived, CaseGarageFacts garage)
    {
        if (!CanUndo(state, isArchived, garage))
        {
            throw new InvalidOperationException(UndoNotOffered);
        }
    }

    /// <summary>
    /// Whether the report such an Audit would generate next is its initial
    /// report: the ordinary Audit report, made from the Current repair spec
    /// once the garage is authorised and before the repairer's invoice, with
    /// no fee note and no ULA Invoice. It is while the Outcome does not waive
    /// the invoice, the garage is authorised, no confirmed Repair invoice is
    /// filed and no initial report has been sent; the report after the
    /// invoice is the real one.
    /// </summary>
    public static bool MakesInitialReport(CaseGarageFacts garage) =>
        garage is
        {
            Applies: true,
            Waived: false,
            Authorised: true,
            RepairInvoiceFiled: false,
            InitialReportSent: false,
        };

    /// <summary>
    /// Whether an accepted send puts the Case on its automatic hold for the
    /// repairer's invoice: the send is a Case report send of an initial
    /// report, Submitted or observed Sent; the Case is a Garage authorisation
    /// and invoice Audit With Engineer, not archived, with no confirmed Repair
    /// invoice filed. A send the provider refused places no hold.
    /// </summary>
    public static bool HoldsForRepairInvoice(
        StaffMailPurpose purpose,
        StaffMailState sendState,
        bool initialReport,
        CaseLifecycleState state,
        bool isArchived,
        CaseGarageFacts garage) =>
        purpose == StaffMailPurpose.CaseReport
        && sendState is StaffMailState.Submitted or StaffMailState.Sent
        && initialReport
        && state == CaseLifecycleState.ReportPreparation
        && !isArchived
        && garage is { Applies: true, RepairInvoiceFiled: false };

    /// <summary>
    /// Whether a Case Held on its automatic hold is released by its stored
    /// facts: a confirmed Repair invoice is filed. A hold staff placed is
    /// never released so; staff release it.
    /// </summary>
    public static bool InvoiceReleasesHold(
        CaseLifecycleState state,
        bool holdAwaitsRepairInvoice,
        CaseGarageFacts garage) =>
        state == CaseLifecycleState.Held
        && holdAwaitsRepairInvoice
        && garage is { Applies: true, RepairInvoiceFiled: true };
}

/// <summary>
/// The waits of the Garage authorisation and invoice Audits. The initial
/// report's accepted send is recorded in History and then puts the Case on
/// its automatic hold; a confirmed
/// Repair invoice releases it and returns the Case to With Engineer, and a
/// confirmed External estimate lets a complete Case into Review. The staff
/// acts that file the fact move the Case in their own save; the sweep moves
/// it for every other route a file arrives by.
/// </summary>
public interface IGarageWaitStore
{
    /// <summary>Reconciles up to <paramref name="limit"/> Cases and returns how many moved.</summary>
    Task<int> ReconcileAsync(int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Records one accepted initial report send in the Case's History and
    /// then puts the Case on its automatic hold
    /// (<see cref="GarageAuthorisationPolicy.HoldsForRepairInvoice"/>), both
    /// in the sender's name and keyed by the send, so a replay or a second
    /// caller adds neither again. Returns whether the Case was held by this
    /// call.
    /// </summary>
    Task<bool> HoldForRepairInvoiceAsync(Guid sendOperationId, CancellationToken cancellationToken);
}

public sealed class ReconcileGarageWaits(IGarageWaitStore store)
{
    private readonly IGarageWaitStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<int> ExecuteAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return _store.ReconcileAsync(limit, cancellationToken);
    }
}

/// <summary>
/// Records a Garage authorisation and invoice Audit's accepted initial report
/// send in History, then puts the Case on hold for the repairer's invoice.
/// The send's callers
/// ask it after the provider's answer (the report send) and after the Sent
/// item is observed (the Sent Items poll); the store decides from the stored
/// send and Case and records each once.
/// </summary>
public sealed class PlaceRepairInvoiceHold(IGarageWaitStore store)
{
    private readonly IGarageWaitStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<bool> ExecuteAsync(Guid sendOperationId, CancellationToken cancellationToken)
    {
        if (sendOperationId == Guid.Empty)
        {
            throw new ArgumentException("A send operation is required.", nameof(sendOperationId));
        }

        return _store.HoldForRepairInvoiceAsync(sendOperationId, cancellationToken);
    }
}

/// <summary>Marks the garage authorised.</summary>
public sealed class AuthoriseGarage(IGarageAuthorisationStore store)
{
    private readonly IGarageAuthorisationStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<CaseWorkflowRecord> ExecuteAsync(
        AuthoriseGarageRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // The history reason is Core's for every caller, composed
        // before the replay check: the operation's hash covers it.
        request = request with { Reason = GarageAuthorisationPolicy.HistoryReason };
        CaseLifecycleRules.ValidateMutation(request);
        return await _store.AuthoriseGarageAsync(request, cancellationToken);
    }
}

/// <summary>Takes the garage's authorisation back, with a reason.</summary>
public sealed class UndoGarageAuthorisation(IGarageAuthorisationStore store)
{
    private readonly IGarageAuthorisationStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public async Task<CaseWorkflowRecord> ExecuteAsync(
        UndoGarageAuthorisationRequest request,
        CancellationToken cancellationToken)
    {
        CaseLifecycleRules.ValidateMutation(request);
        return await _store.UndoGarageAuthorisationAsync(request, cancellationToken);
    }
}
