using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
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

    /// <summary>The Principal's workflow, read in the caller's transaction; the standard for none.</summary>
    internal static async Task<PrincipalWorkflow> ReadWorkflowAsync(
        PegasusDbContext context, Guid principalId, CancellationToken cancellationToken)
    {
        var stored = await context.Principals.AsNoTracking()
            .Where(item => item.Id == principalId)
            .Select(item => item.WorkflowJson)
            .SingleOrDefaultAsync(cancellationToken);
        return PrincipalWorkflow.FromStoredText(stored);
    }

    /// <summary>Runs the rules that begin with <paramref name="when"/> for one work of the Case.</summary>
    internal static async Task RunWhenAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        PrincipalRuleEvent when,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var workflowSetting = await ReadWorkflowAsync(context, workflow.Case.PrincipalId, cancellationToken);
        if (!workflowSetting.Rules.Any(rule => rule.On && rule.When == when))
        {
            return;
        }

        if (await ReadFactsAsync(context, workflow, workId, cancellationToken) is not { } facts)
        {
            return;
        }

        var matches = PrincipalRulePolicy.MatchWhen(workflowSetting, when, facts);
        await RunAsync(
            context, workflow, workId, matches, match => PrincipalRulePolicy.WhenKey(match.Rule.Id, workId),
            facts, when.ToString(), now, cancellationToken);
    }

    /// <summary>
    /// Runs the rules that begin with a fact which <paramref name="before"/>
    /// did not hold and the Case holds now; with no <paramref name="before"/>
    /// (a Case being created) every rule whose fact holds now.
    /// </summary>
    internal static async Task RunIfAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        PrincipalRuleFacts? before,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var workflowSetting = await ReadWorkflowAsync(context, workflow.Case.PrincipalId, cancellationToken);
        if (!workflowSetting.Rules.Any(rule => rule.On && rule.BeginsWithIf))
        {
            return;
        }

        var workId = await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
        if (await ReadFactsAsync(context, workflow, workId, cancellationToken) is not { } after)
        {
            return;
        }

        var matches = before is null
            ? PrincipalRulePolicy.MatchIfAtCreation(workflowSetting, after)
            : PrincipalRulePolicy.MatchIf(workflowSetting, before, after);
        await RunAsync(
            context, workflow, workId, matches, match => PrincipalRulePolicy.IfKey(match.Rule.Id, workflow.CaseId),
            after, "If", now, cancellationToken);
    }

    /// <summary>Whether a Principal has any rule beginning with a fact; a cheap check before reading facts.</summary>
    internal static async Task<bool> HasIfRulesAsync(
        PegasusDbContext context, Guid principalId, CancellationToken cancellationToken) =>
        (await ReadWorkflowAsync(context, principalId, cancellationToken)).Rules.Any(rule => rule.On && rule.BeginsWithIf);

    private static async Task RunAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        IReadOnlyList<PrincipalRuleMatch> matches,
        Func<PrincipalRuleMatch, string> keyOf,
        PrincipalRuleFacts facts,
        string trigger,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (matches.Count == 0)
        {
            return;
        }

        // The rules that have already run here, in one read, with any this
        // command has already recorded but not saved.
        var keys = matches.Select(keyOf).ToArray();
        var ran = (await context.CaseWorkflowEvents.AsNoTracking()
                .Where(item => item.CaseId == workflow.CaseId && keys.Contains(item.OperationKey))
                .Select(item => item.OperationKey)
                .ToListAsync(cancellationToken))
            .Concat(context.CaseWorkflowEvents.Local
                .Where(item => item.CaseId == workflow.CaseId && keys.Contains(item.OperationKey))
                .Select(item => item.OperationKey))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var match in matches)
        {
            var key = keyOf(match);
            if (ran.Contains(key))
            {
                continue;
            }

            var state = await ReadStateAsync(context, workflow, workId, cancellationToken);
            var plan = PrincipalRulePolicy.Plan(match, facts, state);
            var changed = new Dictionary<string, (string? Before, string? After)>(StringComparer.Ordinal);
            if (plan.Applies)
            {
                foreach (var action in plan.Actions)
                {
                    await ApplyAsync(context, workflow, workId, match.Rule, action, key, changed, now, cancellationToken);
                }
            }

            Record(context, workflow, match.Rule, plan, key, trigger, changed, now);
            ran.Add(key);
        }
    }

    /// <summary>
    /// The Case's facts as stored before a save, for its current work: what
    /// an If rule compares the save's result with. Null for a Case not stored yet.
    /// </summary>
    internal static async Task<PrincipalRuleFacts?> ReadStoredFactsAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken)
    {
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (workflow is null)
        {
            return null;
        }

        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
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
            SetByPerson(snapshot, CaseDataFieldNames.InHire),
            workflow.DueWork?.DueBySetByStaff == true,
            OutcomeRecordedOrTouchedByPerson: true,
            RoadworthinessRecordedOrTouchedByPerson: true,
            SetByPerson(snapshot, CaseDataFieldNames.ClaimSourceId),
            SetByPerson(snapshot, CaseDataFieldNames.RepairerId),
            heldByRule);
    }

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

    private static async Task ApplyAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        PrincipalRule rule,
        PrincipalRuleAction action,
        string runKey,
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
                var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                    .SingleAsync(item => item.WorkId == workflow.CaseId, cancellationToken);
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
                var before = workflow.DueWork?.DueBy;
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
                    TaskId(runKey),
                    action.Text!,
                    $"{runKey}:task",
                    RuleTaskReason,
                    now);
                changed["case_task"] = (null, task.Id.ToString("D"));
                break;
            }
            case PrincipalRuleActionKind.PlaceOnHold:
            {
                await context.Entry(workflow).Reference(item => item.DueWork).LoadAsync(cancellationToken);
                EfCaseWorkflowStore.PlaceHold(workflow, now, reviewOn: null, action.Text!);
                workflow.StateEnteredAtUtc = now;
                changed["held"] = (null, action.Text);
                break;
            }
            case PrincipalRuleActionKind.ReleaseHold:
            {
                await context.Entry(workflow).Reference(item => item.DueWork).LoadAsync(cancellationToken);
                var previous = EfCaseWorkflowStore.LiftHold(workflow, now);
                if (previous == CaseLifecycleState.NotReady && !CaseGarage.Applies(workflow.Case))
                {
                    await EfCaseWorkflowStore.MoveOnFromNotReadyAsync(context, workflow, now, cancellationToken);
                }
                changed["released"] = (null, previous.ToString());
                break;
            }
            default:
                // The validator refuses an action this release does not carry out.
                throw new InvalidOperationException($"The rule action {action.Kind} is not carried out by this release.");
        }
    }

    /// <summary>The reason a rule's task records; placeholder words until the operator gives them.</summary>
    internal const string RuleTaskReason = "Added by a rule of the Principal's";

    /// <summary>
    /// Writes a rule's value as the work's fact for <paramref name="fieldName"/>,
    /// over a fact Pegasus filled, never over a person's value or clear.
    /// Returns the value before, or null when nothing changed.
    /// </summary>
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
        PrincipalRule rule,
        PrincipalRulePlan plan,
        string runKey,
        string trigger,
        IReadOnlyDictionary<string, (string? Before, string? After)> changed,
        DateTimeOffset now)
    {
        var actor = Actor(rule.Id);
        var resultJson = JsonSerializer.Serialize(
            new
            {
                RuleId = rule.Id,
                Trigger = trigger,
                Applied = plan.Applies,
                plan.RefusedBecause,
                Facts = changed.Keys.Where(key => key is CaseDataFieldNames.InspectionDate or CaseDataFieldNames.InHire).ToArray(),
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
