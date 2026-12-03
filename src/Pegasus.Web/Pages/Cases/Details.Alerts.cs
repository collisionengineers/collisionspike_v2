using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Notifications;
using Pegasus.Core.Workflow;
using AlertLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.Alerts;
using PinLabels = Pegasus.Web.Presentation.CaseWorkspaceLabels.PinnedNotes;

namespace Pegasus.Web.Pages.Cases;

/// <summary>
/// Case alerts and pinned notes. Like a Case note, an act takes no edit lease
/// and no expected version: it joins the Case's record rather than changing the
/// Case, so a session in this browser carries on untouched. An act in the Case
/// alerts dialog lands back on it.
/// </summary>
public sealed partial class DetailsModel
{
    private Guid? viewerStaffId;
    private bool colleagueIsEditingAlerts;

    /// <summary>The Case alerts dialog's body, read when the dialog is drawn open or its fragment is fetched.</summary>
    public CaseAlertsSection? AlertsSection { get; private set; }

    /// <summary>Whether the signed-in member of staff has acknowledged <paramref name="alert"/>.</summary>
    public bool HasAcknowledged(CaseAlert alert)
    {
        ArgumentNullException.ThrowIfNull(alert);
        return viewerStaffId is { } staffId && alert.AcknowledgedBy.Contains(staffId);
    }

    /// <summary>The active alerts the pop-up shows this person, oldest first; none on a closed or archived Case.</summary>
    public IReadOnlyList<CaseAlert> UnacknowledgedAlerts =>
        viewerStaffId is null || Case is null ? [] : [.. Case.Alerts.Where(alert => !HasAcknowledged(alert))];

    /// <summary>
    /// The alert pop-up opens automatically only on a full page load when no
    /// other dialog was asked for. In-place posts, commits and catch-up polls
    /// carry <c>X-Requested-With: fetch</c> (<see cref="StaffPageModel.IsScriptRequest"/>),
    /// so a redrawn dialog host never reopens an alert the operator closed for
    /// this visit.
    /// </summary>
    public bool OpenAlertPopupOnLoad =>
        UnacknowledgedAlerts.Count > 0 && OpenDialog is null && !IsScriptRequest;

    /// <summary>The active alerts the Actions menu's Case alerts counts.</summary>
    public int ActiveAlertCount => Case?.Alerts.Count ?? 0;

    public IReadOnlyList<CasePinnedNote> PinnedNotes => Case?.PinnedNotes ?? [];

    /// <summary>Raise and cancel are offered, and Case alerts is listed in the Actions menu.</summary>
    public bool MayManageAlerts =>
        (AlertsSection?.Frame.Workflow ?? CurrentWorkflow) is { } workflow
        && CaseAlertActions.MayManage(workflow, AlertsSection is null ? ColleagueIsEditing : colleagueIsEditingAlerts);

    public bool MayAcknowledgeAlerts =>
        (AlertsSection?.Frame.Workflow ?? CurrentWorkflow) is { } workflow
        && CaseAlertActions.MayAcknowledge(workflow);

    public bool MayPinNotes =>
        (NotesSection?.Frame.Workflow ?? CurrentWorkflow) is { } workflow
        && CaseAlertActions.MayPin(workflow);

    /// <summary>Whether the Notes row of <paramref name="entry"/> is pinned.</summary>
    public bool IsPinned(CaseHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return NotesSection?.PinnedNoteIds.Contains(entry.EntryId) == true;
    }

    public Task<IActionResult> OnPostRaiseCaseAlertAsync(
        Guid id,
        string operationKey,
        string text,
        CancellationToken cancellationToken) =>
        ExecuteRecordActAsync(
            id,
            "raise_case_alert",
            actor => raiseCaseAlert.ExecuteAsync(
                new(id, actor, RequireOperationKey(operationKey), text), cancellationToken),
            AlertLabels.RaisedNotice,
            RedirectToAlerts);

    /// <param name="fromDialog">The act was taken in the Case alerts dialog, which it returns to; the pop-up's returns to the page.</param>
    public Task<IActionResult> OnPostAcknowledgeCaseAlertAsync(
        Guid id,
        Guid alertId,
        string operationKey,
        bool fromDialog,
        CancellationToken cancellationToken) =>
        ExecuteRecordActAsync(
            id,
            "acknowledge_case_alert",
            actor => acknowledgeCaseAlert.ExecuteAsync(
                new(id, alertId, actor, RequireOperationKey(operationKey)), cancellationToken),
            AlertLabels.AcknowledgedNotice,
            fromDialog ? RedirectToAlerts : RedirectToDetails);

    /// <param name="fromDialog">As for an acknowledgement.</param>
    public Task<IActionResult> OnPostCancelCaseAlertAsync(
        Guid id,
        Guid alertId,
        string operationKey,
        bool fromDialog,
        CancellationToken cancellationToken) =>
        ExecuteRecordActAsync(
            id,
            "cancel_case_alert",
            actor => cancelCaseAlert.ExecuteAsync(
                new(id, alertId, actor, RequireOperationKey(operationKey)), cancellationToken),
            AlertLabels.CancelledNotice,
            fromDialog ? RedirectToAlerts : RedirectToDetails);

    public Task<IActionResult> OnPostPinCaseNoteAsync(
        Guid id,
        Guid noteId,
        string operationKey,
        bool pinned,
        CancellationToken cancellationToken) =>
        ExecuteRecordActAsync(
            id,
            pinned ? "pin_case_note" : "unpin_case_note",
            actor => setCaseNotePin.ExecuteAsync(
                new(id, noteId, actor, RequireOperationKey(operationKey), pinned), cancellationToken),
            pinned ? PinLabels.PinnedNotice : PinLabels.UnpinnedNotice,
            RedirectToDetails);

    /// <summary>One act that takes no lease: its notice, or the shared refusal, is said on the page it returns to.</summary>
    private async Task<IActionResult> ExecuteRecordActAsync(
        Guid id,
        string commandName,
        Func<ActionActor, Task> execute,
        string notice,
        Func<Guid, RedirectToPageResult> redirect)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            await execute(actor);
            TempData[StatusTempDataKey] = notice;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCaseCommandFailed(logger, id, commandName, exception);
            TempData[ErrorTempDataKey] = CaseCommandRefused;
        }

        return redirect(id);
    }

    /// <summary>The dialog's body; the frame it carries names the lease, which a fragment reads nowhere else.</summary>
    private async Task LoadAlertsAsync(
        Guid id,
        ActionActor actor,
        CaseSectionFrame? frame,
        CancellationToken cancellationToken)
    {
        AlertsSection = await getCaseAlertsSection.ExecuteAsync(new(id, actor, Frame: frame), cancellationToken);
        colleagueIsEditingAlerts = AlertsSection?.Frame.ActiveEditLease is { } lease
            && !CaseEditAuthority.IsHolder(lease.HolderKind, lease.Holder, actor);
    }

    private void ApplyAlertViewer(ActionActor actor) => viewerStaffId = StaffNotificationPolicy.StaffId(actor);

    private RedirectToPageResult RedirectToAlerts(Guid id) =>
        RedirectToPage("/Cases/Details", new { id, section = ReturnSection, view = ReturnView, dialog = "alerts" });
}
