using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Where every writer's save meets a Principal's rules, so no writer needs to
/// know about them. Before the save, in its transaction and under the lock of
/// each Case of a Principal with rules, it notes what the save does to that
/// Case (a stage reached, the Case created, a Current repair specification
/// completed, the facts an If rule begins with, each for the work it is
/// about). After the save it finds every rule those set off, on the facts as
/// the save leaves them, before any rule acts; then it runs them in the order
/// of the Principal's rules. A save that touches no Case costs nothing; one
/// whose Cases and Principals the context already tracks costs nothing more;
/// any other costs one read of the Principals with a workflow.
/// </summary>
internal static class PrincipalRuleSaveHook
{
    /// <summary>What one save did to one Case of a Principal with rules, noted before it.</summary>
    internal sealed record PendingCase(
        Guid CaseId,
        PrincipalWorkflow Setting,
        bool Created,
        IReadOnlyList<PrincipalRuleEvent> Stages,
        IReadOnlyDictionary<Guid, bool> SpecificationCompleteBefore,
        IReadOnlyDictionary<Guid, PrincipalRuleFacts> FactsBefore);

    /// <summary>What one save touched, from the tracker alone, and the workflows that may apply to it.</summary>
    internal sealed record Touched(
        HashSet<Guid> CaseIds,
        HashSet<Guid> WorkIds,
        List<Guid> Created,
        List<(Guid CaseId, string State)> StageMoves,
        IReadOnlyDictionary<Guid, PrincipalWorkflow> Workflows);

    /// <summary>
    /// What the save touches, when any Principal has a rule that is on; null
    /// otherwise. Reads nothing when the save touches no Case, and one small
    /// read of the Principals with a workflow when it does.
    /// </summary>
    internal static async Task<Touched?> TouchedAsync(PegasusDbContext context, CancellationToken cancellationToken)
    {
        context.ChangeTracker.DetectChanges();
        var workIds = new HashSet<Guid>();
        var caseIds = new HashSet<Guid>();
        var created = new List<Guid>();
        var stageMoves = new List<(Guid CaseId, string State)>();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached)
            {
                continue;
            }

