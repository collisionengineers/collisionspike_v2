using Pegasus.Core.Actors;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

/// <summary>
/// A Case alert: words raised on a Case that each member of staff, the raiser
/// included, is shown until that person acknowledges them, or until anyone
/// cancels the alert.
/// </summary>
/// <param name="RaisedByStaffId">The member of staff who raised it; null when a Principal's rule did.</param>
public sealed record CaseAlert(
    Guid AlertId,
    string Text,
    Guid? RaisedByStaffId,
    DateTimeOffset RaisedAtUtc,
    IReadOnlyList<Guid> AcknowledgedBy)
{
    public string RaisedByName { get; init; } = ActorDisplayNames.FormerStaff;
}

/// <summary>An alert as the Case alerts dialog lists it: <see cref="Cancellation"/> is null while it is active.</summary>
public sealed record CaseAlertListing(
    CaseAlert Alert,
    int AcknowledgedByEnabledStaff,
    CaseAlertCancellation? Cancellation);

public sealed record CaseAlertCancellation(Guid CancelledByStaffId, DateTimeOffset CancelledAtUtc)
{
    public string CancelledByName { get; init; } = ActorDisplayNames.FormerStaff;
}

/// <summary>Every alert of a Case, newest first, and the number of enabled staff accounts.</summary>
public sealed record CaseAlertList(IReadOnlyList<CaseAlertListing> Alerts, int EnabledStaff);

/// <summary>The Case alerts dialog's body source.</summary>
public sealed record CaseAlertsSection(
    CaseSectionFrame Frame,
    IReadOnlyList<CaseAlertListing> Active,
    IReadOnlyList<CaseAlertListing> Past,
    int EnabledStaff);

/// <summary>
/// When a Case takes alert and pin actions. None is taken on a closed or
/// archived Case, whose alerts are not shown as a pop-up either. While a
/// colleague is editing, an alert is acknowledged and neither raised nor
/// cancelled.
/// </summary>
public static class CaseAlertActions
{
    public static bool MayAcknowledge(CaseWorkflowRecord workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        return workflow.Archive is null && !CaseLifecycleRules.IsTerminal(workflow.State);
    }

    public static bool MayManage(CaseWorkflowRecord workflow, bool colleagueIsEditing) =>
        MayAcknowledge(workflow) && !colleagueIsEditing;

    public static bool MayPin(CaseWorkflowRecord workflow) => MayAcknowledge(workflow);
}

public sealed record RaiseCaseAlertRequest(Guid CaseId, ActionActor Actor, string OperationKey, string Text);

public sealed record CaseAlertRequest(Guid CaseId, Guid AlertId, ActionActor Actor, string OperationKey);

public interface ICaseAlertStore
{
    Task RaiseAsync(
        RaiseCaseAlertRequest request,
        Guid staffId,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records that this person has acknowledged the alert; a second acknowledgement, or one of
    /// a cancelled alert, records nothing.
    /// </summary>
    Task AcknowledgeAsync(
        CaseAlertRequest request,
        Guid staffId,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    /// <summary>Cancels the alert for everyone; cancelling a cancelled alert records nothing.</summary>
    Task CancelAsync(
        CaseAlertRequest request,
        Guid staffId,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken);

    Task<CaseAlertList> ListAsync(Guid caseId, CancellationToken cancellationToken);
}

public sealed class RaiseCaseAlert(ICaseAlertStore store, TimeProvider timeProvider)
{
    public const string EventType = "case_alert_raised";
    public const int MaximumLength = 500;

    public Task ExecuteAsync(RaiseCaseAlertRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var staffId = CaseAlertRequests.RequireStaff(request.Actor, request.CaseId, request.OperationKey);
        var text = request.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("An alert is required.", nameof(request));
        }

        if (text.Length > MaximumLength)
        {
            throw new ArgumentException($"An alert cannot exceed {MaximumLength} characters.", nameof(request));
        }

        return store.RaiseAsync(
            request with { Text = text, OperationKey = request.OperationKey.Trim() },
            staffId,
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}

public sealed class AcknowledgeCaseAlert(ICaseAlertStore store, TimeProvider timeProvider)
{
    public const string EventType = "case_alert_acknowledged";

    public Task ExecuteAsync(CaseAlertRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var staffId = CaseAlertRequests.RequireStaff(request.Actor, request.CaseId, request.OperationKey);
        return store.AcknowledgeAsync(
            request with { OperationKey = request.OperationKey.Trim() },
            staffId,
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}

public sealed class CancelCaseAlert(ICaseAlertStore store, TimeProvider timeProvider)
{
    public const string EventType = "case_alert_cancelled";

    public Task ExecuteAsync(CaseAlertRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var staffId = CaseAlertRequests.RequireStaff(request.Actor, request.CaseId, request.OperationKey);
        return store.CancelAsync(
            request with { OperationKey = request.OperationKey.Trim() },
            staffId,
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}

public sealed class GetCaseAlertsSection(
    ICaseQueryStore store,
    ICaseAlertStore alerts,
    IStaffAccountQueries staffAccounts)
{
    public async Task<CaseAlertsSection?> ExecuteAsync(GetCaseSectionQuery query, CancellationToken cancellationToken)
    {
        CaseSectionQueries.Validate(query);
        var frame = query.Frame ?? await store.GetSectionFrameAsync(query.CaseId, cancellationToken);
        if (frame is null)
        {
            return null;
        }

        var list = await alerts.ListAsync(query.CaseId, cancellationToken);
        if (list.Alerts.Count == 0)
        {
            return new(frame, [], [], list.EnabledStaff);
        }

        var names = await ActorDisplayNames.ResolveStaffNamesAsync(
            staffAccounts,
            list.Alerts.Select(item => item.Alert.RaisedByStaffId).OfType<Guid>()
                .Concat(list.Alerts.Where(item => item.Cancellation is not null)
                    .Select(item => item.Cancellation!.CancelledByStaffId)),
            cancellationToken);
        var named = list.Alerts.Select(item => item with
        {
            Alert = item.Alert with { RaisedByName = CaseAlertRequests.Name(item.Alert.RaisedByStaffId, names) },
            Cancellation = item.Cancellation is { } cancellation
                ? cancellation with { CancelledByName = CaseAlertRequests.Name(cancellation.CancelledByStaffId, names) }
                : null
        }).ToArray();
        return new(
            frame,
            [.. named.Where(item => item.Cancellation is null)],
            [.. named.Where(item => item.Cancellation is not null)],
            list.EnabledStaff);
    }
}

internal static class CaseAlertRequests
{
    /// <summary>The member of staff acting: alerts and pins belong to people, so no other actor takes one.</summary>
    public static Guid RequireStaff(ActionActor actor, Guid caseId, string operationKey)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        StaffAuthorization.Require(actor, StaffAccessRight.AccessStaffApplication);
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        return Guid.Parse(actor.SubjectId);
    }

    public static string Name(Guid staffId, IReadOnlyDictionary<Guid, string> names) =>
        ActorDisplayNames.Resolve(ActorKind.Staff, staffId.ToString("D"), names);

    /// <summary>An alert's raiser: a member of staff, or, with no staff id, a Principal's rule, named as its History line names it.</summary>
    public static string Name(Guid? staffId, IReadOnlyDictionary<Guid, string> names) =>
        staffId is { } id
            ? Name(id, names)
            : ActorDisplayNames.Resolve(ActorKind.SystemWorker, Pegasus.Core.Workflow.PrincipalRulePolicy.RecorderId, names);
}
