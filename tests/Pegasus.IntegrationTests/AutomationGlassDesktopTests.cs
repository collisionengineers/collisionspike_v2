using Pegasus.Core.Identity;
using Pegasus.Web.Presentation;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;
using static Pegasus.IntegrationTests.DesktopSignInTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The Glass's tools are the Automation Actor's: a member of staff signed in
/// from Pegasus Desktop is refused every one of them with the sentence the
/// connector gives that caller, before anything is read, settled or sent.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationGlassDesktopTests
{
    [Fact]
    public async Task AMemberOfStaffSignedInFromPegasusDesktopIsRefusedEveryGlassTool()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var host = WithDesktopSignIn(factory);
        using var desktop = CreateConnector(host);
        var (_, token) = await SignedInStaffAsync(host, desktop, "desktop-glass", StaffRole.Administrator);
        var caseId = Guid.NewGuid();
        var calls = new (string Tool, object Arguments)[]
        {
            ("pegasus_glass_session_get", new { caseId }),
            (
                "pegasus_glass_session_act",
                new { caseId, action = "close", operationKey = "mcp:desktop-glass-close", expectedSessionVersion = 0, reason = "Stopped." }),
            ("pegasus_glass_catalogue_search", new { caseId, term = "door" }),
            (
                "pegasus_glass_position_act",
                new { caseId, action = "remove", operationKey = "mcp:desktop-glass-remove", expectedSessionVersion = 0, positionId = "C1.2.C3.4" }),
        };

        for (var index = 0; index < calls.Length; index++)
        {
            using var refused = await PostMcpAsync(
                desktop, token, ToolCallPayload(index + 1, calls[index].Tool, calls[index].Arguments));
            Assert.Contains(
                OperatorLabels.DesktopSignIn.ActionNotAllowed,
                await ReadErrorTextAsync(refused),
                StringComparison.Ordinal);
        }
    }
}
