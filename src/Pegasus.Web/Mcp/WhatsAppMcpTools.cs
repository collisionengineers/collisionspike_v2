using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Documents;
using Pegasus.Core.Operations;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

/// <summary>Where the next page of messages starts: after this time and id, going back.</summary>
internal sealed record WhatsAppCursorToolItem(DateTimeOffset BeforeUtc, Guid BeforeId);

internal sealed record WhatsAppStatusToolResult(
    [property: Description("How the office PC's reader reports: Current, Partial (silent for five minutes or WhatsApp closed), Failed (it reports faults), or Configured (never reported).")] string Bridge,
    DateTimeOffset? LastHeartbeatUtc,
    DateTimeOffset? LastSuccessfulBatchUtc,
    string? LastFailureCode,
    bool? WhatsAppRunning,
    int? LoadedKeyCount,
    [property: Description("How many days a message linked to no Case is kept.")] int RetentionDays,
    [property: Description("Chats the office PC reports unread messages in, or marked unread.")] int UnreadChats,
    [property: Description("Chats with a message that is not revoked and has no Case link in any state.")] int ChatsNeedingCase);

internal sealed record WhatsAppChatListToolResult(
    IReadOnlyList<WhatsAppChatRow> Chats,
    [property: Description("How many chats match in all.")] int Total,
    int Skip);

internal sealed record WhatsAppChatToolResult(
    WhatsAppChatHeader Chat,
    [property: Description("Newest first.")] IReadOnlyList<WhatsAppThreadMessage> Messages,
    WhatsAppCursorToolItem? Next);

internal sealed record WhatsAppMessageListToolResult(
    [property: Description("Newest first.")] IReadOnlyList<WhatsAppMessageRow> Messages,
    WhatsAppCursorToolItem? Next);

internal sealed record WhatsAppMediaToolResult(
    Guid MessageId,
    string FileName,
    string MediaType,
    long ContentLength,
    string Sha256,
    bool ContentIncluded,
    string? Notice,
    string CorrelationId);

internal sealed record WhatsAppLinkToolResult(
    Guid CaseId,
    int Linked,
    int AlreadyLinked,
    [property: Description("The follow-on asked for: file_image, file_document, chase or query; null when none was.")] string? FollowOn,
    [property: Description("file_image or file_document: the Case file the message's file became.")] Guid? DocumentOccurrenceId,
    [property: Description("file_image or file_document: true when the file was filed before and nothing was added. chase or query: true when the message's link already records one and nothing was added.")] bool? AlreadyDone,
    [property: Description("query: the query the Case opened.")] Guid? QueryId,
    string OperationKey);

internal sealed record WhatsAppUnlinkToolResult(Guid CaseId, Guid MessageId, bool Replayed, string OperationKey);

internal sealed record WhatsAppMarkedToolItem(
    Guid MessageId,
    [property: Description("marked, already_marked, already_decided (another decision stands and is never overwritten), stands_linked (linked to a Case, so not chatter) or not_found.")] string Outcome);

internal sealed record WhatsAppMarkToolResult(
    IReadOnlyList<WhatsAppMarkedToolItem> Messages,
    int Marked,
    string OperationKey);

