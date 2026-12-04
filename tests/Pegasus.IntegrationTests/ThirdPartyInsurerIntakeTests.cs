using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The third party insurer from an e-mailed QDOS instruction to the stored Case
/// and the Automation read (operator, 4 December 2026): real intake, allocation,
/// persistence and HTTP against /mcp. The letter's details are invented.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class ThirdPartyInsurerIntakeTests
{
    [Theory]
    [InlineData("row", ", TP Representative Name row")]
    [InlineData("note", ", Hastings note")]
    public async Task AnInsurerReadFromTheLetterIsStoredOnTheCaseAndReadByAutomation(string anchor, string place)
    {
        // The note wraps, as it does in the letters.
        var printed = anchor == "row"
            ? "TP Representative Name: Hastings Direct"
            : "Please note this is a Hastings\nInsurance case. DO NOT produce an audit\nreport.";
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        string[] thirdPartyRows = ["TP Vehicle: EXAMPLE HATCHBACK", "TP Registration: CD34 EFG", printed];
        var letter = IntakeTestEvidence.CreateDefinitiveQdosInstructionDocument(
            claimantName: "Synthetic Person",
            claimNumber: "SYN-TPI-001",
            registration: "AB12 CDE",
            additionalLines: thirdPartyRows);
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(
            mcpFactory.Services,
            IntakeTestEvidence.CreateEmail(
                "instruction.eml",
                "Please see the attached instruction.",
                attachments: [("100_1_LtrtoEngineerIn.pdf", "application/pdf", letter)]));

        Guid caseId;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var receipt = Assert.IsType<IntakeReceipt>(await scope.ServiceProvider
                .GetRequiredService<IIntakeReceiptQueries>()
                .GetAsync(receiptId, CancellationToken.None));
            var read = Assert.Single(receipt.Fields, field => field.Name == "Third party insurer");
            Assert.Equal(ThirdPartyInsurers.Hastings, read.SuggestedValue);
            caseId = Assert.IsType<Guid>(receipt.CurrentCaseId);

            var data = Assert.IsType<CaseDataProjection>(await scope.ServiceProvider
                .GetRequiredService<ICaseDataQueries>()
                .GetAsync(caseId, CaseWorkSelector.Current, CancellationToken.None));
            var fact = Assert.IsType<CaseDataValue<string>>(data.Claim.ThirdPartyInsurer.Fact);
            Assert.Equal(ThirdPartyInsurers.Hastings, fact.Value);
            Assert.Equal(CaseDataSourceKind.IntakeEvidence, fact.Source.Kind);
            Assert.Equal(receipt.Id.ToString("D"), fact.Source.Identity);
            Assert.StartsWith("PdfContent:", fact.Source.Label, StringComparison.Ordinal);
            Assert.EndsWith(place, fact.Source.Label, StringComparison.Ordinal);
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AllScopes);
        using var get = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_case_get", new { caseId, limit = 1 }));
        var structured = await ReadStructuredContentAsync(get);
        var insurer = structured.GetProperty("thirdPartyInsurer");
        Assert.Equal(JsonValueKind.String, insurer.ValueKind);
        Assert.Equal(ThirdPartyInsurers.Hastings, insurer.GetString());
    }
}
