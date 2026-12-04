using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Notifications;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Runs a Principal's rules inside the transaction and context of the event
/// that sets them off, under the Case's lock the caller holds: reads the
/// Case's facts as the save leaves them, asks
/// <see cref="PrincipalRulePolicy"/> which rules match and what each will do,
/// skips a rule that has already run on this Case or work, applies each
/// planned rule through the owner of each act, and writes one History line
/// per run, each with its own Case version. A rule's acts raise no events.
/// </summary>
internal static class PrincipalRuleRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The actor a rule's History line and its acts are recorded under.</summary>
    internal static ActionActor Actor(Guid ruleId) =>
        ActionActor.SystemWorker($"{PrincipalRulePolicy.RecorderId}:{ruleId:D}");

    /// <summary>
    /// One rule one event or fact set off, for one work, with the facts it
    /// was matched on: every trigger of a save is found before any rule acts,
    /// so no rule's act sets off, or stops, another.
    /// </summary>
    internal sealed record Trigger(PrincipalRuleMatch Match, Guid WorkId, string Key, PrincipalRuleFacts Facts, string Name);

    /// <summary>The rules <paramref name="when"/> sets off for one work.</summary>
    internal static IEnumerable<Trigger> WhenTriggers(
        PrincipalWorkflow setting, PrincipalRuleEvent when, Guid workId, PrincipalRuleFacts facts) =>
        PrincipalRulePolicy.MatchWhen(setting, when, facts)
            .Select(match => new Trigger(match, workId, PrincipalRulePolicy.WhenKey(match.Rule.Id, workId), facts, when.ToString()));

    /// <summary>
    /// The rules a fact sets off that <paramref name="before"/> did not hold
    /// and <paramref name="after"/> does, for one work; with no
    /// <paramref name="before"/> (a Case being created) every rule whose fact holds.
    /// </summary>
    internal static IEnumerable<Trigger> IfTriggers(
        PrincipalWorkflow setting, Guid caseId, Guid workId, PrincipalRuleFacts? before, PrincipalRuleFacts after) =>
        (before is null
            ? PrincipalRulePolicy.MatchIfAtCreation(setting, after)
            : PrincipalRulePolicy.MatchIf(setting, before, after))
        .Select(match => new Trigger(match, workId, PrincipalRulePolicy.IfKey(match.Rule.Id, caseId), after, "If"));

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    /// <summary>Runs the rules that begin with <paramref name="when"/> for one work of the Case.</summary>
    internal static async Task RunWhenAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        PrincipalRuleEvent when,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The revision this command's other reads of the Principal use, held
        // to commit; through the Case in one read when the caller's workflow
        // comes without it.
        var setting = PrincipalWorkflow.FromStoredText(
            await CaseReviewGate.HeldWorkflowJsonForCaseAsync(context, workflow, cancellationToken));
        if (!setting.Rules.Any(rule => rule.On && rule.When == when))
        {
            return;
        }

        var caseReference = context.Entry(workflow).Reference(item => item.Case);
        if (!caseReference.IsLoaded)
        {
            await caseReference.LoadAsync(cancellationToken);
        }

        if (await ReadFactsAsync(context, workflow, workId, cancellationToken) is not { } facts)
        {
            return;
        }

        await ApplyAsync(context, workflow, setting, [.. WhenTriggers(setting, when, workId, facts)], now, cancellationToken);
    }

    /// <summary>
    /// Applies a Case's triggers in the order of its Principal's rules, each
    /// run once: a key already taken (by the rule's earlier run, or by any
    /// other line) is never written again, so the event that set the rule
    /// off is never refused for it.
    /// </summary>
    internal static async Task ApplyAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        PrincipalWorkflow setting,
        IReadOnlyList<Trigger> triggers,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (triggers.Count == 0)
        {
            return;
        }

        var position = setting.Rules
            .Select((rule, index) => (rule.Id, index))
            .ToDictionary(item => item.Id, item => item.index);
        var ordered = triggers
            .Select((trigger, index) => (trigger, index))
            .OrderBy(item => position.GetValueOrDefault(item.trigger.Match.Rule.Id, int.MaxValue))
            .ThenBy(item => item.index)
            .Select(item => item.trigger)
            .DistinctBy(trigger => trigger.Key, StringComparer.Ordinal)
            .ToList();
        var keys = ordered.Select(trigger => trigger.Key).ToArray();
        var taken = (await context.CaseWorkflowEvents.AsNoTracking()
                .Where(item => item.CaseId == workflow.CaseId && keys.Contains(item.OperationKey))
                .Select(item => item.OperationKey)
                .ToListAsync(cancellationToken))
            .Concat(context.CaseWorkflowEvents.Local
                .Where(item => item.CaseId == workflow.CaseId && keys.Contains(item.OperationKey))
                .Select(item => item.OperationKey))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var trigger in ordered)
        {
            if (!taken.Add(trigger.Key))
            {
                continue;
            }

            var state = await ReadStateAsync(context, workflow, trigger.WorkId, cancellationToken);
            var plan = PrincipalRulePolicy.Plan(trigger.Match, trigger.Facts, state);
            // What only the store can check (an account's, a contact's, the
            // Review gate's) is checked for every action before any applies.
            if (plan.Applies && await PreCheckAsync(context, workflow, trigger.WorkId, plan, state, cancellationToken) is { } refusal)
            {
                plan = plan with { Actions = [], RefusedBecause = refusal };
            }

            var changed = new Dictionary<string, (string? Before, string? After)>(StringComparer.Ordinal);
            for (var index = 0; index < plan.Actions.Count; index++)
            {
                var stage = workflow.State;
                await ApplyActionAsync(
                    context, workflow, trigger.WorkId, trigger.Match.Rule, plan.Actions[index],
                    $"{trigger.Key}:{index.ToString(CultureInfo.InvariantCulture)}", changed, now, cancellationToken);
                await OpenStageTasksAsync(context, workflow, stage, cancellationToken);
            }

            // A requirement a rule filled is judged at once, as any system
            // write's is, rather than waiting for the next writer.
            if ((changed.ContainsKey(CaseDataFieldNames.InspectionDate) || changed.ContainsKey(CaseDataFieldNames.InHire))
                && workflow.State == nameof(CaseLifecycleState.NotReady)
                && !CaseGarage.Applies(workflow.Case))
            {
                await EfCaseWorkflowStore.MoveOnFromNotReadyAsync(context, workflow, now, cancellationToken);
                await OpenStageTasksAsync(context, workflow, nameof(CaseLifecycleState.NotReady), cancellationToken);
            }

            Record(context, workflow, trigger, plan, changed, now);
        }
    }

    /// <summary>
    /// Every stage a rule moves the Case through opens the tasks waiting for
    /// it, not only the one it ends in.
    /// </summary>
    private static Task OpenStageTasksAsync(
        PegasusDbContext context, CaseWorkflowEntity workflow, string before, CancellationToken cancellationToken) =>
        string.Equals(before, workflow.State, StringComparison.Ordinal)
            ? Task.CompletedTask
            : ScheduledCaseTaskOpener.OpenForAsync(context, workflow.CaseId, workflow.State, cancellationToken);

    /// <summary>
    /// The Case's facts as stored before a save, for one work: what an If
    /// rule compares the save's result with. Null for a Case not stored yet.
    /// </summary>
    internal static async Task<PrincipalRuleFacts?> ReadStoredFactsAsync(
        PegasusDbContext context, Guid caseId, Guid workId, CancellationToken cancellationToken)
    {
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (workflow is null)
        {
            return null;
        }

        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: false)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
        if (snapshot is null)
        {
            return null;
        }

        var outcome = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == workId && item.FieldPath == AssessmentVocabulary.Outcome)
            .Select(item => item.Value)
            .SingleOrDefaultAsync(cancellationToken);
        return Facts(workflow, workId, snapshot, outcome);
    }

    /// <summary>The Case's facts as the save leaves them, for one work; null for a work with no data yet.</summary>
    internal static async Task<PrincipalRuleFacts?> ReadFactsAsync(
        PegasusDbContext context, CaseWorkflowEntity workflow, Guid workId, CancellationToken cancellationToken)
    {
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken);
        if (snapshot is null)
        {
            return null;
        }
        var outcome = await AssessmentValueAsync(context, workId, AssessmentVocabulary.Outcome, cancellationToken);
        return Facts(workflow, workId, snapshot, outcome);
    }

    private static PrincipalRuleFacts Facts(
        CaseWorkflowEntity workflow, Guid workId, CaseDataSnapshotEntity snapshot, string? outcome)
    {
        var data = CaseDataFieldWriter.ReadEditable(snapshot);
        return new(
            CaseTypeCodes.Parse(workflow.Case.Type),
            workId == workflow.CaseId ? CaseWorkKind.Primary : CaseWorkKind.Audit,
            data.ClaimSourceId,
            data.RepairerId,
            outcome,
            CaseInHire.Of(data.InHire),
            snapshot.Work.HistoryCheckPreviousTotalLoss,
            workflow.Case.ImagesComplete,
            workflow.GarageAuthorisedAtUtc is not null);
    }

    /// <summary>An assessment value as this context holds it, saved or not.</summary>
    private static async Task<string?> AssessmentValueAsync(
        PegasusDbContext context, Guid workId, string path, CancellationToken cancellationToken)
    {
        var tracked = context.CaseAssessmentFields.Local
            .SingleOrDefault(item => item.WorkId == workId && item.FieldPath == path);
        if (tracked is not null)
        {
            return context.Entry(tracked).State == EntityState.Deleted ? null : tracked.Value;
        }

        return await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == workId && item.FieldPath == path)
            .Select(item => item.Value)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static async Task<PrincipalRuleCaseState> ReadStateAsync(
        PegasusDbContext context, CaseWorkflowEntity workflow, Guid workId, CancellationToken cancellationToken)
    {
        var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
            .SingleAsync(item => item.WorkId == workId, cancellationToken);
        // Every work holds its own copy of the Case's data, which an action
        // on the work reads, writes and is judged on.
        var primary = snapshot;
        await context.Entry(workflow).Reference(item => item.DueWork).LoadAsync(cancellationToken);
        var heldByRule = false;
        if (workflow.State == nameof(CaseLifecycleState.Held) && workflow.HeldAtUtc is { } heldAt)
        {
            heldByRule = await context.CaseWorkflowEvents.AsNoTracking()
                    .AnyAsync(
                        item => item.CaseId == workflow.CaseId
                            && item.EventType == PrincipalRulePolicy.RunEventType
                            && item.ResultJson != null
                            && item.ResultJson.Contains("\"held\":true")
                            && item.OccurredAtUtc >= heldAt,
                        cancellationToken)
                || context.CaseWorkflowEvents.Local.Any(item =>
                    item.CaseId == workflow.CaseId
                    && item.EventType == PrincipalRulePolicy.RunEventType
                    && item.ResultJson?.Contains("\"held\":true", StringComparison.Ordinal) == true);
        }

        return new(
            Enum.Parse<CaseLifecycleState>(workflow.State),
            workflow.ArchivedAtUtc is not null,
            SetByPerson(snapshot, CaseDataFieldNames.InspectionDate),
            workflow.Case.CorrectedReceivedAtUtc is not null,
            SetByPerson(primary, CaseDataFieldNames.InHire),
            workflow.DueWork?.DueBySetByStaff == true,
            await RecordedOrTouchedAsync(context, workflow.CaseId, workId, AssessmentVocabulary.Outcome, cancellationToken),
            await RecordedOrTouchedAsync(context, workflow.CaseId, workId, AssessmentVocabulary.LegalStatus, cancellationToken),
            // The Claim Source and every detail that goes with it, the Case's own
            // contact overrides included, are changed together or not at all.
            SetByPerson(primary, CaseDataFieldNames.ClaimSourceId)
                || SetByPerson(primary, CaseDataFieldNames.ClaimSourceContactName)
                || SetByPerson(primary, CaseDataFieldNames.ClaimSourceContactTelephone)
                || SetByPerson(primary, CaseDataFieldNames.ClaimSourceContactEmailAddress)
                || primary.ClaimSourceOverrideContactName is not null
                || primary.ClaimSourceOverrideContactTelephone is not null
                || primary.ClaimSourceOverrideContactEmailAddress is not null,
            SetByPerson(primary, CaseDataFieldNames.RepairerId),
            heldByRule,
            Enum.TryParse<CaseLifecycleState>(workflow.PreHoldState, out var preHold) ? preHold : null,
            workflow.AssignedEngineerId is not null);
    }

    /// <summary>
    /// Whether a finding holds any value, whoever recorded it, or a person's
    /// save on the Case ever changed it: a cleared finding leaves no row, so
    /// a clear is told from a value never set only by the History, where a
    /// save's fields before and after differ for the path. A save carries
    /// every field of its work, so a field merely carried along is no touch.
    /// </summary>
    private static async Task<bool> RecordedOrTouchedAsync(
        PegasusDbContext context, Guid caseId, Guid workId, string path, CancellationToken cancellationToken)
    {
        if (await AssessmentValueAsync(context, workId, path, cancellationToken) is not null)
        {
            return true;
        }

        var aggregate = caseId.ToString("D");
        var quoted = $"\"{path}\"";
        var saves = await context.ActionHistory.AsNoTracking()
            .Where(item => item.AggregateType == "case"
                && item.AggregateId == aggregate
                && (item.EventKind == "case_assessment_saved" || item.EventKind == EfCaseWorkspaceStore.EventType)
                && (item.ActorKind == "Staff" || item.ActorKind == "Automation")
                && ((item.BeforeJson != null && item.BeforeJson.Contains(quoted))
                    || (item.AfterJson != null && item.AfterJson.Contains(quoted))))
            .Select(item => new { item.BeforeJson, item.AfterJson })
            .ToListAsync(cancellationToken);
        return saves.Any(save => FieldValue(save.BeforeJson, path) is var before
            && FieldValue(save.AfterJson, path) is var after
            && (before.Written || after.Written)
            && (before.Written != after.Written || !string.Equals(before.Value, after.Value, StringComparison.Ordinal)));
    }

    /// <summary>
    /// A path's value in a save's recorded fields, which name each path the
    /// save wrote with its value, null for a clear; not written where the
    /// save did not name the path.
    /// </summary>
    private static (bool Written, string? Value) FieldValue(string? json, string path)
    {
        if (json is null)
        {
            return (false, null);
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return (false, null);
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (!string.Equals(property.Name, "fields", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in property.Value.EnumerateObject())
                {
                    if (string.Equals(field.Name, path, StringComparison.Ordinal))
                    {
                        return (true, Text(field.Value));
                    }
                }
            }
            else if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in property.Value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
                {
                    string? fieldPath = null;
                    string? value = null;
                    foreach (var part in field.EnumerateObject())
                    {
                        if (string.Equals(part.Name, "path", StringComparison.OrdinalIgnoreCase))
                        {
                            fieldPath = part.Value.ValueKind == JsonValueKind.String ? part.Value.GetString() : null;
                        }
                        else if (string.Equals(part.Name, "value", StringComparison.OrdinalIgnoreCase))
                        {
                            value = Text(part.Value);
                        }
                    }

                    if (string.Equals(fieldPath, path, StringComparison.Ordinal))
                    {
                        return (true, value);
                    }
                }
            }
        }

        return (false, null);

        static string? Text(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => value.GetString(),
            _ => value.GetRawText()
        };
    }

    /// <summary>
    /// The store's own checks of a planned rule, for every action before any
    /// applies: an Engineer's account, a Case's admission to Review, a
    /// contact's role and activity. The reason for the first that fails.
    /// </summary>
    private static async Task<string?> PreCheckAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        PrincipalRulePlan plan,
        PrincipalRuleCaseState state,
        CancellationToken cancellationToken)
    {
        // Each action is checked at the stage the actions before it leave the Case.
        var working = state;
        foreach (var action in plan.Actions)
        {
            var stage = working.State;
            working = PrincipalRulePolicy.After(action, working);
            try
            {
                switch (action.Kind)
                {
                    case PrincipalRuleActionKind.AssignEngineer:
                        CaseEngineerEligibilityPolicy.Require(
                            await EfCaseEngineerEligibility.ReadAsync(context, action.TargetId!.Value, cancellationToken));
                        if (stage == CaseLifecycleState.Review)
                        {
                            await EfCaseWorkflowStore.RequireReviewReadinessAsync(context, workflow, cancellationToken);
                        }
                        break;
                    case PrincipalRuleActionKind.ReturnToReview:
                        await EfCaseWorkflowStore.RequireReviewReadinessAsync(context, workflow, cancellationToken);
                        break;
                    case PrincipalRuleActionKind.SetClaimSource or PrincipalRuleActionKind.SetRepairer:
                        var role = action.Kind == PrincipalRuleActionKind.SetClaimSource ? "claim_source" : "repairer";
                        if (!await context.Organizations.AsNoTracking().AnyAsync(
                                item => item.Id == action.TargetId && item.Active && item.Role == role,
                                cancellationToken))
                        {
                            return ContactNotActiveReason;
                        }
                        break;
                    case PrincipalRuleActionKind.SetRoadworthiness or PrincipalRuleActionKind.SetOutcome
                        when workId != workflow.CaseId && !await IsCurrentWorkAsync(context, workflow.CaseId, workId, cancellationToken):
                        return PrincipalRulePolicy.ClosedReason;
                }
            }
            catch (InvalidOperationException exception)
            {
                // The transition's own refusal words, as staff would read them.
                return exception.Message;
            }
        }

        return null;
    }

    private static async Task<bool> IsCurrentWorkAsync(
        PegasusDbContext context, Guid caseId, Guid workId, CancellationToken cancellationToken) =>
        await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken) == workId;

    /// <summary>The reason a rule gives when its contact is gone or inactive; placeholder words.</summary>
    internal const string ContactNotActiveReason = "The contact is not an active one of that kind.";

    /// <summary>
    /// Whether a person set or cleared a Case datum: a confirmed row (a staff
    /// value or a clear) whose source is not a rule's, or a fact a person
    /// corrected.
    /// </summary>
    private static bool SetByPerson(CaseDataSnapshotEntity snapshot, string fieldName) =>
        snapshot.Fields.Any(field => field.FieldName == fieldName
            && (field.ValueKind == CaseDataCodes.Confirmed || field.SourceKind == CaseDataCodes.StaffCorrection)
            && !IsRules(field));

    private static bool IsRules(CaseDataFieldEntity field) =>
        field.SourceKind == CaseDataCodes.PrincipalSetting && field.PolicyKey == PrincipalRulePolicy.RecorderId;

    private static async Task ApplyActionAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        PrincipalRule rule,
        PrincipalRuleAction action,
        string actionKey,
        Dictionary<string, (string? Before, string? After)> changed,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        switch (action.Kind)
        {
            case PrincipalRuleActionKind.SetInspectionDateToday:
            {
                var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                    .SingleAsync(item => item.WorkId == workId, cancellationToken);
                var today = LondonCalendar.DateAt(now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (WriteFact(snapshot, rule, CaseDataFieldNames.InspectionDate, CaseDataCodes.Date, today) is { } before)
                {
                    changed[CaseDataFieldNames.InspectionDate] = (before, today);
                    await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                        context, workflow.CaseId, workId, CaseReportStaleReasons.AssessmentFactsChanged, now, cancellationToken);
                }
                break;
            }
            case PrincipalRuleActionKind.SetInHire:
            {
                // The work's own copy of the Case's data, as staff on that work's page edit it.
                var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                    .SingleAsync(item => item.WorkId == workId, cancellationToken);
                var value = action.Value == CaseInHire.Yes ? "true" : action.Value == CaseInHire.No ? "false" : null;
                if (value is not null
                    && WriteFact(snapshot, rule, CaseDataFieldNames.InHire, CaseDataCodes.Text, value) is { } before)
                {
                    changed[CaseDataFieldNames.InHire] = (before, value);
                }
                break;
            }
            case PrincipalRuleActionKind.SetDueBy:
            {
                var dueBy = action.Date ?? LondonCalendar.DateAt(now).AddDays(action.Days!.Value);
                // The Due by the Case showed: a form read before this run posts it.
                var before = CaseDuePolicy.Resolve(workflow.DueWork?.DueBy, workflow.Case.AcceptedInspectionDeadline);
                CaseDueWorkScheduler.ApplyStaffDueBy(
                    context, workflow, dueBy, workflow.Case.AcceptedInspectionDeadline, versionBeforeSave: null);
                changed["due_by"] = (
                    before?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    dueBy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                break;
            }
            case PrincipalRuleActionKind.AddCaseTask:
            {
                var task = EfCaseTaskStore.AddConsequenceTask(
                    context,
                    workflow,
                    Actor(rule.Id),
                    viaConnector: false,
                    TaskId(actionKey),
                    action.Text!,
                    actionKey,
                    RuleTaskReason,
                    now);
                changed[$"case_task:{task.Id:D}"] = (null, task.Id.ToString("D"));
                break;
            }
            case PrincipalRuleActionKind.RaiseAlert:
            {
                // An alert the rule raised, with the alert's own History line.
                var alertId = TaskId(actionKey);
                context.CaseAlerts.Add(new()
                {
                    Id = alertId,
                    CaseId = workflow.CaseId,
                    Text = action.Text!,
                    RaisedByRuleId = rule.Id,
                    RaisedAtUtc = now
                });
                context.CaseWorkflowEvents.Add(CaseRecordEvents.Entry(
                    workflow, Actor(rule.Id), RaiseCaseAlert.EventType, actionKey, LineHash(actionKey, action.Text!), action.Text!, now));
                changed[$"case_alert:{alertId:D}"] = (null, alertId.ToString("D"));
                break;
            }
            case PrincipalRuleActionKind.AddCaseNote:
            {
                // A note is its History line; a pin is its own row and line.
                var note = CaseRecordEvents.Entry(
                    workflow, Actor(rule.Id), AddCaseNote.EventType, actionKey, LineHash(actionKey, action.Text!), action.Text!, now);
                context.CaseWorkflowEvents.Add(note);
                if (action.Pin)
                {
                    context.CaseNotePins.Add(new()
                    {
                        NoteId = note.Id,
                        CaseId = workflow.CaseId,
                        PinnedByRuleId = rule.Id,
                        PinnedAtUtc = now
                    });
                    var pinKey = $"{actionKey}:pin";
                    context.CaseWorkflowEvents.Add(CaseRecordEvents.Entry(
                        workflow, Actor(rule.Id), SetCaseNotePin.PinnedEventType, pinKey, LineHash(pinKey, action.Text!), action.Text!, now));
                }
                changed[$"case_note:{note.Id:D}"] = (null, action.Pin ? "pinned" : note.Id.ToString("D"));
                break;
            }
            case PrincipalRuleActionKind.NotifyEngineer:
            {
                // The Case's Engineer, as an assignment earlier in the rule may have made it.
                var engineerId = workflow.AssignedEngineerId
                    ?? throw new InvalidOperationException("The rule's plan let a Case with no Engineer be notified.");
                context.Set<StaffNotificationEntity>().Add(new()
                {
                    Id = TaskId(actionKey),
                    StaffId = engineerId,
                    CaseId = workflow.CaseId,
                    Reference = workflow.Case.Reference,
                    Registration = null,
                    Cause = nameof(StaffNotificationCause.PrincipalRule),
                    Route = StaffNotificationPolicy.CaseRoute(workflow.CaseId),
                    ActorSubjectId = null,
                    RaisedAtUtc = now
                });
                changed["notified_engineer"] = (null, engineerId.ToString("D"));
                break;
            }
            case PrincipalRuleActionKind.PlaceOnHold:
            {
                await context.Entry(workflow).Reference(item => item.DueWork).LoadAsync(cancellationToken);
                var beforeJson = JsonSerializer.Serialize(new { workflow.State }, JsonOptions);
                EfCaseWorkflowStore.PlaceHold(workflow, now, reviewOn: null, action.Text!);
                workflow.StateEnteredAtUtc = now;
                NativeEvent(context, workflow, rule, actionKey, "case_held", action.Text!, beforeJson, now);
                changed["held"] = (null, action.Text);
                break;
            }
            case PrincipalRuleActionKind.ReleaseHold:
            {
                await context.Entry(workflow).Reference(item => item.DueWork).LoadAsync(cancellationToken);
                var beforeJson = JsonSerializer.Serialize(new { workflow.State }, JsonOptions);
                var previous = EfCaseWorkflowStore.LiftHold(workflow, now);
                NativeEvent(context, workflow, rule, actionKey, "case_hold_released", RuleReleaseReason, beforeJson, now);
                if (previous == CaseLifecycleState.NotReady && !CaseGarage.Applies(workflow.Case))
                {
                    await EfCaseWorkflowStore.MoveOnFromNotReadyAsync(context, workflow, now, cancellationToken);
                }
                changed["released"] = (null, previous.ToString());
                break;
            }
            case PrincipalRuleActionKind.SetReceivedDateToday:
            {
                var caseEntity = workflow.Case;
                var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                    .SingleAsync(item => item.WorkId == workflow.CaseId, cancellationToken);
                var today = LondonCalendar.DateAt(now);
                var before = CaseDataPolicy.ReceivedDate(
                    caseEntity.CorrectedReceivedAtUtc ?? snapshot.OriginReceivedAtUtc, caseEntity.CreatedAtUtc);
                if (before != today)
                {
                    caseEntity.CorrectedReceivedAtUtc = CaseDataPolicy.CorrectedReceivedAt(
                        today, snapshot.OriginReceivedAtUtc, caseEntity.CreatedAtUtc);
                    changed["received_date"] = (
                        before.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    // Every report prints it, the Inspection's and the Audit's.
                    foreach (var work in await context.CaseWorks.AsNoTracking()
                                 .Where(item => item.CaseId == workflow.CaseId)
                                 .Select(item => item.Id)
                                 .ToListAsync(cancellationToken))
                    {
                        await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                            context, workflow.CaseId, work, CaseReportStaleReasons.AssessmentFactsChanged, now, cancellationToken);
                    }
                }
                break;
            }
            case PrincipalRuleActionKind.SetClaimSource:
            case PrincipalRuleActionKind.SetRepairer:
            {
                var claimSource = action.Kind == PrincipalRuleActionKind.SetClaimSource;
                var organization = await context.Organizations.AsNoTracking()
                    .SingleAsync(item => item.Id == action.TargetId, cancellationToken);
                var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                    .SingleAsync(item => item.WorkId == workId, cancellationToken);
                var version = organization.Version.ToString(CultureInfo.InvariantCulture);
                var idField = claimSource ? CaseDataFieldNames.ClaimSourceId : CaseDataFieldNames.RepairerId;
                if (WriteFact(snapshot, rule, idField, CaseDataCodes.Text, organization.Id.ToString("D")) is { } before)
                {
                    changed[idField] = (before, organization.Id.ToString("D"));
                    WriteFact(snapshot, rule, claimSource ? CaseDataFieldNames.ClaimSourceVersion : CaseDataFieldNames.RepairerVersion,
                        CaseDataCodes.Integer, version);
                    WriteFact(snapshot, rule, claimSource ? CaseDataFieldNames.ClaimSourceName : CaseDataFieldNames.RepairerName,
                        CaseDataCodes.Text, organization.Name);
                    if (claimSource)
                    {
                        // The new source's details replace the old one's whole:
                        // a detail it has not got is cleared, never left over.
                        ReplaceFact(context, snapshot, rule, CaseDataFieldNames.ClaimSourceContactName, null);
                        ReplaceFact(context, snapshot, rule, CaseDataFieldNames.ClaimSourceContactTelephone, organization.Telephone);
                        ReplaceFact(context, snapshot, rule, CaseDataFieldNames.ClaimSourceContactEmailAddress, organization.Email);
                    }
                }
                break;
            }
            case PrincipalRuleActionKind.SetRoadworthiness:
            case PrincipalRuleActionKind.SetOutcome:
            {
                var path = action.Kind == PrincipalRuleActionKind.SetOutcome
                    ? AssessmentVocabulary.Outcome
                    : AssessmentVocabulary.LegalStatus;
                // Only where nothing is recorded and no person ever wrote it:
                // a fill, never the coupled write, so no salvage value or
                // contract sum is set or cleared.
                AssessmentFieldWriter.Write(
                    context, workId, null, path, action.Value!,
                    ActorKind.Automation, PrincipalRulePolicy.RecorderId, now);
                changed[path] = (null, action.Value);
                await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                    context, workflow.CaseId, workId, CaseReportStaleReasons.AssessmentFactsChanged, now, cancellationToken);
                break;
            }
            case PrincipalRuleActionKind.AssignEngineer:
            {
                var fromReview = workflow.State == nameof(CaseLifecycleState.Review);
                var beforeJson = JsonSerializer.Serialize(new { workflow.State, workflow.AssignedEngineerId }, JsonOptions);
                var profiles = await EfStaffAccountQueries.ListSignOffEngineersAsync(context, cancellationToken);
                var beforeSignOff = CaseSignOffEngineerResolver.Resolve(
                    workflow.SignOffEngineerId, workflow.AssignedEngineerId, profiles)?.StaffId;
                workflow.AssignedEngineerId = action.TargetId;
                workflow.SignOffEngineerId = CaseSignOffEngineerResolver.Resolve(
                    workflow.SignOffEngineerId, action.TargetId, profiles)?.StaffId;
                workflow.State = nameof(CaseLifecycleState.ReportPreparation);
                if (fromReview)
                {
                    workflow.StateEnteredAtUtc = now;
                }
                if (CaseReportFreshness.ClassifySignatory(beforeSignOff, workflow.SignOffEngineerId) is { IsStale: true } freshness)
                {
                    await EfCaseReportGenerationStore.MarkStaleAsync(
                        context, workflow.CaseId, freshness.ReasonCode!, now, cancellationToken);
                }
                var name = await context.Users.AsNoTracking()
                    .Where(item => item.Id == action.TargetId)
                    .Select(item => item.UserName)
                    .SingleOrDefaultAsync(cancellationToken);
                // The native line every reader of an assignment reads, First sent to Engineer included.
                NativeEvent(context, workflow, rule, actionKey, "state_ReportPreparation", $"Assigned to {name}", beforeJson, now);
                changed["assigned_engineer"] = (null, action.TargetId!.Value.ToString("D"));
                break;
            }
            case PrincipalRuleActionKind.ReturnToReview:
            {
                var beforeJson = JsonSerializer.Serialize(new { workflow.State }, JsonOptions);
                workflow.State = nameof(CaseLifecycleState.Review);
                workflow.StateEnteredAtUtc = now;
                CaseChaseState.Stop(workflow);
                NativeEvent(context, workflow, rule, actionKey, "case_returned_to_review", RuleReturnReason, beforeJson, now);
                changed["returned_to_review"] = (null, nameof(CaseLifecycleState.Review));
                break;
            }
            default:
                // The validator refuses an action this release does not carry out.
                throw new InvalidOperationException($"The rule action {action.Kind} is not carried out by this release.");
        }
    }

    /// <summary>The reason a rule's task records; placeholder words until the operator gives them.</summary>
    internal const string RuleTaskReason = "Added by a rule of the Principal's";

    /// <summary>The reason a rule's return to Review records; placeholder words.</summary>
    internal const string RuleReturnReason = "Returned to Review by a rule of the Principal's";

    /// <summary>The reason a rule's release records; placeholder words.</summary>
    internal const string RuleReleaseReason = "Released by a rule of the Principal's";

    /// <summary>
    /// The native line of a transition a rule makes, as the command's own
    /// would be, in the rule's name and with its own Case version, so every
    /// reader of that transition (activity counts, report evidence checks)
    /// reads it.
    /// </summary>
    private static void NativeEvent(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        PrincipalRule rule,
        string actionKey,
        string eventType,
        string reason,
        string beforeJson,
        DateTimeOffset now)
    {
        var beforeVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        var afterJson = JsonSerializer.Serialize(new { workflow.State, workflow.AssignedEngineerId }, JsonOptions);
        EfCaseWorkflowStore.AddEvent(
            context,
            workflow,
            Actor(rule.Id),
            actionKey,
            reason,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(afterJson))),
            eventType,
            beforeVersion,
            workflow.Version,
            now,
            beforeJson,
            afterJson);
    }

    /// <summary>
    /// Writes a rule's value as the work's fact for <paramref name="fieldName"/>,
    /// over a fact Pegasus filled, never over a person's value or clear.
    /// Returns the value before, or null when nothing changed.
    /// </summary>
    /// <summary>
    /// Writes a detail that goes with a contact a rule chose, or, when the
    /// contact has none, removes the detail the work held (never one a person set).
    /// </summary>
    private static void ReplaceFact(
        PegasusDbContext context, CaseDataSnapshotEntity snapshot, PrincipalRule rule, string fieldName, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            WriteFact(snapshot, rule, fieldName, CaseDataCodes.Text, value);
            return;
        }

        if (!SetByPerson(snapshot, fieldName)
            && snapshot.Fields.SingleOrDefault(item => item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Fact) is { } fact)
        {
            snapshot.Fields.Remove(fact);
            context.CaseDataFields.Remove(fact);
        }
    }

    private static string? WriteFact(
        CaseDataSnapshotEntity snapshot, PrincipalRule rule, string fieldName, string valueType, string value)
    {
        if (SetByPerson(snapshot, fieldName))
        {
            return null;
        }

        var fact = snapshot.Fields.SingleOrDefault(item => item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Fact);
        if (fact?.Value == value)
        {
            return null;
        }

        var before = fact?.Value ?? string.Empty;
        if (fact is null)
        {
            snapshot.Fields.Add(new()
            {
                WorkId = snapshot.WorkId,
                Snapshot = snapshot,
                FieldName = fieldName,
                ValueKind = CaseDataCodes.Fact,
                ValueType = valueType,
                Value = value,
                SourceKind = CaseDataCodes.PrincipalSetting,
                SourceIdentity = rule.Id.ToString("D"),
                SourceLabel = PrincipalRulePolicy.RecorderId,
                PolicyKey = PrincipalRulePolicy.RecorderId,
                PolicyVersion = 1
            });
        }
        else
        {
            fact.Value = value;
            fact.ValueType = valueType;
            fact.SourceKind = CaseDataCodes.PrincipalSetting;
            fact.SourceIdentity = rule.Id.ToString("D");
            fact.SourceLabel = PrincipalRulePolicy.RecorderId;
            fact.PolicyKey = PrincipalRulePolicy.RecorderId;
            fact.PolicyVersion = 1;
        }

        return before;
    }

    private static string LineHash(string key, string words) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{key}\n{words}")));

    private static Guid TaskId(string runKey)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes($"principal-rule-task:{runKey}"), hash);
        return new Guid(hash[..16]);
    }

    /// <summary>
    /// The run's one History line, by the rule, under the run's key: its own
    /// Case version, the facts it filled (so a Save prepared before it keeps
    /// them), and whether it placed a hold (so only its hold is released by a rule).
    /// </summary>
    private static void Record(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Trigger run,
        PrincipalRulePlan plan,
        IReadOnlyDictionary<string, (string? Before, string? After)> changed,
        DateTimeOffset now)
    {
        var rule = run.Match.Rule;
        var runKey = run.Key;
        var actor = Actor(rule.Id);
        // The rule as it stood when it ran, so the line still explains the
        // run after the rule is edited or removed.
        using var asStored = JsonDocument.Parse(
            PrincipalWorkflow.ToStoredText(new(PrincipalWorkflow.CurrentVersion, [], [rule]))!);
        var resultJson = JsonSerializer.Serialize(
            new
            {
                RuleId = rule.Id,
                Trigger = run.Name,
                run.WorkId,
                Rule = asStored.RootElement,
                MatchedOn = run.Facts,
                Applied = plan.Applies,
                plan.RefusedBecause,
                // The Case data it filled, which a form read before the run
                // and posted blank does not clear (CaseWorkspacePolicy.KeepSystemCaseDataFills).
                Facts = changed.Keys.Where(key => key is CaseDataFieldNames.InspectionDate
                    or CaseDataFieldNames.InHire
                    or CaseDataFieldNames.ClaimSourceId
                    or CaseDataFieldNames.RepairerId).ToArray(),
                // The assessment values it filled, each with its value before,
                // which a form read before the run keeps
                // (CaseWorkspacePolicy.KeepSystemFills).
                Filled = changed
                    .Where(item => item.Key is AssessmentVocabulary.Outcome or AssessmentVocabulary.LegalStatus)
                    .ToDictionary(item => item.Key, item => item.Value.Before),
                // The Case's dates it changed, each with the date shown before,
                // which a form read before the run posts and does not mean.
                ReceivedDate = changed.TryGetValue("received_date", out var received)
                    ? new { Before = ParseDate(received.Before) }
                    : null,
                DueBy = changed.TryGetValue("due_by", out var due)
                    ? new { Before = ParseDate(due.Before) }
                    : null,
                ReplacedInspectionDate = changed.TryGetValue(CaseDataFieldNames.InspectionDate, out var date)
                    && DateOnly.TryParseExact(date.Before, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var replaced)
                    ? replaced
                    : (DateOnly?)null,
                Held = changed.ContainsKey("held"),
                Changed = changed.ToDictionary(item => item.Key, item => new { item.Value.Before, item.Value.After })
            },
            JsonOptions);
        var beforeVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = PrincipalRulePolicy.RunEventType,
            OperationKey = runKey,
            RequestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(resultJson))),
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = "[]",
            Reason = PrincipalRulePolicy.Reason(plan),
            OccurredAtUtc = now,
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version,
            ResultJson = resultJson
        });
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = workflow.CaseId.ToString("D"),
            EventKind = PrincipalRulePolicy.RunEventType,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = "[]",
            OccurredAtUtc = now,
            Outcome = plan.Applies ? "Succeeded" : "Refused",
            CorrelationId = runKey,
            Reason = PrincipalRulePolicy.Reason(plan),
            BeforeJson = null,
            AfterJson = resultJson,
            PolicyVersion = $"principal-workflow/v{PrincipalWorkflow.CurrentVersion}"
        });
    }
}