/// <summary>
/// The WhatsApp messages Pegasus keeps, for the Automation Actor and a
/// member of staff signed in from Pegasus Desktop: the same Core reads and
/// commands the Case page and the WhatsApp page use, under
/// <c>automation.whatsapp</c>. There is no tool that sends a WhatsApp message.
/// </summary>
[McpServerToolType]
internal sealed class WhatsAppMcpTools(
    ReadWhatsAppChats chats,
    ReadCaseWhatsApp caseReads,
    ReadWhatsAppMedia mediaReads,
    IWhatsAppStore store,
    LinkWhatsAppMessagesToCase linkMessages,
    UnlinkWhatsAppMessageFromCase unlinkMessage,
    FileWhatsAppMediaToCase fileMedia,
    RecordWhatsAppCaseChase recordCaseChase,
    OpenWhatsAppCaseQuery openCaseQuery,
    MarkWhatsAppMessagesNoCase markNoCase,
    IRenderImageForDelivery images,
    IExtractPdfPageText pdfText,
    TimeProvider timeProvider,
    AutomationMcpAuditor auditor,
    OneCommandEdit leases,
    IWhatsAppBridgeStates? bridge = null)
{
    /// <summary>The audit resource of a call that is about no one record.</summary>
    private const string AllMessages = "whatsapp";

    /// <summary>
    /// A WhatsApp write's key, at most this long: Pegasus adds a message's id
    /// or a follow-on's name to it.
    /// </summary>
    private const int MaximumLinkKeyLength = 50;

    private const string CursorText = "With beforeId: only messages sent before this time (the previous page's next.beforeUtc); omit both for the newest.";

    private const string CursorIdText = "With beforeUtc: the previous page's next.beforeId.";

    [McpServerTool(
        Name = "pegasus_whatsapp_status",
        Title = "WhatsApp status",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("How WhatsApp stands in Pegasus: whether the office PC's reader is current, when it last reported and last sent messages, whether it reports faults, how many days an unlinked message is kept, and how many chats are unread or hold a message that needs a Case. Chats the audit marked Private or CE internal are not counted.")]
    public async Task<WhatsAppStatusToolResult> StatusAsync(CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_status",
            AllMessages,
            async context =>
            {
                var state = bridge is null ? null : await bridge.GetAsync(cancellationToken);
                var unread = await chats.ListAsync(
                    context.Actor, new(WhatsAppChatScope.Unread, null, 0, 1), cancellationToken);
                var needsCase = await chats.ListAsync(
                    context.Actor, new(WhatsAppChatScope.NeedsCase, null, 0, 1), cancellationToken);
                return new WhatsAppStatusToolResult(
                    WhatsAppBridgeHealthPolicy.State(state, timeProvider.GetUtcNow()).ToString(),
                    state?.LastHeartbeatUtc,
                    state?.LastSuccessfulBatchUtc,
                    state?.LastFailureCode ?? (state is null ? null : WhatsAppBridgeHealthPolicy.FailureCode(state.Report)),
                    state?.Report.WhatsAppProcessRunning,
                    state?.Report.LoadedKeyCount,
                    await store.GetRetentionDaysAsync(cancellationToken),
                    unread.Total,
                    needsCase.Total);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_chat_list",
        Title = "List WhatsApp chats",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists the synced WhatsApp chats and groups, newest activity first, with each chat's unread count, how many of its messages need a Case, its last message and the contacts linked to it. Chats the audit marked Private or CE internal are left out unless category asks for them.")]
    public async Task<WhatsAppChatListToolResult> ListChatsAsync(
        [Description("Which chats: All (default), Groups, Direct, SuggestedLinks (a contact is suggested), NeedsCase (a message has no Case link in any state) or Unread.")] string? scope = null,
        [Description("Only chats whose name, phone number (its members' included), suggested or confirmed contact's name, or a kept message's words, caption, file name or recorded registrations hold this text (at most 100 characters).")] string? query = null,
        [Description("Which contact a chat has: Any (default), Principal, ClaimSource or Repairer (confirmed), Suggested (suggested and none confirmed) or NoContact.")] string? contact = null,
        [Description("The audit category: Business, CE internal, Private, or All for every chat; omitted, Private and CE internal chats are left out.")] string? category = null,
        [Description("How many chats to skip; omit for the first page.")] int skip = 0,
        [Description(AutomationToolText.PageSize)] int take = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_chat_list",
            AllMessages,
            async context =>
            {
                var parsedScope = string.IsNullOrWhiteSpace(scope)
                    ? WhatsAppChatScope.All
                    : AutomationMcpErrors.ParseName<WhatsAppChatScope>(
                        scope, "The scope must be one of: All, Groups, Direct, SuggestedLinks, NeedsCase, Unread.");
                var parsedContact = string.IsNullOrWhiteSpace(contact)
                    ? WhatsAppContactFilter.Any
                    : AutomationMcpErrors.ParseName<WhatsAppContactFilter>(
                        contact, "The contact must be one of: Any, Principal, ClaimSource, Repairer, Suggested, NoContact.");
                var parsedCategory = ParseCategory(category);
                var page = await chats.ListAsync(
                    context.Actor,
                    new(parsedScope, query, skip, take, parsedContact, parsedCategory),
                    cancellationToken);
                return new WhatsAppChatListToolResult(page.Chats, page.Total, Math.Max(skip, 0));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_chat_get",
        Title = "Get a WhatsApp chat",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One WhatsApp chat: its name, group description, members (names, phone numbers, admins), audit category, linked contacts and counts, and a page of its messages, newest first, each with its Case links, reactions and, for a message the office PC sent, who has received and read it.")]
    public async Task<WhatsAppChatToolResult> GetChatAsync(
        [Description("The chat's identifier, from pegasus_whatsapp_chat_list.")] Guid chatId,
        [Description(CursorText)] DateTimeOffset? beforeUtc = null,
        [Description(CursorIdText)] Guid? beforeId = null,
        [Description(AutomationToolText.PageSize)] int take = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_chat_get",
            AutomationMcpAuditor.Resource(chatId),
            async context =>
            {
                AutomationMcpErrors.RequireId(chatId, "chat identifier");
                var page = PageOf(beforeUtc, beforeId, take);
                var thread = await chats.ThreadAsync(context.Actor, chatId, page, cancellationToken)
                    ?? throw new McpException("The chat was not found.");
                return new WhatsAppChatToolResult(
                    thread.Header,
                    thread.Messages,
                    NextOf(thread.Messages.Select(item => item.Message).ToList(), page));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_message_list",
        Title = "List WhatsApp messages",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists WhatsApp messages, newest first, in exactly one of three ways: a chat's own messages (chatId); the messages linked to a Case (caseId); or everything the chats confirmed to one contact said (contactOrganizationId, a Principal, Claim Source or Repairer, from pegasus_case_get or pegasus_directory_search), optionally narrowed by sinceUtc, text, registration or notOnCaseId. Each message carries its type, text, caption, file facts, any registrations read from it and its Case links.")]
    public async Task<WhatsAppMessageListToolResult> ListMessagesAsync(
        [Description("A chat's identifier: its own messages.")] Guid? chatId = null,
        [Description("A Case's identifier: the messages linked to it.")] Guid? caseId = null,
        [Description("A contact's organisation identifier: everything its confirmed chats said, linked to a Case or not.")] Guid? contactOrganizationId = null,
        [Description("With contactOrganizationId: only messages sent at or after this time.")] DateTimeOffset? sinceUtc = null,
        [Description("With contactOrganizationId: only messages whose text, caption or file name holds this text (at most 100 characters).")] string? text = null,
        [Description("With contactOrganizationId: only messages that name this vehicle registration, as read from the message or the one it quotes; spaces, hyphens and case are ignored.")] string? registration = null,
        [Description("With contactOrganizationId: leave out messages already linked to this Case.")] Guid? notOnCaseId = null,
        [Description(CursorText)] DateTimeOffset? beforeUtc = null,
        [Description(CursorIdText)] Guid? beforeId = null,
        [Description(AutomationToolText.PageSize)] int take = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_message_list",
            AllMessages,
            async context =>
            {
                var modes = new[] { chatId is not null, caseId is not null, contactOrganizationId is not null }
                    .Count(chosen => chosen);
                if (modes != 1)
                {
                    throw new McpException("Give exactly one of chatId, caseId and contactOrganizationId.");
                }

                var page = PageOf(beforeUtc, beforeId, take);
                IReadOnlyList<WhatsAppMessageRow> rows;
                if (chatId is { } chat)
                {
                    var thread = await chats.ThreadAsync(
                        context.Actor, AutomationMcpErrors.RequireId(chat, "chat identifier"), page, cancellationToken)
                        ?? throw new McpException("The chat was not found.");
                    rows = [.. thread.Messages.Select(item => item.Message)];
                }
                else if (caseId is { } kase)
                {
                    rows = await caseReads.LinkedAsync(
                        context.Actor, AutomationMcpErrors.RequireId(kase, "case identifier"), page, cancellationToken);
                }
                else
                {
                    rows = await caseReads.FromContactAsync(
                        context.Actor,
                        AutomationMcpErrors.RequireId(contactOrganizationId!.Value, "contact identifier"),
                        new WhatsAppContactFeedFilter(sinceUtc, text, notOnCaseId, registration),
                        page,
                        cancellationToken);
                }

                return new WhatsAppMessageListToolResult(rows, NextOf(rows, page));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_message_window",
        Title = "Read around a WhatsApp message",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("One WhatsApp message and the messages sent just before and after it in the same chat, oldest first, as a person would read the conversation: each with its quoted text, reactions, Case links and, for a message the office PC sent, who has received and read it.")]
    public async Task<WhatsAppMessageWindow> MessageWindowAsync(
        [Description("The message's identifier, from any other WhatsApp tool.")] Guid messageId,
        [Description("How many messages before it, 0 to 20; omit for 5.")] int? before = null,
        [Description("How many messages after it, 0 to 20; omit for 5.")] int? after = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_message_window",
            AutomationMcpAuditor.Resource(messageId),
            async context =>
            {
                AutomationMcpErrors.RequireId(messageId, "message identifier");
                return await chats.WindowAsync(context.Actor, messageId, before, after, cancellationToken)
                    ?? throw new McpException("The message was not found.");
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_search",
        Title = "Search WhatsApp messages",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Searches every retained WhatsApp message, newest first, for the text in its body, caption or file name (at most 100 characters; a blank text finds nothing). To find a vehicle registration, use pegasus_whatsapp_message_list with a contact and registration.")]
    public async Task<WhatsAppMessageListToolResult> SearchAsync(
        [Description("The text to find.")] string text,
        [Description(CursorText)] DateTimeOffset? beforeUtc = null,
        [Description(CursorIdText)] Guid? beforeId = null,
        [Description(AutomationToolText.PageSize)] int take = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_search",
            AllMessages,
            async context =>
            {
                var page = PageOf(beforeUtc, beforeId, take);
                var rows = await chats.SearchAsync(context.Actor, text, page, cancellationToken);
                return new WhatsAppMessageListToolResult(rows, NextOf(rows, page));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_media_download",
        Title = "Download a WhatsApp file",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Returns the file Pegasus keeps for a WhatsApp message as native content: an image as a JPEG image block re-encoded to fit maxInlineBytes, a PDF as its page text, a small text file as text; any other file as metadata only. Every result carries the file name, media type, size and SHA-256. A message whose file Pegasus does not hold, or that was revoked, has none.")]
    public async Task<CallToolResult> DownloadMediaAsync(
        [Description("The message's identifier.")] Guid messageId,
        [Description("Byte budget for inline content; 0 selects 100 KiB, at most 10 MiB.")] int maxInlineBytes = 0,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_media_download",
            AutomationMcpAuditor.Resource(messageId),
            async context =>
            {
                AutomationMcpErrors.RequireId(messageId, "message identifier");
                var inlineLimit = AutomationFileContent.NormalizeInlineLimit(maxInlineBytes);
                var file = await mediaReads.ExecuteAsync(context.Actor, messageId, cancellationToken)
                    ?? throw new McpException("The message has no file Pegasus holds.");
                var fileName = WhatsAppFileNames.Usable(file.FileName)
                    ?? string.Create(CultureInfo.InvariantCulture, $"whatsapp-{messageId:N}");
                var sha256 = Convert.ToHexString(SHA256.HashData(file.Content.Span)).ToLowerInvariant();
                AutomationFileDelivery delivery;
                if (AutomationFileContent.CanDeliverInline(file.ContentType, file.Content.Length, inlineLimit))
                {
                    delivery = await AutomationFileContent.DeliverAsync(
                        images,
                        pdfText,
                        fileName,
                        file.ContentType,
                        file.Content.Length,
                        sha256,
                        file.Content,
                        inlineLimit,
                        NoContentUrl,
                        cancellationToken);
                }
                else
                {
                    var notice = $"The content ({file.Content.Length} bytes, {file.ContentType}) exceeds the inline limit of {inlineLimit} bytes or is not an image, PDF or text file; Pegasus has no other way to hand a WhatsApp file over.";
                    delivery = new AutomationFileDelivery(
                        false,
                        notice,
                        [
                            new TextContentBlock
                            {
                                Text = $"{fileName} ({file.ContentType}, {file.Content.Length} bytes, SHA-256 {sha256}). {notice}"
                            }
                        ]);
                }

                return AutomationFileContent.ToResult(
                    delivery,
                    new WhatsAppMediaToolResult(
                        messageId,
                        fileName,
                        file.ContentType,
                        file.Content.Length,
                        sha256,
                        delivery.ContentIncluded,
                        delivery.Notice,
                        context.TraceIdentifier));
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_link_case",
        Title = "Link WhatsApp messages to a case",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Links 1 to 100 WhatsApp messages (an album, a run of related messages) to a Case, as staff do from the WhatsApp page: every message goes on or none does, a message already on the Case is left alone, and the Case's history records it. The Case must be open or a Triage Case. Optionally one follow-on, for a single message: fileAs image or document files the message's file on the Case; recordChase records that the Case was chased by WhatsApp about it (needs chaseRecipient and chaseOutcome); openQuery opens a query on the Case from it. Filing and chasing need the expected case version and use the Case's edit lease; a message's link records each of them once, so asking again changes nothing. Nothing is ever sent by WhatsApp.")]
    public async Task<WhatsAppLinkToolResult> LinkCaseAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("The messages' identifiers, 1 to 100.")] IReadOnlyList<Guid> messageIds,
        [Description("Caller idempotency key prefixed 'mcp:', at most 50 characters; replaying it with the same inputs changes nothing.")] string operationKey,
        [Description("Why the messages belong to the Case (at most 1000 characters); omitted, the link says it was made by staff.")] string? reason = null,
        [Description("Follow-on: file the one message's file on the Case as an image (a JPEG, PNG or similar picture) or a document.")] string? fileAs = null,
        [Description("Follow-on: record that the Case was chased by WhatsApp about the one message.")] bool recordChase = false,
        [Description("recordChase: who was chased (at most 500 characters).")] string? chaseRecipient = null,
        [Description("recordChase: what the chase achieved (at most 500 characters).")] string? chaseOutcome = null,
        [Description("recordChase: an optional note (at most 1000 characters).")] string? chaseNote = null,
        [Description("Follow-on: open a query on the Case from the one message.")] bool openQuery = false,
        [Description("openQuery: what the query asks (at most 1000 characters).")] string? queryDetails = null,
        [Description("fileAs and recordChase: " + AutomationToolText.ExpectedCaseVersion)] long? expectedVersion = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_link_case",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var ids = (messageIds ?? []).Distinct().ToList();
                if (ids.Count is 0 or > LinkWhatsAppMessagesToCase.MaximumMessages || ids.Contains(Guid.Empty))
                {
                    throw new McpException("Give 1 to 100 message identifiers.");
                }

                RequireKeyWithin(key, MaximumLinkKeyLength);
                var target = string.IsNullOrWhiteSpace(fileAs)
                    ? (WhatsAppFileTarget?)null
                    : fileAs.Trim().ToLowerInvariant() switch
                    {
                        "image" => WhatsAppFileTarget.Image,
                        "document" => WhatsAppFileTarget.Document,
                        _ => throw new McpException("The fileAs value must be image or document.")
                    };
                var followOns = (target is null ? 0 : 1) + (recordChase ? 1 : 0) + (openQuery ? 1 : 0);
                if (followOns > 1)
                {
                    throw new McpException("Ask for at most one of fileAs, recordChase and openQuery.");
                }

                if (followOns == 1 && ids.Count != 1)
                {
                    throw new McpException("A follow-on is for exactly one message.");
                }

                if ((target is not null || recordChase) && expectedVersion is null)
                {
                    throw new McpException("Filing a file and recording a chase need expectedVersion.");
                }

                if (recordChase && (string.IsNullOrWhiteSpace(chaseRecipient) || string.IsNullOrWhiteSpace(chaseOutcome)))
                {
                    throw new McpException("The recordChase follow-on needs chaseRecipient and chaseOutcome.");
                }

                var linked = await Translate(() => linkMessages.ExecuteAsync(
                    new(context.Actor, caseId, ids, reason, key), cancellationToken));
                string? followOn = null;
                Guid? occurrence = null;
                bool? alreadyDone = null;
                Guid? queryId = null;
                var messageId = ids[0];
                if (target is { } fileTarget)
                {
                    var version = expectedVersion!.Value;
                    var filed = await leases.RunCaseAsync(
                        caseId,
                        version,
                        editLeaseToken,
                        context.Actor,
                        key,
                        token => Translate(() => fileMedia.ExecuteAsync(
                            new(context.Actor, caseId, messageId, fileTarget, key, version, token), cancellationToken)),
                        cancellationToken);
                    followOn = fileTarget == WhatsAppFileTarget.Image ? "file_image" : "file_document";
                    occurrence = filed.DocumentOccurrenceId;
                    alreadyDone = filed.AlreadyFiled;
                }
                else if (recordChase)
                {
                    var version = expectedVersion!.Value;
                    followOn = "chase";
                    try
                    {
                        await leases.RunCaseAsync(
                            caseId,
                            version,
                            editLeaseToken,
                            context.Actor,
                            key,
                            token => Translate(() => recordCaseChase.ExecuteAsync(
                                new(
                                    messageId,
                                    new ManualChaseRecord(
                                        caseId,
                                        version,
                                        token,
                                        context.Actor,
                                        key + "-chase",
                                        RecordWhatsAppCaseChase.Channel,
                                        chaseRecipient!,
                                        timeProvider.GetUtcNow(),
                                        chaseOutcome!,
                                        chaseNote)),
                                cancellationToken)),
                            cancellationToken);
                        alreadyDone = false;
                    }
                    catch (McpException exception) when (exception.Message == AlreadyRecordedSentence)
                    {
                        alreadyDone = true;
                    }
                }
                else if (openQuery)
                {
                    followOn = "query";
                    try
                    {
                        queryId = await Translate(() => openCaseQuery.ExecuteAsync(
                            new(context.Actor, caseId, messageId, key + "-query", queryDetails), cancellationToken));
                        alreadyDone = false;
                    }
                    catch (McpException exception) when (exception.Message == AlreadyRecordedSentence)
                    {
                        alreadyDone = true;
                    }
                }

                return new WhatsAppLinkToolResult(
                    caseId, linked.Linked, linked.AlreadyLinked, followOn, occurrence, alreadyDone, queryId, key);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_unlink_case",
        Title = "Unlink a WhatsApp message from a case",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Ends one WhatsApp message's link to a Case, as staff do from the WhatsApp page. The link stays on record with who ended it and why, and the automatic sweep never links that message to a Case again. What was already made from the link (a filed file, a chase, a query) stays.")]
    public async Task<WhatsAppUnlinkToolResult> UnlinkCaseAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("The message's identifier.")] Guid messageId,
        [Description("Caller idempotency key prefixed 'mcp:', at most 60 characters; replaying it changes nothing.")] string operationKey,
        [Description("Why the link ends (at most 1000 characters).")] string? reason = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_unlink_case",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                AutomationMcpErrors.RequireId(messageId, "message identifier");
                RequireKeyWithin(key, LinkWhatsAppMessagesToCase.MaximumOperationKeyLength);
                var result = await Translate(() => unlinkMessage.ExecuteAsync(
                    new(context.Actor, caseId, messageId, reason, key), cancellationToken));
                return new WhatsAppUnlinkToolResult(caseId, messageId, result.Replayed, key);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_whatsapp_mark_no_case",
        Title = "Mark WhatsApp chatter as needing no case",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Marks 1 to 100 undecided WhatsApp messages as needing no Case: NoCaseNeeded for chatter that belongs to no Case (\"Morning\", \"Cheers\"), or PrePegasusCase for a job dealt with before Pegasus held Cases. Only a message that is undecided and linked to no Case changes; a message that already carries any decision, or stands linked to a Case, is reported as it is and never overwritten. Each message's outcome is returned.")]
    public async Task<WhatsAppMarkToolResult> MarkNoCaseAsync(
        [Description("The messages' identifiers, 1 to 100.")] IReadOnlyList<Guid> messageIds,
        [Description("NoCaseNeeded or PrePegasusCase.")] string decision,
        [Description("Caller idempotency key prefixed 'mcp:'; replaying it with the same inputs changes nothing.")] string operationKey,
        [Description("Why (at most 1000 characters).")] string? reason = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_whatsapp_mark_no_case",
            AllMessages,
            operationKey,
            async (context, key) =>
            {
                var parsed = AutomationMcpErrors.ParseName<WhatsAppTriageDecision>(
                    decision, "The decision must be NoCaseNeeded or PrePegasusCase.");
                var ids = (messageIds ?? []).Distinct().ToList();
                if (ids.Count is 0 or > MarkWhatsAppMessagesNoCase.MaximumMessages || ids.Contains(Guid.Empty))
                {
                    throw new McpException("Give 1 to 100 message identifiers.");
                }

                var marked = await markNoCase.ExecuteAsync(
                    new(context.Actor, ids, parsed, reason, key), cancellationToken);
                return new WhatsAppMarkToolResult(
                    [.. marked.Select(item => new WhatsAppMarkedToolItem(item.MessageId, OutcomeText(item.Outcome)))],
                    marked.Count(item => item.Outcome == WhatsAppMarkOutcome.Marked),
                    key);
            },
            cancellationToken);
    }

    private static readonly string[] AuditCategories =
    [
        WhatsAppAuditCategories.Business,
        WhatsAppAuditCategories.CeInternal,
        WhatsAppAuditCategories.Private,
        WhatsAppAuditCategories.All
    ];

    private const string NoContentUrl = "none: WhatsApp files are handed over inline only";

    private const string AlreadyRecordedSentence =
        "The message's link already records one: nothing was added.";

    private static string OutcomeText(WhatsAppMarkOutcome outcome) => outcome switch
    {
        WhatsAppMarkOutcome.Marked => "marked",
        WhatsAppMarkOutcome.AlreadyMarked => "already_marked",
        WhatsAppMarkOutcome.AlreadyDecided => "already_decided",
        WhatsAppMarkOutcome.StandsLinked => "stands_linked",
        _ => "not_found"
    };

    private static WhatsAppPage PageOf(DateTimeOffset? beforeUtc, Guid? beforeId, int take) =>
        new WhatsAppPage(beforeUtc, beforeId, take).Normalized();

    /// <summary>The next page starts after the last message of a full page.</summary>
    private static WhatsAppCursorToolItem? NextOf(IReadOnlyList<WhatsAppMessageRow> rows, WhatsAppPage page) =>
        rows.Count > 0 && rows.Count >= page.Take
            ? new(rows[^1].TimestampUtc, rows[^1].MessageId)
            : null;

    private static string? ParseCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return null;
        }

        return AuditCategories
            .FirstOrDefault(known => string.Equals(known, category.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException("The category must be one of: Business, CE internal, Private, All.");
    }

    private static void RequireKeyWithin(string key, int maximum)
    {
        if (key.Length > maximum)
        {
            throw new McpException($"The operation key of a WhatsApp write is at most {maximum} characters.");
        }
    }

    /// <summary>A refusal of a link or an action, in the words an agent reads.</summary>
    private static async Task<T> Translate<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (WhatsAppCaseLinkException exception)
        {
            throw new McpException(exception.Error switch
            {
                WhatsAppCaseLinkError.CaseNotFound => "The case was not found.",
                WhatsAppCaseLinkError.CaseNotLinkable => "The case cannot take a WhatsApp link: it has no open workflow and is not a Triage Case.",
                WhatsAppCaseLinkError.MessageNotFound => "A message was not found.",
                WhatsAppCaseLinkError.LinkNotFound => "The message is not linked to this case.",
                WhatsAppCaseLinkError.NoFileToFile => "The message has no file Pegasus holds, or it was revoked.",
                WhatsAppCaseLinkError.NotAnImage => "The message's file is not an image; file it as a document.",
                WhatsAppCaseLinkError.AlreadyRecorded => AlreadyRecordedSentence,
                _ => "The message's link to the case could not be changed."
            });
        }
    }
}
