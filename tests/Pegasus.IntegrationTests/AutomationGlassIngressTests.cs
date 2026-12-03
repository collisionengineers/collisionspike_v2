using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Infrastructure.Glass;
using Pegasus.Web.Authentication;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A connector's Glass's session tools over real HTTP against the one
/// server and LocalDB: each tool's
/// success, its scope refusal, its validation refusals and its history line.
/// The provider work of start and finish is proved against the scripted
/// provider in the gateway suite; here no request reaches Glass's.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationGlassIngressTests
{
    /// <summary>The Glass's login of the person the connector acts as: a made-up username.</summary>
    private const string PersonLogin = "connector-ingress-login";

    /// <summary>The lining's three options (glasses7 #356, row 0), all ticked.</summary>
    private static readonly string[] LiningOptions = ["12000", "24119", "90109"];

    private static readonly string[] FogLamp = ["12000"];

    /// <summary>The door's optional trim support kit, as its "Mandatory parts:" page lists it.</summary>
    private static readonly string[] TrimSupportKit = ["8099801.ER."];

    private static readonly string[] SessionGetParameters = ["caseId", "positionId", "read", "sessionId"];

    [Fact]
    public async Task TheGlassToolsNeedTheGlassScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithGlass(WithAutomationMcp(factory));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var casework = await RequestTokenAsync(client, AllScopes);

        using (var get = await PostMcpAsync(client, casework, ToolCallPayload(
            1, "pegasus_glass_session_get", new { caseId })))
        {
            await AssertScopeDeniedAsync(get, AutomationMcp.GlassScope);
        }
        using (var act = await PostMcpAsync(client, casework, ToolCallPayload(
            2, "pegasus_glass_session_act", new { caseId, action = "close", operationKey = "mcp:close-denied", expectedSessionVersion = 0, reason = "No scope." })))
        {
            await AssertScopeDeniedAsync(act, AutomationMcp.GlassScope);
        }
        using (var search = await PostMcpAsync(client, casework, ToolCallPayload(
            3, "pegasus_glass_catalogue_search", new { caseId, term = "door" })))
        {
            await AssertScopeDeniedAsync(search, AutomationMcp.GlassScope);
        }
        using (var position = await PostMcpAsync(client, casework, ToolCallPayload(
            4, "pegasus_glass_position_act", new { caseId, action = "remove", operationKey = "mcp:remove-denied", expectedSessionVersion = 0, positionId = "C1.2.C3.4" })))
        {
            await AssertScopeDeniedAsync(position, AutomationMcp.GlassScope);
        }

        Assert.Equal(4, await CountScopeDenialsAsync(factory));
    }

    /// <summary>
    /// The Automation client's own token names no person, so no Glass's login
    /// is its to use: every Glass's tool refuses it, whatever its scopes.
    /// </summary>
    [Fact]
    public async Task TheAutomationClientsOwnTokenIsRefusedEveryGlassTool()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithGlass(WithAutomationMcp(factory));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.GlassScope);
        var calls = new (string Tool, object Arguments)[]
        {
            ("pegasus_glass_session_get", new { caseId }),
            (
                "pegasus_glass_session_act",
                new { caseId, action = "close", operationKey = "mcp:client-close", expectedSessionVersion = 0, reason = "Stopped." }),
            ("pegasus_glass_catalogue_search", new { caseId, term = "door" }),
            (
                "pegasus_glass_position_act",
                new { caseId, action = "remove", operationKey = "mcp:client-remove", expectedSessionVersion = 0, positionId = "C1.2.C3.4" }),
        };

        for (var index = 0; index < calls.Length; index++)
        {
            using var refused = await PostMcpAsync(
                client, token, ToolCallPayload(index + 1, calls[index].Tool, calls[index].Arguments));
            Assert.Contains(
                Pegasus.Web.Presentation.OperatorLabels.DesktopSignIn.ActionNotAllowed,
                await RefusalAsync(refused),
                StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A person with no enabled Glass's login reads no account: it is their
    /// own login the tools act under, and they have none.
    /// </summary>
    [Fact]
    public async Task APersonWithNoGlassLoginReadsNoAccount()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithGlass(WithAutomationMcp(factory));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await ConnectorTokenAsync(mcpFactory, client, AutomationMcp.GlassScope);

        using var read = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_session_get", new { caseId }));

        var structured = await ReadStructuredContentAsync(read);
        Assert.True(IsAbsent(structured, "session"));
        Assert.True(IsAbsent(structured, "account"));
    }

    /// <summary>
    /// session_get on a Case with no connector session answers none and a
    /// free account; with one, its state and version, and the account held
    /// by the connector on that Case. Nothing names a member of staff.
    /// </summary>
    [Fact]
    public async Task SessionGetReadsTheConnectorsSessionAndWhoHoldsTheAccount()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithGlass(WithAutomationMcp(factory));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);

        using (var none = await PostMcpAsync(client, token, ToolCallPayload(
            1, "pegasus_glass_session_get", new { caseId })))
        {
            var structured = await ReadStructuredContentAsync(none);
            Assert.True(IsAbsent(structured, "session"));
            Assert.True(structured.GetProperty("account").GetProperty("free").GetBoolean());
        }

        var sessionId = await SeedConnectorSessionAsync(mcpFactory, caseId);
        using (var read = await PostMcpAsync(client, token, ToolCallPayload(
            2, "pegasus_glass_session_get", new { caseId })))
        {
            var structured = await ReadStructuredContentAsync(read);
            var session = structured.GetProperty("session");
            Assert.Equal(sessionId, session.GetProperty("sessionId").GetGuid());
            Assert.Equal("Active", session.GetProperty("state").GetString());
            Assert.Equal(0, session.GetProperty("version").GetInt64());
            Assert.False(session.GetProperty("working").GetBoolean());
            var account = structured.GetProperty("account");
            Assert.False(account.GetProperty("free").GetBoolean());
            Assert.Equal("connector", account.GetProperty("heldBy").GetString());
            Assert.Equal(caseId, account.GetProperty("caseId").GetGuid());
            Assert.DoesNotContain(PersonLogin, structured.ToString(), StringComparison.Ordinal);
        }

        Assert.Equal(2, await CountHistoryAsync(factory, "pegasus_glass_session_get"));
    }

    /// <summary>
    /// close ends the connector's session with a reason: nothing is sent to
    /// Glass's, no Case lease is taken, and the account is free. A stale
    /// session version, a missing reason and a session already closed are
    /// refused with their sentences.
    /// </summary>
    [Fact]
    public async Task CloseEndsTheSessionWithAReasonAndRefusesWhatItMust()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithGlass(WithAutomationMcp(factory));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId);

        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_session_act", new
        {
            caseId, action = "close", operationKey = "mcp:close-stale", expectedSessionVersion = 7, reason = "Stopped.",
        })))
        {
            Assert.Contains("changed before it could be closed", await RefusalAsync(stale), StringComparison.Ordinal);
        }
        using (var unreasoned = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_session_act", new
        {
            caseId, action = "close", operationKey = "mcp:close-unreasoned", expectedSessionVersion = 0, reason = " ",
        })))
        {
            Assert.Contains("a reason", await RefusalAsync(unreasoned), StringComparison.Ordinal);
        }

        using (var closed = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_session_act", new
        {
            caseId, action = "close", operationKey = "mcp:close-1", expectedSessionVersion = 0, reason = "The work is done elsewhere.",
        })))
        {
            var structured = await ReadStructuredContentAsync(closed);
            Assert.Equal("Cancelled", structured.GetProperty("session").GetProperty("state").GetString());
            Assert.Equal("mcp:close-1", structured.GetProperty("operationKey").GetString());
        }

        using (var again = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_session_act", new
        {
            caseId, action = "close", operationKey = "mcp:close-2", expectedSessionVersion = 1, reason = "Again.",
        })))
        {
            Assert.Contains(AutomationToolText.GlassNoSession, await RefusalAsync(again), StringComparison.Ordinal);
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'connector_mcp'
              AND EventKind = N'pegasus_glass_session_act'
              AND ActorKind = N'Staff'
              AND Outcome = N'Succeeded'
              AND CorrelationId = N'mcp:close-1'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'glass-repair-estimate-session'
              AND EventKind = N'glass_session_closed'
              AND ActorKind = N'Staff'
              AND Reason = N'The work is done elsewhere.'
            """));
    }

    /// <summary>
    /// The act's own refusals, before anything is asked of Glass's: an action
    /// it does not have, a start without the Case version, and a finish with
    /// no open session on the Case.
    /// </summary>
    [Fact]
    public async Task TheActRefusesAnUnknownActionAMissingVersionAndAFinishWithNoSession()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithGlass(WithAutomationMcp(factory));
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);

        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_session_act", new
        {
            caseId, action = "build", operationKey = "mcp:build-1",
        })))
        {
            Assert.Contains("The action must be one of: start, finish, close.", await RefusalAsync(unknown), StringComparison.Ordinal);
        }
        using (var versionless = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_session_act", new
        {
            caseId, action = "start", operationKey = "mcp:start-1",
        })))
        {
            Assert.Contains("expectedVersion", await RefusalAsync(versionless), StringComparison.Ordinal);
        }
        using (var finish = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_session_act", new
        {
            caseId, action = "finish", operationKey = "mcp:finish-1", expectedVersion = 0, expectedSessionVersion = 0,
        })))
        {
            Assert.Contains(AutomationToolText.GlassNoSession, await RefusalAsync(finish), StringComparison.Ordinal);
        }
        using (var keyless = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_session_act", new
        {
            caseId, action = "close", operationKey = "close-1", expectedSessionVersion = 0, reason = "No key.",
        })))
        {
            Assert.Contains("mcp:", await RefusalAsync(keyless), StringComparison.Ordinal);
        }
    }

    /// <summary>A host that does not reach Glass's refuses both tools with the page's own sentence.</summary>
    [Fact]
    public async Task AHostWithoutGlassRefusesTheTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);

        using var refused = await PostMcpAsync(client, token, ToolCallPayload(
            1, "pegasus_glass_session_get", new { caseId }));

        Assert.Contains(Pegasus.Web.Presentation.CaseWorkspaceLabels.GlassSession.Unavailable, await RefusalAsync(refused), StringComparison.Ordinal);
    }

    /// <summary>
    /// The catalogue search reads the open estimate's lists and pages its
    /// rows by a cursor bound to the session and the term; the position act
    /// adds the row it returned, posted as Glass's dialog serves it, and
    /// answers the act with Glass's own figures and the session's new
    /// version. Each call is a history line. The scripted editor stands in
    /// for Glass's on the host's own named client.
    /// </summary>
    [Fact]
    public async Task SearchPagesTheRowsAndPositionActAddsOne()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);

        string? next;
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_catalogue_search", new
        {
            caseId, term = "door shell", kind = "part", limit = 1,
        })))
        {
            var structured = await ReadStructuredContentAsync(first);
            var row = Assert.Single(structured.GetProperty("items").EnumerateArray());
            Assert.Equal("771", row.GetProperty("row").GetString());
            Assert.Equal("L", row.GetProperty("side").GetString());
            Assert.True(row.GetProperty("paintable").GetBoolean());
            next = structured.GetProperty("nextCursor").GetString();
            Assert.False(string.IsNullOrEmpty(next));
        }
        using (var second = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_catalogue_search", new
        {
            caseId, term = "door shell", kind = "part", limit = 1, cursor = next,
        })))
        {
            var structured = await ReadStructuredContentAsync(second);
            Assert.Equal("790", Assert.Single(structured.GetProperty("items").EnumerateArray()).GetProperty("row").GetString());
            Assert.True(IsAbsent(structured, "nextCursor"));
        }

        long version;
        using (var special = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_catalogue_search", new
        {
            caseId, term = "appraisal", kind = "special_operation",
        })))
        {
            var structured = await ReadStructuredContentAsync(special);
            var row = Assert.Single(structured.GetProperty("items").EnumerateArray());
            Assert.Equal("AC0000073", row.GetProperty("row").GetString());
            Assert.Equal("special_operation", row.GetProperty("kind").GetString());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
            Assert.Equal(3, version);
        }

        using (var added = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-1", expectedSessionVersion = version,
            kind = "special_operation", row = "AC0000073",
        })))
        {
            var structured = await ReadStructuredContentAsync(added);
            var act = structured.GetProperty("act");
            Assert.Equal("added", act.GetProperty("outcome").GetString());
            Assert.Equal(176.96m, act.GetProperty("price").GetDecimal());
            Assert.Contains("A350880.1.A73.A73", act.GetProperty("positionIds").EnumerateArray().Select(id => id.GetString()));
            Assert.Equal(version + 3, structured.GetProperty("session").GetProperty("version").GetInt64());
            Assert.Equal("mcp:add-1", structured.GetProperty("operationKey").GetString());
        }
        Assert.Equal(1, glass.Count("POST /ere/aco/compproc.php"));

        using (var read = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_glass_session_get", new { caseId })))
        {
            var structured = await ReadStructuredContentAsync(read);
            var act = Assert.Single(structured.GetProperty("acts").EnumerateArray());
            Assert.Equal("mcp:add-1", act.GetProperty("operationKey").GetString());
            Assert.Equal("added", act.GetProperty("outcome").GetString());
        }

        Assert.Equal(3, await CountHistoryAsync(factory, "pegasus_glass_catalogue_search"));
        Assert.Equal(1, await CountHistoryAsync(factory, "pegasus_glass_position_act"));
    }

    /// <summary>
    /// A part's equipment question through the tools: an answer on a
    /// remove is refused before anything is asked of Glass's; the search
    /// answers a row with its question, as Glass's names the options, and
    /// every answer that leads to a part; an add with no answer is refused
    /// with the question; an add with inputs.equipment stores the answer and
    /// adds the part as served, and its act keeps the answer, the rows and
    /// the values it changed.
    /// </summary>
    [Fact]
    public async Task APartsEquipmentQuestionIsAnsweredThroughTheTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);

        using (var remove = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_position_act", new
        {
            caseId, action = "remove", operationKey = "mcp:remove-1", expectedSessionVersion = 0, positionId = "C1.2.C3.4",
            inputs = new { equipment = FogLamp },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsEquipmentRefused, await RefusalAsync(remove), StringComparison.Ordinal);
        }
        Assert.Empty(glass.Requests);

        long version;
        using (var found = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_catalogue_search", new { caseId, row = "0" })))
        {
            var structured = await ReadStructuredContentAsync(found);
            var equipment = Assert.Single(structured.GetProperty("items").EnumerateArray()).GetProperty("equipment");
            var options = equipment.GetProperty("options").EnumerateArray().ToList();
            Assert.Equal(LiningOptions, options.Select(option => option.GetProperty("code").GetString()));
            Assert.Equal("Fog Lamp", options[0].GetProperty("name").GetString());
            Assert.Equal("144", options[1].GetProperty("group").GetString());
            Assert.Equal(8, equipment.GetProperty("answers").GetArrayLength());
        }

        // A variant's own part number finds its head, and its row the answers that lead to it.
        using (var keyless = await PostMcpAsync(client, token, ToolCallPayload(21, "pegasus_glass_catalogue_search", new { caseId, row = "276" })))
        {
            var structured = await ReadStructuredContentAsync(keyless);
            var item = Assert.Single(structured.GetProperty("items").EnumerateArray());
            Assert.Equal("274", item.GetProperty("row").GetString());
            var variant = item.GetProperty("variant");
            Assert.Equal("276", variant.GetProperty("row").GetString());
            Assert.Equal("5G0837205NGRU", variant.GetProperty("partNumber").GetString());
            Assert.Equal(2, variant.GetProperty("answers").GetArrayLength());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }

        using (var unanswered = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:lining-1", expectedSessionVersion = version,
            kind = "part", row = "0", operation = "part",
        })))
        {
            var structured = await ReadStructuredContentAsync(unanswered);
            var act = structured.GetProperty("act");
            Assert.Equal("refused", act.GetProperty("outcome").GetString());
            Assert.Equal(GlassEstimateBuildPolicy.EquipmentCode, act.GetProperty("code").GetString());
            Assert.Equal(3, act.GetProperty("equipment").GetProperty("options").GetArrayLength());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }
        Assert.DoesNotContain(glass.Requests, request => request.Query.Contains("globcrit=", StringComparison.Ordinal));

        using (var added = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:lining-2", expectedSessionVersion = version,
            kind = "part", row = "0", operation = "part", inputs = new { equipment = LiningOptions },
        })))
        {
            var act = (await ReadStructuredContentAsync(added)).GetProperty("act");
            Assert.Equal("added", act.GetProperty("outcome").GetString());
            Assert.Equal("0|5", act.GetProperty("rowPair").GetString());
            Assert.True(act.GetProperty("equipmentStored").GetBoolean());
            Assert.Equal(3, act.GetProperty("inputs").GetProperty("equipment").GetArrayLength());
            Assert.Equal(3, act.GetProperty("equipmentChanged").GetArrayLength());
            Assert.Equal(379.00m, act.GetProperty("price").GetDecimal());
        }
        Assert.Single(glass.Requests, request => request.Query.Contains("globcrit=", StringComparison.Ordinal));
        Assert.Equal(2, glass.Count("POST /ere/aco/compproc.php"));
    }

    /// <summary>
    /// preview and the dialog's own inputs through the tools: a
    /// preview answers the door's dialog as a form with Glass's own texts,
    /// what an add with its inputs would send and the question it would meet,
    /// and posts nothing; the add with the question answered, another button
    /// and an optional part ticked is posted, and its act keeps every input
    /// beside Glass's figures. Inputs the act does not take are refused
    /// before anything is asked of Glass's.
    /// </summary>
    [Fact]
    public async Task APreviewAndTheDialogsInputsGoThroughTheTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);

        long version;
        using (var preview = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_position_act", new
        {
            caseId, action = "preview", operationKey = "mcp:preview-1",
            kind = "part", row = "771", operation = "part", inputs = new { operation = "AD" },
        })))
        {
            var structured = await ReadStructuredContentAsync(preview);
            Assert.True(IsAbsent(structured, "act"));
            var dialog = structured.GetProperty("dialog");
            Assert.Equal("part_paintable", dialog.GetProperty("kind").GetString());
            var operations = dialog.GetProperty("operations").EnumerateArray().ToList();
            var sealing = operations.Single(item => item.GetProperty("code").GetString() == "AD");
            Assert.Equal("S (Sealing)", sealing.GetProperty("text").GetString());
            Assert.True(sealing.GetProperty("changeable").GetBoolean());
            var dismantle = operations.Single(item => item.GetProperty("code").GetString() == "Z");
            Assert.True(dismantle.GetProperty("changeable").GetBoolean());
            var sends = dialog.GetProperty("sends");
            Assert.Equal(GlassFailure.EditorRefused, sends.GetProperty("code").GetString());
            var question = sends.GetProperty("questions").EnumerateArray()
                .Single(item => item.GetProperty("kind").GetString() == "no_figures");
            Assert.False(question.GetProperty("answered").GetBoolean());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }
        Assert.Equal(0, glass.Count("POST /ere/aco/compproc.php"));
        Assert.Equal(1, glass.Count("GET /ere/aco/comp.php"));

        using (var added = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-z", expectedSessionVersion = version,
            kind = "part", row = "771", operation = "part",
            inputs = new { operation = "AD", button = "part_and_paint", confirmNoFigures = true, optionalParts = TrimSupportKit },
        })))
        {
            var structured = await ReadStructuredContentAsync(added);
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
            var act = structured.GetProperty("act");
            Assert.Equal("added", act.GetProperty("outcome").GetString());
            var inputs = act.GetProperty("inputs");
            Assert.Equal("AD", inputs.GetProperty("operation").GetString());
            Assert.Equal("part_and_paint", inputs.GetProperty("button").GetString());
            Assert.True(inputs.GetProperty("confirmNoFigures").GetBoolean());
            var kit = act.GetProperty("mandatoryParts").EnumerateArray()
                .Single(item => item.GetProperty("code").GetString() == "8099801.ER.");
            Assert.True(kit.GetProperty("ticked").GetBoolean());
            Assert.True(kit.GetProperty("optional").GetBoolean());
        }
        Assert.Equal(2, glass.Count("POST /ere/aco/compproc.php"));
        Assert.Equal(
            GlassEditorFixture.Text("door_left_ad_part_and_paint.post.txt"),
            glass.Requests.First(request => request.Method == "POST").Body);

        glass.Respond("GET /ere/aco/oldfrnew.php", _ => GlassProviderFixture.EditorPage("door_shell_oldfrnew.html", null));
        using (var renew = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-renew", expectedSessionVersion = version,
            kind = "part", row = "771", operation = "part",
            inputs = new { operation = "AN", confirmNoFigures = true, renew = new { priceDeduction = 10m } },
        })))
        {
            var structured = await ReadStructuredContentAsync(renew);
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
            var act = structured.GetProperty("act");
            Assert.Equal("added", act.GetProperty("outcome").GetString());
            Assert.Equal("AN", act.GetProperty("inputs").GetProperty("operation").GetString());
            Assert.Equal(10m, act.GetProperty("inputs").GetProperty("renew").GetProperty("priceDeduction").GetDecimal());
        }
        // The door's dialog post, then its "Mandatory parts:" page confirmed (BX), as for any add of it.
        Assert.Equal(1, glass.Count("GET /ere/aco/oldfrnew.php"));
        Assert.Equal(4, glass.Count("POST /ere/aco/compproc.php"));
        Assert.Contains(
            "ANReason=Original+price+568.86+%5B%A3%5D+Less+10.00+%5B%25%5D",
            glass.Requests.Last(request => request.Method == "POST" && request.Path == "/ere/aco/compproc.php"
                && !request.Query.Contains("BX=", StringComparison.Ordinal)).Body,
            StringComparison.Ordinal);

        var requests = glass.Requests.Count;
        using (var button = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-x", expectedSessionVersion = 0,
            kind = "part", row = "771", operation = "part", inputs = new { button = "glitter" },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsButtonRefused, await RefusalAsync(button), StringComparison.Ordinal);
        }
        using (var side = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_position_act", new
        {
            caseId, action = "preview", operationKey = "mcp:preview-x",
            kind = "part", row = "771", operation = "part", inputs = new { side = "L" },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsSideRefused, await RefusalAsync(side), StringComparison.Ordinal);
        }
        using (var chosen = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-y", expectedSessionVersion = 0,
            kind = "part", row = "771", operation = "repair", inputs = new { operation = "AE" },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsOperationRefused, await RefusalAsync(chosen), StringComparison.Ordinal);
        }
        using (var special = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-w", expectedSessionVersion = 0,
            kind = "special_operation", row = "AC0000073", inputs = new { confirmNoFigures = true },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsConfirmNoFiguresRefused, await RefusalAsync(special), StringComparison.Ordinal);
        }
        using (var position = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_glass_position_act", new
        {
            caseId, action = "preview", operationKey = "mcp:preview-y", positionId = "C1.2.C3.4", kind = "part",
        })))
        {
            Assert.Contains(AutomationToolText.GlassPreviewPositionAlone, await RefusalAsync(position), StringComparison.Ordinal);
        }
        Assert.Equal(requests, glass.Requests.Count);
    }

    /// <summary>
    /// Typed figures through the tools: a preview gives the hours
    /// box's input and Glass's own hours above which a reason is needed; an
    /// add above them with no reason is refused with its code and nothing is
    /// posted; with the Automation's own reason, a typed price and overlap
    /// hours, each is posted as the canonical text and the act keeps the
    /// inputs beside the figures served and sent. A negative figure, one with
    /// three decimal places, a reason without hours and hours with Part and
    /// Paint are refused before anything is asked of Glass's.
    /// </summary>
    [Fact]
    public async Task TypedFiguresAndTheAutomationsReasonGoThroughTheTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);

        long version;
        using (var preview = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_position_act", new
        {
            caseId, action = "preview", operationKey = "mcp:typed-preview",
            kind = "special_operation", row = "AC0000075", inputs = new { hours = 0.8m },
        })))
        {
            var structured = await ReadStructuredContentAsync(preview);
            var dialog = structured.GetProperty("dialog");
            var hours = dialog.GetProperty("fields").EnumerateArray().Single(field => field.GetProperty("name").GetString() == "Time");
            Assert.Equal("inputs.hours", hours.GetProperty("input").GetString());
            Assert.Equal(0.50m, hours.GetProperty("reasonAbove").GetDecimal());
            var sends = dialog.GetProperty("sends");
            Assert.Equal(GlassAutomationPositionPolicy.ReasonRequiredCode, sends.GetProperty("code").GetString());
            Assert.False(sends.GetProperty("questions").EnumerateArray()
                .Single(item => item.GetProperty("kind").GetString() == "reason").GetProperty("answered").GetBoolean());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }

        using (var unreasoned = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:typed-1", expectedSessionVersion = version,
            kind = "special_operation", row = "AC0000075", inputs = new { hours = 0.8m },
        })))
        {
            var structured = await ReadStructuredContentAsync(unreasoned);
            var act = structured.GetProperty("act");
            Assert.Equal("refused", act.GetProperty("outcome").GetString());
            Assert.Equal(GlassAutomationPositionPolicy.ReasonRequiredCode, act.GetProperty("code").GetString());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }
        Assert.Equal(0, glass.Count("POST /ere/aco/compproc.php"));

        using (var reasoned = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:typed-2", expectedSessionVersion = version,
            kind = "special_operation", row = "AC0000075", inputs = new { hours = 0.8m, reason = "Seized bolts" },
        })))
        {
            var structured = await ReadStructuredContentAsync(reasoned);
            var act = structured.GetProperty("act");
            Assert.Equal("added", act.GetProperty("outcome").GetString());
            Assert.Equal(0.8m, act.GetProperty("inputs").GetProperty("hours").GetDecimal());
            Assert.Equal("Seized bolts", act.GetProperty("inputs").GetProperty("reason").GetString());
            Assert.Equal(0.50m, act.GetProperty("served").GetProperty("hours").GetDecimal());
            Assert.Equal(0.80m, act.GetProperty("sent").GetProperty("hours").GetDecimal());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }

        using (var priced = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:typed-3", expectedSessionVersion = version,
            kind = "special_operation", row = "AC0000073", inputs = new { price = 150m },
        })))
        {
            var structured = await ReadStructuredContentAsync(priced);
            Assert.Equal("added", structured.GetProperty("act").GetProperty("outcome").GetString());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }

        using (var overlapped = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:typed-4", expectedSessionVersion = version,
            kind = "part", row = "193", operation = "part", inputs = new { overlapHours = 0.4m },
        })))
        {
            var structured = await ReadStructuredContentAsync(overlapped);
            Assert.Equal("added", structured.GetProperty("act").GetProperty("outcome").GetString());
            Assert.Equal(0.40m, structured.GetProperty("act").GetProperty("sent").GetProperty("overlapHours").GetDecimal());
        }

        var posts = glass.Requests.Where(request => request.Method == "POST").Select(request => request.Body!).ToList();
        Assert.Equal(3, posts.Count);
        Assert.Contains("&Time=0.80&", posts[0], StringComparison.Ordinal);
        Assert.Contains("&Reason=Seized+bolts&", posts[0], StringComparison.Ordinal);
        Assert.Contains("&Price=150.00&", posts[1], StringComparison.Ordinal);
        Assert.Contains("&Ctime=0.40&", posts[2], StringComparison.Ordinal);

        var requests = glass.Requests.Count;
        using (var negative = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:typed-5", expectedSessionVersion = 0,
            kind = "special_operation", row = "AC0000075", inputs = new { hours = -1m },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsHoursRefused, await RefusalAsync(negative), StringComparison.Ordinal);
        }
        using (var precise = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:typed-6", expectedSessionVersion = 0,
            kind = "special_operation", row = "AC0000073", inputs = new { price = 1.234m },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsPriceRefused, await RefusalAsync(precise), StringComparison.Ordinal);
        }
        using (var unhoured = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:typed-7", expectedSessionVersion = 0,
            kind = "special_operation", row = "AC0000075", inputs = new { reason = "Seized bolts" },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsReasonRefused, await RefusalAsync(unhoured), StringComparison.Ordinal);
        }
        using (var painted = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:typed-8", expectedSessionVersion = 0,
            kind = "part", row = "193", operation = "part", inputs = new { hours = 2m, side = "both" },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsHoursRefused, await RefusalAsync(painted), StringComparison.Ordinal);
        }
        Assert.Equal(requests, glass.Requests.Count);
    }

    /// <summary>
    /// change through the tools: a preview of the walk's windscreen
    /// with typed hours shows its own dialog, Glass's own hours and the
    /// reason it would ask for; a change with the Automation's reason posts
    /// that dialog as the browser posted it, and the act says change and
    /// changed. A change with no inputs, with a kind, or with an equipment
    /// answer is refused before anything is asked of Glass's.
    /// </summary>
    [Fact]
    public async Task APositionIsChangedThroughTheTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        glass.Respond("GET /ere/aco/selected.php", _ => GlassProviderFixture.EditorPage("selected_before_change.html", null));
        glass.Respond("GET /ere/aco/part.php", _ => GlassProviderFixture.EditorPage("windscreen_change_hours.dialog.html", null));
        glass.Respond("POST /ere/aco/compproc.php", request => GlassProviderFixture.EditorPage(
            request.Query.Contains("BX=1", StringComparison.Ordinal)
                ? "windscreen_change_hours.confirm_answer.html"
                : "windscreen_change_hours.answer.html",
            null));
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);

        long version;
        using (var preview = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_position_act", new
        {
            caseId, action = "preview", operationKey = "mcp:change-preview", positionId = Windscreen, inputs = new { hours = 2.8m },
        })))
        {
            var structured = await ReadStructuredContentAsync(preview);
            var dialog = structured.GetProperty("dialog");
            Assert.Equal("part", dialog.GetProperty("kind").GetString());
            var hours = dialog.GetProperty("fields").EnumerateArray().Single(field => field.GetProperty("name").GetString() == "Time");
            Assert.Equal(1.80m, hours.GetProperty("reasonAbove").GetDecimal());
            Assert.Equal(GlassAutomationPositionPolicy.ReasonRequiredCode, dialog.GetProperty("sends").GetProperty("code").GetString());
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }
        Assert.Equal(0, glass.Count("POST /ere/aco/compproc.php"));

        var requests = glass.Requests.Count;
        using (var bare = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_position_act", new
        {
            caseId, action = "change", operationKey = "mcp:change-x", expectedSessionVersion = version, positionId = Windscreen,
        })))
        {
            Assert.Contains(AutomationToolText.GlassChangePositionAndInputs, await RefusalAsync(bare), StringComparison.Ordinal);
        }
        using (var kinded = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_position_act", new
        {
            caseId, action = "change", operationKey = "mcp:change-y", expectedSessionVersion = version, positionId = Windscreen,
            kind = "part", inputs = new { price = 10m },
        })))
        {
            Assert.Contains(AutomationToolText.GlassChangePositionAndInputs, await RefusalAsync(kinded), StringComparison.Ordinal);
        }
        using (var equipped = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_position_act", new
        {
            caseId, action = "change", operationKey = "mcp:change-z", expectedSessionVersion = version, positionId = Windscreen,
            inputs = new { equipment = FogLamp },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsEquipmentRefused, await RefusalAsync(equipped), StringComparison.Ordinal);
        }
        Assert.Equal(requests, glass.Requests.Count);

        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_glass_position_act", new
        {
            caseId, action = "change", operationKey = "mcp:change-1", expectedSessionVersion = version, positionId = Windscreen,
            inputs = new { hours = 2.8m, reason = "test" },
        })))
        {
            var act = (await ReadStructuredContentAsync(changed)).GetProperty("act");
            Assert.Equal("change", act.GetProperty("action").GetString());
            Assert.Equal("changed", act.GetProperty("outcome").GetString());
            Assert.Equal(Windscreen, act.GetProperty("positionId").GetString());
            Assert.Equal(2.80m, act.GetProperty("sent").GetProperty("hours").GetDecimal());
            Assert.Equal("test", act.GetProperty("inputs").GetProperty("reason").GetString());
        }
        Assert.Equal(
            GlassEditorFixture.Text("windscreen_change_hours.post.txt"),
            glass.Requests.First(request => request.Method == "POST").Body);
    }

    /// <summary>The windscreen on the estimate of the operator's walk of 19 November 2026 (#776).</summary>
    private const string Windscreen = "C421260.10.C1100400.2205";

    /// <summary>The bonnet with its paint on the same estimate.</summary>
    private const string Bonnet = "C421280.12.C1060000.2102";

    /// <summary>
    /// Paint through the tools: a preview of the walk's bonnet gives
    /// each paint type and level with Glass's figures, says its figures are
    /// the position's own, and names the paint inputs; a change to 2 Coat at
    /// level II posts its own dialog as the browser posted it, and the act
    /// keeps the paint served and sent. Paint with a remove is refused before
    /// anything is asked of Glass's.
    /// </summary>
    [Fact]
    public async Task APositionsPaintIsChangedThroughTheTools()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        glass.Respond("GET /ere/aco/selected.php", _ => GlassProviderFixture.EditorPage("selected_before_change.html", null));
        glass.Respond("GET /ere/aco/comp.php", _ => GlassProviderFixture.EditorPage("bonnet_change_paint.dialog.html", null));
        glass.Respond("POST /ere/aco/compproc.php", request => GlassProviderFixture.EditorPage(
            request.Query.Contains("BX=1", StringComparison.Ordinal)
                ? "bonnet_change_paint.confirm_answer.html"
                : "bonnet_change_paint.answer.html",
            null));
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);

        long version;
        using (var preview = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_position_act", new
        {
            caseId, action = "preview", operationKey = "mcp:paint-preview", positionId = Bonnet,
            inputs = new { paint = new { coats = "2", level = "2" } },
        })))
        {
            var structured = await ReadStructuredContentAsync(preview);
            var dialog = structured.GetProperty("dialog");
            Assert.Equal("part_paintable", dialog.GetProperty("kind").GetString());
            var paint = dialog.GetProperty("paint");
            Assert.True(paint.GetProperty("positionsOwn").GetBoolean());
            Assert.Contains(paint.GetProperty("choices").EnumerateArray(), choice =>
                choice.GetProperty("coats").GetString() == "2" && choice.GetProperty("level").GetString() == "2");
            Assert.Equal("inputs.paint.level", dialog.GetProperty("fields").EnumerateArray()
                .Single(field => field.GetProperty("name").GetString() == "Lackstufe").GetProperty("input").GetString());
            var sends = dialog.GetProperty("sends");
            Assert.Equal("Part and Paint", sends.GetProperty("button").GetString());
            Assert.Equal("2", sends.GetProperty("paintCoats").GetString());
            Assert.True(IsAbsent(sends, "code"));
            version = structured.GetProperty("session").GetProperty("version").GetInt64();
        }

        var requests = glass.Requests.Count;
        using (var remove = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_position_act", new
        {
            caseId, action = "remove", operationKey = "mcp:paint-remove", expectedSessionVersion = version, positionId = Bonnet,
            inputs = new { paint = new { coats = "2" } },
        })))
        {
            Assert.Contains(AutomationToolText.GlassInputsPaintRefused, await RefusalAsync(remove), StringComparison.Ordinal);
        }
        Assert.Equal(requests, glass.Requests.Count);

        using (var changed = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_position_act", new
        {
            caseId, action = "change", operationKey = "mcp:paint-1", expectedSessionVersion = version, positionId = Bonnet,
            inputs = new { paint = new { coats = "2", level = "2" } },
        })))
        {
            var act = (await ReadStructuredContentAsync(changed)).GetProperty("act");
            Assert.Equal("changed", act.GetProperty("outcome").GetString());
            Assert.Equal("2", act.GetProperty("inputs").GetProperty("paint").GetProperty("coats").GetString());
            Assert.Equal("3", act.GetProperty("served").GetProperty("paintCoats").GetString());
            Assert.Equal(1.40m, act.GetProperty("sent").GetProperty("paintHours").GetDecimal());
        }
        Assert.Equal(
            GlassEditorFixture.Text("bonnet_change_paint.post.txt"),
            glass.Requests.First(request => request.Method == "POST").Body);
    }

    /// <summary>
    /// session_get's read in the Automation's own session, one
    /// request to Glass's each and nothing posted: the positions with
    /// Glass's running totals, one position's figures with its paint, and
    /// Glass's calculation. A position Glass's does not answer for answers
    /// its code and nothing read, and leaves the session open as it was.
    /// </summary>
    [Fact]
    public async Task SessionGetReadsTotalsAPositionAndTheCalculation()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);

        using (var positions = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_session_get", new
        {
            caseId, read = "positions",
        })))
        {
            var structured = await ReadStructuredContentAsync(positions);
            var estimate = structured.GetProperty("estimate");
            Assert.Empty(estimate.GetProperty("positionIds").EnumerateArray());
            var due = Assert.Single(estimate.GetProperty("totals").EnumerateArray());
            Assert.Equal("Amount due (£)", due.GetProperty("label").GetString());
            Assert.Equal(0m, due.GetProperty("amount").GetDecimal());
            Assert.True(IsAbsent(structured, "readCode"));
            Assert.Equal(1, structured.GetProperty("session").GetProperty("version").GetInt64());
        }
        using (var position = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_session_get", new
        {
            caseId, read = "position", positionId = "C350898.20.C1060000.2464",
        })))
        {
            var structured = await ReadStructuredContentAsync(position);
            var figures = structured.GetProperty("position");
            Assert.Equal("Bonnet", figures.GetProperty("description").GetString());
            Assert.Equal("ER", figures.GetProperty("operation").GetString());
            Assert.Equal(412.12m, figures.GetProperty("price").GetDecimal());
            Assert.Equal(0.80m, figures.GetProperty("hours").GetDecimal());
            Assert.Equal("41007290942", figures.GetProperty("partNumber").GetString());
            Assert.True(IsAbsent(figures, "side"));
            Assert.Equal(697.10m, figures.GetProperty("paint").GetProperty("price").GetDecimal());
            Assert.Equal(2.60m, figures.GetProperty("paint").GetProperty("labourTime").GetDecimal());
            Assert.True(IsAbsent(structured, "estimate"));
        }
        using (var calculation = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_session_get", new
        {
            caseId, read = "calculation",
        })))
        {
            var summary = (await ReadStructuredContentAsync(calculation)).GetProperty("calculation");
            Assert.Equal(4, summary.GetProperty("trades").GetArrayLength());
            var body = summary.GetProperty("trades")[0];
            Assert.Equal("Body", body.GetProperty("trade").GetString());
            Assert.Equal(1952.00m, body.GetProperty("labourCosts").GetDecimal());
            Assert.Equal(7336.24m, summary.GetProperty("totalMaterial").GetDecimal());
            Assert.Equal(11008.24m, summary.GetProperty("repairCostsExclVat").GetDecimal());
            Assert.Equal("VAT (20.00 %)", summary.GetProperty("vatLabel").GetString());
            Assert.Equal(13209.89m, summary.GetProperty("repairCostsInclVat").GetDecimal());
        }
        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_session_get", new
        {
            caseId, read = "position", positionId = "C1.2.C3.4",
        })))
        {
            var structured = await ReadStructuredContentAsync(unknown);
            Assert.Equal(GlassFailure.EditorRequest, structured.GetProperty("readCode").GetString());
            Assert.True(IsAbsent(structured, "position"));
            var session = structured.GetProperty("session");
            Assert.Equal("Active", session.GetProperty("state").GetString());
            Assert.True(IsAbsent(session, "failureCode"));
        }

        Assert.Equal(4, glass.Requests.Count);
        Assert.Equal(1, glass.Count("GET /ere/aco/selected.php"));
        Assert.Equal(2, glass.Count("GET /ere/aco/mcode.php"));
        Assert.Equal(1, glass.Count("GET /ere/aco/report.php"));
        Assert.Contains("&cml=C&calcid=0&dummy=", glass.Requests.Single(request => request.Path.EndsWith("/report.php", StringComparison.Ordinal)).Query, StringComparison.Ordinal);
        Assert.Equal(4, await CountHistoryAsync(factory, "pegasus_glass_session_get"));
    }

    /// <summary>
    /// The read's own refusals, before anything is asked of Glass's: a kind
    /// it does not have, a position read with no position id or one that is
    /// not as Glass's lists them, and a position id with another read. The
    /// tool takes read and positionId, and readEstimate no longer.
    /// </summary>
    [Fact]
    public async Task SessionGetRefusesAReadItDoesNotHave()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);

        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_session_get", new { caseId, read = "everything" })))
        {
            Assert.Contains(AutomationToolText.GlassReadRefused, await RefusalAsync(unknown), StringComparison.Ordinal);
        }
        using (var unnamed = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_session_get", new { caseId, read = "position" })))
        {
            Assert.Contains(AutomationToolText.GlassReadPositionIdRefused, await RefusalAsync(unnamed), StringComparison.Ordinal);
        }
        using (var injected = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_session_get", new
        {
            caseId, read = "position", positionId = "C1.2.C3.4&cml=C",
        })))
        {
            Assert.Contains(AutomationToolText.GlassReadPositionIdRefused, await RefusalAsync(injected), StringComparison.Ordinal);
        }
        using (var stray = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_session_get", new
        {
            caseId, read = "positions", positionId = "C1.2.C3.4",
        })))
        {
            Assert.Contains(AutomationToolText.GlassReadPositionIdNotForRead, await RefusalAsync(stray), StringComparison.Ordinal);
        }
        Assert.Empty(glass.Requests);

        using var tools = await PostMcpAsync(client, token, ToolsListPayload(5));
        using var document = await ReadJsonRpcAsync(tools);
        var get = document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "pegasus_glass_session_get");
        Assert.Equal(
            SessionGetParameters,
            get.GetProperty("inputSchema").GetProperty("properties").EnumerateObject()
                .Select(property => property.Name)
                .Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// The two tools' own refusals, before anything is asked of Glass's: a
    /// blank term, a kind or an action they do not have, a part without its
    /// operation, a Case with no Automation session; then, on an open
    /// session, a foreign cursor and a stale session version.
    /// </summary>
    [Fact]
    public async Task SearchAndPositionActRefuseWhatTheyMust()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);

        using (var blank = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_catalogue_search", new { caseId, term = " " })))
        {
            Assert.Contains(AutomationToolText.GlassSearchTermRefused, await RefusalAsync(blank), StringComparison.Ordinal);
        }
        using (var kind = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_catalogue_search", new { caseId, term = "door", kind = "wheel" })))
        {
            Assert.Contains(AutomationToolText.GlassSearchKindRefused, await RefusalAsync(kind), StringComparison.Ordinal);
        }
        using (var none = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_catalogue_search", new { caseId, term = "door" })))
        {
            Assert.Contains(AutomationToolText.GlassNoSession, await RefusalAsync(none), StringComparison.Ordinal);
        }
        using (var move = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_position_act", new
        {
            caseId, action = "move", operationKey = "mcp:move-1", expectedSessionVersion = 0,
        })))
        {
            Assert.Contains(AutomationToolText.GlassPositionActionRefused, await RefusalAsync(move), StringComparison.Ordinal);
        }
        using (var unoperated = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-1", expectedSessionVersion = 0, kind = "part", row = "771",
        })))
        {
            Assert.Contains(AutomationToolText.GlassAddOperationMissing, await RefusalAsync(unoperated), StringComparison.Ordinal);
        }
        using (var sessionless = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-2", expectedSessionVersion = 0,
            kind = "special_operation", row = "AC0000073",
        })))
        {
            Assert.Contains(AutomationToolText.GlassNoSession, await RefusalAsync(sessionless), StringComparison.Ordinal);
        }

        await SeedConnectorSessionAsync(mcpFactory, caseId, withEditor: true);
        using (var foreign = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_glass_catalogue_search", new
        {
            caseId, term = "door", cursor = "not-a-cursor",
        })))
        {
            Assert.Contains("The cursor is invalid", await RefusalAsync(foreign), StringComparison.Ordinal);
        }
        using (var stale = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:add-3", expectedSessionVersion = 7,
            kind = "special_operation", row = "AC0000073",
        })))
        {
            Assert.Contains("is at version 0 and not 7", await RefusalAsync(stale), StringComparison.Ordinal);
        }

        Assert.Empty(glass.Requests);
    }

    /// <summary>
    /// On an Engineer's sessions the tools refuse with the glass.help.* codes
    /// before anything is asked of Glass's: no
    /// window connected, several sessions (session_get lists them and a named
    /// one is chosen), a named session no longer Active; and session_act will
    /// not finish or close an Engineer's session.
    /// </summary>
    [Fact]
    public async Task OnAnEngineersSessionTheToolsRefuseWithTheHelpCodes()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);

        var first = await SeedEngineerSessionAsync(mcpFactory, caseId, "engineer-one");
        using (var unconnected = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:help-add-0", expectedSessionVersion = 0,
            kind = "special_operation", row = "AC0000073",
        })))
        {
            Assert.Contains(GlassSessionHelpPolicy.NoWindowCode, await RefusalAsync(unconnected), StringComparison.Ordinal);
        }
        using (var read = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_glass_session_get", new { caseId })))
        {
            var session = (await ReadStructuredContentAsync(read)).GetProperty("session");
            Assert.Equal(first, session.GetProperty("sessionId").GetGuid());
            Assert.Equal("staff", session.GetProperty("owner").GetString());
            Assert.False(session.GetProperty("windowConnected").GetBoolean());
        }
        using (var finish = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_glass_session_act", new
        {
            caseId, action = "finish", operationKey = "mcp:finish-engineer", expectedVersion = 0, expectedSessionVersion = 0,
        })))
        {
            Assert.Contains(GlassSessionHelpPolicy.NotAutomationSessionCode, await RefusalAsync(finish), StringComparison.Ordinal);
        }
        using (var close = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_glass_session_act", new
        {
            caseId, action = "close", operationKey = "mcp:close-engineer", expectedSessionVersion = 0, reason = "Not mine.",
        })))
        {
            Assert.Contains(GlassSessionHelpPolicy.NotAutomationSessionCode, await RefusalAsync(close), StringComparison.Ordinal);
        }

        var second = await SeedEngineerSessionAsync(mcpFactory, caseId, "engineer-two");
        using (var several = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_glass_catalogue_search", new { caseId, term = "door" })))
        {
            Assert.Contains(GlassSessionHelpPolicy.SeveralCode, await RefusalAsync(several), StringComparison.Ordinal);
        }
        using (var read = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_glass_session_get", new { caseId })))
        {
            var structured = await ReadStructuredContentAsync(read);
            Assert.Equal(GlassSessionHelpPolicy.SeveralCode, structured.GetProperty("code").GetString());
            Assert.Equal(2, structured.GetProperty("sessions").GetArrayLength());
        }
        using (var named = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_glass_catalogue_search", new
        {
            caseId, term = "door", sessionId = second,
        })))
        {
            Assert.Contains(GlassSessionHelpPolicy.NoWindowCode, await RefusalAsync(named), StringComparison.Ordinal);
        }

        await MoveAsync(mcpFactory, second, GlassRepairEstimateSessionState.Importing);
        using (var ended = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_glass_catalogue_search", new
        {
            caseId, term = "door", sessionId = second,
        })))
        {
            Assert.Contains(GlassSessionHelpPolicy.NoSessionCode, await RefusalAsync(ended), StringComparison.Ordinal);
        }

        Assert.Empty(glass.Requests);
    }

    /// <summary>
    /// With the window's key held, position_act adds in the
    /// Engineer's session through help alone: posted as Glass's dialog
    /// serves it, answered with the positions the Engineer added meanwhile
    /// and whether the window shows it, recorded as the Automation's history
    /// row, and the same key again answers that row and sends nothing. The
    /// session's version does not move and no Case lease is taken.
    /// </summary>
    [Fact]
    public async Task PositionActAddsInAnEngineersSessionWithAKeyHeld()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        var sessionId = await SeedEngineerSessionAsync(mcpFactory, caseId, "engineer-one");
        var keys = mcpFactory.Services.GetRequiredService<GlassHelpKeys>();
        var options = mcpFactory.Services.GetRequiredService<GlassRepairEstimateOptions>();
        keys.Hold(sessionId, keys.Read(GlassHelpFrameTests.FrameAddress(
            GlassHelpFrameTests.Url0(options.CallbackFor(GlassHelpFrameTests.Token).AbsoluteUri)))
            ?? throw new InvalidOperationException("The frame was not read."));
        var database = await factory.DatabaseAsync;
        const string HeldLeases = "SELECT COUNT(*) FROM CaseWorkflows WHERE EditLeaseHolder IS NOT NULL";
        var leasesBefore = await database.ScalarAsync<int>(HeldLeases);

        using (var added = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:help-add-1", expectedSessionVersion = 0,
            kind = "special_operation", row = "AC0000073",
        })))
        {
            var structured = await ReadStructuredContentAsync(added);
            var act = structured.GetProperty("act");
            Assert.Equal("added", act.GetProperty("outcome").GetString());
            Assert.Equal("A350880.1.A73.A73", Assert.Single(act.GetProperty("positionIds").EnumerateArray()).GetString());
            Assert.Contains(
                "C350926.27.C2027021.4646",
                structured.GetProperty("alsoNew").EnumerateArray().Select(id => id.GetString()));
            Assert.False(structured.GetProperty("shownInWindow").GetBoolean());
            var session = structured.GetProperty("session");
            Assert.Equal("staff", session.GetProperty("owner").GetString());
            Assert.Equal(0, session.GetProperty("version").GetInt64());
        }
        Assert.Equal(1, glass.Count("POST /ere/aco/compproc.php"));

        using (var replayed = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_position_act", new
        {
            caseId, action = "add", operationKey = "mcp:help-add-1", expectedSessionVersion = 0,
            kind = "special_operation", row = "AC0000073",
        })))
        {
            var structured = await ReadStructuredContentAsync(replayed);
            Assert.Equal("added", structured.GetProperty("act").GetProperty("outcome").GetString());
        }
        Assert.Equal(1, glass.Count("POST /ere/aco/compproc.php"));
        Assert.Equal(0, glass.Count("GET /ere/aco/close.php"));

        Assert.Equal(1, await database.ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'glass-repair-estimate-session'
              AND EventKind = N'glass_session_help_act'
              AND ActorKind = N'Staff'
              AND CorrelationId = N'mcp:help-add-1'
            """));
        // No Case lease was taken: the Engineer keeps the edit.
        Assert.Equal(leasesBefore, await database.ScalarAsync<int>(HeldLeases));
    }

    /// <summary>
    /// In an Engineer's session with the window's key held, the
    /// read is asked through help alone: the calculation is answered,
    /// a position Glass's does not answer for answers its code, nothing is
    /// posted, the session's version does not move and no Case lease is
    /// taken.
    /// </summary>
    [Fact]
    public async Task SessionGetReadsInAnEngineersSessionWithAKeyHeld()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        var glass = new ScriptedGlass();
        GlassProviderFixture.ScriptEditor(glass);
        using var mcpFactory = WithEditor(WithGlass(WithAutomationMcp(factory)), glass);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        using var client = CreateConnector(mcpFactory);
        var token = await GlassConnectorTokenAsync(mcpFactory, client);
        var sessionId = await SeedEngineerSessionAsync(mcpFactory, caseId, "engineer-one");
        var keys = mcpFactory.Services.GetRequiredService<GlassHelpKeys>();
        var options = mcpFactory.Services.GetRequiredService<GlassRepairEstimateOptions>();
        keys.Hold(sessionId, keys.Read(GlassHelpFrameTests.FrameAddress(
            GlassHelpFrameTests.Url0(options.CallbackFor(GlassHelpFrameTests.Token).AbsoluteUri)))
            ?? throw new InvalidOperationException("The frame was not read."));
        var database = await factory.DatabaseAsync;
        const string HeldLeases = "SELECT COUNT(*) FROM CaseWorkflows WHERE EditLeaseHolder IS NOT NULL";
        var leasesBefore = await database.ScalarAsync<int>(HeldLeases);

        using (var calculation = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_glass_session_get", new
        {
            caseId, read = "calculation",
        })))
        {
            var structured = await ReadStructuredContentAsync(calculation);
            Assert.Equal(13209.89m, structured.GetProperty("calculation").GetProperty("repairCostsInclVat").GetDecimal());
            Assert.True(IsAbsent(structured, "code"));
            Assert.True(IsAbsent(structured, "readCode"));
            var session = structured.GetProperty("session");
            Assert.Equal("staff", session.GetProperty("owner").GetString());
            Assert.Equal(0, session.GetProperty("version").GetInt64());
        }
        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_glass_session_get", new
        {
            caseId, read = "position", positionId = "C1.2.C3.4",
        })))
        {
            var structured = await ReadStructuredContentAsync(unknown);
            Assert.Equal(GlassFailure.EditorRequest, structured.GetProperty("readCode").GetString());
            Assert.True(IsAbsent(structured, "code"));
            Assert.True(IsAbsent(structured, "position"));
        }

        Assert.Equal(2, glass.Requests.Count);
        Assert.Equal(0, glass.Count("POST /ere/aco/compproc.php"));
        Assert.Equal(leasesBefore, await database.ScalarAsync<int>(HeldLeases));
    }

    /// <summary>
    /// The host composes Glass's (DevelopmentOffline with Features:LiveGlass)
    /// with reserved test origins. Host
    /// settings are the one channel Program reads this early.
    /// </summary>
    private static WebApplicationFactory<Program> WithGlass(WebApplicationFactory<Program> factory) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Features:LiveGlass", "true");
            builder.UseSetting("Glass:MarketValueAssessorBaseUri", GlassProviderFixture.MvaBase.AbsoluteUri);
            builder.UseSetting("Glass:EstimatorBaseUri", GlassProviderFixture.EstimatorBase.AbsoluteUri);
            builder.UseSetting("Glass:CallbackBaseUri", GlassProviderFixture.CallbackBase.AbsoluteUri);
            builder.UseSetting("Glass:RepairProfileId", GlassProviderFixture.ProfileId);
        });

    /// <summary>
    /// The scripted editor on the host's own named Glass's client, so the
    /// gateway's requests reach it and nothing else.
    /// </summary>
    private static WebApplicationFactory<Program> WithEditor(WebApplicationFactory<Program> factory, ScriptedGlass glass) =>
        factory.WithWebHostBuilder(builder =>
        {
            // The editor's own pace is a browser's; here it waits for nothing.
            builder.UseSetting("Glass:EditorPauseMilliseconds", "0");
            builder.ConfigureTestServices(services => services.Configure<HttpClientFactoryOptions>(
                GlassRepairEstimateOptions.HttpClientName,
                options => options.HttpMessageHandlerBuilderActions.Add(
                    handlerBuilder => handlerBuilder.PrimaryHandler = glass)));
        });

    /// <summary>
    /// A connector's token holding the Glass's scope, approved by the host's
    /// Administrator, whose account holds an enabled Glass's login.
    /// </summary>
    private static async Task<string> GlassConnectorTokenAsync(
        WebApplicationFactory<Program> factory, HttpClient connector)
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var administrator = ActionActor.Staff(
                DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
            var account = await scope.ServiceProvider.GetRequiredService<IGetStaffAccount>().ExecuteAsync(
                new(administrator, DevelopmentOfflineIdentity.AdministratorId), CancellationToken.None);
            var staffAccount = account?.Account
                ?? throw new InvalidOperationException("The seeded staff account was not found.");
            await scope.ServiceProvider.GetRequiredService<IPerUserExternalCredentialAdministration>().ReplaceAsync(
                administrator,
                DevelopmentOfflineIdentity.AdministratorId,
                ExternalCredentialProvider.GlassRepairEstimate,
                expectedCredentialVersion: 0,
                expectedStaffAccountVersion: staffAccount.Version,
                PersonLogin,
                "connector-ingress-synthetic-password",
                enabled: true,
                CancellationToken.None);
        }

        return await ConnectorTokenAsync(factory, connector, AutomationMcp.GlassScope);
    }

    /// <summary>
    /// The protected state of a connector's session whose editor is open on
    /// the scripted estimator, in the shape the gateway keeps it, protected
    /// by the host's own key ring. Every value is made up.
    /// </summary>
    private static string OpenEditorState(IServiceProvider services) =>
        services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(GlassRepairEstimateGateway.ProtectionPurpose)
            .Protect(JsonSerializer.Serialize(new
            {
                registration = "AB12CDE",
                mileageMiles = 33000,
                editor = new
                {
                    baseAddress = GlassProviderFixture.EstimatorBase.AbsoluteUri + "ere/aco/",
                    url0 = "made-up-url0",
                    key = "made-up-session-key",
                    cookies = new Dictionary<string, string>(),
                },
            }));

    /// <summary>
    /// The connector's open session on the Case, as its start records it,
    /// on its person's login: written through the real store. With its editor,
    /// its protected state holds an open editor on the scripted estimator.
    /// </summary>
    private static async Task<Guid> SeedConnectorSessionAsync(
        WebApplicationFactory<Program> factory, Guid caseId, bool withEditor = false)
    {
        var sessionId = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionStore>().CreateAsync(
            new GlassRepairEstimateSessionMaterial(
                new GlassRepairEstimateSession(
                    sessionId,
                    caseId,
                    DevelopmentOfflineIdentity.AdministratorId,
                    CredentialGeneration: 1,
                    GlassAccountKey.Of(PersonLogin),
                    GlassRepairEstimateSessionState.Active,
                    Version: 0,
                    OperationKey: "mcp:seeded-start",
                    SeedUtcNow,
                    ProviderVehicleId: null,
                    ProviderEstimateId: null,
                    FailureCode: null)
                {
                    OwnerKind = ActorKind.Automation,
                },
                protectedProviderState: withEditor
                    ? OpenEditorState(scope.ServiceProvider)
                    : "protected:fixture:not-a-secret",
                GlassRepairEstimateGateway.CallbackDigestOf(GlassRepairEstimateCallbackWebTests.NewCorrelation())),
            CancellationToken.None);
        return sessionId;
    }

    /// <summary>
    /// An Engineer's own Active session on the Case, as their launch records
    /// it on their own made-up login.
    /// </summary>
    private static async Task<Guid> SeedEngineerSessionAsync(
        WebApplicationFactory<Program> factory, Guid caseId, string login)
    {
        var sessionId = Guid.NewGuid();
        var engineerId = Guid.NewGuid();
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionStore>().CreateAsync(
            new GlassRepairEstimateSessionMaterial(
                new GlassRepairEstimateSession(
                    sessionId,
                    caseId,
                    engineerId,
                    CredentialGeneration: 1,
                    GlassAccountKey.Of(login),
                    GlassRepairEstimateSessionState.Active,
                    Version: 0,
                    OperationKey: "launch-" + login,
                    SeedUtcNow,
                    ProviderVehicleId: null,
                    ProviderEstimateId: null,
                    FailureCode: null),
                protectedProviderState: "protected:fixture:not-a-secret",
                GlassRepairEstimateGateway.CallbackDigestOf(GlassRepairEstimateCallbackWebTests.NewCorrelation())),
            CancellationToken.None);
        return sessionId;
    }

    /// <summary>The session moved on, as the Engineer's own Save &amp; Exit moves it.</summary>
    private static async Task MoveAsync(
        WebApplicationFactory<Program> factory, Guid sessionId, GlassRepairEstimateSessionState state)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IGlassRepairEstimateSessionStore>();
        var material = await store.GetAsync(sessionId, CancellationToken.None)
            ?? throw new InvalidOperationException("The session was not seeded.");
        await store.SaveAsync(
            new GlassRepairEstimateSessionMaterial(
                material.Session with { State = state },
                material.ProtectedProviderState,
                material.CallbackDigest,
                material.ResultArtifactsJson),
            material.Session.Version,
            CancellationToken.None);
    }

    private static async Task<int> CountHistoryAsync(IntakeWebApplicationFactory factory, string tool) =>
        await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'connector_mcp'
              AND EventKind = N'{tool}'
              AND ActorKind = N'Staff'
              AND Outcome = N'Succeeded'
            """);

    /// <summary>A refused call's own sentence, as the content blocks carry it.</summary>
    private static async Task<string> RefusalAsync(HttpResponseMessage response)
    {
        using var document = await ReadJsonRpcAsync(response);
        var result = document.RootElement.GetProperty("result");
        Assert.True(
            result.TryGetProperty("isError", out var isError) && isError.GetBoolean(),
            "Expected a refused tool call: " + result);
        return string.Join(
            ' ',
            result.GetProperty("content").EnumerateArray()
                .Select(block => block.TryGetProperty("text", out var text) ? text.GetString() : null)
                .OfType<string>());
    }

    private static bool IsAbsent(JsonElement element, string name) =>
        !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;
}
