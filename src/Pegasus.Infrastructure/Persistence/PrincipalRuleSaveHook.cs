using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Where every writer's save meets a Principal's rules, so no writer needs to
/// know about them: before the save it notes what the save does to a Case of
/// a Principal with rules (a stage reached, a Case created, a Current repair
/// specification completed, any fact a rule may begin with), and after the
/// save, in the same transaction, runs the rules those set off. A save that
/// touches no Case of a Principal with rules costs one read of the Principals'
/// workflow column for the Cases it touches.
/// </summary>
internal static class PrincipalRuleSaveHook
{
    /// <summary>What one save set off, noted before it.</summary>
    internal sealed record Pending(
        IReadOnlyList<(Guid CaseId, PrincipalRuleEvent Event)> Stages,
        IReadOnlyList<Guid> Created,
        IReadOnlyDictionary<Guid, bool> SpecificationCompleteBefore,
        IReadOnlyDictionary<Guid, PrincipalRuleFacts> FactsBefore);

    /// <summary>Notes what this save does to Cases of Principals with rules; null when there is nothing to run.</summary>
    internal static async Task<Pending?> CollectAsync(PegasusDbContext context, CancellationToken cancellationToken)
    {
        context.ChangeTracker.DetectChanges();
        var workIds = new HashSet<Guid>();
        var caseIds = new HashSet<Guid>();
        var created = new List<Guid>();
        var stageMoves = new List<(Guid CaseId, string State)>();
        var specificationIds = new HashSet<Guid>();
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
                    break;
                case CaseRepairSpecificationEntity specification:
                    workIds.Add(specification.WorkId);
                    specificationIds.Add(specification.Id);
                    break;
                case CaseEstimateLineEntity line:
                    specificationIds.Add(line.RepairSpecificationId);
                    break;
            }
        }

        if (workIds.Count == 0 && caseIds.Count == 0 && specificationIds.Count == 0)
        {
            return null;
        }

        // Most of the time no Principal has a workflow: one read settles it.
        if (!await context.Principals.AsNoTracking().AnyAsync(item => item.WorkflowJson != null, cancellationToken))
        {
            return null;
        }

        // A specification's work, for lines whose specification this save did not touch.
        var specificationWorks = specificationIds.Count == 0
            ? []
            : await context.CaseRepairSpecifications.AsNoTracking()
                .Where(item => specificationIds.Contains(item.Id))
                .Select(item => item.WorkId)
                .ToListAsync(cancellationToken);
        workIds.UnionWith(specificationWorks);
        // Each work's Case: the primary work's id is the Case's; an Audit work's is read.
        var worksByCase = await context.CaseWorks.AsNoTracking()
            .Where(item => workIds.Contains(item.Id))
            .Select(item => new { item.Id, item.CaseId })
            .ToListAsync(cancellationToken);
        foreach (var work in worksByCase)
        {
            caseIds.Add(work.CaseId);
        }
        foreach (var work in context.ChangeTracker.Entries<CaseWorkEntity>())
        {
            caseIds.Add(work.Entity.CaseId);
        }

        var principals = await context.Cases.AsNoTracking()
            .Where(item => caseIds.Contains(item.Id))
            .Select(item => new { item.Id, item.PrincipalId, item.Principal.WorkflowJson })
            .ToListAsync(cancellationToken);
        // A Case created in this save is not in the database yet.
        foreach (var caseEntry in context.ChangeTracker.Entries<CaseEntity>().Where(item => item.State == EntityState.Added))
        {
            var json = await context.Principals.AsNoTracking()
                .Where(item => item.Id == caseEntry.Entity.PrincipalId)
                .Select(item => item.WorkflowJson)
                .SingleOrDefaultAsync(cancellationToken);
            principals.Add(new { caseEntry.Entity.Id, caseEntry.Entity.PrincipalId, WorkflowJson = json });
        }

        var withRules = principals
            .Where(item => item.WorkflowJson is not null
                && PrincipalWorkflow.FromStoredText(item.WorkflowJson).Rules.Any(rule => rule.On))
            .Select(item => item.Id)
            .ToHashSet();
        if (withRules.Count == 0)
        {
            return null;
        }

        var stages = stageMoves
            .Where(move => withRules.Contains(move.CaseId))
            .Select(move => (move.CaseId, Event: StageEvent(move.State)))
            .Where(move => move.Event is not null)
            .Select(move => (move.CaseId, move.Event!.Value))
            .ToList();
        var specificationBefore = new Dictionary<Guid, bool>();
        foreach (var workId in workIds.Where(id => worksByCase.Any(work => work.Id == id && withRules.Contains(work.CaseId))))
        {
            specificationBefore[workId] = await SpecificationCompleteAsync(context, workId, cancellationToken);
        }

        var factsBefore = new Dictionary<Guid, PrincipalRuleFacts>();
        foreach (var caseId in caseIds.Where(withRules.Contains).Except(created))
        {
            if (await PrincipalRuleRunner.ReadStoredFactsAsync(context, caseId, cancellationToken) is { } facts)
            {
                factsBefore[caseId] = facts;
            }
        }

        return new(stages, [.. created.Where(withRules.Contains)], specificationBefore, factsBefore);
    }

    /// <summary>Runs, after the save, the rules the save set off.</summary>
    internal static async Task RunAsync(PegasusDbContext context, Pending pending, CancellationToken cancellationToken)
    {
        var now = TimeProvider.System.GetUtcNow();
        foreach (var caseId in pending.Created)
        {
            if (await WorkflowAsync(context, caseId, cancellationToken) is not { } workflow
                || workflow.OriginalCaseId is not null
                || workflow.Case.Type == CaseTypeCodes.Triage)
            {
                // A Correct principal replacement copies its facts; a Triage has no workflow of rules.
                continue;
            }

            await PrincipalRuleRunner.RunWhenAsync(
                context, workflow, caseId, PrincipalRuleEvent.CaseCreated, now, cancellationToken);
            await PrincipalRuleRunner.RunIfAsync(context, workflow, before: null, now, cancellationToken);
        }

        foreach (var (caseId, stage) in pending.Stages)
        {
            if (await WorkflowAsync(context, caseId, cancellationToken) is { } workflow)
            {
                await PrincipalRuleRunner.RunWhenAsync(context, workflow, caseId, stage, now, cancellationToken);
            }
        }

        foreach (var (workId, before) in pending.SpecificationCompleteBefore)
        {
            if (before || !await SpecificationCompleteAsync(context, workId, cancellationToken))
            {
                continue;
            }

            var caseId = await context.CaseWorks.AsNoTracking()
                .Where(item => item.Id == workId)
                .Select(item => item.CaseId)
                .SingleAsync(cancellationToken);
            if (await WorkflowAsync(context, caseId, cancellationToken) is { } workflow)
            {
                await PrincipalRuleRunner.RunWhenAsync(
                    context, workflow, workId, PrincipalRuleEvent.RepairSpecificationComplete, now, cancellationToken);
            }
        }

        foreach (var (caseId, before) in pending.FactsBefore)
        {
            if (await WorkflowAsync(context, caseId, cancellationToken) is { } workflow)
            {
                await PrincipalRuleRunner.RunIfAsync(context, workflow, before, now, cancellationToken);
            }
        }
    }

    private static Task<CaseWorkflowEntity?> WorkflowAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken) =>
        context.CaseWorkflows
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);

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
}
