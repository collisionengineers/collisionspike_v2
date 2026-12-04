using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Create audit (Stage 2 slice 6): an Inspection + Audit Case in work gains
/// its Audit work under the same Case — one Cases row, one Case/PO — with a
/// full copy of the Inspection's data, and goes back to its Engineer, whether
/// or not its Inspection report was sent (operator, 1 October 2026).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class CreateAuditPersistenceTests
{
    private const string Reference = "QDOS31007";
    private const string AuditReference = "a.QDOS31007";
    private static readonly int[] CopiedSpecificationVersions = [1, 2, 4];
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary>The seeded Inspection's frozen calculation: the guide retail less a condition deduction.</summary>
    private static readonly ValuationCalculation SeededCalculation = new(
        GuideRetailValue: 12500m,
        CommercialVatApplied: false,
        CommercialVatAmount: 0m,
        ValueIncludingVat: 12500m,
        PriorTotalLossPercentage: null,
        PriorTotalLossAmount: 0m,
        Additions: [],
        AdditionsTotal: 0m,
        ConditionDeduction: 500m,
        Proposal: 12000m);

    [Fact]
    public async Task CreateAuditKeepsOneCaseAndCopiesTheInspectionIntoItsAuditWork()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit");
        var before = await harness.Workflows.GetAsync(harness.CaseId, default);

        var result = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.False(result.IsReplay);
        Assert.Equal(AuditReference, result.AuditReference);
        Assert.Equal(harness.CaseId, result.Case.CaseId);
        Assert.Equal(Reference, result.Case.Reference);
        Assert.Equal(AuditReference, result.Case.AuditReference);
        Assert.NotNull(harness.Services.GetRequiredService<ICreateAudit>());

        await using var context = await harness.ContextAsync();
        Assert.Equal(1, await context.Cases.CountAsync(
            item => item.Reference == Reference || item.Reference == AuditReference));
        var caseEntity = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal(Reference, caseEntity.Reference);
        Assert.Equal(AuditReference, caseEntity.AuditReference);

        var works = await context.CaseWorks.AsNoTracking()
            .Where(item => item.CaseId == harness.CaseId)
            .ToListAsync();
        Assert.Equal(2, works.Count);
        var primary = Assert.Single(works, item => item.Kind == CaseWorkKinds.Primary);
        var audit = Assert.Single(works, item => item.Kind == CaseWorkKinds.Audit);
        Assert.Equal(harness.CaseId, primary.Id);
        Assert.Equal(result.AuditWorkId, audit.Id);
        Assert.Equal(harness.ApprovalId, primary.ReportApprovalId);
        Assert.Equal(harness.EvidenceId, primary.ReportSentEvidenceId);
        Assert.Null(audit.ReportApprovalId);
        Assert.Null(audit.ReportSentEvidenceId);

        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), workflow.State);
        Assert.Null(workflow.ClosureOutcome);
        Assert.Equal(harness.EngineerId, workflow.AssignedEngineerId);
        Assert.Equal(harness.EngineerId, workflow.SignOffEngineerId);
        Assert.Null(workflow.ReportApprovalId);
        Assert.Null(workflow.ReportSentEvidenceId);
        Assert.Equal(before!.Version + 1, workflow.Version);
        Assert.Null(workflow.EditLeaseTokenHash);

        var custodyWork = await context.ExternalWorkItems.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId
                && item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody);
        Assert.Equal($"audit-reference-custody:{harness.CaseId:N}", custodyWork.OperationKey);
        Assert.Equal("pending", custodyWork.State);
        Assert.False(string.IsNullOrWhiteSpace(custodyWork.AuditFolderCreationToken));
        Assert.Equal(custodyWork.Id, Assert.Single(harness.Publisher.Published));

        var history = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.OperationKey == "create-audit");
        Assert.Equal("audit_created", history.EventType);
        Assert.Equal($"Audit {AuditReference} created by {harness.EngineerUserName}", history.Reason);

        await AssertTheAuditIsAFullCopyAsync(context, harness, audit.Id);
    }

    /// <summary>
    /// A Principal's "With Engineer is reached" rule runs once per work: for
    /// the Inspection when it goes to its Engineer, again for the Audit when
    /// Create audit makes the Audit current and returns the Case to its
    /// Engineer, and not again when the Case returns to With Engineer on the
    /// same work (lead's ruling, 4 December 2026, waiting for the operator).
    /// </summary>
    [Fact]
    public async Task AWithEngineerRuleRunsOnceForTheInspectionOnceForTheAuditAndNotOnReEntry()
    {
        await using var harness = await Harness.CreateAsync();
        var stored = PrincipalWorkflow.ToStoredText(new PrincipalWorkflow(
            PrincipalWorkflow.CurrentVersion,
            [],
            [
                new PrincipalRule(
                    Guid.NewGuid(), true, PrincipalRuleEvent.WithEngineerReached, null, [],
                    [new(PrincipalRuleActionKind.AddCaseTask, Text: "Chase the garage")])
            ]));
        await using (var context = await harness.ContextAsync())
        {
            Assert.Equal(1, await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {stored} WHERE Id = (SELECT PrincipalId FROM Cases WHERE Id = {harness.CaseId})"));
        }

        async Task MoveToAsync(CaseLifecycleState state)
        {
            await using var context = await harness.ContextAsync();
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == harness.CaseId);
            workflow.State = state.ToString();
            CaseMutationGuard.Advance(workflow);
            await context.SaveChangesAsync();
        }

        async Task<int> TasksAsync()
        {
            await using var context = await harness.ContextAsync();
            return await context.CaseTasks.CountAsync(item =>
                item.CaseId == harness.CaseId && item.Description == "Chase the garage");
        }

        // The Inspection goes back to its Engineer, then its report is sent.
        await MoveToAsync(CaseLifecycleState.ReportPreparation);
        Assert.Equal(1, await TasksAsync());
        await MoveToAsync(CaseLifecycleState.ReportSent);

        var created = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-rule"), default);
        Assert.Equal(2, await TasksAsync());

        // The Audit leaves its Engineer and comes back: the same work, no new run.
        await MoveToAsync(CaseLifecycleState.Review);
        await MoveToAsync(CaseLifecycleState.ReportPreparation);
        Assert.Equal(2, await TasksAsync());

        await using var verification = await harness.ContextAsync();
        var runs = await verification.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == harness.CaseId && item.EventType == PrincipalRulePolicy.RunEventType)
            .Select(item => item.OperationKey)
            .ToListAsync();
        Assert.Equal(2, runs.Count);
        Assert.Contains(runs, key => key.EndsWith($":{harness.CaseId:N}", StringComparison.Ordinal));
        Assert.Contains(runs, key => key.EndsWith($":{created.AuditWorkId:N}", StringComparison.Ordinal));
    }

    /// <summary>
    /// A Total loss Inspection: the Audit
    /// keeps every guide card with its values but has no valuation Selected,
    /// no Retail, Trade or Engineer's Value and no Salvage value; the Salvage
    /// category and the Current repair spec carry over, and the Inspection is
    /// untouched.
    /// </summary>
    [Fact]
    public async Task ATotalLossInspectionGivesTheAuditItsGuideCardsWithNoValuationSelectedAndNoSalvageValue()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.AddAssessmentFieldsAsync(
            (AssessmentVocabulary.Outcome, "total_loss"),
            (AssessmentVocabulary.ValueRetail, "12500.00"),
            (AssessmentVocabulary.ValueTrade, "11000.00"),
            (AssessmentVocabulary.ValueEngineer, "12000.00"),
            (AssessmentVocabulary.SalvageCategory, "S"),
            (AssessmentVocabulary.SalvageValue, "2400.00"));

        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-total-loss"), default);

        await using var context = await harness.ContextAsync();
        var auditFields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == result.AuditWorkId)
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        Assert.Equal("total_loss", auditFields[AssessmentVocabulary.Outcome]);
        Assert.Equal("S", auditFields[AssessmentVocabulary.SalvageCategory]);
        Assert.Equal("150.00", auditFields["assessment.fee"]);
        Assert.DoesNotContain(AssessmentVocabulary.ValueRetail, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.ValueTrade, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.ValueEngineer, auditFields.Keys);
        Assert.DoesNotContain(AssessmentVocabulary.SalvageValue, auditFields.Keys);

        var guide = await context.CaseValuations.AsNoTracking().SingleAsync(item => item.WorkId == result.AuditWorkId);
        Assert.Equal(12500m, guide.RetailValue);
        Assert.Equal(11000m, guide.TradeValue);
        Assert.False(await context.Set<AppliedValuationSnapshotEntity>()
            .AnyAsync(item => item.WorkId == result.AuditWorkId));
        var current = await context.CaseRepairSpecifications.AsNoTracking()
            .SingleAsync(item => item.WorkId == result.AuditWorkId && item.IsCurrent);
        Assert.Equal(2, current.Version);

        Assert.Equal(7, await context.CaseAssessmentFields.CountAsync(item => item.WorkId == harness.CaseId));
        Assert.True(await context.Set<AppliedValuationSnapshotEntity>()
            .AnyAsync(item => item.WorkId == harness.CaseId));
    }

    [Fact]
    public async Task ATotalLossInspectionLeavesOutAutoFilledPavCommentaryOnAuditWork()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, "total_loss"));
        await using (var context = await harness.ContextAsync())
        {
            var now = DateTimeOffset.UtcNow;
            context.CaseAssessmentFields.AddRange(
                new CaseAssessmentFieldEntity
                {
                    WorkId = harness.CaseId,
                    FieldPath = AssessmentVocabulary.ReportValuationCommentary,
                    Value = "true",
                    RecordedByKind = nameof(ActorKind.Automation),
                    RecordedBy = ValuationCommentaryFillPolicy.RecorderId,
                    RecordedAtUtc = now
                },
                new CaseAssessmentFieldEntity
                {
                    WorkId = harness.CaseId,
                    FieldPath = AssessmentVocabulary.ReportValuationCommentaryText,
                    Value = "Value based on Brego",
                    RecordedByKind = nameof(ActorKind.Automation),
                    RecordedBy = ValuationCommentaryFillPolicy.RecorderId,
                    RecordedAtUtc = now
                });
            await context.SaveChangesAsync();
        }

        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync("create-audit-total-loss-pav-fill"), default);

        await using var verify = await harness.ContextAsync();
        var auditFields = await verify.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == result.AuditWorkId)
            .Select(item => item.FieldPath)
            .ToArrayAsync();
        Assert.DoesNotContain(AssessmentVocabulary.ReportValuationCommentary, auditFields);
        Assert.DoesNotContain(AssessmentVocabulary.ReportValuationCommentaryText, auditFields);
    }

    /// <summary>
    /// A Repairable, Cash in lieu or Contract repair Inspection: the Audit gets every repair spec and none is
    /// Current, as an AI draft arrives; the valuation and the Inspection's
    /// Current spec are unchanged.
    /// </summary>
    [Theory]
    [InlineData("repairable")]
    [InlineData("cash_in_lieu")]
    [InlineData("contract_repair")]
    public async Task ARepairableInspectionGivesTheAuditEveryRepairSpecWithNoneCurrent(string outcome)
    {
        await using var harness = await Harness.CreateAsync();
        await harness.AddAssessmentFieldsAsync(
            (AssessmentVocabulary.Outcome, outcome),
            (AssessmentVocabulary.ValueRetail, "12500.00"),
            (AssessmentVocabulary.ValueEngineer, "12000.00"));

        var result = await harness.CreateAudit.ExecuteAsync(
            await harness.RequestAsync($"create-audit-{outcome}"), default);

        await using var context = await harness.ContextAsync();
        var auditSpecifications = await context.CaseRepairSpecifications.AsNoTracking()
            .Where(item => item.WorkId == result.AuditWorkId)
            .ToListAsync();
        Assert.Equal(CopiedSpecificationVersions, auditSpecifications.Select(item => item.Version).Order());
        Assert.DoesNotContain(auditSpecifications, item => item.IsCurrent);
        var inspectionCurrent = await context.CaseRepairSpecifications.AsNoTracking()
            .SingleAsync(item => item.WorkId == harness.CaseId && item.IsCurrent);
        Assert.Equal(2, inspectionCurrent.Version);

        var auditFields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == result.AuditWorkId)
            .ToDictionaryAsync(item => item.FieldPath, item => item.Value);
        Assert.Equal("12500.00", auditFields[AssessmentVocabulary.ValueRetail]);
        Assert.Equal("12000.00", auditFields[AssessmentVocabulary.ValueEngineer]);
        Assert.True(await context.Set<AppliedValuationSnapshotEntity>()
            .AnyAsync(item => item.WorkId == result.AuditWorkId));
    }

    [Fact]
    public async Task AReplayReturnsTheCommittedAuditAndASecondCreateIsRefused()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit-once");

        var first = await harness.CreateAudit.ExecuteAsync(request, default);
        var replay = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.True(replay.IsReplay);
        Assert.Equal(first.AuditWorkId, replay.AuditWorkId);
        Assert.Equal(first.AuditReference, replay.AuditReference);
        Assert.Single(harness.Publisher.Published);

        var second = await harness.RequestAsync("create-audit-twice");
        var refused = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(second, default));
        Assert.Equal(AuditRefusal.AuditAlreadyExists, refused.Refusal);

        await using var context = await harness.ContextAsync();
        Assert.Equal(2, await context.CaseWorks.CountAsync(item => item.CaseId == harness.CaseId));
        Assert.Equal(1, await context.ExternalWorkItems.CountAsync(item => item.CaseId == harness.CaseId
            && item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody));
    }

    [Theory]
    [InlineData(CaseLifecycleState.Held, AuditRefusal.Held)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, AuditRefusal.Closed)]
    [InlineData(CaseLifecycleState.CollisionEngineersRejected, AuditRefusal.Closed)]
    public async Task CreateAuditIsRefusedOnAHeldOrClosedCaseAndLeavesTheCaseUntouched(
        CaseLifecycleState state,
        AuditRefusal refusal)
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = '{state}' WHERE CaseId = '{harness.CaseId:D}'");
        var request = await harness.RequestAsync($"create-audit-{state}");

        var refused = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));

        Assert.Equal(refusal, refused.Refusal);
        await harness.AssertNoAuditAsync();
    }

    /// <summary>
    /// Create audit no longer waits for the Inspection report (operator,
    /// 1 October 2026): before it is approved or sent, the Audit is created
    /// all the same and the primary work records no approval and no Sent
    /// evidence, never a borrowed one.
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.NotReady)]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.ReportPreparation)]
    public async Task CreateAuditBeforeTheInspectionReportLeavesThePrimaryWorkWithoutReportEvidence(
        CaseLifecycleState state)
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = '{state}', ReportApprovalId = NULL, ReportSentEvidenceId = NULL "
            + $"WHERE CaseId = '{harness.CaseId:D}'");
        var request = await harness.RequestAsync($"create-audit-unsent-{state}");

        var result = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.False(result.IsReplay);
        Assert.Equal(AuditReference, result.AuditReference);
        await using var context = await harness.ContextAsync();
        var works = await context.CaseWorks.AsNoTracking()
            .Where(item => item.CaseId == harness.CaseId)
            .ToListAsync();
        var primary = Assert.Single(works, item => item.Kind == CaseWorkKinds.Primary);
        var audit = Assert.Single(works, item => item.Kind == CaseWorkKinds.Audit);
        Assert.Null(primary.ReportApprovalId);
        Assert.Null(primary.ReportSentEvidenceId);
        Assert.Null(audit.ReportApprovalId);
        Assert.Null(audit.ReportSentEvidenceId);
        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), workflow.State);
        Assert.Equal(harness.EngineerId, workflow.AssignedEngineerId);
        Assert.Null(workflow.ReportApprovalId);
        Assert.Null(workflow.ReportSentEvidenceId);
        var caseEntity = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal(AuditReference, caseEntity.AuditReference);
        var history = await context.CaseWorkflowEvents.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.OperationKey == request.OperationKey);
        Assert.Equal("audit_created", history.EventType);
    }

    [Fact]
    public async Task APostReportCaseWithoutSentEvidenceStillCreatesItsAudit()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET ReportSentEvidenceId = NULL WHERE CaseId = '{harness.CaseId:D}'");
        var request = await harness.RequestAsync("create-audit-unsent");

        var result = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.Equal(AuditReference, result.AuditReference);
        await using var context = await harness.ContextAsync();
        var primary = await context.CaseWorks.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.Kind == CaseWorkKinds.Primary);
        Assert.Equal(harness.ApprovalId, primary.ReportApprovalId);
        Assert.Null(primary.ReportSentEvidenceId);
    }

    /// <summary>The store applies the Create audit rule to the Case it reads under its lock.</summary>
    [Fact]
    public async Task TheStoreRefusesAHeldCaseByItself()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit-held-store");
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = 'Held' WHERE CaseId = '{harness.CaseId:D}'");
        var store = harness.Services.GetRequiredService<ICreateAuditStore>();

        var refused = await Assert.ThrowsAsync<AuditCreationException>(() => store.CreateAsync(request, default));

        Assert.Equal(AuditRefusal.Held, refused.Refusal);
        await harness.AssertNoAuditAsync();
    }

    /// <summary>
    /// The Claim Source's Audit reports setting is asked inside the store after
    /// every other refusal, for staff and the Automation alike: Never refuses on
    /// any outcome, "Do not produce an audit on Total loss" only on a total
    /// loss, and Allow never; a refusal names the Claim Source and its rule and
    /// leaves the Case untouched.
    /// </summary>
    [Theory]
    [InlineData("never-open", ClaimSourceAuditReportsPolicy.NeverCode, null, true)]
    [InlineData("never-repairable", ClaimSourceAuditReportsPolicy.NeverCode, "repairable", true)]
    [InlineData("tl-total-loss", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode, "total_loss", true)]
    [InlineData("tl-repairable", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode, "repairable", false)]
    [InlineData("tl-open", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode, null, false)]
    [InlineData("allow-total-loss", ClaimSourceAuditReportsPolicy.AllowCode, "total_loss", false)]
    public async Task AClaimSourceRuleWithholdsTheAuditInTheStore(
        string name, string setting, string? outcome, bool refused)
    {
        Assert.NotEmpty(name);
        await using var harness = await Harness.CreateAsync();
        await harness.NameClaimSourceAsync("Alder Direct", setting);
        if (outcome is not null)
        {
            await harness.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, outcome));
        }

        var request = await harness.RequestAsync("create-audit-claim-source-" + name);
        if (!refused)
        {
            Assert.False((await harness.CreateAudit.ExecuteAsync(request, default)).IsReplay);
            return;
        }

        var refusal = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));
        Assert.Equal(AuditRefusal.ClaimSourceLimit, refusal.Refusal);
        Assert.Equal(
            setting == ClaimSourceAuditReportsPolicy.NeverCode
                ? "Audit not produced — Alder Direct rule (no audit on any Case)."
                : "Audit not produced — Alder Direct rule (no audit on Total loss).",
            refusal.Message);
        await harness.AssertNoAuditAsync();
    }

    /// <summary>
    /// The page's rule is read live from the Claim Source the Case names:
    /// none while it allows Audit reports, and the Inspection's outcome only
    /// where the setting turns on it. A Case's own state is refused first.
    /// </summary>
    [Fact]
    public async Task TheCaseReadsItsClaimSourceRuleLive()
    {
        await using var harness = await Harness.CreateAsync();
        Assert.Null(await ReadLimitAsync(harness));

        await harness.NameClaimSourceAsync("Bracken Brokers", ClaimSourceAuditReportsPolicy.NotOnTotalLossCode);
        var repairable = await ReadLimitAsync(harness);
        Assert.Equal(
            new CaseAuditLimit("Bracken Brokers", ClaimSourceAuditReports.NotOnTotalLoss, TotalLoss: false), repairable);
        Assert.False(repairable!.Withholds);

        await harness.AddAssessmentFieldsAsync((AssessmentVocabulary.Outcome, "total_loss"));
        Assert.True((await ReadLimitAsync(harness))!.Withholds);

        var request = await harness.RequestAsync("create-audit-held-claim-source");
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = 'Held' WHERE CaseId = '{harness.CaseId:D}'");
        var held = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));
        Assert.Equal(AuditRefusal.Held, held.Refusal);
    }

    private static async Task<CaseAuditLimit?> ReadLimitAsync(Harness harness)
    {
        await using var context = await harness.ContextAsync();
        return await EfCaseAuditLimit.ReadAsync(context, harness.CaseId, default);
    }

    /// <summary>
    /// The migration sets Right Choice to "no audit on Total loss" and Hastings
    /// Insurance to "no audit at all" where each is a Claim Source still on
    /// Allow, leaves a changed setting, another type and an absent Claim Source
    /// alone, and a second run changes nothing.
    /// </summary>
    [Fact]
    public async Task TheMigrationSetsTheTwoClaimSourcesOnceAndOnlyWhereTheyAreOnAllow()
    {
        await using var harness = await Harness.CreateAsync();
        // The contacts migration already seeds Hastings Insurance as a Claim
        // Source (the name and role are unique), so it is added only where a
        // database lacks it, and every row starts on Allow.
        await harness.ExecuteSqlAsync(
            """
            INSERT INTO Organizations (Role, Id, Name, Version, AuditReports) VALUES
              (N'claim_source', '00000000-0000-4000-8000-0000000a0001', N'Right Choice Insurance Brokers', 0, N'allow'),
              (N'repairer', '00000000-0000-4000-8000-0000000a0003', N'Hastings Insurance', 0, N'allow'),
              (N'claim_source', '00000000-0000-4000-8000-0000000a0004', N'Alder Direct', 0, N'allow');
            IF NOT EXISTS (SELECT 1 FROM Organizations WHERE Role = N'claim_source' AND Name = N'Hastings Insurance')
                INSERT INTO Organizations (Role, Id, Name, Version, AuditReports)
                VALUES (N'claim_source', '00000000-0000-4000-8000-0000000a0002', N'Hastings Insurance', 0, N'allow');
            UPDATE Organizations SET AuditReports = N'allow' WHERE Role = N'claim_source' AND Name = N'Hastings Insurance';
            """);

        for (var run = 1; run <= 2; run++)
        {
            await harness.ExecuteSqlAsync(Pegasus.Infrastructure.Persistence.Migrations.ClaimSourceAuditLimit.SetSql);
            var settings = await SettingsAsync(harness);
            Assert.Equal("total_loss", settings["claim_source:Right Choice Insurance Brokers"]);
            Assert.Equal("never", settings["claim_source:Hastings Insurance"]);
            Assert.Equal("allow", settings["repairer:Hastings Insurance"]);
            Assert.Equal("allow", settings["claim_source:Alder Direct"]);
        }

        // A setting an Administrator has changed since is left alone.
        await harness.ExecuteSqlAsync(
            "UPDATE Organizations SET AuditReports = N'total_loss' WHERE Role = N'claim_source' AND Name = N'Hastings Insurance'");
        await harness.ExecuteSqlAsync(Pegasus.Infrastructure.Persistence.Migrations.ClaimSourceAuditLimit.SetSql);
        Assert.Equal("total_loss", (await SettingsAsync(harness))["claim_source:Hastings Insurance"]);
    }

    private static async Task<Dictionary<string, string>> SettingsAsync(Harness harness)
    {
        await using var context = await harness.ContextAsync();
        return await context.Organizations.AsNoTracking()
            .Where(item => item.Name == "Right Choice Insurance Brokers" || item.Name == "Hastings Insurance"
                || item.Name == "Alder Direct")
            .ToDictionaryAsync(item => item.Role + ":" + item.Name, item => item.AuditReports);
    }

    [Fact]
    public async Task ACaseWithNoAssignedEngineerIsRefusedAndLeavesTheCaseUntouched()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET AssignedEngineerId = NULL WHERE CaseId = '{harness.CaseId:D}'");
        var request = await harness.RequestAsync("create-audit-no-engineer");

        var refused = await Assert.ThrowsAsync<AuditCreationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));

        Assert.Equal(AuditRefusal.NoAssignedEngineer, refused.Refusal);
        await harness.AssertNoAuditAsync();
    }

    /// <summary>
    /// The store asks the assigned Engineer's eligibility under its lock, as Return to
    /// Engineer does, and not again for a replay of the Create audit it already committed.
    /// </summary>
    [Fact]
    public async Task ADisabledEngineerIsRefusedAndLeavesTheCaseUntouched()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit-disabled-engineer");
        await harness.SetEngineerEnabledAsync(false);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.CreateAudit.ExecuteAsync(request, default));

        Assert.Equal("The assigned staff account is disabled.", refused.Message);
        await harness.AssertNoAuditAsync();
    }

    [Fact]
    public async Task AReplayIsAnsweredEvenAfterTheEngineerIsDisabled()
    {
        await using var harness = await Harness.CreateAsync();
        var request = await harness.RequestAsync("create-audit-then-disable");
        var first = await harness.CreateAudit.ExecuteAsync(request, default);
        await harness.SetEngineerEnabledAsync(false);

        var replay = await harness.CreateAudit.ExecuteAsync(request, default);

        Assert.True(replay.IsReplay);
        Assert.Equal(first.AuditWorkId, replay.AuditWorkId);
        Assert.Equal(first.Case, replay.Case);
    }

    /// <summary>
    /// The Audit's report is sent after the Audit exists: evidence sent before
    /// it belongs to the Inspection and is refused; evidence sent after it links.
    /// </summary>
    [Fact]
    public async Task AuditSentEvidenceMustFollowTheCreationOfTheAudit()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-evidence"), default);
        var retain = harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>();
        var now = DateTimeOffset.UtcNow;
        var older = await retain.ExecuteAsync(Evidence("older", now.AddHours(-2), now.AddHours(-1)), default);

        var olderLink = await harness.LinkRequestAsync("link-older", older.EvidenceId);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Workflows.LinkReportEvidenceAsync(olderLink, default));
        Assert.Equal("Retained Sent evidence must follow the creation of the Audit.", refused.Message);

        var later = DateTimeOffset.UtcNow;
        var newer = await retain.ExecuteAsync(Evidence("newer", later, later), default);
        // The refusal left the lease held at the same version, so the second
        // link reuses it: a fresh take-over writes its event at the version
        // Create audit already occupies (#826).
        var linkedResult = await harness.Workflows.LinkReportEvidenceAsync(
            olderLink with { OperationKey = "link-newer", EvidenceId = newer.EvidenceId },
            default);
        var linked = linkedResult.Workflow;

        Assert.Equal(CaseLifecycleState.ReportSent, linked.State);
        Assert.Equal(newer.EvidenceId, linked.ReportSentEvidence?.EvidenceId);
        await using var context = await harness.ContextAsync();
        var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal(harness.EvidenceId, primary.ReportSentEvidenceId);
    }

    /// <summary>
    /// Operator, 5 November 2026 (replacing 13 October 2026): an Inspection +
    /// Audit Case need not have an Audit, so the Inspection report's Sent item
    /// with no Audit moves it to Report sent, where it takes a query. Create
    /// audit stays live there: it moves that evidence to the Inspection and
    /// returns the Case to With Engineer, and the Audit report's send reaches
    /// Report sent again.
    /// </summary>
    [Fact]
    public async Task TheInspectionReportSentWithoutAnAuditEndsTheWorkAndCreateAuditStillReturnsItToTheEngineer()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await harness.ResetToReportPreparationAsync(now.AddHours(-3));
        var retain = harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>();
        var inspection = await retain.ExecuteAsync(Evidence("inspection-first", now.AddHours(-2), now.AddHours(-1)), default);

        var link = await harness.LinkRequestAsync("link-inspection-first", inspection.EvidenceId);
        var linked = (await harness.Workflows.LinkReportEvidenceAsync(link, default)).Workflow;

        Assert.Equal(CaseLifecycleState.ReportSent, linked.State);
        Assert.Equal(inspection.EvidenceId, linked.ReportSentEvidence?.EvidenceId);
        Assert.Equal(CaseType.InspectionAndAudit, linked.CaseType);
        Assert.True(CaseQueryRules.CanOpen(linked));

        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-after-inspection-send"), default);
        await using (var context = await harness.ContextAsync())
        {
            var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
            Assert.Equal(inspection.EvidenceId, primary.ReportSentEvidenceId);
            var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
            Assert.Equal(nameof(CaseLifecycleState.ReportPreparation), workflow.State);
            Assert.Null(workflow.ReportSentEvidenceId);
        }

        var later = DateTimeOffset.UtcNow;
        var audit = await retain.ExecuteAsync(Evidence("audit-after", later, later), default);
        var auditLinked = (await harness.Workflows.LinkReportEvidenceAsync(
            await harness.LinkRequestAsync("link-audit-after", audit.EvidenceId),
            default)).Workflow;

        Assert.Equal(CaseLifecycleState.ReportSent, auditLinked.State);
        Assert.Equal(audit.EvidenceId, auditLinked.ReportSentEvidence?.EvidenceId);
    }

    /// <summary>
    /// The Worker's automatic link on the same shape: the committed link reads
    /// Report sent, and a replay of the same operation answers the same.
    /// </summary>
    [Fact]
    public async Task TheWorkersLinkOfTheInspectionReportWithoutAnAuditReadsReportSent()
    {
        await using var harness = await Harness.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        await harness.ResetToReportPreparationAsync(now.AddHours(-3));
        var evidence = await harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>()
            .ExecuteAsync(Evidence("inspection-auto", now.AddHours(-1), now.AddHours(-1)), default);
        var autoLink = new AutoLinkReportEvidence(harness.Services.GetRequiredService<IAutoLinkReportEvidenceStore>());
        var request = new AutoLinkReportEvidenceRequest(
            harness.CaseId,
            evidence.EvidenceId,
            ActionActor.SystemWorker("sent-evidence-poll"),
            "auto-link-inspection-before-audit",
            "Exact approved-mailbox Sent evidence");

        var linked = await autoLink.ExecuteAsync(request, default);
        var replayed = await autoLink.ExecuteAsync(request, default);

        Assert.Equal(AutoLinkReportEvidenceDisposition.Linked, linked.Disposition);
        Assert.Equal(CaseLifecycleState.ReportSent, linked.Link!.State);
        Assert.True(linked.Link.OfCurrentWork);
        Assert.Equal(AutoLinkReportEvidenceDisposition.Linked, replayed.Disposition);
        Assert.Equal(CaseLifecycleState.ReportSent, replayed.Link!.State);
        await using var context = await harness.ContextAsync();
        var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
        Assert.Equal(nameof(CaseLifecycleState.ReportSent), workflow.State);
        Assert.Equal(evidence.EvidenceId, workflow.ReportSentEvidenceId);
    }

    /// <summary>
    /// The Inspection report sent after Create audit (operator, 1 October
    /// 2026): its evidence links to the Inspection's own work, the Case's
    /// state stays the Audit's, and the Inspection takes one evidence only.
    /// </summary>
    [Fact]
    public async Task InspectionSentEvidenceAfterTheAuditLinksToTheInspectionAndLeavesTheCaseState()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET ReportSentEvidenceId = NULL WHERE CaseId = '{harness.CaseId:D}'");
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-unsent-inspection"), default);
        var retain = harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>();
        var now = DateTimeOffset.UtcNow;
        var evidence = await retain.ExecuteAsync(Evidence("inspection", now.AddHours(-2), now.AddHours(-1)), default);

        var link = await harness.LinkRequestAsync("link-inspection", evidence.EvidenceId);
        var linkedResult = await harness.Workflows.LinkReportEvidenceAsync(
            link with { Work = CaseWorkSelector.Primary },
            default);
        var linked = linkedResult.Workflow;

        Assert.Equal(CaseLifecycleState.ReportPreparation, linked.State);
        Assert.Null(linked.ReportSentEvidence);
        await using (var context = await harness.ContextAsync())
        {
            var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
            Assert.Equal(evidence.EvidenceId, primary.ReportSentEvidenceId);
        }

        var second = await retain.ExecuteAsync(Evidence("inspection-again", now, now), default);
        var again = await harness.LinkRequestAsync("link-inspection-again", second.EvidenceId);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => harness.Workflows.LinkReportEvidenceAsync(again with { Work = CaseWorkSelector.Primary }, default));
        Assert.Equal("The case already has current report-Sent evidence.", refused.Message);
    }

    /// <summary>
    /// One send carried both reports (operator, 12 October 2026): the one Sent
    /// item links to the Audit, moving the Case to Report sent, and to the
    /// Inspection's own work. Unlinking the Audit's leaves the Inspection's
    /// link and the evidence the Case's.
    /// </summary>
    [Fact]
    public async Task OneSentItemCarryingBothReportsLinksToBothWorks()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET ReportSentEvidenceId = NULL WHERE CaseId = '{harness.CaseId:D}'");
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-both-reports"), default);
        await using (var context = await harness.ContextAsync())
        {
            Assert.Null((await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId)).ReportSentEvidenceId);
        }
        var auditWorkId = await harness.AuditWorkIdAsync();
        var inspectionGeneration = Guid.NewGuid();
        var auditGeneration = Guid.NewGuid();
        foreach (var (generationId, workId) in new[] { (inspectionGeneration, harness.CaseId), (auditGeneration, auditWorkId) })
        {
            await harness.ExecuteSqlAsync(
                $$"""
                INSERT INTO CaseReportGenerations
                    (Id, CaseId, CaseVersion, SnapshotHash, SnapshotJson, TemplateVersion, RendererVersion,
                     State, GeneratedAtUtc, Version, WorkId)
                VALUES
                    ('{{generationId:D}}', '{{harness.CaseId:D}}', 0, REPLICATE(N'f', 64), N'{}', N'1', N'1',
                     N'Confirmed', SYSDATETIMEOFFSET(), 1, '{{workId:D}}')
                """);
        }
        var now = DateTimeOffset.UtcNow;
        var evidence = await harness.Services.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>()
            .ExecuteAsync(Evidence("both-reports", now, now), default);
        var autoLink = new AutoLinkReportEvidence(harness.Services.GetRequiredService<IAutoLinkReportEvidenceStore>());

        var linked = await autoLink.ExecuteAsync(
            new(harness.CaseId, evidence.EvidenceId, ActionActor.SystemWorker("sent-evidence-poll"),
                "auto-link-both-reports", "Exact approved-mailbox Sent evidence",
                auditGeneration, inspectionGeneration),
            default);

        Assert.Equal(AutoLinkReportEvidenceDisposition.Linked, linked.Disposition);
        Assert.Equal(CaseLifecycleState.ReportSent, linked.Link!.State);
        Assert.True(linked.Link.OfCurrentWork);
        await using (var context = await harness.ContextAsync())
        {
            var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == harness.CaseId);
            var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
            Assert.Equal(evidence.EvidenceId, workflow.ReportSentEvidenceId);
            Assert.Equal(evidence.EvidenceId, primary.ReportSentEvidenceId);
        }

        // Unlink asks its state rule (only while Report preparation is active) of the
        // workflow it reads under its lock, so the Case is put back to With Engineer first.
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseWorkflows SET State = 'ReportPreparation' WHERE CaseId = '{harness.CaseId:D}'");
        var (version, token) = await harness.ClaimAsync("unlink-audit-evidence");
        var unlinked = await harness.Workflows.UnlinkReportEvidenceAsync(
            new(harness.CaseId, version, harness.Actor, "unlink-audit-evidence", "Not the Audit report", token, evidence.EvidenceId),
            default);

        Assert.Equal(CaseLifecycleState.ReportPreparation, unlinked.State);
        await using (var context = await harness.ContextAsync())
        {
            var primary = await context.CaseWorks.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
            var retained = await context.CaseReportSentEvidence.AsNoTracking().SingleAsync(item => item.Id == evidence.EvidenceId);
            Assert.Equal(evidence.EvidenceId, primary.ReportSentEvidenceId);
            Assert.Equal(harness.CaseId, retained.CaseId);
        }
    }

    /// <summary>
    /// Correct principal after Create audit starts the replacement from the
    /// Inspection's own values, never the Audit's, and the replacement carries
    /// no Audit report reference.
    /// </summary>
    [Fact]
    public async Task AReplacementAfterCreateAuditStartsFromTheInspectionValues()
    {
        await using var harness = await Harness.CreateAsync();
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-replace"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = 'Audit Claimant' WHERE WorkId = '{result.AuditWorkId:D}' AND FieldName = '{CaseDataFieldNames.ClaimantName}'");
        await harness.SeedPrincipalAsync("AUDR");
        var (version, token) = await harness.ClaimAsync("replace-after-audit");
        var replace = new CreateLinkedReplacement(
            harness.Services.GetRequiredService<ILinkedCaseReplacementStore>(),
            new DiscardingCommittedWorkPublisher());

        var replacement = await replace.ExecuteAsync(
            new CreateLinkedReplacementRequest(
                harness.CaseId,
                version,
                harness.Actor,
                "replace-after-audit",
                "The case was allocated to the wrong principal",
                token,
                "AUDR"),
            default);

        await using var context = await harness.ContextAsync();
        var replacementCase = await context.Cases.AsNoTracking()
            .SingleAsync(item => item.Id == replacement.Identity.CaseId);
        Assert.Null(replacementCase.AuditReference);
        Assert.Equal(1, await context.CaseWorks.CountAsync(item => item.CaseId == replacementCase.Id));
        var claimant = await context.Set<CaseDataFieldEntity>().AsNoTracking()
            .Where(item => item.WorkId == replacementCase.Id
                && item.FieldName == CaseDataFieldNames.ClaimantName
                && item.ValueKind == "confirmed")
            .Select(item => item.Value)
            .SingleAsync();
        Assert.Equal("Jane Inspection", claimant);
    }

    /// <summary>
    /// The Audit's a. folder is not a workflow fact: confirming it records the
    /// folder and leaves whoever is editing the Audit their lease and version.
    /// </summary>
    [Fact]
    public async Task ConfirmingTheAuditFolderLeavesTheEditLeaseAndVersionAlone()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-folder"), default);
        await harness.ClaimAsync("edit-while-the-folder-is-made");
        var editing = await harness.ReadEditAsync();
        var workId = await harness.AuditCustodyWorkIdAsync();

        await harness.CustodyProcessor(new AuditFolderCustody()).ExecuteAsync(workId, default);

        Assert.NotNull(editing.LeaseTokenHash);
        Assert.Equal(editing, await harness.ReadEditAsync());
        await using var context = await harness.ContextAsync();
        var caseEntity = await context.Cases.AsNoTracking().SingleAsync(item => item.Id == harness.CaseId);
        Assert.Equal($"case-{Reference}/{AuditReference}", caseEntity.AuditCustodyRemoteId);
        Assert.NotNull(caseEntity.AuditCustodyConfirmedAtUtc);
        Assert.Equal("completed", await context.ExternalWorkItems
            .Where(item => item.Id == workId)
            .Select(item => item.State)
            .SingleAsync());
        var confirmed = await context.CaseHistory.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.EventType == "audit_custody_confirmed");
        Assert.Equal(editing.Version, confirmed.BeforeVersion);
        Assert.Equal(editing.Version, confirmed.AfterVersion);
    }

    /// <summary>A failed a. folder likewise leaves the editor's lease and version alone.</summary>
    [Fact]
    public async Task AFailedAuditFolderLeavesTheEditLeaseAndVersionAlone()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-folder-fails"), default);
        await harness.ClaimAsync("edit-while-the-folder-fails");
        var editing = await harness.ReadEditAsync();
        var workId = await harness.AuditCustodyWorkIdAsync();

        await Assert.ThrowsAsync<HttpRequestException>(
            () => harness.CustodyProcessor(new AuditFolderCustody(fails: true)).ExecuteAsync(workId, default));

        Assert.NotNull(editing.LeaseTokenHash);
        Assert.Equal(editing, await harness.ReadEditAsync());
        await using var context = await harness.ContextAsync();
        Assert.Equal("failed", await context.ExternalWorkItems
            .Where(item => item.Id == workId)
            .Select(item => item.State)
            .SingleAsync());
        var failed = await context.CaseHistory.AsNoTracking()
            .SingleAsync(item => item.CaseId == harness.CaseId && item.EventType == "audit_custody_failed");
        Assert.Equal(editing.Version, failed.BeforeVersion);
        Assert.Equal(editing.Version, failed.AfterVersion);
    }

    /// <summary>
    /// Once the Audit exists its confirmed vehicle facts are the ones read,
    /// as the Case data read beside them is; the Inspection's stay its own.
    /// </summary>
    [Fact]
    public async Task VehicleEvidenceReadsTheAuditsConfirmedVehicleFacts()
    {
        await using var harness = await Harness.CreateAsync();
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET ValueKind = 'confirmed', ConfirmedByActor = 'engineer', ConfirmedAtUtc = SYSDATETIMEOFFSET() WHERE WorkId = '{harness.CaseId:D}' AND FieldName = '{CaseDataFieldNames.VehicleRegistration}'");
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-vehicle"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = 'AU12DIT' WHERE WorkId = '{result.AuditWorkId:D}' AND FieldName = '{CaseDataFieldNames.VehicleRegistration}'");

        var evidence = await harness.Services.GetRequiredService<Pegasus.Core.Vehicle.IVehicleEvidenceQueries>()
            .GetAsync(harness.CaseId, default);

        Assert.Equal("AU12DIT", evidence?.Confirmed?.Registration?.Value);
    }

    /// <summary>
    /// Each work's report is assessed on that work's own Inspection date
    /// (issue #834): the Audit reads the date recorded on the Audit work, the
    /// Inspection keeps its own, and both print the one Case's received date.
    /// </summary>
    [Fact]
    public async Task AssessedDateReadsEachWorksOwnInspectionDate()
    {
        await using var harness = await Harness.CreateAsync();
        await using (var context = await harness.ContextAsync())
        {
            context.Set<CaseDataFieldEntity>().Add(new CaseDataFieldEntity
            {
                WorkId = harness.CaseId,
                FieldName = CaseDataFieldNames.InspectionDate,
                ValueKind = "confirmed",
                ValueType = "date",
                Value = "2031-05-20",
                SourceKind = "staff_correction",
                SourceIdentity = "create-audit-test",
                SourceLabel = "Staff",
                PolicyKey = "case-data",
                PolicyVersion = 1,
                ConfirmedByActor = "engineer",
                ConfirmedAtUtc = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync();
        }
        var result = await harness.CreateAudit.ExecuteAsync(await harness.RequestAsync("create-audit-inspection-date"), default);
        await harness.ExecuteSqlAsync(
            $"UPDATE CaseDataFields SET Value = '2031-06-02' WHERE WorkId = '{result.AuditWorkId:D}' AND FieldName = '{CaseDataFieldNames.InspectionDate}'");

        var source = new EfAssessmentWorkspaceSource(
            harness.Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>());
        var audit = Assert.IsType<AssessmentWorkspace>(
            await source.GetAsync(harness.CaseId, CaseWorkSelector.Current)).Assessment.CaseOwned;
        var inspection = Assert.IsType<AssessmentWorkspace>(
            await source.GetAsync(harness.CaseId, CaseWorkSelector.Primary)).Assessment.CaseOwned;

        Assert.Equal(new DateOnly(2031, 6, 2), audit.InspectionDate);
        Assert.Equal(new DateOnly(2031, 5, 20), inspection.InspectionDate);
        Assert.Equal(inspection.ReceivedDate, audit.ReceivedDate);
    }

    private static async Task AssertTheAuditIsAFullCopyAsync(PegasusDbContext context, Harness harness, Guid auditWorkId)
    {
        var sourceSnapshot = await context.CaseDataSnapshots.AsNoTracking()
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == harness.CaseId);
        var auditSnapshot = await context.CaseDataSnapshots.AsNoTracking()
            .Include(item => item.Fields)
            .SingleAsync(item => item.WorkId == auditWorkId);
        Assert.Equal("Audit contact", auditSnapshot.ClaimSourceOverrideContactName);
        Assert.Equal("0113 999 0014", auditSnapshot.ClaimSourceOverrideContactTelephone);
        Assert.Equal("audit-contact@example.test", auditSnapshot.ClaimSourceOverrideContactEmailAddress);
        Assert.Equal(sourceSnapshot.CompletenessPolicyKey, auditSnapshot.CompletenessPolicyKey);
        Assert.Equal(sourceSnapshot.AcceptedAtUtc, auditSnapshot.AcceptedAtUtc);
        Assert.Equal(
            sourceSnapshot.Fields.OrderBy(item => item.FieldName).ThenBy(item => item.ValueKind)
                .Select(item => (item.FieldName, item.ValueKind, item.Value, item.ConfirmedByActor, item.ConfirmedAtUtc)),
            auditSnapshot.Fields.OrderBy(item => item.FieldName).ThenBy(item => item.ValueKind)
                .Select(item => (item.FieldName, item.ValueKind, item.Value, item.ConfirmedByActor, item.ConfirmedAtUtc)));

        var auditFields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == auditWorkId)
            .ToListAsync();
        var fee = Assert.Single(auditFields);
        Assert.Equal("assessment.fee", fee.FieldPath);
        Assert.Equal("150.00", fee.Value);
        Assert.Equal(nameof(ActorKind.Staff), fee.RecordedByKind);

        var sourceSpecifications = await context.CaseRepairSpecifications.AsNoTracking()
            .Include(item => item.Lines)
            .Where(item => item.WorkId == harness.CaseId)
            .ToListAsync();
        var auditSpecifications = await context.CaseRepairSpecifications.AsNoTracking()
            .Include(item => item.Lines)
            .Where(item => item.WorkId == auditWorkId)
            .ToListAsync();
        Assert.Equal(CopiedSpecificationVersions, auditSpecifications.Select(item => item.Version).Order());
        Assert.Empty(auditSpecifications.Select(item => item.Id).Intersect(sourceSpecifications.Select(item => item.Id)));
        var earlier = Assert.Single(auditSpecifications, item => item.Version == 1);
        var current = Assert.Single(auditSpecifications, item => item.Version == 2);
        var draft = Assert.Single(auditSpecifications, item => item.Version == 4);
        Assert.False(earlier.IsCurrent);
        Assert.Equal(nameof(RepairSpecificationState.Draft), earlier.State);
        // A supplementary names a frozen version, which the Audit does not copy (v38 P3).
        Assert.Null(draft.SupplementaryOfSnapshotId);
        Assert.Null(draft.SupplementaryReason);
        Assert.Null(draft.SupplementaryStatement);
        // The Current choice is copied with the estimates: one Current Draft.
        Assert.True(current.IsCurrent);
        Assert.Equal(nameof(RepairSpecificationState.Draft), current.State);
        Assert.Single(auditSpecifications, item => item.IsCurrent);
        Assert.Equal(harness.AiJobId, current.AiJobId);
        Assert.Equal("specification-2", current.CreationOperationKey);
        // The Audit's copy belongs to the same Glass's estimate (operator, 6 October 2026).
        Assert.Equal("33584499", current.GlassVehicleId);
        Assert.Equal("1954488", current.GlassEstimateId);
        Assert.Equal("10203040", current.GlassNatCode);
        Assert.False(current.GlassPlaceholder);
        Assert.Equal("AB12CDE", current.GlassRegistration);
        Assert.Equal(33000, current.GlassMileageMiles);
        Assert.Null(earlier.GlassVehicleId);
        var sourceLine = Assert.Single(sourceSpecifications.Single(item => item.Version == 2).Lines);
        var line = Assert.Single(current.Lines);
        Assert.NotEqual(sourceLine.Id, line.Id);
        Assert.Equal(auditWorkId, line.WorkId);
        Assert.Equal(current.Id, line.RepairSpecificationId);
        Assert.Equal(sourceLine.Materials, line.Materials);
        Assert.Equal(sourceLine.OriginalValuesJson, line.OriginalValuesJson);
        Assert.Equal(sourceLine.SourceDocumentIdentity, line.SourceDocumentIdentity);
        Assert.Equal(sourceLine.SourceRowIdentity, line.SourceRowIdentity);
        Assert.Equal(sourceLine.AmendedBy, line.AmendedBy);
        Assert.Equal(sourceLine.AmendedAtUtc, line.AmendedAtUtc);
        Assert.Equal(sourceLine.Price, line.Price);

        Assert.False(await context.CaseRepairSpecificationSnapshots.AnyAsync(item => item.WorkId == auditWorkId));

        var guide = await context.CaseValuations.AsNoTracking().SingleAsync(item => item.WorkId == auditWorkId);
        Assert.NotEqual(harness.GuideValuationId, guide.Id);
        Assert.Equal(12500m, guide.RetailValue);
        Assert.Equal(harness.GuideStampUtc, guide.RecordedAtUtc);

        var applied = await context.Set<AppliedValuationSnapshotEntity>().AsNoTracking()
            .SingleAsync(item => item.WorkId == auditWorkId);
        Assert.NotEqual(harness.AppliedValuationId, applied.Id);
        Assert.Contains(guide.Id.ToString("D"), applied.SnapshotJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(harness.GuideValuationId.ToString("D"), applied.SnapshotJson, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            EfValuationStore.AppliedSnapshotHash(
                harness.CaseId, 3L, guide.Id, harness.GuideStampUtc, SeededCalculation, 12000m, "Adopted the guide figures"),
            applied.SnapshotHash);
        Assert.Equal(12000m, applied.AcceptedEngineerValue);
        // The copy carries the calculation rows the reads use, re-pointed at the
        // copied guide card like the JSON.
        var calculation = await context.Set<AppliedValuationCalculationEntity>().AsNoTracking()
            .SingleAsync(item => item.SnapshotId == applied.Id);
        Assert.Equal(guide.Id, calculation.GuideValuationId);
        Assert.Equal(3L, calculation.CaseVersion);
        Assert.Equal(12500m, calculation.GuideRetailValue);
        Assert.Equal(12000m, calculation.Proposal);
        Assert.Empty(await context.Set<AppliedValuationAdditionEntity>().AsNoTracking()
            .Where(item => item.SnapshotId == applied.Id).ToListAsync());

        var wording = await context.CaseReportWordings.AsNoTracking().SingleAsync(item => item.WorkId == auditWorkId);
        Assert.Equal("summary", wording.BlockKey);
        Assert.Equal("The Engineer's own summary.", wording.Text);
    }

    private static RetainApprovedMailboxReportSentEvidenceRequest Evidence(
        string suffix,
        DateTimeOffset sentAtUtc,
        DateTimeOffset discoveredAtUtc) => new(
            Guid.NewGuid(),
            Harness.ApprovedMailboxAddress,
            $"sent-folder-{suffix}",
            $"immutable-item-{suffix}",
            $"internet-message-{suffix}",
            $"conversation-{suffix}",
            $"reply-chain-{suffix}",
            $"source-occurrence-{suffix}",
            new string('a', 64),
            new string('b', 64),
            sentAtUtc,
            discoveredAtUtc,
            ActionActor.SystemWorker("approved-mailbox-evidence-ingestion"),
            $"retain-{suffix}");

    private sealed class RecordingPublisher : ICommittedExternalWorkPublisher
    {
        public List<Guid> Published { get; } = [];

        public Task PublishAsync(Guid workItemId, CancellationToken cancellationToken)
        {
            Published.Add(workItemId);
            return Task.CompletedTask;
        }
    }

    /// <summary>The Case folder already exists; the Audit's a. folder is made inside it, or the adapter fails.</summary>
    private sealed class AuditFolderCustody(bool fails = false) : ICaseCustody
    {
        public Task<CaseCustodyRoot> CreateCaseRootAsync(
            Guid caseId, string caseReference, string creationOwnerToken, string operationKey,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The Case folder already exists.");

        public Task<CaseCustodyRoot> GetExistingCaseRootAsync(
            Guid caseId,
            string caseReference,
            CancellationToken cancellationToken) => Task.FromResult(
                new CaseCustodyRoot(caseId, $"case-{caseReference}", caseReference));

        public Task<CustodyDocumentVersion> RetainAcceptedIntakeSourceAsync(
            CaseCustodyRoot root, IntakeSourceCustodyReference source, string operationKey,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("An Audit folder retains no intake source.");

        public Task<string> CreateAuditReferenceFolderAsync(
            CaseCustodyRoot root, string auditReference, string creationOwnerToken, string operationKey,
            CancellationToken cancellationToken) => fails
                ? throw new HttpRequestException("Fixture adapter failure.")
                : Task.FromResult($"{root.RemoteId}/{auditReference}");
    }

    private sealed class Harness : IAsyncDisposable
    {
        public const string ApprovedMailboxIdentity = "instructions";
        public const string ApprovedMailboxAddress = "instructions@collisionengineers.co.uk";

        private readonly LocalDbTestDatabase database;
        private readonly AsyncServiceScope scope;

        private Harness(LocalDbTestDatabase database, AsyncServiceScope scope, Seed seed)
        {
            this.database = database;
            this.scope = scope;
            CaseId = seed.CaseId;
            EngineerId = seed.EngineerId;
            EngineerUserName = seed.EngineerUserName;
            ApprovalId = seed.ApprovalId;
            EvidenceId = seed.EvidenceId;
            GuideValuationId = seed.GuideValuationId;
            AppliedValuationId = seed.AppliedValuationId;
            GuideStampUtc = seed.GuideStampUtc;
            AiJobId = seed.AiJobId;
            Actor = ActionActor.Staff(seed.EngineerId, [StaffRole.Engineer]);
            var services = scope.ServiceProvider;
            Workflows = services.GetRequiredService<ICaseWorkflowStore>();
            Leases = services.GetRequiredService<ILeaseCaseForEdit>();
            CreateAudit = new Pegasus.Core.Lifecycle.CreateAudit(
                services.GetRequiredService<ICreateAuditStore>(),
                Publisher);
        }

        public Guid CaseId { get; }
        public Guid EngineerId { get; }
        public string EngineerUserName { get; }
        public Guid ApprovalId { get; }
        public Guid EvidenceId { get; }
        public Guid GuideValuationId { get; }
        public Guid AppliedValuationId { get; }
        public DateTimeOffset GuideStampUtc { get; }
        public Guid AiJobId { get; }
        public ActionActor Actor { get; }
        public IServiceProvider Services => scope.ServiceProvider;
        public ICaseWorkflowStore Workflows { get; }
        public ILeaseCaseForEdit Leases { get; }
        public RecordingPublisher Publisher { get; } = new();
        public CreateAudit CreateAudit { get; }

        public Task<PegasusDbContext> ContextAsync() => database.CreateContextAsync();

        public Task ExecuteSqlAsync(string sql) => database.ExecuteAsync(sql);

        /// <summary>The Case names a Claim Source holding this Audit reports setting.</summary>
        public async Task NameClaimSourceAsync(string name, string setting)
        {
            var organizationId = Guid.NewGuid();
            await ExecuteSqlAsync(
                $"INSERT INTO Organizations (Role, Id, Name, Version, AuditReports) VALUES (N'claim_source', '{organizationId:D}', N'{name}', 0, N'{setting}')");
            await using var context = await ContextAsync();
            var snapshot = await context.CaseDataSnapshots.Include(item => item.Fields)
                .SingleAsync(item => item.WorkId == CaseId);
            snapshot.Fields.Add(Field(
                snapshot, CaseId, CaseDataFieldNames.ClaimSourceId, "confirmed", organizationId.ToString("D"),
                EngineerId.ToString("D"), DateTimeOffset.UtcNow));
            await context.SaveChangesAsync();
        }

        /// <summary>Adds assessment fields to the Inspection's work, as its Engineer recorded them.</summary>
        public async Task AddAssessmentFieldsAsync(params (string Path, string Value)[] fields)
        {
            await using var context = await database.CreateContextAsync();
            foreach (var (path, value) in fields)
            {
                context.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
                {
                    WorkId = CaseId,
                    FieldPath = path,
                    Value = value,
                    RecordedByKind = nameof(ActorKind.Staff),
                    RecordedBy = EngineerId.ToString("D"),
                    RecordedAtUtc = DateTimeOffset.UtcNow.AddDays(-4)
                });
            }

            await context.SaveChangesAsync();
        }

        public async Task SetEngineerEnabledAsync(bool isEnabled)
        {
            await using var context = await ContextAsync();
            var engineer = await context.Users.SingleAsync(item => item.Id == EngineerId);
            engineer.IsEnabled = isEnabled;
            await context.SaveChangesAsync();
        }

        /// <summary>A second active Principal, so Correct principal has somewhere to go.</summary>
        public async Task SeedPrincipalAsync(string code)
        {
            var organizationId = Guid.NewGuid();
            var lineageId = Guid.NewGuid();
            await ExecuteSqlAsync(
                $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', '{organizationId:D}', N'{code} provider', 0)");
            await ExecuteSqlAsync(
                $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ('{lineageId:D}', '2026-01-01 00:00:00 +00:00')");
            await ExecuteSqlAsync(
                $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, PredecessorId, SuccessorId, IsActive, Version) VALUES ('{Guid.NewGuid():D}', '{organizationId:D}', N'{code}', '{lineageId:D}', NULL, NULL, 1, 0)");
        }

        public async Task<CreateAuditRequest> RequestAsync(string operationKey)
        {
            var (version, token) = await ClaimAsync(operationKey);
            return new(CaseId, version, Actor, operationKey, token);
        }

        /// <summary>
        /// The seeded Case before its Inspection report was sent: With Engineer,
        /// no Sent evidence, and the Report preparation event an exact Sent item
        /// must follow.
        /// </summary>
        public async Task ResetToReportPreparationAsync(DateTimeOffset enteredAtUtc)
        {
            await ExecuteSqlAsync(
                $"UPDATE CaseWorkflows SET State = 'ReportPreparation', ReportSentEvidenceId = NULL WHERE CaseId = '{CaseId:D}'");
            await ExecuteSqlAsync(
                "INSERT INTO CaseWorkflowEvents (Id, CaseId, EventType, OperationKey, RequestHash, ActorKind, ActorSubjectId, ActorRolesJson, Reason, OccurredAtUtc, BeforeVersion, AfterVersion, ResultJson) VALUES ("
                + $"'{Guid.NewGuid():D}', '{CaseId:D}', N'state_ReportPreparation', N'seed-report-preparation', N'{new string('0', 64)}', "
                + $"N'Staff', N'{EngineerId:D}', N'[\"Engineer\"]', NULL, '{enteredAtUtc:O}', 4, 5, NULL)");
        }

        public async Task<LinkReportEvidenceRequest> LinkRequestAsync(string operationKey, Guid evidenceId)
        {
            var (version, token) = await ClaimAsync(operationKey);
            return new(CaseId, version, Actor, operationKey, "The Audit report was sent", token, evidenceId);
        }

        /// <summary>A fresh lease at the current version; a refused command leaves the last one held.</summary>
        public async Task<(long Version, string Token)> ClaimAsync(string operationKey)
        {
            var workflow = await Workflows.GetAsync(CaseId, default)
                ?? throw new InvalidOperationException("The seeded Case has no workflow.");
            var lease = await Leases.ClaimAsync(
                new ClaimCaseEditLeaseRequest(CaseId, workflow.Version, Actor, $"claim-{operationKey}") { TakeOver = true },
                default);
            return (workflow.Version, lease.Token);
        }

        /// <summary>The workflow version and its edit lease, read as one value to compare.</summary>
        public async Task<(long Version, string? LeaseTokenHash, string? LeaseHolder, DateTimeOffset? LeaseExpiresAtUtc)> ReadEditAsync()
        {
            await using var context = await ContextAsync();
            var workflow = await context.CaseWorkflows.AsNoTracking().SingleAsync(item => item.CaseId == CaseId);
            return (workflow.Version, workflow.EditLeaseTokenHash, workflow.EditLeaseHolder, workflow.EditLeaseExpiresAtUtc);
        }

        public async Task<Guid> AuditWorkIdAsync()
        {
            await using var context = await database.CreateContextAsync();
            return await context.CaseWorks.AsNoTracking()
                .Where(item => item.CaseId == CaseId && item.Kind == CaseWorkKinds.Audit)
                .Select(item => item.Id)
                .SingleAsync();
        }

        public async Task<Guid> AuditCustodyWorkIdAsync()
        {
            await using var context = await ContextAsync();
            return await context.ExternalWorkItems.AsNoTracking()
                .Where(item => item.CaseId == CaseId && item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody)
                .Select(item => item.Id)
                .SingleAsync();
        }

        /// <summary>The real custody processor over this database, behind the given adapter.</summary>
        public EfQueuedCustodyProcessor CustodyProcessor(ICaseCustody custody) => new(
            Services.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            Services.GetRequiredService<IExternalWorkStore>(),
            custody,
            Services.GetRequiredService<TimeProvider>());

        public async Task AssertNoAuditAsync()
        {
            await using var context = await ContextAsync();
            Assert.Equal(1, await context.CaseWorks.CountAsync(item => item.CaseId == CaseId));
            Assert.False(await context.ExternalWorkItems.AnyAsync(item => item.CaseId == CaseId
                && item.Kind == ExternalWorkKinds.CreateAuditReferenceCustody));
            Assert.Null(await context.Cases.Where(item => item.Id == CaseId)
                .Select(item => item.AuditReference)
                .SingleAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await scope.DisposeAsync();
            await database.DisposeAsync();
        }

        public static async Task<Harness> CreateAsync()
        {
            var database = await LocalDbTestDatabase.CreateAsync();
            try
            {
                var seed = await SeedAsync(database);
                return new(database, database.CreateAsyncScope(), seed);
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        private static async Task<Seed> SeedAsync(LocalDbTestDatabase database)
        {
            var now = DateTimeOffset.UtcNow;
            var caseId = Guid.NewGuid();
            var engineerId = Guid.NewGuid();
            var engineerUserName = $"create-audit-{engineerId:N}";
            var approvalId = Guid.NewGuid();
            var evidenceId = Guid.NewGuid();
            var guideValuationId = Guid.NewGuid();
            var appliedValuationId = Guid.NewGuid();
            var guideStampUtc = new DateTimeOffset(2031, 5, 1, 9, 0, 0, TimeSpan.Zero);
            var aiJobId = Guid.NewGuid();

            await using (var context = await database.CreateContextAsync())
            {
                var principal = await SeededPrincipals.QdosAsync(context);
                var engineerRoleId = await context.Roles
                    .Where(role => role.NormalizedName == "ENGINEER")
                    .Select(role => role.Id)
                    .SingleAsync();
                context.Users.Add(new PegasusIdentityUser
                {
                    Id = engineerId,
                    UserName = engineerUserName,
                    NormalizedUserName = engineerUserName.ToUpperInvariant(),
                    IsEnabled = true,
                    MustChangePassword = false,
                    SecurityStamp = Guid.NewGuid().ToString("N"),
                    ConcurrencyStamp = Guid.NewGuid().ToString("N")
                });
                context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = engineerId, RoleId = engineerRoleId });
                var mailbox = (await context.ApprovedMailboxes.FindAsync(
                    await TestMailboxId.EnsureApprovedAsync(
                        context, ApprovedMailboxIdentity, ApprovedMailboxAddress, now.AddDays(-30))))!;
                mailbox.AllowOutgoing = true;
                mailbox.SentFolderIdentity = "sent-items";
                mailbox.Version = 2;

                var caseEntity = new CaseEntity
                {
                    Id = caseId,
                    PrincipalId = principal.Id,
                    SequenceLineageId = principal.SequenceLineageId,
                    Year = 2031,
                    Sequence = 7,
                    Reference = Reference,
                    Type = "inspection_and_audit",
                    InitialState = "review",
                    CustodyState = "confirmed",
                    CustodyRootRemoteId = "case-root",
                    CustodyConfirmedAtUtc = now.AddDays(-9),
                    InstructionComplete = true,
                    ImagesComplete = true,
                    CreatedAtUtc = now.AddDays(-10),
                    ConcurrencyToken = Guid.NewGuid()
                };
                context.Cases.Add(caseEntity);
                context.CaseReportApprovals.Add(new CaseReportApprovalEntity
                {
                    Id = approvalId,
                    CaseId = caseId,
                    ArtifactIdentity = $"artifact-{approvalId:N}",
                    ArtifactSha256 = new string('c', 64),
                    ApprovedByKind = nameof(ActorKind.Staff),
                    ApprovedBySubjectId = engineerId.ToString("D"),
                    ApprovedByRolesJson = JsonSerializer.Serialize(new[] { StaffRole.Engineer }),
                    ApprovedAtUtc = now.AddDays(-3)
                });
                context.CaseReportSentEvidence.Add(new CaseReportSentEvidenceEntity
                {
                    Id = evidenceId,
                    CaseId = caseId,
                    MailboxIdentity = ApprovedMailboxAddress,
                    SentFolderIdentity = "sent-items",
                    ImmutableItemIdentity = $"inspection-item-{evidenceId:N}",
                    InternetMessageIdentity = $"inspection-message-{evidenceId:N}",
                    ConversationIdentity = $"inspection-conversation-{evidenceId:N}",
                    ReplyChainIdentity = $"inspection-reply-chain-{evidenceId:N}",
                    SourceOccurrenceIdentity = $"inspection-occurrence-{evidenceId:N}",
                    SourceSha256 = new string('d', 64),
                    MimeSha256 = new string('e', 64),
                    SentAtUtc = now.AddDays(-2),
                    DiscoveredAtUtc = now.AddDays(-2),
                    DiscoveredByKind = nameof(ActorKind.SystemWorker),
                    DiscoveredBySubjectId = "approved-mailbox-evidence-ingestion",
                    RetentionOperationKey = $"retain-inspection-{evidenceId:N}",
                    RetentionRequestHash = new string('f', 64),
                    LinkedAtUtc = now.AddDays(-2),
                    LinkedByKind = nameof(ActorKind.SystemWorker),
                    LinkedBySubjectId = "approved-mailbox-sent-poll",
                    LinkedByRolesJson = "[]"
                });
                context.CaseWorkflows.Add(new CaseWorkflowEntity
                {
                    CaseId = caseId,
                    Case = caseEntity,
                    State = nameof(CaseLifecycleState.ReportSent),
                    StateEnteredAtUtc = now.AddDays(-2),
                    AssignedEngineerId = engineerId,
                    SignOffEngineerId = engineerId,
                    ReportApprovalId = approvalId,
                    ReportSentEvidenceId = evidenceId,
                    Version = 5,
                    ConcurrencyToken = Guid.NewGuid()
                });
                await context.SaveChangesAsync();
            }

            await using (var context = await database.CreateContextAsync())
            {
                SeedInspectionData(context, caseId, engineerId.ToString("D"), now);
                SeedSpecifications(context, caseId, aiJobId, now);
                context.CaseValuations.Add(new CaseValuationEntity
                {
                    Id = guideValuationId,
                    WorkId = caseId,
                    Source = nameof(ValuationSource.Glasses),
                    Date = new DateOnly(2031, 5, 1),
                    Time = new TimeOnly(9, 0),
                    GuideMonth = new DateOnly(2031, 5, 1),
                    Mileage = 42000,
                    RetailValue = 12500m,
                    TradeValue = 11000m,
                    RecordedBy = engineerId.ToString("D"),
                    RecordedAtUtc = guideStampUtc
                });
                // A frozen calculation adopted from the guide card; the copy
                // re-points it and rehashes it from its own proposal.
                var snapshotJson = JsonSerializer.Serialize(
                    new { caseVersion = 3L, guideValuationId, guideValuationStampUtc = guideStampUtc, calculation = SeededCalculation },
                    WebJson);
                context.Set<AppliedValuationSnapshotEntity>().Add(new AppliedValuationSnapshotEntity
                {
                    Id = appliedValuationId,
                    WorkId = caseId,
                    SnapshotJson = snapshotJson,
                    CalculationPolicyVersion = "valuation-calculation/v1",
                    GeneratedByKind = nameof(ActorKind.Staff),
                    GeneratedBySubjectId = engineerId.ToString("D"),
                    SnapshotHash = EfValuationStore.AppliedSnapshotHash(
                        caseId, 3L, guideValuationId, guideStampUtc, SeededCalculation, 12000m, "Adopted the guide figures"),
                    AcceptedEngineerValue = 12000m,
                    AcceptedBy = engineerId.ToString("D"),
                    AcceptedAtUtc = now.AddDays(-4),
                    Reason = "Adopted the guide figures",
                    PolicyVersion = "valuation/v1"
                });
                EfValuationStore.AddCalculationRows(
                    context,
                    appliedValuationId,
                    new(3L, guideValuationId, guideStampUtc, SeededCalculation));
                context.CaseReportWordings.Add(new CaseReportWordingEntity
                {
                    Id = Guid.NewGuid(),
                    WorkId = caseId,
                    BlockKey = "summary",
                    Title = "Summary",
                    Text = "The Engineer's own summary.",
                    Order = 1,
                    Included = true,
                    Manual = false,
                    UpdatedBy = engineerId.ToString("D"),
                    UpdatedAtUtc = now.AddDays(-4)
                });
                await context.SaveChangesAsync();
            }

            return new(
                caseId,
                engineerId,
                engineerUserName,
                approvalId,
                evidenceId,
                guideValuationId,
                appliedValuationId,
                guideStampUtc,
                aiJobId);
        }

        private static void SeedInspectionData(PegasusDbContext context, Guid caseId, string staff, DateTimeOffset now)
        {
            var snapshot = new CaseDataSnapshotEntity
            {
                WorkId = caseId,
                CompletenessPolicyKey = "case-completeness",
                CompletenessPolicyVersion = 1,
                CompletenessPolicySatisfied = true,
                AcceptedAtUtc = now.AddDays(-10),
                ClaimSourceOverrideContactName = "Audit contact",
                ClaimSourceOverrideContactTelephone = "0113 999 0014",
                ClaimSourceOverrideContactEmailAddress = "audit-contact@example.test"
            };
            snapshot.Fields.Add(Field(snapshot, caseId, CaseDataFieldNames.ClaimantName, "confirmed", "Jane Inspection", staff, now));
            snapshot.Fields.Add(Field(snapshot, caseId, CaseDataFieldNames.VehicleRegistration, "fact", "AB12CDE", null, now));
            context.CaseDataSnapshots.Add(snapshot);
            context.CaseAssessmentFields.Add(new CaseAssessmentFieldEntity
            {
                WorkId = caseId,
                FieldPath = "assessment.fee",
                Value = "150.00",
                RecordedByKind = "Staff",
                RecordedBy = staff,
                RecordedAtUtc = now.AddDays(-4)
            });
        }

        private static CaseDataFieldEntity Field(
            CaseDataSnapshotEntity snapshot,
            Guid caseId,
            string name,
            string valueKind,
            string value,
            string? confirmedBy,
            DateTimeOffset now) => new()
        {
            WorkId = caseId,
            Snapshot = snapshot,
            FieldName = name,
            ValueKind = valueKind,
            ValueType = "text",
            Value = value,
            SourceKind = "staff_correction",
            SourceIdentity = "create-audit-test",
            SourceLabel = "Staff",
            PolicyKey = "case-data",
            PolicyVersion = 1,
            ConfirmedByActor = confirmedBy,
            ConfirmedAtUtc = confirmedBy is null ? null : (DateTimeOffset?)now.AddDays(-5)
        };

        /// <summary>
        /// Three specifications: an earlier v1, the v2 in use and a draft v4
        /// supplementing v3, which was discarded and so deleted.
        /// </summary>
        private static void SeedSpecifications(PegasusDbContext context, Guid caseId, Guid aiJobId, DateTimeOffset now)
        {
            var earlier = Specification(caseId, 1, nameof(RepairSpecificationState.Draft), now);
            earlier.Lines.Add(Line(caseId, earlier.Id, now));
            var current = Specification(caseId, 2, nameof(RepairSpecificationState.Draft), now);
            current.IsCurrent = true;
            current.AiJobId = aiJobId;
            current.GlassVehicleId = "33584499";
            current.GlassEstimateId = "1954488";
            current.GlassNatCode = "10203040";
            current.GlassPlaceholder = false;
            current.GlassRegistration = "AB12CDE";
            current.GlassMileageMiles = 33000;
            current.Lines.Add(Line(caseId, current.Id, now));
            var discardedId = Guid.NewGuid();
            var draft = Specification(caseId, 4, nameof(RepairSpecificationState.Draft), now);
            draft.SupplementaryOfSnapshotId = discardedId;
            draft.SupplementaryReason = "additional";
            draft.SupplementaryStatement = "Further damage found.";
            context.CaseRepairSpecifications.AddRange(earlier, current, draft);
            context.CaseRepairSpecificationSnapshots.Add(new CaseRepairSpecificationSnapshotEntity
            {
                Id = Guid.NewGuid(),
                WorkId = caseId,
                SpecificationId = current.Id,
                Number = 1,
                Kind = nameof(RepairSpecificationSnapshotKind.Imported),
                Origin = "import",
                CreatedBy = "engineer",
                CreatedAtUtc = now.AddDays(-5),
                DetailsJson = "{}",
                LinesJson = "[]",
                SupplementaryJson = "{}",
                ContentHash = new string('9', 64),
                Gross = 480m,
                SentOnReport = false
            });
        }

        private static CaseRepairSpecificationEntity Specification(
            Guid caseId,
            int version,
            string state,
            DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            Version = version,
            State = state,
            SourceRoute = nameof(RepairSpecificationSourceRoute.Manual),
            CreatedBy = "engineer",
            CreationOperationKey = $"specification-{version}",
            CreatedAtUtc = now.AddDays(-7 + version),
            Name = $"Estimate {version}",
            VatPercent = 20m,
            LastOperationKey = $"specification-{version}"
        };

        private static CaseEstimateLineEntity Line(Guid caseId, Guid specificationId, DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            WorkId = caseId,
            RepairSpecificationId = specificationId,
            Position = 1,
            LineType = "repair",
            Description = "Front bumper",
            WorkUnits = 10m,
            Quantity = 1,
            Price = 400m,
            RecordedByKind = "Staff",
            RecordedBy = "engineer",
            RecordedAtUtc = now.AddDays(-6),
            Materials = 80m,
            OriginalValuesJson = "{\"price\":380}",
            SourceDocumentIdentity = "estimate.pdf",
            SourceRowIdentity = "row-1",
            AmendedBy = "engineer",
            AmendedAtUtc = now.AddDays(-5)
        };

        private sealed record Seed(
            Guid CaseId,
            Guid EngineerId,
            string EngineerUserName,
            Guid ApprovalId,
            Guid EvidenceId,
            Guid GuideValuationId,
            Guid AppliedValuationId,
            DateTimeOffset GuideStampUtc,
            Guid AiJobId);
    }
}