            switch (entry.Entity)
            {
                case CaseWorkflowEntity workflow when entry.State == EntityState.Added:
                    created.Add(workflow.CaseId);
                    caseIds.Add(workflow.CaseId);
                    break;
                case CaseWorkflowEntity workflow:
                    caseIds.Add(workflow.CaseId);
                    var state = entry.Property(nameof(CaseWorkflowEntity.State));
                    if (state.IsModified && !Equals(state.OriginalValue, state.CurrentValue))
                    {
                        stageMoves.Add((workflow.CaseId, workflow.State));
                    }
                    break;
                case CaseEntity caseEntity:
                    caseIds.Add(caseEntity.Id);
                    break;
                case CaseDataFieldEntity field:
                    workIds.Add(field.WorkId);
                    break;
                case CaseAssessmentFieldEntity field:
                    workIds.Add(field.WorkId);
                    break;
                case CaseWorkEntity work:
                    workIds.Add(work.Id);
                    caseIds.Add(work.CaseId);
                    break;
                case CaseRepairSpecificationEntity specification:
                    workIds.Add(specification.WorkId);
                    break;
                case CaseEstimateLineEntity line:
                    workIds.Add(line.WorkId);
                    break;
            }
        }

        if (workIds.Count == 0 && caseIds.Count == 0)
        {
            return null;
        }

        // What the save already holds usually settles it with no read: each
        // touched work's Case, each Case's Principal and that Principal's
        // workflow, as this context tracks them.
        var trackedWorks = context.ChangeTracker.Entries<CaseWorkEntity>()
            .ToDictionary(entry => entry.Entity.Id, entry => entry.Entity.CaseId);
        var trackedCases = context.ChangeTracker.Entries<CaseEntity>()
            .ToDictionary(entry => entry.Entity.Id, entry => entry.Entity.PrincipalId);
        var trackedPrincipals = context.ChangeTracker.Entries<PrincipalEntity>()
            .ToDictionary(entry => entry.Entity.Id, entry => entry.Entity.WorkflowJson);
        var resolved = workIds.All(trackedWorks.ContainsKey)
            && caseIds.Concat(workIds.Select(id => trackedWorks[id])).All(trackedCases.ContainsKey)
            && caseIds.Concat(workIds.Select(id => trackedWorks[id]))
                .Select(id => trackedCases[id])
                .All(trackedPrincipals.ContainsKey);
        var stored = resolved
            ? trackedPrincipals
                .Where(pair => pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value)
            // Otherwise one read of the few Principals that carry a workflow.
            : (await context.Principals.AsNoTracking()
                    .Where(item => item.WorkflowJson != null)
                    .Select(item => new { item.Id, item.WorkflowJson })
                    .ToListAsync(cancellationToken))
                .ToDictionary(row => row.Id, row => row.WorkflowJson);
        // A revision this command's Review gate judged by is the one its rules
        // run by, whatever the context loaded earlier or reads now.
        foreach (var (id, json) in context.HeldWorkflowJson.Current(context))
        {
            stored[id] = json;
        }
        var workflows = new Dictionary<Guid, PrincipalWorkflow>();
        foreach (var (id, json) in stored)
        {
            var workflow = PrincipalWorkflow.FromStoredText(json);
            if (workflow.Rules.Any(rule => rule.On))
            {
                workflows[id] = workflow;
            }
        }

        return workflows.Count == 0 ? null : new(caseIds, workIds, created, stageMoves, workflows);
    }

    /// <summary>
    /// Locks each Case of a Principal with rules that the save touches, and
    /// notes, as stored before the save, only what that Principal's rules
    /// begin with. Runs inside the save's transaction.
    /// </summary>
    internal static async Task<IReadOnlyList<PendingCase>> CollectAsync(
        PegasusDbContext context, Touched touched, CancellationToken cancellationToken)
    {
        var caseIds = new HashSet<Guid>(touched.CaseIds);
        var workCases = new Dictionary<Guid, Guid>();
        foreach (var work in context.ChangeTracker.Entries<CaseWorkEntity>())
        {
            workCases[work.Entity.Id] = work.Entity.CaseId;
        }
        var unknownWorks = touched.WorkIds.Where(id => !workCases.ContainsKey(id)).ToArray();
        if (unknownWorks.Length > 0)
        {
            foreach (var work in await context.CaseWorks.AsNoTracking()
                         .Where(item => unknownWorks.Contains(item.Id))
                         .Select(item => new { item.Id, item.CaseId })
                         .ToListAsync(cancellationToken))
            {
                workCases[work.Id] = work.CaseId;
            }
        }
        caseIds.UnionWith(workCases.Values);

        // Each Case's Principal: a Case this save creates is not stored yet.
        var principals = context.ChangeTracker.Entries<CaseEntity>()
            .Where(entry => caseIds.Contains(entry.Entity.Id))
            .ToDictionary(entry => entry.Entity.Id, entry => entry.Entity.PrincipalId);
        var unknownCases = caseIds.Where(id => !principals.ContainsKey(id)).ToArray();
        if (unknownCases.Length > 0)
        {
            foreach (var row in await context.Cases.AsNoTracking()
                         .Where(item => unknownCases.Contains(item.Id))
                         .Select(item => new { item.Id, item.PrincipalId })
                         .ToListAsync(cancellationToken))
            {
                principals[row.Id] = row.PrincipalId;
            }
        }

        var pending = new List<PendingCase>();
        var created = touched.Created.ToHashSet();
        var ordered = caseIds.Where(principals.ContainsKey).Order().ToArray();
        // Each Case's own lock, before anything is read of it: a competing
        // writer waits, and reads what this one commits.
        foreach (var caseId in ordered.Where(id => !created.Contains(id) && touched.Workflows.ContainsKey(principals[id])))
        {
            await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
        }

        // The Principals' workflows read again, held until this save commits:
        // a Principal's save lands wholly before this one or wholly after it.
        var settings = await HeldWorkflowsAsync(
            context, [.. ordered.Select(id => principals[id]).Distinct()], touched.Workflows, cancellationToken);
        foreach (var caseId in ordered)
        {
            if (!settings.TryGetValue(principals[caseId], out var setting))
            {
                continue;
            }

            var isNew = created.Contains(caseId);
            if (!isNew && !touched.Workflows.ContainsKey(principals[caseId]))
            {
                await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, caseId, cancellationToken);
            }

            var on = setting.Rules.Where(rule => rule.On).ToArray();
            var stages = on.Any(rule => rule.When is { } begins && IsStage(begins))
                ? touched.StageMoves
                    .Where(move => move.CaseId == caseId)
                    .Select(move => StageEvent(move.State))
                    .OfType<PrincipalRuleEvent>()
                    .Where(stage => on.Any(rule => rule.When == stage))
                    .ToList()
                : [];
            var works = workCases.Where(pair => pair.Value == caseId).Select(pair => pair.Key).ToHashSet();

            var specificationBefore = new Dictionary<Guid, bool>();
            if (!isNew && on.Any(rule => rule.When == PrincipalRuleEvent.RepairSpecificationComplete))
            {
                foreach (var workId in works)
                {
                    specificationBefore[workId] = await SpecificationCompleteBeforeAsync(context, workId, cancellationToken);
                }
            }

            var factsBefore = new Dictionary<Guid, PrincipalRuleFacts>();
            if (!isNew && on.Any(rule => rule.BeginsWithIf))
            {
                // Every work the save touched, and the Current one, whose facts
                // a save of the Case alone (its images, its garage) changes.
                works.Add(await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken));
                foreach (var workId in works)
                {
                    if (await PrincipalRuleRunner.ReadStoredFactsAsync(context, caseId, workId, cancellationToken) is { } facts)
                    {
                        factsBefore[workId] = facts;
                    }
                }
            }

            if (isNew || stages.Count > 0 || specificationBefore.Count > 0 || factsBefore.Count > 0)
            {
                pending.Add(new(caseId, setting, isNew, stages, specificationBefore, factsBefore));
            }
        }

        return pending;
    }

    /// <summary>
    /// After the save: every rule the save set off, found on the facts as the
    /// save leaves them before any rule acts, then run Case by Case in the
    /// order of the Principal's rules.
    /// </summary>
    internal static async Task RunAsync(
        PegasusDbContext context, IReadOnlyList<PendingCase> pending, CancellationToken cancellationToken)
    {
        var now = TimeProvider.System.GetUtcNow();
        var found = new List<(CaseWorkflowEntity Workflow, PrincipalWorkflow Setting, List<PrincipalRuleRunner.Trigger> Triggers)>();
        foreach (var item in pending)
        {
            var workflow = await context.CaseWorkflows
                .Include(entity => entity.Case)
                .SingleOrDefaultAsync(entity => entity.CaseId == item.CaseId, cancellationToken);
            if (workflow is null
                || (item.Created && (workflow.OriginalCaseId is not null || workflow.Case.Type == CaseTypeCodes.Triage)))
            {
                // A Correct principal replacement copies its facts; a Triage has no workflow of rules.
                continue;
            }

            var triggers = new List<PrincipalRuleRunner.Trigger>();
            if (item.Created)
            {
                var currentWork = await CaseWorkScope.CurrentIdAsync(context, item.CaseId, cancellationToken);
                if (await PrincipalRuleRunner.ReadFactsAsync(context, workflow, item.CaseId, cancellationToken) is { } primary)
                {
                    triggers.AddRange(PrincipalRuleRunner.WhenTriggers(
                        item.Setting, PrincipalRuleEvent.CaseCreated, item.CaseId, primary));
                }
                if (await PrincipalRuleRunner.ReadFactsAsync(context, workflow, currentWork, cancellationToken) is { } current)
                {
                    triggers.AddRange(PrincipalRuleRunner.IfTriggers(item.Setting, item.CaseId, currentWork, null, current));
                }
            }

            // A stage is the current work's: once an Audit exists the Case
            // passes its stages again for it, and a stage rule runs again.
            if (item.Stages.Count > 0)
            {
                var stageWork = await CaseWorkScope.CurrentIdAsync(context, item.CaseId, cancellationToken);
                if (await PrincipalRuleRunner.ReadFactsAsync(context, workflow, stageWork, cancellationToken) is { } stageFacts)
                {
                    foreach (var stage in item.Stages)
                    {
                        triggers.AddRange(PrincipalRuleRunner.WhenTriggers(item.Setting, stage, stageWork, stageFacts));
                    }
                }
            }

            foreach (var (workId, before) in item.SpecificationCompleteBefore)
            {
                if (!before
                    && await SpecificationCompleteAsync(context, workId, cancellationToken)
                    && await PrincipalRuleRunner.ReadFactsAsync(context, workflow, workId, cancellationToken) is { } workFacts)
                {
                    triggers.AddRange(PrincipalRuleRunner.WhenTriggers(
                        item.Setting, PrincipalRuleEvent.RepairSpecificationComplete, workId, workFacts));
                }
            }

            foreach (var (workId, before) in item.FactsBefore)
            {
                if (await PrincipalRuleRunner.ReadFactsAsync(context, workflow, workId, cancellationToken) is { } after)
                {
                    triggers.AddRange(PrincipalRuleRunner.IfTriggers(item.Setting, item.CaseId, workId, before, after));
                }
            }

            if (triggers.Count > 0)
            {
                found.Add((workflow, item.Setting, triggers));
            }
        }

        foreach (var (workflow, setting, triggers) in found)
        {
            await PrincipalRuleRunner.ApplyAsync(context, workflow, setting, triggers, now, cancellationToken);
        }
    }

    /// <summary>
    /// The workflows with a rule switched on of <paramref name="principalIds"/>,
    /// read with a shared lock the save's transaction keeps, so no Principal
    /// save commits between this read and this save's commit.
    /// </summary>
    private static async Task<IReadOnlyDictionary<Guid, PrincipalWorkflow>> HeldWorkflowsAsync(
        PegasusDbContext context,
        Guid[] principalIds,
        IReadOnlyDictionary<Guid, PrincipalWorkflow> read,
        CancellationToken cancellationToken)
    {
        if (!context.Database.IsSqlServer())
        {
            return read;
        }

        var held = new Dictionary<Guid, PrincipalWorkflow>();
        foreach (var principalId in principalIds)
        {
            var stored = await CaseReviewGate.HeldWorkflowJsonAsync(context, principalId, cancellationToken);
            var workflow = PrincipalWorkflow.FromStoredText(stored);
            if (workflow.Rules.Any(rule => rule.On))
            {
                held[principalId] = workflow;
            }
        }

        return held;
    }

    private static bool IsStage(PrincipalRuleEvent when) => when is PrincipalRuleEvent.NotReadyReached
        or PrincipalRuleEvent.ReviewReached
        or PrincipalRuleEvent.WithEngineerReached
        or PrincipalRuleEvent.ReportSentReached;

    /// <summary>The stage events a rule may begin with; Held and the closed states are none.</summary>
    private static PrincipalRuleEvent? StageEvent(string state) => state switch
    {
        nameof(CaseLifecycleState.NotReady) => PrincipalRuleEvent.NotReadyReached,
        nameof(CaseLifecycleState.Review) => PrincipalRuleEvent.ReviewReached,
        nameof(CaseLifecycleState.ReportPreparation) => PrincipalRuleEvent.WithEngineerReached,
        nameof(CaseLifecycleState.ReportSent) => PrincipalRuleEvent.ReportSentReached,
        _ => null
    };

    /// <summary>
    /// Whether the work's Current repair specification has lines and a
    /// labour rate, as saved: what a report needs of it
    /// (<see cref="Pegasus.Core.Reports.CaseReportReadiness"/>).
    /// </summary>
    private static Task<bool> SpecificationCompleteAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken) =>
        context.CaseRepairSpecifications.AsNoTracking()
            .AnyAsync(
                item => item.WorkId == workId
                    && item.IsCurrent
                    && item.LabourRate > 0
                    && context.CaseEstimateLines.Any(line => line.RepairSpecificationId == item.Id),
                cancellationToken);

    /// <summary>
    /// The same, before the save: the Current specification as stored, or
    /// the one a writer has already un-made Current in SQL for this save.
    /// </summary>
    private static Task<bool> SpecificationCompleteBeforeAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken)
    {
        var replaced = context.SpecificationsCurrentBeforeSave.ToArray();
        return context.CaseRepairSpecifications.AsNoTracking()
            .AnyAsync(
                item => item.WorkId == workId
                    && (item.IsCurrent || replaced.Contains(item.Id))
                    && item.LabourRate > 0
                    && context.CaseEstimateLines.Any(line => line.RepairSpecificationId == item.Id),
                cancellationToken);
    }
}
