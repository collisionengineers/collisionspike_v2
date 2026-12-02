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
    DecideWhatsAppChatContactLink decideContactLink,
    SetWhatsAppChatFileIntake setFileIntake,
    RequestWhatsAppMedia requestMedia,
    ISearchCases searchCases,
    IContactDirectoryQueries contactDirectory,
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
    public int ChatSkip { get; set; }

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
    public bool HasPreviousChats => ChatSkip > 0;
    public bool HasMoreChats => ChatSkip + ChatPage.Chats.Count < ChatPage.Total;
    public bool IsViewingEarlierPage => BeforeUtc is not null && BeforeId is not null;
    public bool HasEarlierMessages { get; private set; }
    public DateTimeOffset? OldestMessageUtc { get; private set; }
    public Guid? OldestMessageId { get; private set; }
    public bool CanManageContacts { get; private set; }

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
        WhatsAppAuditCategories.Business,
        WhatsAppAuditCategories.CeInternal,
        WhatsAppAuditCategories.Private,
        WhatsAppAuditCategories.All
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
        ChatSkip = Math.Max(ChatSkip, 0);
        Category = string.IsNullOrWhiteSpace(Category) ? null : Category.Trim();
        CanManageContacts = StaffAuthorization.IsAuthorized(actor, StaffAccessRight.ManageOrganizationsAndPrincipals);

        try
        {
            RetentionDays = await whatsAppStore.GetRetentionDaysAsync(cancellationToken);
            RetentionCutoffUtc = NowUtc.AddDays(-RetentionDays);
            BridgeState = bridgeStates is null ? null : await bridgeStates.GetAsync(cancellationToken);

            var query = new WhatsAppChatQuery(Scope, Search, ChatSkip, DefaultChatTake, Contact, Category);
            ChatPage = await readChats.ListAsync(actor, query, cancellationToken);

            var targetChatId = ChatId ?? (ChatPage.Chats.Count > 0 ? ChatPage.Chats[0].ChatId : (Guid?)null);
            if (targetChatId is { } id && id != Guid.Empty)
            {
                ChatId = id;
                // Request one extra message so HasEarlierMessages is exact (never false-positive at 50).
                var page = new WhatsAppPage(BeforeUtc, BeforeId, DefaultMessageTake + 1);
                var raw = await readChats.ThreadAsync(actor, id, page, cancellationToken);
                if (raw is not null)
                {
                    HasEarlierMessages = raw.Messages.Count > DefaultMessageTake;
                    var slice = HasEarlierMessages ? raw.Messages.Take(DefaultMessageTake).ToList() : raw.Messages;
                    SelectedThread = new WhatsAppThread(raw.Header, slice);
                    if (slice.Count > 0)
                    {
                        var oldest = slice[^1].Message;
                        OldestMessageUtc = oldest.TimestampUtc;
                        OldestMessageId = oldest.MessageId;
                    }

                    ChronologicalMessages = [.. slice.Reverse()];
                }
            }
        }
        catch (StaffAuthorizationException)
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
                new(actor, new CaseSearchFilters(Query: trimmed, IncludeTriage: true), PageSize: 10),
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
        var ids = (messageIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (string.IsNullOrWhiteSpace(trimmedRef) || ids.Length == 0)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
            return RedirectToCurrent();
        }

        var searchResult = await searchCases.ExecuteAsync(
            new(actor, new CaseSearchFilters(Query: trimmedRef, IncludeTriage: true), PageSize: 10),
            cancellationToken);
        var matched = searchResult.Items.FirstOrDefault(
            item => string.Equals(item.Reference, trimmedRef, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(WhatsAppCaseLinkError.CaseNotFound);
            return RedirectToCurrent();
        }

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await linkMessages.ExecuteAsync(
                new WhatsAppManualCaseLink(actor, matched.CaseId, ids, reason, key),
                cancellationToken);
            StatusMessage = OperatorLabels.WhatsApp.LinkedTo(matched.Reference);
        }
        catch (WhatsAppCaseLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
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
                ? OperatorLabels.WhatsApp.UnlinkedFromThisCase
                : OperatorLabels.WhatsApp.UnlinkedFrom(caseReference) + ".";
        }
        catch (WhatsAppCaseLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.CaseLinkErrorText(ex.Error);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    public async Task<IActionResult> OnGetContactOptionsAsync(
        Guid? chatId,
        string? q,
        CancellationToken cancellationToken)
    {
        if (!whatsAppBridge.IsConfigured)
        {
            return NotFound();
        }

        if (!TryGetActor(out var actor)
            || !StaffAuthorization.IsAuthorized(actor, StaffAccessRight.ManageOrganizationsAndPrincipals))
        {
            return Forbid();
        }

        var trimmed = q?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 100)
        {
            return new JsonResult(Array.Empty<object>());
        }

        var versions = chatId is { } cid && cid != Guid.Empty
            ? await decideContactLink.ReadLinkVersionsAsync(actor, cid, cancellationToken)
            : new Dictionary<Guid, long>();

        var principals = await contactDirectory.ListByRoleAsync(actor, ContactRole.Principal, cancellationToken);
        var claimSources = await contactDirectory.ListByRoleAsync(actor, ContactRole.ClaimSource, cancellationToken);
        var repairers = await contactDirectory.ListByRoleAsync(actor, ContactRole.Repairer, cancellationToken);

        var matches = principals
            .Concat(claimSources)
            .Concat(repairers)
            .Where(item => item.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || OperatorLabels.WhatsApp.ContactRoleLabel(item.Role.ToString()).Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .Select(item => new
            {
                id = item.OrganizationId,
                name = item.Name,
                role = OperatorLabels.WhatsApp.ContactRoleLabel(item.Role.ToString()),
                version = versions.TryGetValue(item.OrganizationId, out var ver) ? (long?)ver : null
            });

        return new JsonResult(matches);
    }

    public Task<IActionResult> OnPostConfirmContactAsync(
        Guid chatId,
        Guid organizationId,
        long? expectedVersion,
        string? note,
        string? contactName,
        string? contactRole,
        string? operationKey,
        CancellationToken cancellationToken) =>
        ExecuteContactLinkDecisionAsync(
            chatId,
            organizationId,
            WhatsAppLinkAction.Confirm,
            expectedVersion,
            note,
            contactRole,
            operationKey,
            OperatorLabels.WhatsApp.ConfirmedContact(contactRole, contactName),
            cancellationToken);

    public Task<IActionResult> OnPostDismissContactAsync(
        Guid chatId,
        Guid organizationId,
        long? expectedVersion,
        string? operationKey,
        CancellationToken cancellationToken) =>
        ExecuteContactLinkDecisionAsync(
            chatId,
            organizationId,
            WhatsAppLinkAction.Dismiss,
            expectedVersion,
            null,
            null,
            operationKey,
            OperatorLabels.WhatsApp.ContactDismissed,
            cancellationToken);

    public Task<IActionResult> OnPostUnlinkContactAsync(
        Guid chatId,
        Guid organizationId,
        long? expectedVersion,
        string? operationKey,
        CancellationToken cancellationToken) =>
        ExecuteContactLinkDecisionAsync(
            chatId,
            organizationId,
            WhatsAppLinkAction.Unlink,
            expectedVersion,
            null,
            null,
            operationKey,
            OperatorLabels.WhatsApp.ContactUnlinked,
            cancellationToken);

    public Task<IActionResult> OnPostSetContactNoteAsync(
        Guid chatId,
        Guid organizationId,
        long? expectedVersion,
        string? note,
        string? operationKey,
        CancellationToken cancellationToken) =>
        ExecuteContactLinkDecisionAsync(
            chatId,
            organizationId,
            WhatsAppLinkAction.SetNote,
            expectedVersion,
            note ?? string.Empty,
            null,
            operationKey,
            OperatorLabels.WhatsApp.ContactNoteSaved,
            cancellationToken);

    public async Task<IActionResult> OnPostSetFileCollectionAsync(
        Guid chatId,
        string? collect,
        long expectedVersion,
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

        bool? parsed = collect?.Trim().ToLowerInvariant() switch
        {
            "true" => true,
            "false" => false,
            null or "" or "default" => null,
            _ => null
        };

        try
        {
            var key = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey.Trim();
            await setFileIntake.ExecuteAsync(
                new WhatsAppChatFileIntakeChange(actor, chatId, parsed, expectedVersion, key),
                cancellationToken);
            StatusMessage = OperatorLabels.WhatsApp.FileCollectionSaved;
        }
        catch (WhatsAppLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.ContactLinkErrorText(ex.Error);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        ChatId = chatId;
        return RedirectToCurrent();
    }

    public async Task<IActionResult> OnPostRequestMediaAsync(
        Guid messageId,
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
            var outcome = await requestMedia.ExecuteAsync(actor, messageId, cancellationToken);
            if (outcome is WhatsAppMediaRequestOutcome.Requested or WhatsAppMediaRequestOutcome.AlreadyRequested)
            {
                StatusMessage = OperatorLabels.WhatsApp.MediaRequestOutcomeText(outcome);
            }
            else
            {
                ErrorMessage = OperatorLabels.WhatsApp.MediaRequestOutcomeText(outcome);
            }
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        return RedirectToCurrent();
    }

    private async Task<IActionResult> ExecuteContactLinkDecisionAsync(
        Guid chatId,
        Guid organizationId,
        WhatsAppLinkAction action,
        long? expectedVersion,
        string? note,
        string? contactRole,
        string? operationKey,
        string successNotice,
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
            await decideContactLink.ExecuteAsync(
                new WhatsAppLinkDecision(actor, chatId, organizationId, action, expectedVersion, note, key),
                cancellationToken);
            StatusMessage = successNotice;
        }
        catch (WhatsAppLinkException ex)
        {
            ErrorMessage = OperatorLabels.WhatsApp.ContactLinkErrorText(ex.Error, contactRole);
        }
        catch (ArgumentException)
        {
            ErrorMessage = OperatorLabels.ActionNotApplied;
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        ChatId = chatId;
        return RedirectToCurrent();
    }

    public string SerializeReceipts(IReadOnlyList<WhatsAppReceiptRow> receipts) =>
        JsonSerializer.Serialize(receipts.Select(r => new
        {
            name = string.IsNullOrWhiteSpace(r.ReceiverName) ? OperatorLabels.WhatsApp.Recipient : r.ReceiverName,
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
            chatSkip = ChatSkip > 0 ? ChatSkip : (int?)null,
            beforeUtc = BeforeUtc?.ToString("O"),
            beforeId = BeforeId
        });
}
