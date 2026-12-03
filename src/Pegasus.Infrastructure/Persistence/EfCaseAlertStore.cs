using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Case alerts. Like a Case note, an alert act takes no edit lease and no
/// expected version, and its history event leaves the Case's version alone.
/// The Case's workflow row is locked for the act, so two people acting at once
/// are put in order and each act is recorded once.
/// </summary>
internal sealed class EfCaseAlertStore(IDbContextFactory<PegasusDbContext> contextFactory) : ICaseAlertStore
{
    public Task RaiseAsync(
        RaiseCaseAlertRequest request,
        Guid staffId,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        CaseRecordEvents.ActAsync(
            contextFactory,
            new(request.CaseId, request.Actor, request.OperationKey, RaiseCaseAlert.EventType, request.Text),
            occurredAtUtc,
            (context, workflow) =>
            {
                RequireNoColleagueEditing(workflow, request.Actor, occurredAtUtc);
                var alert = new CaseAlertEntity
                {
                    Id = Guid.NewGuid(),
                    CaseId = request.CaseId,
                    Text = request.Text,
                    RaisedByStaffId = staffId,
                    RaisedAtUtc = occurredAtUtc
                };
                context.CaseAlerts.Add(alert);
                context.CaseAlertAcknowledgements.Add(new()
                {
                    AlertId = alert.Id,
                    StaffId = staffId,
                    AcknowledgedAtUtc = occurredAtUtc
                });
                return Task.FromResult<string?>(request.Text);
            },
            cancellationToken);

    public Task AcknowledgeAsync(
        CaseAlertRequest request,
        Guid staffId,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        CaseRecordEvents.ActAsync(
            contextFactory,
            new(request.CaseId, request.Actor, request.OperationKey, AcknowledgeCaseAlert.EventType, request.AlertId.ToString("N")),
            occurredAtUtc,
            async (context, _) =>
            {
                var alert = await LoadAsync(context, request, cancellationToken);
                // A colleague may have cancelled it while the pop-up was open:
                // there is then nothing left to acknowledge.
                if (alert.CancelledAtUtc is not null
                    || await context.CaseAlertAcknowledgements.AnyAsync(
                        item => item.AlertId == alert.Id && item.StaffId == staffId, cancellationToken))
                {
                    return null;
                }

                context.CaseAlertAcknowledgements.Add(new()
                {
                    AlertId = alert.Id,
                    StaffId = staffId,
                    AcknowledgedAtUtc = occurredAtUtc
                });
                return alert.Text;
            },
            cancellationToken);

    public Task CancelAsync(
        CaseAlertRequest request,
        Guid staffId,
        DateTimeOffset occurredAtUtc,
        CancellationToken cancellationToken) =>
        CaseRecordEvents.ActAsync(
            contextFactory,
            new(request.CaseId, request.Actor, request.OperationKey, CancelCaseAlert.EventType, request.AlertId.ToString("N")),
            occurredAtUtc,
            async (context, workflow) =>
            {
                RequireNoColleagueEditing(workflow, request.Actor, occurredAtUtc);
                var alert = await LoadAsync(context, request, cancellationToken);
                if (alert.CancelledAtUtc is not null)
                {
                    return null;
                }

                alert.CancelledByStaffId = staffId;
                alert.CancelledAtUtc = occurredAtUtc;
                return alert.Text;
            },
            cancellationToken);

    public async Task<CaseAlertList> ListAsync(Guid caseId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var alerts = await context.CaseAlerts
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .OrderByDescending(item => item.RaisedAtUtc)
            .ThenByDescending(item => item.Id)
            .ToArrayAsync(cancellationToken);
        var alertIds = alerts.Select(item => item.Id).ToArray();
        var acknowledgements = alerts.Length == 0
            ? []
            : await context.CaseAlertAcknowledgements
                .AsNoTracking()
                .Where(item => alertIds.Contains(item.AlertId))
                .ToArrayAsync(cancellationToken);
        // The staff who can open Cases: an enabled account holding a role.
        var enabledStaff = (await context.Users
            .AsNoTracking()
            .Where(user => user.IsEnabled && context.UserRoles.Any(role => role.UserId == user.Id))
            .Select(user => user.Id)
            .ToArrayAsync(cancellationToken)).ToHashSet();
        var byAlert = acknowledgements.ToLookup(item => item.AlertId, item => item.StaffId);
        return new(
            [.. alerts.Select(item => new CaseAlertListing(
                Map(item, [.. byAlert[item.Id]]),
                byAlert[item.Id].Count(enabledStaff.Contains),
                item is { CancelledByStaffId: { } cancelledBy, CancelledAtUtc: { } cancelledAt }
                    ? new(cancelledBy, cancelledAt)
                    : null))],
            enabledStaff.Count);
    }

    /// <summary>
    /// The active alerts and pinned notes the Case page draws, in one command,
    /// on the frame's own context. A closed or archived Case shows no alert. The
    /// pinned notes' words are a second command, sent only when one is pinned.
    /// </summary>
    internal static async Task<(IReadOnlyList<CaseAlert> Alerts, IReadOnlyList<CasePinnedNote> PinnedNotes)>
        ReadForPageAsync(
            PegasusDbContext context,
            CaseWorkflowEntity workflow,
            CancellationToken cancellationToken)
    {
        var caseId = workflow.CaseId;
        var read = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => new
            {
                Alerts = context.CaseAlerts
                    .Where(alert => alert.CaseId == item.CaseId && alert.CancelledAtUtc == null)
                    .OrderBy(alert => alert.RaisedAtUtc)
                    .ThenBy(alert => alert.Id)
                    .Select(alert => new
                    {
                        alert.Id,
                        alert.Text,
                        alert.RaisedByStaffId,
                        alert.RaisedAtUtc,
                        AcknowledgedBy = context.CaseAlertAcknowledgements
                            .Where(acknowledgement => acknowledgement.AlertId == alert.Id)
                            .Select(acknowledgement => acknowledgement.StaffId)
                            .ToList()
                    })
                    .ToList(),
                Pins = context.CaseNotePins
                    .Where(pin => pin.CaseId == item.CaseId)
                    .OrderByDescending(pin => pin.PinnedAtUtc)
                    .ThenByDescending(pin => pin.NoteId)
                    .Select(pin => new { pin.NoteId, pin.PinnedAtUtc })
                    .ToList()
            })
            .SingleAsync(cancellationToken);

        var open = workflow.ArchivedAtUtc is null
            && !CaseLifecycleRules.IsTerminal(Enum.Parse<CaseLifecycleState>(workflow.State));
        IReadOnlyList<CaseAlert> alerts = open
            ? [.. read.Alerts.Select(alert => new CaseAlert(
                alert.Id, alert.Text, alert.RaisedByStaffId, alert.RaisedAtUtc, alert.AcknowledgedBy))]
            : [];
        if (read.Pins.Count == 0)
        {
            return (alerts, []);
        }

        var noteIds = read.Pins.Select(pin => pin.NoteId).ToArray();
        var notes = await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(item => noteIds.Contains(item.Id))
            .Select(item => new { item.Id, item.Reason, item.ActorSubjectId, item.ActorKind })
            .ToDictionaryAsync(item => item.Id, cancellationToken);
        return (
            alerts,
            [.. read.Pins
                .Where(pin => notes.ContainsKey(pin.NoteId))
                .Select(pin => new CasePinnedNote(
                    pin.NoteId,
                    notes[pin.NoteId].Reason ?? string.Empty,
                    notes[pin.NoteId].ActorSubjectId,
                    notes[pin.NoteId].ActorKind,
                    pin.PinnedAtUtc))]);
    }

    private static CaseAlert Map(CaseAlertEntity item, IReadOnlyList<Guid> acknowledgedBy) =>
        new(item.Id, item.Text, item.RaisedByStaffId, item.RaisedAtUtc, acknowledgedBy);

    private static async Task<CaseAlertEntity> LoadAsync(
        PegasusDbContext context,
        CaseAlertRequest request,
        CancellationToken cancellationToken) =>
        await context.CaseAlerts.SingleOrDefaultAsync(
            item => item.Id == request.AlertId && item.CaseId == request.CaseId, cancellationToken)
        ?? throw new KeyNotFoundException($"Case alert '{request.AlertId}' was not found.");

    private static void RequireNoColleagueEditing(
        CaseWorkflowEntity workflow,
        ActionActor actor,
        DateTimeOffset nowUtc)
    {
        ActorKind? holderKind = Enum.TryParse<ActorKind>(workflow.EditLeaseHolderKind, out var parsed) ? parsed : null;
        if (CaseEditAuthority.IsHeld(workflow.EditLeaseExpiresAtUtc, nowUtc)
            && !CaseEditAuthority.IsHolder(holderKind, workflow.EditLeaseHolder, actor))
        {
            throw new CaseEditLeaseConflictException(workflow.CaseId, workflow.Version);
        }
    }
}

/// <summary>One alert or pin act: who, under which key, recorded as what, and what it was asked for.</summary>
internal sealed record CaseRecordAct(
    Guid CaseId,
    ActionActor Actor,
    string OperationKey,
    string EventType,
    string Content);

/// <summary>
/// The history events of the acts that join a Case's record without changing
/// the Case: the workflow version stands, and the operation key is the replay
/// boundary.
/// </summary>
internal static class CaseRecordEvents
{
    /// <summary>
    /// Runs one act under the Case's lock, on a Case neither closed nor
    /// archived. <paramref name="act"/> answers the history entry's words, or
    /// null when there was nothing to do and nothing is recorded.
    /// </summary>
    public static async Task ActAsync(
        IDbContextFactory<PegasusDbContext> contextFactory,
        CaseRecordAct request,
        DateTimeOffset occurredAtUtc,
        Func<PegasusDbContext, CaseWorkflowEntity, Task<string?>> act,
        CancellationToken cancellationToken)
    {
        var requestHash = CaseOperationReplay.Hash(JsonSerializer.Serialize(new
        {
            request.CaseId,
            ActorKind = request.Actor.Kind.ToString(),
            request.Actor.SubjectId,
            request.OperationKey,
            request.EventType,
            request.Content
        }));
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var replay = await context.CaseWorkflowEvents
            .AsNoTracking()
            .Where(item => item.CaseId == request.CaseId && item.OperationKey == request.OperationKey)
            .Select(item => item.RequestHash)
            .SingleOrDefaultAsync(cancellationToken);
        if (replay is not null)
        {
            if (!CaseOperationReplay.FixedTimeEquals(replay, requestHash))
            {
                throw new InvalidOperationException(
                    "This operation key is already associated with a different Case action.");
            }

            return;
        }

        var workflow = await CaseMutationGuard.RequireMutableAsync(context, request.CaseId, cancellationToken);
        var words = await act(context, workflow);
        if (words is null)
        {
            return;
        }

        context.CaseWorkflowEvents.Add(Entry(
            workflow, request.Actor, request.EventType, request.OperationKey, requestHash, words, occurredAtUtc));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public static CaseWorkflowEventEntity Entry(
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string eventType,
        string operationKey,
        string requestHash,
        string words,
        DateTimeOffset occurredAtUtc) => new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = eventType,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = actor.Kind.ToString(),
            ViaConnector = actor.ViaConnector,
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role)),
            Reason = words,
            OccurredAtUtc = occurredAtUtc,
            BeforeVersion = workflow.Version,
            AfterVersion = workflow.Version
        };
}
