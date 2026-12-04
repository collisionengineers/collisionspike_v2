using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A Principal's workflow on real creation: its requirements decide where a
/// Case starts, its rules run in the creation's own transaction once each,
/// and a Principal with no workflow is untouched (operator, 4 December 2026).
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class PrincipalWorkflowPersistenceTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTimeOffset FixedUtcNow = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private static PrincipalWorkflow Workflow(
        IReadOnlyList<PrincipalRequirementChoice>? requirements = null,
        params PrincipalRule[] rules) =>
        new(PrincipalWorkflow.CurrentVersion, requirements ?? [], rules);

    private static PrincipalRule TaskWhenCreated(string text) =>
        new(Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
            [new(PrincipalRuleActionKind.AddCaseTask, Text: text)]);

    private static CaseEditableData CompleteInstruction(bool? inHire = null) => new(
        ClaimantName: "Jane Doe",
        ClaimNumber: "C-1",
        VehicleRegistration: "AB12CDE",
        VehicleMake: "Ford",
        VehicleModel: "Focus",
        VehicleMileage: 42000,
        AccidentCircumstances: "Rear-ended at lights",
        IncidentDate: new DateOnly(2026, 11, 30),
        InspectionAddress: "1 High Street, Leeds",
        InHire: inHire,
        VehicleMileageUnit: "miles",
        InspectionMode: CaseInspectionMode.PhysicalAddress);

    [Fact]
    public async Task ARuleOnCreationAddsItsTaskOnceWithItsOwnHistoryLine()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(rules: TaskWhenCreated("Check the instruction")));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{caseId:D}' AND Description = N'Check the instruction' AND State = 'Open'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = '{PrincipalRulePolicy.RunEventType}'"));
    }

    [Fact]
    public async Task APrincipalWithNoWorkflowGetsNothingAndStartsAsBefore()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, workflow: null);

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = '{PrincipalRulePolicy.RunEventType}'"));
        // A Case made by hand starts with its images incomplete, so the standard holds it Not ready.
        Assert.Equal(nameof(CaseLifecycleState.NotReady), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
    }

    [Fact]
    public async Task APrincipalThatWaivesImagesLetsACompleteCaseStartInReviewWithoutMarkingItsImages()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)]));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal(nameof(CaseLifecycleState.Review), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.False(await database.ScalarAsync<bool>(
            $"SELECT ImagesComplete FROM Cases WHERE Id = '{caseId:D}'"));
    }

    [Fact]
    public async Task ARequiredExtraHoldsACaseThatLacksIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(
            [
                new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired),
                new(PrincipalRequirement.InHireTold, PrincipalRequirementSetting.Required)
            ]));

        var untold = await CreateAsync(database, code, CompleteInstruction());
        var told = await CreateAsync(database, code, CompleteInstruction(inHire: false));

        Assert.Equal(nameof(CaseLifecycleState.NotReady), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{untold:D}'"));
        Assert.Equal(nameof(CaseLifecycleState.Review), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{told:D}'"));
    }

    [Fact]
    public async Task AnIfRuleRunsOnACaseCreatedWithItsFact()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var rule = new PrincipalRule(
            Guid.NewGuid(), true, null, new(PrincipalRuleFact.InHire, [CaseInHire.Yes]), [],
            [new(PrincipalRuleActionKind.AddCaseTask, Text: "Ask for the hire agreement")]);
        var code = await SeedPrincipalAsync(database, Workflow(rules: rule));

        var inHire = await CreateAsync(database, code, CompleteInstruction(inHire: true));
        var notInHire = await CreateAsync(database, code, CompleteInstruction(inHire: false));

        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{inHire:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{notInHire:D}'"));
    }

    [Fact]
    public async Task ARuleThatFillsTheLastRequirementMovesTheCaseOnInTheSameSave()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var rule = new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
            [new(PrincipalRuleActionKind.SetInHire, Value: CaseInHire.No)]);
        var code = await SeedPrincipalAsync(database, Workflow(
            [
                new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired),
                new(PrincipalRequirement.InHireTold, PrincipalRequirementSetting.Required)
            ],
            rule));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal("false", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'{CaseDataFieldNames.InHire}' AND SourceKind = N'principal_setting'"));
        Assert.Equal(nameof(CaseLifecycleState.Review), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.True(await database.ScalarAsync<bool>(
            $"SELECT CompletenessPolicySatisfied FROM CaseDataSnapshots WHERE WorkId = '{caseId:D}'"));
    }

    [Fact]
    public async Task ARulesActNeverSetsOffAnotherRuleInTheSameSave()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var fills = new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
            [new(PrincipalRuleActionKind.SetInHire, Value: CaseInHire.Yes)]);
        var follows = new PrincipalRule(
            Guid.NewGuid(), true, null, new(PrincipalRuleFact.InHire, [CaseInHire.Yes]), [],
            [new(PrincipalRuleActionKind.AddCaseTask, Text: "Ask for the hire agreement")]);
        var code = await SeedPrincipalAsync(database, Workflow(rules: [fills, follows]));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal("true", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'{CaseDataFieldNames.InHire}' AND SourceKind = N'principal_setting'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = '{PrincipalRulePolicy.RunEventType}'"));
    }

    [Fact]
    public async Task TwoTasksInOneRuleAreTwoTasksEachWithItsOwnLine()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var rule = new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
            [
                new(PrincipalRuleActionKind.AddCaseTask, Text: "Check the instruction"),
                new(PrincipalRuleActionKind.AddCaseTask, Text: "Call the claimant")
            ]);
        var code = await SeedPrincipalAsync(database, Workflow(rules: rule));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal(2, await database.ScalarAsync<int>(
            $"SELECT COUNT(DISTINCT Id) FROM CaseTasks WHERE CaseId = '{caseId:D}' AND State = 'Open'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = '{PrincipalRulePolicy.RunEventType}'"));
    }

    [Fact]
    public async Task ACaseMadeByHandMeetsARequiredInspectionDateWithItsReceivedDate()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(
            [
                new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired),
                new(PrincipalRequirement.InspectionDate, PrincipalRequirementSetting.Required)
            ]));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal(nameof(CaseLifecycleState.Review), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'{CaseDataFieldNames.InspectionDate}'"));
    }

    /// <summary>
    /// A one-off for a private customer belongs to the standing Private
    /// customer record, and is judged and run by that record's workflow as
    /// any Principal's Case is.
    /// </summary>
    [Fact]
    public async Task APrivateCustomersCaseFollowsThePrivateCustomerRecordsWorkflow()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var stored = PrincipalWorkflow.ToStoredText(Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
            TaskWhenCreated("Call the customer")));
        await using (var setup = await database.CreateContextAsync())
        {
            Assert.Equal(1, await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {stored} WHERE ReferenceScheme = N'registration' AND IsActive = 1"));
        }

        var caseId = await CreateAsync(database, null, CompleteInstruction() with { ClaimNumber = null });

        Assert.Equal(nameof(CaseLifecycleState.Review), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Contains(
            CaseWorkflowConfiguration.PrincipalKeyMarker,
            await database.ScalarAsync<string>($"SELECT CompletenessPolicyKey FROM CaseDataSnapshots WHERE WorkId = '{caseId:D}'"),
            StringComparison.Ordinal);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{caseId:D}' AND Description = N'Call the customer'"));
    }

    [Fact]
    public async Task ACaseAdmittedUnderItsPrincipalsRequirementsKeepsItAfterThePrincipalReturnsToTheStandard()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)]));
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        await using (var reset = await database.CreateContextAsync())
        {
            await reset.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = NULL WHERE Code = {code}");
        }

        // Unrelated system writes re-judge the Case, each in a fresh context.
        for (var save = 0; save < 2; save++)
        {
            await using var context = await database.CreateContextAsync();
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleAsync(item => item.WorkId == caseId);
            await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }

        Assert.Equal(nameof(CaseLifecycleState.Review), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Contains(
            CaseWorkflowConfiguration.PrincipalKeyMarker,
            await database.ScalarAsync<string>($"SELECT CompletenessPolicyKey FROM CaseDataSnapshots WHERE WorkId = '{caseId:D}'"),
            StringComparison.Ordinal);
        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case)
                .SingleAsync(item => item.CaseId == caseId);
            // Assign Engineer's readiness check lets it through.
            await EfCaseWorkflowStore.RequireReviewReadinessAsync(context, workflow, CancellationToken.None);
        }
        await using (var scope = database.CreateAsyncScope())
        {
            var admitted = await scope.ServiceProvider.GetRequiredService<ICaseWorkflowConfiguration>()
                .GetAdmittedUnderOwnRequirementsAsync([caseId], CancellationToken.None);
            Assert.Contains(caseId, admitted);
        }
    }

    [Fact]
    public async Task ARuleSetsTheClaimSourceWithTheRowsAChosenOneHas()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var claimSourceId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'claim_source', {claimSourceId}, N'Hackney Brokers', {0L})");
        }
        var rule = new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
            [new(PrincipalRuleActionKind.SetClaimSource, TargetId: claimSourceId)]);
        var code = await SeedPrincipalAsync(database, Workflow(rules: rule));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal(claimSourceId.ToString("D"), await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'{CaseDataFieldNames.ClaimSourceId}' AND SourceKind = N'principal_setting'"));
        Assert.Equal("Hackney Brokers", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseDataFields WHERE WorkId = '{caseId:D}' AND FieldName = N'{CaseDataFieldNames.ClaimSourceName}' AND SourceKind = N'principal_setting'"));
    }

    [Fact]
    public async Task ARuleHoldsTheCaseWithTheNativeHoldLine()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var rule = new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
            [new(PrincipalRuleActionKind.PlaceOnHold, Text: "Waiting for the hire agreement")]);
        var code = await SeedPrincipalAsync(database, Workflow(rules: rule));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal(nameof(CaseLifecycleState.Held), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = 'case_held'"));
    }

    [Fact]
    public async Task ARuleSetsAnUnrecordedOutcomeAsARulesFill()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var rule = new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
            [new(PrincipalRuleActionKind.SetOutcome, Value: "repairable")]);
        var code = await SeedPrincipalAsync(database, Workflow(rules: rule));

        var caseId = await CreateAsync(database, code, CompleteInstruction());

        Assert.Equal("repairable", await database.ScalarAsync<string>(
            $"SELECT Value FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = N'{Pegasus.Core.Assessment.AssessmentVocabulary.Outcome}' AND RecordedBy = N'{PrincipalRulePolicy.RecorderId}'"));
    }

    [Fact]
    public async Task AnAdmissionSurvivesAHoldAndASystemWriteWhileHeld()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)]));
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        await using (var setup = await database.CreateContextAsync())
        {
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = NULL WHERE Code = {code}");
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = N'Held', PreHoldState = N'Review' WHERE CaseId = {caseId}");
        }

        // A system write (a lookup filling a field, say) re-judges the held Case.
        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleAsync(item => item.WorkId == caseId);
            await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }

        Assert.Contains(
            CaseWorkflowConfiguration.PrincipalKeyMarker,
            await database.ScalarAsync<string>($"SELECT CompletenessPolicyKey FROM CaseDataSnapshots WHERE WorkId = '{caseId:D}'"),
            StringComparison.Ordinal);
        await using (var release = await database.CreateContextAsync())
        {
            await release.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE CaseWorkflows SET State = N'Review', PreHoldState = NULL WHERE CaseId = {caseId}");
        }
        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case)
                .SingleAsync(item => item.CaseId == caseId);
            await EfCaseWorkflowStore.RequireReviewReadinessAsync(context, workflow, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData("Staff")]
    [InlineData("Automation")]
    public async Task ARuleNeverFillsAnOutcomeAPersonCleared(string actorKind)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var rule = new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
            [new(PrincipalRuleActionKind.SetOutcome, Value: "repairable")]);
        var code = await SeedPrincipalAsync(database, Workflow(rules: rule));
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        var outcome = Pegasus.Core.Assessment.AssessmentVocabulary.Outcome;
        var json = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        await using (var context = await database.CreateContextAsync())
        {
            // A save that recorded an Outcome, then one that cleared it, as
            // the assessment save records them.
            context.ActionHistory.AddRange(
                History(caseId, actorKind,
                    new Dictionary<string, object?> { [outcome] = null },
                    new Dictionary<string, object?> { [outcome] = "total_loss" }, json),
                History(caseId, actorKind,
                    new Dictionary<string, object?> { [outcome] = "total_loss" },
                    new Dictionary<string, object?> { [outcome] = null }, json));
            await context.SaveChangesAsync();
        }

        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows.SingleAsync(item => item.CaseId == caseId);
            workflow.State = nameof(CaseLifecycleState.Review);
            await context.SaveChangesAsync();
        }

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseAssessmentFields WHERE WorkId = '{caseId:D}' AND FieldPath = N'{outcome}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = '{PrincipalRulePolicy.RunEventType}' AND Reason LIKE N'Rule not applied%'"));
    }

    private static ActionHistoryEntity History(
        Guid caseId,
        string actorKind,
        Dictionary<string, object?> before,
        Dictionary<string, object?> after,
        System.Text.Json.JsonSerializerOptions json) => new()
    {
        Id = Guid.NewGuid(),
        AggregateType = "case",
        AggregateId = caseId.ToString("D"),
        EventKind = "case_assessment_saved",
        ActorKind = actorKind,
        ActorSubjectId = Guid.NewGuid().ToString("D"),
        ActorRolesJson = "[]",
        OccurredAtUtc = FixedUtcNow,
        Outcome = "Succeeded",
        CorrelationId = Guid.NewGuid().ToString("N"),
        BeforeJson = System.Text.Json.JsonSerializer.Serialize(new { Fields = before }, json),
        AfterJson = System.Text.Json.JsonSerializer.Serialize(new { Fields = after }, json)
    };

    [Fact]
    public async Task ACommandRunsTheRulesItsPrincipalHadWhenTheCommandReadIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, workflow: null);
        var before = await CreateAsync(database, code, CompleteInstruction());
        var after = await CreateAsync(database, code, CompleteInstruction());
        var stored = PrincipalWorkflow.ToStoredText(Workflow(rules: new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
            [new(PrincipalRuleActionKind.AddCaseTask, Text: "Check the instruction")])));

        // A command that read its Principal (no rules) before the rules were
        // switched on is ordered before them, though it saves after.
        await using (var early = await database.CreateContextAsync())
        {
            var workflow = await early.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == before);
            await using (var admin = await database.CreateContextAsync())
            {
                await admin.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE Principals SET WorkflowJson = {stored} WHERE Code = {code}");
            }

            workflow.State = nameof(CaseLifecycleState.Review);
            await early.SaveChangesAsync();
        }

        // A command that reads it afterwards runs them.
        await using (var late = await database.CreateContextAsync())
        {
            var workflow = await late.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == after);
            workflow.State = nameof(CaseLifecycleState.Review);
            await late.SaveChangesAsync();
        }

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{before:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{after:D}'"));
    }

    [Fact]
    public async Task AStageMoveCostsNoReadMoreWithNoRulesAndIsCountedWithTen()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var plain = await SeedPrincipalAsync(database, workflow: null);
        var first = await CreateAsync(database, plain, CompleteInstruction());
        var second = await CreateAsync(database, plain, CompleteInstruction());
        var before = await StageMoveCommandsAsync(database, first);

        var rules = Enumerable.Range(1, 10)
            .Select(number => new PrincipalRule(
                Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
                [new(PrincipalRuleActionKind.AddCaseTask, Text: $"Task {number}")]))
            .ToArray();
        var ruled = await SeedPrincipalAsync(database, Workflow(rules: rules));
        var third = await CreateAsync(database, ruled, CompleteInstruction());
        var afterRulesExist = await StageMoveCommandsAsync(database, second);
        var withTen = await StageMoveCommandsAsync(database, third);

        output.WriteLine($"Stage move, no Principal with rules: {before} SQL commands.");
        output.WriteLine($"Stage move, its Principal with none, another with ten: {afterRulesExist}.");
        output.WriteLine($"Stage move setting off ten rules: {withTen}.");
        Assert.Equal(before, afterRulesExist);
        Assert.Equal(10, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{third:D}'"));
    }

    /// <summary>The SQL commands one save moving a Case to Review sends, its Case and Principal loaded first.</summary>
    private static async Task<int> StageMoveCommandsAsync(LocalDbTestDatabase database, Guid caseId)
    {
        string connectionString;
        await using (var probe = await database.CreateContextAsync())
        {
            connectionString = probe.Database.GetConnectionString()
                ?? throw new InvalidOperationException("The SQL fixture has no connection string.");
        }

        var counter = new SqlStatementCounter();
        var factory = new Microsoft.EntityFrameworkCore.Infrastructure.PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>()
                .UseSqlServer(connectionString)
                .AddInterceptors(counter)
                .Options);
        await using var context = await factory.CreateDbContextAsync();
        var workflow = await context.CaseWorkflows
            .Include(item => item.Case).ThenInclude(item => item.Principal)
            .SingleAsync(item => item.CaseId == caseId);
        counter.Reset();
        workflow.State = nameof(CaseLifecycleState.Review);
        await context.SaveChangesAsync();
        return counter.Count;
    }

    /// <summary>
    /// A writer's Review gate reads a customised Principal's workflow under a
    /// shared lock its transaction keeps, so an Administrator's save of that
    /// Principal waits until the Case's save is done, and the save's rules
    /// read the revision the gate judged by. Read-committed snapshot is on,
    /// as in production. The Administrator's save is sent with no lock wait.
    /// </summary>
    [Fact]
    public async Task AnAdministratorsSaveWaitsForACaseSaveThatJudgedByItsPrincipal()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
            TaskWhenCreated("Check the instruction")));

        await using (var caseSave = await database.CreateContextAsync())
        {
            var principal = await caseSave.Principals.SingleAsync(item => item.Code == code);
            await using var transaction = await caseSave.Database.BeginTransactionAsync();
            var configuration = await CaseReviewGate.ForSaveAsync(
                caseSave,
                await EfWorkflowConfigurationStore.ReadAsync(caseSave, CancellationToken.None),
                principal,
                CancellationToken.None);
            Assert.NotNull(configuration.Principal);

            await using var admin = await database.CreateContextAsync();
            await admin.Database.OpenConnectionAsync();
            await admin.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 0");
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => admin.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = NULL WHERE Code = {code}"));
            Assert.Equal(1222, SqlErrorNumber(refused));
        }

        await using (var admin = await database.CreateContextAsync())
        {
            Assert.Equal(1, await admin.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = NULL WHERE Code = {code}"));
        }
    }

    /// <summary>
    /// While an Administrator's save of a Principal is uncommitted, a plain
    /// read sees the last committed workflow without waiting, but the held
    /// read a Case's save judges and runs rules by waits for it: the save
    /// never judges by one revision and commits beside another.
    /// </summary>
    [Fact]
    public async Task ACaseSavesHeldReadWaitsForAnAdministratorsUncommittedSave()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)]));
        var changed = PrincipalWorkflow.ToStoredText(Workflow(rules: TaskWhenCreated("Check the instruction")));

        await using var admin = await database.CreateContextAsync();
        await using var transaction = await admin.Database.BeginTransactionAsync();
        Assert.Equal(1, await admin.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Principals SET WorkflowJson = {changed} WHERE Code = {code}"));

        await using var caseSave = await database.CreateContextAsync();
        await caseSave.Database.OpenConnectionAsync();
        await caseSave.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 0");
        var principal = await caseSave.Principals.AsNoTracking().SingleAsync(item => item.Code == code);
        Assert.NotEqual(changed, principal.WorkflowJson);

        var refused = await Assert.ThrowsAnyAsync<Exception>(() =>
            CaseReviewGate.HeldWorkflowJsonAsync(caseSave, principal.Id, CancellationToken.None));
        Assert.Equal(1222, SqlErrorNumber(refused));
    }

    /// <summary>
    /// A command that loaded its Principal with no workflow, then judges the
    /// Case after an Administrator gave the Principal requirements and a
    /// rule, runs the rule of the revision its gate judged by: the Case is
    /// admitted under the new requirements and the Review rule runs with it.
    /// </summary>
    [Fact]
    public async Task AGateAndItsSavesRulesReadOneRevisionWhenThePrincipalChangesMidCommand()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, null);
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        Assert.Equal(nameof(CaseLifecycleState.NotReady), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        var changed = PrincipalWorkflow.ToStoredText(Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
            new PrincipalRule(
                Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
                [new(PrincipalRuleActionKind.AddCaseTask, Text: "Book the inspection")])));

        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            Assert.Null(workflow.Case.Principal.WorkflowJson);
            await using (var admin = await database.CreateContextAsync())
            {
                Assert.Equal(1, await admin.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE Principals SET WorkflowJson = {changed} WHERE Code = {code}"));
            }

            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleAsync(item => item.WorkId == caseId);
            await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }

        Assert.Equal(nameof(CaseLifecycleState.Review), await database.ScalarAsync<string>(
            $"SELECT State FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{caseId:D}' AND Description = N'Book the inspection'"));
    }

    /// <summary>
    /// A form read before a rule filled In hire posts it blank, which is not
    /// staff clearing it: the rule's No stands. A form read after the fill may
    /// clear it.
    /// </summary>
    [Fact]
    public async Task AFormReadBeforeARuleFilledInHireKeepsTheFillAndAFreshFormMayClearIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, null);
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        var editor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await using var scope = database.CreateAsyncScope();
        var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
        var store = scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>();

        async Task<CaseEditLease> ClaimAsync(string key) => await leases.ClaimAsync(
            new(caseId, await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"), editor, key),
            CancellationToken.None);

        async Task<bool?> InHireAsync()
        {
            await using var context = await database.CreateContextAsync();
            return CaseDataFieldWriter.ReadEditable(await EfCaseDataStore.SnapshotQuery(context, tracking: false)
                .SingleAsync(item => item.WorkId == caseId)).InHire;
        }

        async Task SaveAsync(CaseEditLease lease, string key)
        {
            await using var context = await database.CreateContextAsync();
            var dueBy = await context.CaseDueWork.AsNoTracking()
                .Where(item => item.CaseId == caseId).Select(item => item.DueBy).SingleOrDefaultAsync();
            var data = CompleteInstruction();
            await store.SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, editor, key, null, lease.Token)
                {
                    Overview = new(
                        data.ClaimantName, "01234 567890", null, data.ClaimNumber, data.IncidentDate,
                        data.AccidentCircumstances, null, null, null, DueBy: dueBy, InHire: null)
                },
                CancellationToken.None);
        }

        var stale = await ClaimAsync("claim-before-fill");
        await using (var setup = await database.CreateContextAsync())
        {
            var changed = PrincipalWorkflow.ToStoredText(Workflow(
                [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
                new PrincipalRule(
                    Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
                    [new(PrincipalRuleActionKind.SetInHire, Value: CaseInHire.No)])));
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {changed} WHERE Code = {code}");
        }
        // System work re-judges the Case; it moves to Review and the rule fills In hire.
        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleAsync(item => item.WorkId == caseId);
            await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }
        Assert.False(await InHireAsync());

        await SaveAsync(stale, "save-before-fill");
        Assert.False(await InHireAsync());

        await SaveAsync(await ClaimAsync("claim-after-fill"), "save-after-fill");
        Assert.Null(await InHireAsync());
    }

    /// <summary>
    /// A rule's fill counts against a form only for the work it filled: an
    /// Inspection date or an Outcome a rule filled on one work leaves another
    /// work's save to staff, and still guards the work it filled.
    /// </summary>
    [Fact]
    public async Task ARulesFillIsReadOnlyForTheWorkItFilled()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, null);
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        var otherWork = Guid.NewGuid();
        await using var context = await database.CreateContextAsync();
        var version = await context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync();
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            EventType = PrincipalRulePolicy.RunEventType,
            OperationKey = $"rule-if:{Guid.NewGuid():N}:{caseId:N}",
            RequestHash = new string('0', 64),
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "principal-rule",
            ActorRolesJson = "[]",
            OccurredAtUtc = FixedUtcNow,
            BeforeVersion = version,
            AfterVersion = version + 1,
            ResultJson = $$"""{"workId":"{{otherWork:D}}","facts":["{{CaseDataFieldNames.InspectionDate}}"],"filled":{"{{AssessmentVocabulary.Outcome}}":null},"replacedInspectionDate":"2026-12-01"}"""
        });
        await context.SaveChangesAsync();

        var forThisWork = await EfVehicleLookupWorkStore.FilledCaseDataSinceAsync(
            context, caseId, caseId, version, [], CancellationToken.None);
        var forItsWork = await EfVehicleLookupWorkStore.FilledCaseDataSinceAsync(
            context, caseId, otherWork, version, [], CancellationToken.None);

        Assert.Empty(forThisWork.Names);
        Assert.Null(forThisWork.ReplacedInspectionDate);
        Assert.Contains(CaseDataFieldNames.InspectionDate, forItsWork.Names);
        Assert.Equal(new DateOnly(2026, 12, 1), forItsWork.ReplacedInspectionDate);
        // The Outcome it filled, likewise, for the assessment's reconciliation.
        Assert.Empty(await EfVehicleLookupWorkStore.FilledSinceAsync(context, caseId, caseId, version, CancellationToken.None));
        Assert.True((await EfVehicleLookupWorkStore.FilledSinceAsync(context, caseId, otherWork, version, CancellationToken.None))
            .ContainsKey(AssessmentVocabulary.Outcome));
    }

    /// <summary>
    /// A rule changed the Case's Received date and Due by while a member of
    /// staff had the Overview open. Their form posting the dates it showed
    /// keeps the rule's, any other date is refused as a version conflict so
    /// the page catches up, and a form read after the run changes either date.
    /// </summary>
    [Fact]
    public async Task AFormReadBeforeARuleChangedTheCaseDatesKeepsThemAndAnyOtherDateIsAConflict()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, null);
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        var shownReceived = new DateOnly(2026, 11, 20);
        var ruleDueBy = new DateOnly(2026, 12, 28);
        await database.ExecuteAsync(
            $"UPDATE CaseDataSnapshots SET OriginReceivedAtUtc = '2026-11-20T09:00:00+00:00' WHERE WorkId = '{caseId:D}'");
        var editor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await using var scope = database.CreateAsyncScope();
        var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
        var store = scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>();

        async Task<CaseEditLease> ClaimAsync(string key) => await leases.ClaimAsync(
            new(caseId, await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"), editor, key),
            CancellationToken.None);

        Task SaveAsync(CaseEditLease lease, string key, DateOnly? received, DateOnly? dueBy)
        {
            var data = CompleteInstruction();
            return store.SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, editor, key, null, lease.Token)
                {
                    Overview = new(
                        data.ClaimantName, "01234 567890", null, data.ClaimNumber, data.IncidentDate,
                        data.AccidentCircumstances, null, null, null, DueBy: dueBy, ReceivedDate: received)
                },
                CancellationToken.None);
        }

        async Task<(DateOnly Received, DateOnly? DueBy)> DatesAsync()
        {
            await using var context = await database.CreateContextAsync();
            var row = await context.Cases.AsNoTracking()
                .Where(item => item.Id == caseId)
                .Select(item => new { item.CorrectedReceivedAtUtc, item.CreatedAtUtc, item.AcceptedInspectionDeadline })
                .SingleAsync();
            var origin = await context.CaseDataSnapshots.AsNoTracking()
                .Where(item => item.WorkId == caseId).Select(item => item.OriginReceivedAtUtc).SingleAsync();
            var due = await context.CaseDueWork.AsNoTracking()
                .Where(item => item.CaseId == caseId).Select(item => item.DueBy).SingleOrDefaultAsync();
            return (CaseDataPolicy.ReceivedDate(row.CorrectedReceivedAtUtc ?? origin, row.CreatedAtUtc),
                Pegasus.Core.Tasks.CaseDuePolicy.Resolve(due, row.AcceptedInspectionDeadline));
        }

        async Task AssertDatesAsync(DateOnly received, DateOnly? dueBy)
        {
            var dates = await DatesAsync();
            Assert.Equal(received, dates.Received);
            Assert.Equal(dueBy, dates.DueBy);
        }

        var shown = await DatesAsync();
        Assert.Equal(shownReceived, shown.Received);
        var stale = await ClaimAsync("claim-before-rule");
        await using (var setup = await database.CreateContextAsync())
        {
            var changed = PrincipalWorkflow.ToStoredText(Workflow(
                [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
                new PrincipalRule(
                    Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
                    [
                        new(PrincipalRuleActionKind.SetReceivedDateToday),
                        new(PrincipalRuleActionKind.SetDueBy, Date: ruleDueBy)
                    ])));
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {changed} WHERE Code = {code}");
        }
        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleAsync(item => item.WorkId == caseId);
            await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }
        var today = Pegasus.Core.LondonCalendar.DateAt(DateTimeOffset.UtcNow);
        await AssertDatesAsync(today, ruleDueBy);

        // A third date on the old form is refused, and changes nothing.
        await Assert.ThrowsAnyAsync<CaseVersionConflictException>(() =>
            SaveAsync(stale, "stale-other-received", new DateOnly(2026, 11, 21), shown.DueBy));
        await Assert.ThrowsAnyAsync<CaseVersionConflictException>(() =>
            SaveAsync(stale, "stale-other-due-by", shownReceived, new DateOnly(2026, 12, 29)));
        await AssertDatesAsync(today, ruleDueBy);

        // The dates it showed, with an unrelated change: the rule's dates stand.
        await SaveAsync(stale, "stale-shown-dates", shownReceived, shown.DueBy);
        await AssertDatesAsync(today, ruleDueBy);
        await using (var context = await database.CreateContextAsync())
        {
            Assert.Equal("01234 567890", CaseDataFieldWriter.ReadEditable(
                await EfCaseDataStore.SnapshotQuery(context, tracking: false)
                    .SingleAsync(item => item.WorkId == caseId)).ClaimantContactNumber);
        }

        // A form read after the run changes either.
        await SaveAsync(await ClaimAsync("claim-after-rule"), "fresh-dates", new DateOnly(2026, 11, 22), new DateOnly(2026, 12, 30));
        await AssertDatesAsync(new DateOnly(2026, 11, 22), new DateOnly(2026, 12, 30));
        Assert.True(await database.ScalarAsync<bool>(
            $"SELECT DueBySetByStaff FROM CaseDueWork WHERE CaseId = '{caseId:D}'"));
    }

    private static async Task<string> ConnectionStringAsync(LocalDbTestDatabase database)
    {
        await using var probe = await database.CreateContextAsync();
        return probe.Database.GetConnectionString()
            ?? throw new InvalidOperationException("The SQL fixture has no connection string.");
    }

    /// <summary>
    /// A pooled context remembers a Principal's revision for one command only.
    /// A command that read revision A and ended without saving, as a replay
    /// does, leaves nothing for the next command on the same pooled context:
    /// once the Principal is returned to the standard, or its rule switched
    /// off, a stage move runs no rule.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APooledContextForgetsAPrincipalsRevisionWhenItsCommandEnds(bool toStandard)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, Workflow(rules: new PrincipalRule(
            Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
            [new(PrincipalRuleActionKind.AddCaseTask, Text: "Book the inspection")])));
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        var factory = new Microsoft.EntityFrameworkCore.Infrastructure.PooledDbContextFactory<PegasusDbContext>(
            new DbContextOptionsBuilder<PegasusDbContext>().UseSqlServer(await ConnectionStringAsync(database)).Options,
            poolSize: 1);

        DbContextId first;
        await using (var replay = await factory.CreateDbContextAsync())
        {
            var principalId = await replay.Principals.Where(item => item.Code == code).Select(item => item.Id).SingleAsync();
            await using var transaction = await replay.Database.BeginTransactionAsync();
            Assert.NotNull(await CaseReviewGate.HeldWorkflowJsonAsync(replay, principalId, CancellationToken.None));
            first = replay.ContextId;
        }
        // The administrator returns the Principal to the standard, or keeps
        // its workflow and switches the rule off.
        var switchedOff = PrincipalWorkflow.ToStoredText(Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
            new PrincipalRule(
                Guid.NewGuid(), false, PrincipalRuleEvent.ReviewReached, null, [],
                [new(PrincipalRuleActionKind.AddCaseTask, Text: "Book the inspection")])));
        await using (var admin = await database.CreateContextAsync())
        {
            await admin.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {(toStandard ? null : switchedOff)} WHERE Code = {code}");
        }

        await using (var next = await factory.CreateDbContextAsync())
        {
            Assert.Equal(first.InstanceId, next.ContextId.InstanceId);
            var workflow = await next.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            workflow.State = nameof(CaseLifecycleState.Review);
            await next.SaveChangesAsync();
        }

        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = N'{PrincipalRulePolicy.RunEventType}'"));
    }

    /// <summary>
    /// A writer's gate judges by a revision its command already holds, even
    /// when the Principal it loaded earlier had no workflow.
    /// </summary>
    [Fact]
    public async Task AWritersGateJudgesByTheRevisionItsCommandAlreadyHolds()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, null);
        await using var context = await database.CreateContextAsync();
        var principal = await context.Principals.SingleAsync(item => item.Code == code);
        var changed = PrincipalWorkflow.ToStoredText(Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)]));
        await database.ExecuteAsync(
            $"UPDATE Principals SET WorkflowJson = N'{changed!.Replace("'", "''", StringComparison.Ordinal)}' WHERE Code = N'{code}'");

        await using var transaction = await context.Database.BeginTransactionAsync();
        Assert.Equal(changed, await CaseReviewGate.HeldWorkflowJsonAsync(context, principal.Id, CancellationToken.None));
        var configuration = await CaseReviewGate.ForSaveAsync(
            context,
            await EfWorkflowConfigurationStore.ReadAsync(context, CancellationToken.None),
            principal,
            CancellationToken.None);

        Assert.Null(principal.WorkflowJson);
        Assert.NotNull(configuration.Principal);
    }

    /// <summary>
    /// A rule replaced an automatic In hire, Claim Source and Repairer that the page
    /// showed. The page, saved with an unrelated edit, still posts the old
    /// values: the rule's stand, the chosen contact whole. A page read after
    /// the run may choose the old values again.
    /// </summary>
    [Fact]
    public async Task AFormReadBeforeARuleReplacedShownValuesKeepsTheRulesAndAFreshFormMayChooseAgain()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var alpha = Guid.NewGuid();
        var beta = Guid.NewGuid();
        var oakwood = Guid.NewGuid();
        var elm = Guid.NewGuid();
        await database.ExecuteAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'claim_source', '{alpha:D}', N'Alpha Claims', 0), (N'claim_source', '{beta:D}', N'Beta Claims', 0), (N'repairer', '{oakwood:D}', N'Oakwood Repairs', 0), (N'repairer', '{elm:D}', N'Elm Garage', 3)");
        var code = await SeedPrincipalAsync(database, null);
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        await using (var seed = await database.CreateContextAsync())
        {
            CaseDataFieldEntity Fact(string name, string type, string value) => new()
            {
                WorkId = caseId,
                FieldName = name,
                ValueKind = CaseDataCodes.Fact,
                ValueType = type,
                Value = value,
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = "instruction-fixture",
                SourceLabel = "instruction.pdf",
                PolicyKey = "fixture",
                PolicyVersion = 1
            };
            seed.CaseDataFields.AddRange(
                Fact(CaseDataFieldNames.InHire, CaseDataCodes.Text, "true"),
                Fact(CaseDataFieldNames.ClaimSourceId, CaseDataCodes.Text, alpha.ToString("D")),
                Fact(CaseDataFieldNames.ClaimSourceVersion, CaseDataCodes.Integer, "0"),
                Fact(CaseDataFieldNames.ClaimSourceName, CaseDataCodes.Text, "Alpha Claims"),
                Fact(CaseDataFieldNames.RepairerId, CaseDataCodes.Text, oakwood.ToString("D")),
                Fact(CaseDataFieldNames.RepairerVersion, CaseDataCodes.Integer, "0"),
                Fact(CaseDataFieldNames.RepairerName, CaseDataCodes.Text, "Oakwood Repairs"),
                Fact(CaseDataFieldNames.RepairerAddress, CaseDataCodes.Text, "12 Instruction Road"));
            await seed.SaveChangesAsync();
        }
        var editor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await using var scope = database.CreateAsyncScope();
        var leases = scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>();
        var store = scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>();

        async Task<CaseEditLease> ClaimAsync(string key) => await leases.ClaimAsync(
            new(caseId, await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"), editor, key),
            CancellationToken.None);

        // The page resolves the address from the Repairer link it posts:
        // Oakwood's directory address.
        Task SaveShownAsync(CaseEditLease lease, string key, string? repairerAddress = "1 Oak Lane")
        {
            var data = CompleteInstruction();
            return store.SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, editor, key, null, lease.Token)
                {
                    Overview = new(
                        data.ClaimantName, "01234 567890", null, data.ClaimNumber, data.IncidentDate,
                        data.AccidentCircumstances, null, repairerAddress,
                        new CaseWorkspaceClaimSource(alpha, 0, "Alpha Claims", null, null, null),
                        new CaseWorkspaceRepairer(oakwood, 0, "Oakwood Repairs"),
                        InHire: true)
                },
                CancellationToken.None);
        }

        async Task<CaseEditableData> DataAsync()
        {
            await using var context = await database.CreateContextAsync();
            return CaseDataFieldWriter.ReadEditable(await EfCaseDataStore.SnapshotQuery(context, tracking: false)
                .SingleAsync(item => item.WorkId == caseId));
        }

        var stale = await ClaimAsync("claim-before-rule");
        var changed = PrincipalWorkflow.ToStoredText(Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
            new PrincipalRule(
                Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
                [
                    new(PrincipalRuleActionKind.SetInHire, Value: CaseInHire.No),
                    new(PrincipalRuleActionKind.SetClaimSource, TargetId: beta),
                    new(PrincipalRuleActionKind.SetRepairer, TargetId: elm)
                ])));
        await using (var setup = await database.CreateContextAsync())
        {
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {changed} WHERE Code = {code}");
        }
        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleAsync(item => item.WorkId == caseId);
            await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }
        var ruled = await DataAsync();
        Assert.False(ruled.InHire);
        Assert.Equal(beta, ruled.ClaimSourceId);
        Assert.Equal(elm, ruled.RepairerId);

        await SaveShownAsync(stale, "save-shown-values");
        var kept = await DataAsync();
        Assert.False(kept.InHire);
        Assert.Equal(beta, kept.ClaimSourceId);
        Assert.Equal("Beta Claims", kept.ClaimSourceName);
        Assert.Equal(elm, kept.RepairerId);
        Assert.Equal(3, kept.RepairerVersion);
        Assert.Equal("Elm Garage", kept.RepairerName);
        Assert.Equal("12 Instruction Road", kept.RepairerAddress);
        Assert.Equal("01234 567890", kept.ClaimantContactNumber);

        await SaveShownAsync(await ClaimAsync("claim-after-rule"), "save-chosen-again");
        var chosen = await DataAsync();
        Assert.True(chosen.InHire);
        Assert.Equal(alpha, chosen.ClaimSourceId);
        Assert.Equal(oakwood, chosen.RepairerId);
        Assert.Equal("Oakwood Repairs", chosen.RepairerName);
    }

    /// <summary>
    /// An original report recorded in its result only the date it replaced:
    /// its History line lists the fields it wrote. One that filled an empty
    /// Inspection date, then a rule on the same work that replaced it, leave
    /// a page that showed the box empty posting it unchanged. One that wrote
    /// no date leaves the rule's fill the first, and the page showed the
    /// date the rule replaced.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReportsFillThenARulesLeaveAPagePostingTheEmptyInspectionDateToTheRule(bool reportFilledTheDate)
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, null);
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        await using var context = await database.CreateContextAsync();
        var version = await context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync();
        CaseWorkflowEventEntity Line(string type, long after, string resultJson) => new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            EventType = type,
            OperationKey = $"{type}:{Guid.NewGuid():N}",
            RequestHash = new string('0', 64),
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "fixture",
            ActorRolesJson = "[]",
            OccurredAtUtc = FixedUtcNow,
            BeforeVersion = after - 1,
            AfterVersion = after,
            ResultJson = resultJson
        };
        // As the original report's writer records it: the result, and the
        // History line with each field it wrote.
        var report = Line(EfDocumentCustodyStore.OriginalReportRecordedEventKind, version + 1,
            $$"""{"CaseId":"{{caseId:D}}","DocumentOccurrenceId":"{{Guid.NewGuid():D}}","FileName":"report.pdf","CaseVersion":{{version + 1}},"ReplacedInspectionDate":null}""");
        var written = reportFilledTheDate
            ? $$"""{"{{CaseDataFieldNames.InspectionDate}}":"2026-12-01","{{CaseDataFieldNames.VehicleMileage}}":"28136"}"""
            : $$"""{"{{CaseDataFieldNames.VehicleMileage}}":"28136"}""";
        context.CaseWorkflowEvents.AddRange(
            report,
            Line(PrincipalRulePolicy.RunEventType, version + 2,
                $$"""{"workId":"{{caseId:D}}","facts":["{{CaseDataFieldNames.InspectionDate}}"],"replacedInspectionDate":"2026-12-01"}"""));
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = caseId.ToString("D"),
            EventKind = EfDocumentCustodyStore.OriginalReportRecordedEventKind,
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "fixture",
            ActorRolesJson = "[]",
            OccurredAtUtc = FixedUtcNow,
            Outcome = "Succeeded",
            CorrelationId = report.OperationKey,
            AfterJson = $$"""{"Id":"{{Guid.NewGuid():D}}","SemanticRole":"AuditReport","Fields":{{written}}}"""
        });
        await context.SaveChangesAsync();

        var filled = await EfVehicleLookupWorkStore.FilledCaseDataSinceAsync(
            context, caseId, caseId, version, [], CancellationToken.None);

        if (reportFilledTheDate)
        {
            Assert.Null(filled.ReplacedInspectionDate);
            Assert.Equal(new DateOnly(2026, 12, 4), CaseWorkspacePolicy.KeepFilledInspectionDate(
                caseId, version, version + 2, null, new DateOnly(2026, 12, 4), filled.ReplacedInspectionDate));
        }
        else
        {
            Assert.Equal(new DateOnly(2026, 12, 1), filled.ReplacedInspectionDate);
        }
    }

    /// <summary>
    /// Two rules fill an empty Inspection date in turn while a page that
    /// showed it empty is open: the page still posting the empty box did
    /// not change it, and the later rule's date stands.
    /// </summary>
    [Fact]
    public async Task TwoFillsOfAnEmptyInspectionDateLeaveAPagePostingTheEmptyBoxToTheLatest()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var code = await SeedPrincipalAsync(database, null);
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        await using var context = await database.CreateContextAsync();
        var version = await context.CaseWorkflows.Where(item => item.CaseId == caseId).Select(item => item.Version).SingleAsync();
        CaseWorkflowEventEntity Run(long after, string replaced) => new()
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            EventType = PrincipalRulePolicy.RunEventType,
            OperationKey = $"rule-when:{Guid.NewGuid():N}:{caseId:N}",
            RequestHash = new string('0', 64),
            ActorKind = nameof(ActorKind.SystemWorker),
            ActorSubjectId = "principal-rule",
            ActorRolesJson = "[]",
            OccurredAtUtc = FixedUtcNow,
            BeforeVersion = after - 1,
            AfterVersion = after,
            ResultJson = $$"""{"workId":"{{caseId:D}}","facts":["{{CaseDataFieldNames.InspectionDate}}"],"replacedInspectionDate":{{replaced}}}"""
        };
        context.CaseWorkflowEvents.AddRange(Run(version + 1, "null"), Run(version + 2, "\"2026-12-03\""));
        await context.SaveChangesAsync();

        var filled = await EfVehicleLookupWorkStore.FilledCaseDataSinceAsync(
            context, caseId, caseId, version, [], CancellationToken.None);

        Assert.Contains(CaseDataFieldNames.InspectionDate, filled.Names);
        Assert.Null(filled.ReplacedInspectionDate);
        Assert.Equal(new DateOnly(2026, 12, 4), CaseWorkspacePolicy.KeepFilledInspectionDate(
            caseId, version, version + 2, null, new DateOnly(2026, 12, 4), filled.ReplacedInspectionDate));
    }

    /// <summary>
    /// A rule's Claim Source replaces the old automatic one whole: a contact
    /// name, telephone or e-mail the new source has not got is cleared, not
    /// left on the new source. A Case whose Claim Source contact staff
    /// overrode keeps its source, and the rule is not applied there.
    /// </summary>
    [Fact]
    public async Task ARulesClaimSourceReplacesTheOldOnesDetailsAndNeverAStaffOverride()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var alpha = Guid.NewGuid();
        var beta = Guid.NewGuid();
        await database.ExecuteAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version, Telephone, Email) VALUES (N'claim_source', '{alpha:D}', N'Alpha Claims', 0, N'0111 111111', N'alpha@example.test'), (N'claim_source', '{beta:D}', N'Beta Claims', 0, NULL, NULL)");
        var code = await SeedPrincipalAsync(database, null);
        var plain = await CreateAsync(database, code, CompleteInstruction());
        var overridden = await CreateAsync(database, code, CompleteInstruction());
        await using (var seed = await database.CreateContextAsync())
        {
            foreach (var caseId in new[] { plain, overridden })
            {
                CaseDataFieldEntity Fact(string name, string type, string value) => new()
                {
                    WorkId = caseId,
                    FieldName = name,
                    ValueKind = CaseDataCodes.Fact,
                    ValueType = type,
                    Value = value,
                    SourceKind = CaseDataCodes.IntakeEvidence,
                    SourceIdentity = "instruction-fixture",
                    SourceLabel = "instruction.pdf",
                    PolicyKey = "fixture",
                    PolicyVersion = 1
                };
                seed.CaseDataFields.AddRange(
                    Fact(CaseDataFieldNames.ClaimSourceId, CaseDataCodes.Text, alpha.ToString("D")),
                    Fact(CaseDataFieldNames.ClaimSourceVersion, CaseDataCodes.Integer, "0"),
                    Fact(CaseDataFieldNames.ClaimSourceName, CaseDataCodes.Text, "Alpha Claims"),
                    Fact(CaseDataFieldNames.ClaimSourceContactName, CaseDataCodes.Text, "Ann Alpha"),
                    Fact(CaseDataFieldNames.ClaimSourceContactTelephone, CaseDataCodes.Text, "0111 111111"),
                    Fact(CaseDataFieldNames.ClaimSourceContactEmailAddress, CaseDataCodes.Text, "alpha@example.test"));
            }
            await seed.SaveChangesAsync();
        }
        await database.ExecuteAsync(
            $"UPDATE CaseDataSnapshots SET ClaimSourceOverrideContactTelephone = N'0222 222222' WHERE WorkId = '{overridden:D}'");
        var changed = PrincipalWorkflow.ToStoredText(Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
            new PrincipalRule(
                Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
                [new(PrincipalRuleActionKind.SetClaimSource, TargetId: beta)])));
        await using (var setup = await database.CreateContextAsync())
        {
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {changed} WHERE Code = {code}");
        }

        foreach (var caseId in new[] { plain, overridden })
        {
            await using var context = await database.CreateContextAsync();
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleAsync(item => item.WorkId == caseId);
            await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }

        async Task<CaseEditableData> DataAsync(Guid caseId)
        {
            await using var context = await database.CreateContextAsync();
            return CaseDataFieldWriter.ReadEditable(await EfCaseDataStore.SnapshotQuery(context, tracking: false)
                .SingleAsync(item => item.WorkId == caseId));
        }

        var replaced = await DataAsync(plain);
        Assert.Equal(beta, replaced.ClaimSourceId);
        Assert.Equal("Beta Claims", replaced.ClaimSourceName);
        Assert.Null(replaced.ClaimSourceContactName);
        Assert.Null(replaced.ClaimSourceContactTelephone);
        Assert.Null(replaced.ClaimSourceContactEmailAddress);

        var kept = await DataAsync(overridden);
        Assert.Equal(alpha, kept.ClaimSourceId);
        Assert.Equal("0222 222222", kept.ClaimSourceOverrideContactTelephone);
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{overridden:D}' AND EventType = N'{PrincipalRulePolicy.RunEventType}' AND Reason LIKE N'%{PrincipalRulePolicy.SetByPersonReason}%'"));
    }

    /// <summary>
    /// A Repairer staff typed with no directory link is theirs: a rule that
    /// would link another is not applied, and nor is any other of its
    /// actions. The Case keeps the typed name and no link, and the History
    /// records the rule as not applied.
    /// </summary>
    [Fact]
    public async Task ARulesRepairerNeverReplacesARepairerStaffTypedWithoutALink()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var elm = Guid.NewGuid();
        await database.ExecuteAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'repairer', '{elm:D}', N'Elm Garage', 3)");
        var code = await SeedPrincipalAsync(database, null);
        var caseId = await CreateAsync(database, code, CompleteInstruction());
        var editor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await using (var scope = database.CreateAsyncScope())
        {
            var lease = await scope.ServiceProvider.GetRequiredService<ILeaseCaseForEdit>().ClaimAsync(
                new(caseId, await database.ScalarAsync<long>($"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"), editor, "claim-typed-repairer"),
                CancellationToken.None);
            var data = CompleteInstruction();
            await scope.ServiceProvider.GetRequiredService<ICaseWorkspaceStore>().SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, editor, "save-typed-repairer", null, lease.Token)
                {
                    Overview = new(
                        data.ClaimantName, data.ClaimantContactNumber, null, data.ClaimNumber, data.IncidentDate,
                        data.AccidentCircumstances, null, null,
                        null,
                        new CaseWorkspaceRepairer(null, null, "Oakwood Repairs"),
                        InHire: data.InHire)
                },
                CancellationToken.None);
        }
        var changed = PrincipalWorkflow.ToStoredText(Workflow(
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
            new PrincipalRule(
                Guid.NewGuid(), true, PrincipalRuleEvent.ReviewReached, null, [],
                [
                    new(PrincipalRuleActionKind.SetRepairer, TargetId: elm),
                    new(PrincipalRuleActionKind.AddCaseTask, Text: "Book the garage")
                ])));
        await using (var setup = await database.CreateContextAsync())
        {
            await setup.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {changed} WHERE Code = {code}");
        }
        await using (var context = await database.CreateContextAsync())
        {
            var workflow = await context.CaseWorkflows
                .Include(item => item.Case).ThenInclude(item => item.Principal)
                .SingleAsync(item => item.CaseId == caseId);
            var snapshot = await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                .SingleAsync(item => item.WorkId == caseId);
            await CaseInstructionCompleteness.ApplyReadinessAsync(context, workflow, snapshot, FixedUtcNow, CancellationToken.None);
            await context.SaveChangesAsync();
        }

        await using var verification = await database.CreateContextAsync();
        var kept = CaseDataFieldWriter.ReadEditable(await EfCaseDataStore.SnapshotQuery(verification, tracking: false)
            .SingleAsync(item => item.WorkId == caseId));
        Assert.Null(kept.RepairerId);
        Assert.Equal("Oakwood Repairs", kept.RepairerName);
        Assert.Equal(0, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseTasks WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await database.ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = N'{PrincipalRulePolicy.RunEventType}' AND Reason LIKE N'%{PrincipalRulePolicy.SetByPersonReason}%'"));
    }

    private static int? SqlErrorNumber(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
        {
            if (error is Microsoft.Data.SqlClient.SqlException sql)
            {
                return sql.Number;
            }
        }

        return null;
    }

    private static async Task<Guid> CreateAsync(LocalDbTestDatabase database, string? code, CaseEditableData data)
    {
        await using var scope = database.CreateAsyncScope();
        var identity = await scope.ServiceProvider
            .GetRequiredService<ICreateManualCase>()
            .ExecuteAsync(
                new(
                    ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                    $"manual-create:{Guid.NewGuid():N}",
                    code,
                    CaseType.Inspection,
                    data),
                CancellationToken.None);
        return identity.CaseId;
    }

    private static async Task<string> SeedPrincipalAsync(LocalDbTestDatabase database, PrincipalWorkflow? workflow)
    {
        var organizationId = Guid.NewGuid();
        var lineageId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var code = $"W{Math.Abs(principalId.GetHashCode() % 997):D3}";
        var stored = workflow is null ? null : PrincipalWorkflow.ToStoredText(workflow);
        await using var context = await database.CreateContextAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Organizations (Role, Id, Name, Version) VALUES (N'principal', {organizationId}, {$"Workflow test {organizationId:N}"}, {0L})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO PrincipalSequenceLineages (Id, CreatedAtUtc) VALUES ({lineageId}, {FixedUtcNow})");
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Principals (Id, OrganizationId, Code, SequenceLineageId, IsActive, Version, WorkflowJson) VALUES ({principalId}, {organizationId}, {code}, {lineageId}, {true}, {0L}, {stored})");
        return code;
    }
}
