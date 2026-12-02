using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Presentation;
using Pegasus.Web.WhatsApp;

namespace Pegasus.Web.Pages.WhatsApp;

/// <summary>
/// The <c>/WhatsApp</c> operational viewer (v56 Stage 2, PR P6a): chat list,
/// thread, receipts, members, shared evidence viewer, and manual Case linking
/// and unlinking. Absent (404) when <c>WhatsApp:BridgeToken</c> is not
/// configured. Authorisation and refusals stay in Core.
/// </summary>
[Authorize(
    Roles = StaffRoleNames.Administrator + "," + StaffRoleNames.Engineer + "," + StaffRoleNames.User)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class IndexModel(
    WhatsAppBridgeSettings whatsAppBridge,
    ReadWhatsAppChats readChats,
    LinkWhatsAppMessagesToCase linkMessages,
    UnlinkWhatsAppMessageFromCase unlinkMessage,
    ISearchCases searchCases,
    IWhatsAppStore whatsAppStore,
    TimeProvider clock,
    IWhatsAppBridgeStates? bridgeStates = null) : StaffPageModel
{
    public const int DefaultChatTake = 50;
    public const int DefaultMessageTake = 50;

    [BindProperty(SupportsGet = true)]
    public WhatsAppChatScope Scope { get; set; } = WhatsAppChatScope.All;

    [BindProperty(SupportsGet = true)]
    public WhatsAppContactFilter Contact { get; set; } = WhatsAppContactFilter.Any;

    [BindProperty(SupportsGet = true)]
    public string? Category { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Search { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid? ChatId { get; set; }

    [BindProperty(SupportsGet = true)]
    public int ChatTake { get; set; } = DefaultChatTake;

    [BindProperty(SupportsGet = true)]
    public DateTimeOffset? BeforeUtc { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid? BeforeId { get; set; }

    [TempData]
    public string? StatusMessage { get; set; }

    [TempData]
    public string? ErrorMessage { get; set; }

    public WhatsAppChatPage ChatPage { get; private set; } = new([], 0);
    public WhatsAppThread? SelectedThread { get; private set; }
    public IReadOnlyList<WhatsAppThreadMessage> ChronologicalMessages { get; private set; } = [];
    public WhatsAppBridgeState? BridgeState { get; private set; }
    public int RetentionDays { get; private set; } = WhatsAppRetention.DefaultDays;
    public DateTimeOffset NowUtc { get; private set; }
    public DateTimeOffset RetentionCutoffUtc { get; private set; }
    public bool HasMoreChats => ChatPage.Chats.Count < ChatPage.Total;
    public bool HasEarlierMessages { get; private set; }
    public DateTimeOffset? OldestMessageUtc { get; private set; }
    public Guid? OldestMessageId { get; private set; }

    public static IReadOnlyList<WhatsAppChatScope> AvailableScopes { get; } =
    [
        WhatsAppChatScope.All,
        WhatsAppChatScope.Groups,
        WhatsAppChatScope.Direct,
        WhatsAppChatScope.NeedsCase,
        WhatsAppChatScope.Unread
    ];

    public static IReadOnlyList<WhatsAppContactFilter> AvailableContactFilters { get; } =
    [
        WhatsAppContactFilter.Any,
        WhatsAppContactFilter.Principal,
        WhatsAppContactFilter.ClaimSource,
        WhatsAppContactFilter.Repairer,
        WhatsAppContactFilter.Suggested,
        WhatsAppContactFilter.NoContact
    ];

    public static IReadOnlyList<string?> AvailableCategories { get; } =
    [
        null,
        "Business",
        "CE internal",
        "Private"
    ];

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        NowUtc = clock.GetUtcNow();
        var take = Math.Clamp(ChatTake <= 0 ? DefaultChatTake : ChatTake, 1, WhatsAppPage.MaximumTake);
        ChatTake = take;

        try
        {
            RetentionDays = await whatsAppStore.GetRetentionDaysAsync(cancellationToken);
            RetentionCutoffUtc = NowUtc.AddDays(-RetentionDays);
            BridgeState = bridgeStates is null ? null : await bridgeStates.GetAsync(cancellationToken);

            var query = new WhatsAppChatQuery(Scope, Search, 0, take, Contact, Category);
            ChatPage = await readChats.ListAsync(actor, query, cancellationToken);

            var targetChatId = ChatId ?? ChatPage.Chats.FirstOrDefault()?.ChatId;
            if (targetChatId is { } id && id != Guid.Empty)
            {
                ChatId = id;
                var page = new WhatsAppPage(BeforeUtc, BeforeId, DefaultMessageTake);
                SelectedThread = await readChats.ThreadAsync(actor, id, page, cancellationToken);
                if (SelectedThread is not null)
                {
                    // ThreadAsync returns newest first; render chronological oldest first.
                    HasEarlierMessages = SelectedThread.Messages.Count >= DefaultMessageTake;
                    if (SelectedThread.Messages.Count > 0)
                    {
                        var oldest = SelectedThread.Messages[^1].Message;
                        OldestMessageUtc = oldest.TimestampUtc;
                        OldestMessageId = oldest.MessageId;
                    }

                    ChronologicalMessages = [.. SelectedThread.Messages.Reverse()];
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        return Page();
    }

    public async Task<IActionResult> OnGetCaseOptionsAsync(string? q, CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var trimmed = q?.Trim();
        var items = string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 300
            ? []
            : (await searchCases.ExecuteAsync(
                new(actor, new CaseSearchFilters(Query: trimmed), PageSize: 10),
                cancellationToken)).Items;

        return Partial(
            "Shared/_CaseOptions",
            new CaseOptions(
                [.. items.Select(item => new CaseOption(item.Reference, item.Registration, item.Claimant))],
                "wa-link-case-option",
                Url.Page("/WhatsApp/Index")!,
                "caseReference"));
    }

    public async Task<IActionResult> OnPostLinkMessagesAsync(
        string? caseReference,
        Guid[]? messageIds,
        string? reason,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        var trimmedRef = caseReference?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedRef))
        {
            ErrorMessage = "Enter a Case reference to link.";
            return RedirectToCurrent();
        }

        var ids = (messageIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0)
        {
            ErrorMessage = "Select at least one message to link.";
            return RedirectToCurrent();
        }

        var searchResult = await searchCases.ExecuteAsync(
            new(actor, new CaseSearchFilters(Query: trimmedRef), PageSize: 10),
            cancellationToken);
        var matched = searchResult.Items.FirstOrDefault(
            item => string.Equals(item.Reference, trimmedRef, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            ErrorMessage = $"Case {trimmedRef} could not be found.";
            return RedirectToCurrent();
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            var result = await linkMessages.ExecuteAsync(
                new WhatsAppManualCaseLink(actor, matched.CaseId, ids, reason, key),
                cancellationToken);
            StatusMessage = result.Linked > 0
                ? $"Linked {result.Linked} {(result.Linked == 1 ? "message" : "messages")} to {matched.Reference}."
                : $"Already linked to {matched.Reference}.";
        }
        catch (WhatsAppCaseLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    public async Task<IActionResult> OnPostUnlinkMessageAsync(
        Guid caseId,
        Guid messageId,
        string? caseReference,
        string? reason,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await unlinkMessage.ExecuteAsync(
                new WhatsAppManualCaseUnlink(actor, caseId, messageId, reason, key),
                cancellationToken);
            StatusMessage = string.IsNullOrWhiteSpace(caseReference)
                ? "Unlinked from Case."
                : $"Unlinked from {caseReference}.";
        }
        catch (WhatsAppCaseLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    public string SerializeReceipts(IReadOnlyList<WhatsAppReceiptRow> receipts) =>
        JsonSerializer.Serialize(receipts.Select(r => new
        {
            name = string.IsNullOrWhiteSpace(r.ReceiverName) ? "Recipient" : r.ReceiverName,
            delivered = r.DeliveredAtUtc is { } d ? OperatorLabels.OfficeTime(d) : "—",
            read = r.ReadAtUtc is { } rd ? OperatorLabels.OfficeTime(rd) : "—",
            played = r.PlayedAtUtc is { } p ? OperatorLabels.OfficeTime(p) : "—"
        }));

    private RedirectToPageResult RedirectToCurrent() =>
        RedirectToPage("/WhatsApp/Index", new
        {
            scope = Scope,
            contact = Contact,
            category = Category,
            search = Search,
            chatId = ChatId,
            chatTake = ChatTake > DefaultChatTake ? ChatTake : (int?)null
        });
}
