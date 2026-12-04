using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A Principal's workflow on the automatic route: an e-mailed QDOS
/// instruction through real intake, allocation and acceptance is judged by
/// the Principal's own requirements and runs its creation rule once, in the
/// acceptance's own transaction. The letter's details are invented.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class PrincipalWorkflowIntakeTests
{
    [Fact]
    public async Task AnAutomaticallyAcceptedCaseIsJudgedByItsPrincipalsRequirementsAndRunsItsCreationRule()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var stored = PrincipalWorkflow.ToStoredText(new PrincipalWorkflow(
            PrincipalWorkflow.CurrentVersion,
            [new(PrincipalRequirement.Images, PrincipalRequirementSetting.NotRequired)],
            [
                new PrincipalRule(
                    Guid.NewGuid(), true, PrincipalRuleEvent.CaseCreated, null, [],
                    [new(PrincipalRuleActionKind.AddCaseTask, Text: "Check the instruction")])
            ]));
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();
            Assert.Equal(1, await context.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE Principals SET WorkflowJson = {stored} WHERE Code = N'QDOS'"));
        }

        var letter = IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(
            claimantName: "Synthetic Person",
            claimNumber: "SYN-RULE-001",
            registration: "AB12 CDE");
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            mcpFactory.Services,
            IntakeTestEvidence.CreateEmail(
                "instruction.eml",
                "Please see the attached instruction.",
                attachments: [("100_1_LtrtoEngineerIn.pdf", "application/pdf", letter)]));

        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None));
            var caseId = Assert.IsType<Guid>(receipt.CurrentCaseId);
            await using var context = await scope.ServiceProvider
                .GetRequiredService<IDbContextFactory<PegasusDbContext>>()
                .CreateDbContextAsync();

            var policyKey = await context.CaseDataSnapshots.AsNoTracking()
                .Where(item => item.WorkId == caseId)
                .Select(item => item.CompletenessPolicyKey)
                .SingleAsync();
            Assert.Contains(CaseWorkflowConfiguration.PrincipalKeyMarker, policyKey, StringComparison.Ordinal);
            Assert.Equal(1, await context.CaseTasks.CountAsync(item => item.CaseId == caseId
                && item.Description == "Check the instruction"));
            Assert.Equal(1, await context.CaseWorkflowEvents.CountAsync(item => item.CaseId == caseId
                && item.EventType == PrincipalRulePolicy.RunEventType));
        }
    }
}
