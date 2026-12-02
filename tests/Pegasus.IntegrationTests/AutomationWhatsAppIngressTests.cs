using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The WhatsApp tools over real HTTP against the one server and LocalDB: the
/// scope each needs, the read-only marks, each read, the writes with their
/// operation-key replay, and the refusals. No tool here sends a message.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationWhatsAppIngressTests
{
    private const string ContactChat = "447700900301@s.whatsapp.net";
    private const string OtherChat = "447700900302@s.whatsapp.net";
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private static readonly string[] WhatsAppTools =
    [
        "pegasus_whatsapp_chat_get",
        "pegasus_whatsapp_chat_list",
        "pegasus_whatsapp_link_case",
        "pegasus_whatsapp_mark_no_case",
        "pegasus_whatsapp_media_download",
        "pegasus_whatsapp_message_list",
        "pegasus_whatsapp_message_window",
        "pegasus_whatsapp_search",
        "pegasus_whatsapp_status",
        "pegasus_whatsapp_unlink_case"
    ];

    private static readonly string[] ReadTools =
    [
        "pegasus_whatsapp_chat_get",
        "pegasus_whatsapp_chat_list",
        "pegasus_whatsapp_media_download",
        "pegasus_whatsapp_message_list",
        "pegasus_whatsapp_message_window",
        "pegasus_whatsapp_search",
        "pegasus_whatsapp_status"
    ];

    [Fact]
    public async Task TheWhatsAppToolsNeedTheWhatsAppScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var someone = Guid.NewGuid();
        using var client = mcpFactory.CreateClient();
        var casework = await RequestTokenAsync(
            client,
            string.Join(' ', AutomationMcp.Scopes.Where(scope => scope != AutomationMcp.WhatsAppScope)));

        var calls = new (string Tool, object Arguments)[]
        {
            ("pegasus_whatsapp_status", new { }),
            ("pegasus_whatsapp_chat_list", new { }),
            ("pegasus_whatsapp_chat_get", new { chatId = someone }),
            ("pegasus_whatsapp_message_list", new { chatId = someone }),
            ("pegasus_whatsapp_message_window", new { messageId = someone }),
            ("pegasus_whatsapp_search", new { text = "plate" }),
            ("pegasus_whatsapp_media_download", new { messageId = someone }),
            ("pegasus_whatsapp_link_case", new { caseId = someone, messageIds = new[] { someone }, operationKey = "mcp:denied-link" }),
            ("pegasus_whatsapp_unlink_case", new { caseId = someone, messageId = someone, operationKey = "mcp:denied-unlink" }),
            ("pegasus_whatsapp_mark_no_case", new { messageIds = new[] { someone }, decision = "NoCaseNeeded", operationKey = "mcp:denied-mark" })
        };
        var id = 1;
        foreach (var (tool, arguments) in calls)
        {
            using var response = await PostMcpAsync(client, casework, ToolCallPayload(id++, tool, arguments));
            await AssertScopeDeniedAsync(response, AutomationMcp.WhatsAppScope);
        }

        Assert.Equal(calls.Length, await CountScopeDenialsAsync(factory));
    }

    [Fact]
    public async Task AWhatsAppTokenListsExactlyTheWhatsAppToolsAndOnlyTheReadsAreMarkedReadOnly()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        using var list = await PostMcpAsync(client, token, ToolsListPayload(1));
        using var document = await ReadJsonRpcAsync(list);
        var tools = document.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToList();

        Assert.Equal(
            WhatsAppTools,
            tools.Select(tool => tool.GetProperty("name").GetString()!).OrderBy(name => name, StringComparer.Ordinal).ToArray());
        foreach (var tool in tools)
        {
            var name = tool.GetProperty("name").GetString()!;
            var readOnly = tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean();
            Assert.Equal(ReadTools.Contains(name, StringComparer.Ordinal), readOnly);
            Assert.False(tool.GetProperty("annotations").GetProperty("openWorldHint").GetBoolean(), name);
        }
    }

    [Fact]
    public async Task StatusAndTheReadsAnswerFromTheRetainedMessages()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        using (var status = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_status", new { })))
        {
            var structured = await ReadStructuredContentAsync(status);
            Assert.Equal(WhatsAppRetention.DefaultDays, structured.GetProperty("retentionDays").GetInt32());
            Assert.Equal("Configured", structured.GetProperty("bridge").GetString());
            Assert.Equal(2, structured.GetProperty("chatsNeedingCase").GetInt32());
        }

        Guid chatId;
        using (var chatList = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_chat_list", new { scope = "NeedsCase" })))
        {
            var structured = await ReadStructuredContentAsync(chatList);
            Assert.Equal(2, structured.GetProperty("total").GetInt32());
            chatId = structured.GetProperty("chats").EnumerateArray()
                .Single(chat => chat.GetProperty("name").GetString() == "A garage")
                .GetProperty("chatId").GetGuid();
        }

        using (var bad = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_chat_list", new { scope = "Everything" })))
        {
            Assert.Contains("The scope must be one of", await RefusalAsync(bad), StringComparison.Ordinal);
        }

        Guid middle;
        using (var thread = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_chat_get", new { chatId })))
        {
            var structured = await ReadStructuredContentAsync(thread);
            Assert.Equal("A garage", structured.GetProperty("chat").GetProperty("chat").GetProperty("name").GetString());
            var messages = structured.GetProperty("messages").EnumerateArray().ToList();
            Assert.Equal(3, messages.Count);
            Assert.Equal(
                "Third",
                messages[0].GetProperty("message").GetProperty("body").GetString());
            middle = messages[1].GetProperty("message").GetProperty("messageId").GetGuid();
        }

        using (var window = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_message_window", new
        {
            messageId = middle, before = 1, after = 1
        })))
        {
            var structured = await ReadStructuredContentAsync(window);
            Assert.Equal(middle, structured.GetProperty("targetMessageId").GetGuid());
            Assert.Equal(
                ["First", "Second plate AB12", "Third"],
                structured.GetProperty("messages").EnumerateArray()
                    .Select(item => item.GetProperty("message").GetProperty("body").GetString()!)
                    .ToArray());
        }

        using (var oneSide = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_whatsapp_message_window", new
        {
            messageId = middle, before = 0, after = 0
        })))
        {
            Assert.Single((await ReadStructuredContentAsync(oneSide)).GetProperty("messages").EnumerateArray());
        }

        using (var found = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_whatsapp_search", new { text = "plate AB12" })))
        {
            var structured = await ReadStructuredContentAsync(found);
            var hit = Assert.Single(structured.GetProperty("messages").EnumerateArray());
            Assert.Equal("Second plate AB12", hit.GetProperty("body").GetString());
        }

        using (var listed = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_whatsapp_message_list", new { chatId, take = 2 })))
        {
            var structured = await ReadStructuredContentAsync(listed);
            Assert.Equal(2, structured.GetProperty("messages").GetArrayLength());
            Assert.Equal(JsonValueKind.Object, structured.GetProperty("next").ValueKind);
        }

        using (var neither = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_whatsapp_message_list", new { })))
        {
            Assert.Contains("exactly one of chatId, caseId and contactOrganizationId", await RefusalAsync(neither), StringComparison.Ordinal);
        }

        using (var missing = await PostMcpAsync(client, token, ToolCallPayload(10, "pegasus_whatsapp_message_window", new { messageId = Guid.NewGuid() })))
        {
            Assert.Contains("The message was not found.", await RefusalAsync(missing), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AFileIsHandedOverInlineAndAMessageWithNoFileIsRefused()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        await SeedMessagesAsync(mcpFactory);
        var content = "Plate AB12 CDE seen on the left rear."u8.ToArray();
        await StageFileAsync(mcpFactory, "m-file", content);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);
        var fileMessage = await MessageIdAsync(factory, "m-file");
        var plain = await MessageIdAsync(factory, "m-1");

        using (var download = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_media_download", new { messageId = fileMessage })))
        {
            var (blocks, structured) = await ReadToolResultAsync(download);
            Assert.True(structured.GetProperty("contentIncluded").GetBoolean());
            Assert.Equal("text/plain", structured.GetProperty("mediaType").GetString());
            Assert.Equal(content.Length, structured.GetProperty("contentLength").GetInt64());
            Assert.Equal(Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant(), structured.GetProperty("sha256").GetString());
            Assert.Contains(
                blocks.EnumerateArray(),
                block => block.TryGetProperty("text", out var text)
                    && text.GetString() == Encoding.UTF8.GetString(content));
        }

        using (var none = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_media_download", new { messageId = plain })))
        {
            Assert.Contains("no file Pegasus holds", await RefusalAsync(none), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task LinkingUnlinkingAndMarkingReplayByKeyAndNeverOverwriteADecision()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await SeedMessagesAsync(mcpFactory);
        var first = await MessageIdAsync(factory, "m-1");
        var second = await MessageIdAsync(factory, "m-2");
        var third = await MessageIdAsync(factory, "m-3");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        using (var link = await PostMcpAsync(client, token, ToolCallPayload(1, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { first, second }, operationKey = "mcp:wa-link-1", reason = "Repairer's photos."
        })))
        {
            var structured = await ReadStructuredContentAsync(link);
            Assert.Equal(2, structured.GetProperty("linked").GetInt32());
            Assert.Equal(0, structured.GetProperty("alreadyLinked").GetInt32());
        }

        using (var replay = await PostMcpAsync(client, token, ToolCallPayload(2, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { first, second }, operationKey = "mcp:wa-link-1", reason = "Repairer's photos."
        })))
        {
            var structured = await ReadStructuredContentAsync(replay);
            Assert.Equal(0, structured.GetProperty("linked").GetInt32());
            Assert.Equal(2, structured.GetProperty("alreadyLinked").GetInt32());
        }

        using (var onCase = await PostMcpAsync(client, token, ToolCallPayload(3, "pegasus_whatsapp_message_list", new { caseId })))
        {
            Assert.Equal(2, (await ReadStructuredContentAsync(onCase)).GetProperty("messages").GetArrayLength());
        }

        // A linked message is not chatter; an undecided one is marked once; a decision is never overwritten.
        using (var mark = await PostMcpAsync(client, token, ToolCallPayload(4, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { first, third }, decision = "NoCaseNeeded", operationKey = "mcp:wa-mark-1"
        })))
        {
            var structured = await ReadStructuredContentAsync(mark);
            Assert.Equal(1, structured.GetProperty("marked").GetInt32());
            Assert.Equal(
                ["stands_linked", "marked"],
                structured.GetProperty("messages").EnumerateArray()
                    .Select(item => item.GetProperty("outcome").GetString()!)
                    .ToArray());
        }

        using (var again = await PostMcpAsync(client, token, ToolCallPayload(5, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { third }, decision = "NoCaseNeeded", operationKey = "mcp:wa-mark-1"
        })))
        {
            var structured = await ReadStructuredContentAsync(again);
            Assert.Equal(0, structured.GetProperty("marked").GetInt32());
            Assert.Equal("already_marked", structured.GetProperty("messages")[0].GetProperty("outcome").GetString());
        }

        using (var other = await PostMcpAsync(client, token, ToolCallPayload(6, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { third }, decision = "PrePegasusCase", operationKey = "mcp:wa-mark-2"
        })))
        {
            Assert.Equal(
                "already_decided",
                (await ReadStructuredContentAsync(other)).GetProperty("messages")[0].GetProperty("outcome").GetString());
        }

        Assert.Equal(
            "NoCaseNeeded",
            await (await factory.DatabaseAsync).ScalarAsync<string>(
                $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{third:D}'"));
        Assert.Equal(
            "Undecided",
            await (await factory.DatabaseAsync).ScalarAsync<string>(
                $"SELECT TriageDisposition FROM RetainedWhatsAppMessages WHERE Id = '{first:D}'"));

        using (var unlink = await PostMcpAsync(client, token, ToolCallPayload(7, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId = first, operationKey = "mcp:wa-unlink-1", reason = "Wrong Case."
        })))
        {
            Assert.False((await ReadStructuredContentAsync(unlink)).GetProperty("replayed").GetBoolean());
        }

        using (var unlinkAgain = await PostMcpAsync(client, token, ToolCallPayload(8, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId = first, operationKey = "mcp:wa-unlink-1", reason = "Wrong Case."
        })))
        {
            Assert.True((await ReadStructuredContentAsync(unlinkAgain)).GetProperty("replayed").GetBoolean());
        }

        using (var notLinked = await PostMcpAsync(client, token, ToolCallPayload(9, "pegasus_whatsapp_unlink_case", new
        {
            caseId, messageId = third, operationKey = "mcp:wa-unlink-2"
        })))
        {
            Assert.Contains("The message is not linked to this case.", await RefusalAsync(notLinked), StringComparison.Ordinal);
        }

        Assert.Equal(1, await CountHistoryAsync(factory, "pegasus_whatsapp_unlink_case", "Failed"));
        Assert.Equal(2, await CountHistoryAsync(factory, "pegasus_whatsapp_link_case", "Succeeded"));
    }

    [Fact]
    public async Task AWriteRefusesWhatItMustBeforeAnythingChanges()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        await SeedMessagesAsync(mcpFactory);
        var first = await MessageIdAsync(factory, "m-1");
        var second = await MessageIdAsync(factory, "m-2");
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, AutomationMcp.WhatsAppScope);

        var refusals = new (object Arguments, string Sentence)[]
        {
            (new { caseId, messageIds = new[] { first }, operationKey = "no-prefix" }, "idempotency operation key"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:" + new string('k', 60) }, "at most 50 characters"),
            (new { caseId, messageIds = Array.Empty<Guid>(), operationKey = "mcp:wa-none" }, "Give 1 to 100 message identifiers."),
            (new { caseId, messageIds = new[] { first, second }, operationKey = "mcp:wa-two", fileAs = "image", expectedVersion = 1 }, "exactly one message"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-noversion", fileAs = "image" }, "need expectedVersion"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-shape", fileAs = "video", expectedVersion = 1 }, "image or document"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-both", openQuery = true, recordChase = true, expectedVersion = 1 }, "at most one of"),
            (new { caseId, messageIds = new[] { first }, operationKey = "mcp:wa-chase", recordChase = true, expectedVersion = 1 }, "chaseRecipient and chaseOutcome")
        };
        var id = 1;
        foreach (var (arguments, sentence) in refusals)
        {
            using var response = await PostMcpAsync(client, token, ToolCallPayload(id++, "pegasus_whatsapp_link_case", arguments));
            Assert.Contains(sentence, await RefusalAsync(response), StringComparison.Ordinal);
        }

        using (var unknown = await PostMcpAsync(client, token, ToolCallPayload(id++, "pegasus_whatsapp_link_case", new
        {
            caseId, messageIds = new[] { Guid.NewGuid() }, operationKey = "mcp:wa-unknown"
        })))
        {
            Assert.Contains("A message was not found.", await RefusalAsync(unknown), StringComparison.Ordinal);
        }

        using (var noDecision = await PostMcpAsync(client, token, ToolCallPayload(id++, "pegasus_whatsapp_mark_no_case", new
        {
            messageIds = new[] { first }, decision = "Dismissed", operationKey = "mcp:wa-bad-decision"
        })))
        {
            Assert.Contains("NoCaseNeeded or PrePegasusCase", await RefusalAsync(noDecision), StringComparison.Ordinal);
        }

        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM WhatsAppMessageCaseLinks"));
    }

    private static async Task SeedMessagesAsync(WebApplicationFactory<Program> factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IWhatsAppStore>().ApplyBatchAsync(
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [
                    new WhatsAppChatInput(ContactChat, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false),
                    new WhatsAppChatInput(OtherChat, "Other garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)
                ],
                null,
                [
                    Message("m-1", ContactChat, At, "First"),
                    Message("m-2", ContactChat, At.AddMinutes(1), "Second plate AB12"),
                    Message("m-3", ContactChat, At.AddMinutes(2), "Third"),
                    Message("m-other", OtherChat, At.AddMinutes(3), "Elsewhere")
                ],
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
    }

    private static WhatsAppMessageInput Message(string id, string chatJid, DateTimeOffset at, string? body) =>
        new(
            id, null, chatJid, false, null, null, null, at, "chat", null, null, false, body, null, null,
            null, null, null, false, null, null, null, null, null, null, null, null, null);

    private static async Task StageFileAsync(WebApplicationFactory<Program> factory, string providerMessageId, byte[] content)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var sha = Convert.ToHexString(SHA256.HashData(content));
        var store = scope.ServiceProvider.GetRequiredService<IWhatsAppStore>();
        await store.ApplyBatchAsync(
            new(
                Guid.NewGuid(), false, At,
                new WhatsAppHealthInput("OFFICE-PC", true, 1, 1, 1, 0, 0, 0, null, false, At, 1),
                null,
                [new WhatsAppChatInput(ContactChat, "A garage", false, null, null, null, null, null, false, At, 0, 0, null, false, false)],
                null,
                [
                    new(
                        providerMessageId, null, ContactChat, false, null, null, null, At.AddMinutes(5), "document", null, null, false,
                        null, null, "note.txt", "text/plain", content.Length, sha, true, null, null, null, null, null, null, null, null, null)
                ],
                null,
                null,
                null),
            WhatsAppOwnNumbers.None,
            At,
            CancellationToken.None);
        var key = await scope.ServiceProvider.GetRequiredService<IWhatsAppMediaStaging>()
            .StoreAsync(sha, content, "text/plain", CancellationToken.None);
        Assert.True(await store.RecordStagedMediaAsync(providerMessageId, key, sha, At, CancellationToken.None));
    }

    private static async Task<Guid> MessageIdAsync(IntakeWebApplicationFactory factory, string providerMessageId) =>
        await (await factory.DatabaseAsync).ScalarAsync<Guid>(
            $"SELECT Id FROM RetainedWhatsAppMessages WHERE ProviderMessageId = N'{providerMessageId}'");

    private static async Task<int> CountHistoryAsync(IntakeWebApplicationFactory factory, string tool, string outcome) =>
        await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND EventKind = N'{tool}'
              AND ActorKind = N'Automation'
              AND Outcome = N'{outcome}'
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
}
