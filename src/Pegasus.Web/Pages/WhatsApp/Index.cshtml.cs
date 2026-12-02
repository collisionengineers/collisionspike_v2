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
    public IReadOnlyList<WhatsAppThreadItem> ThreadItems { get; private set; } = [];
    public IReadOnlyList<WhatsAppThreadGroup> ThreadGroups { get; private set; } = [];
    public WhatsAppBridgeState? BridgeState { get; private set; }
    public DateTimeOffset NowUtc { get; private set; }
    public bool HasActiveFilters =>
        Scope != WhatsAppChatScope.All
        || Contact != WhatsAppContactFilter.Any
        || !string.IsNullOrEmpty(Category)
        || !string.IsNullOrWhiteSpace(Search);
    public bool IsEmptyDeployment => !HasActiveFilters && ChatSkip == 0 && ChatPage.Total == 0;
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
        WhatsAppChatScope.NeedsCase,
        WhatsAppChatScope.Unread,
        WhatsAppChatScope.Groups,
        WhatsAppChatScope.Direct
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
                    ThreadItems = BuildThreadItems(ChronologicalMessages, raw.Header.Chat.Name);
                    ThreadGroups = BuildThreadGroups(ThreadItems, raw.Header.Chat.Name);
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

    /// <summary>
    /// Resolves a quoted reply's bare stanza id against stored provider ids
    /// (<c>{fromMe}_{chatJid}_{stanzaId}</c>, optionally followed by <c>_{authorJid}</c> in groups).
    /// </summary>
    public WhatsAppQuoteTarget? FindQuoteTarget(string? quotedStanzaId)
    {
        var stanza = quotedStanzaId?.Trim();
        if (string.IsNullOrEmpty(stanza) || SelectedThread is null)
        {
            return null;
        }

        var suffix = "_" + stanza;
        var middle = suffix + "_";
        var chatName = SelectedThread.Header.Chat.Name;

        foreach (var item in ChronologicalMessages)
        {
            var msg = item.Message;
            var providerId = msg.ProviderMessageId;
            if (string.IsNullOrEmpty(providerId))
            {
                continue;
            }

            if (string.Equals(providerId, stanza, StringComparison.Ordinal)
                || providerId.EndsWith(suffix, StringComparison.Ordinal)
                || providerId.Contains(middle, StringComparison.Ordinal))
            {
                var sender = OperatorLabels.WhatsApp.SenderDisplayName(
                    msg.FromMe, msg.IsCollisionEngineersSender, msg.SenderName, msg.SenderPhone, chatName);
                return new WhatsAppQuoteTarget(msg.MessageId, sender);
            }
        }

        return null;
    }

    /// <summary>
    /// Groups consecutive non-revoked image messages from the same sender within Core's
    /// burst gap (<see cref="WhatsAppBurstIntake.Gap"/>) on the same day with identical
    /// standing Case links into one album item so albums display as a grid and select as one.
    /// Breaks when a subsequent part carries its own text or quoted reply so no content is lost.
    /// </summary>
    private static List<WhatsAppThreadItem> BuildThreadItems(
        IReadOnlyList<WhatsAppThreadMessage> messages,
        string chatName)
    {
        var result = new List<WhatsAppThreadItem>(messages.Count);
        var i = 0;
        while (i < messages.Count)
        {
            var first = messages[i];
            if (IsAlbumCandidate(first.Message))
            {
                var group = new List<WhatsAppThreadMessage> { first };
                var firstSender = SenderKey(first.Message, chatName);
                var firstDay = OperatorLabels.OfficeDate(first.Message.TimestampUtc);
                var lastTime = first.Message.TimestampUtc;
                var j = i + 1;
                while (j < messages.Count && group.Count < 20)
                {
                    var next = messages[j];
                    if (!IsAlbumCandidate(next.Message))
                    {
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(next.Message.Body)
                        || !string.IsNullOrWhiteSpace(next.Message.Caption)
                        || !string.IsNullOrWhiteSpace(next.Message.QuotedBody)
                        || !string.IsNullOrWhiteSpace(next.Message.QuotedStanzaId))
                    {
                        break;
                    }

                    if (!SameStandingCases(first.Message.Cases, next.Message.Cases))
                    {
                        break;
                    }

                    if (!string.Equals(SenderKey(next.Message, chatName), firstSender, StringComparison.Ordinal)
                        || !string.Equals(OperatorLabels.OfficeDate(next.Message.TimestampUtc), firstDay, StringComparison.Ordinal)
                        || (next.Message.TimestampUtc - lastTime) > WhatsAppBurstIntake.Gap)
                    {
                        break;
                    }

                    group.Add(next);
                    lastTime = next.Message.TimestampUtc;
                    j++;
                }

                result.Add(new WhatsAppThreadItem(group));
                i = j;
            }
            else
            {
                result.Add(new WhatsAppThreadItem([first]));
                i++;
            }
        }

        return result;
    }

    private static bool IsAlbumCandidate(WhatsAppMessageRow msg) =>
        !msg.Revoked
        && msg.HasFile
        && OperatorLabels.WhatsApp.IsImageMime(msg.MimeType, msg.MessageType)
        && !string.Equals(msg.MessageType, "sticker", StringComparison.OrdinalIgnoreCase);

    private static bool SameStandingCases(
        IReadOnlyList<WhatsAppCaseChip> left,
        IReadOnlyList<WhatsAppCaseChip> right)
    {
        if (left.Count == 0 && right.Count == 0)
        {
            return true;
        }

        var leftIds = left.Select(c => c.CaseId).ToHashSet();
        var rightIds = right.Select(c => c.CaseId).ToHashSet();
        return leftIds.SetEquals(rightIds);
    }

    private static List<WhatsAppThreadGroup> BuildThreadGroups(
        IReadOnlyList<WhatsAppThreadItem> items,
        string chatName)
    {
        var groups = new List<WhatsAppThreadGroup>();
        string? lastDay = null;
        string? currentRunKey = null;
        DateTimeOffset? currentRunLastUtc = null;
        List<WhatsAppThreadItem>? currentRunItems = null;
        var currentRunOutbound = false;
        var currentRunSender = string.Empty;
        var currentRunDay = string.Empty;
        var currentRunShowsDay = false;

        void FlushRun()
        {
            if (currentRunItems is { Count: > 0 })
            {
                groups.Add(new WhatsAppThreadGroup(
                    currentRunDay,
                    currentRunShowsDay,
                    IsSystemEvent: false,
                    currentRunOutbound,
                    currentRunSender,
                    currentRunItems));
                currentRunItems = null;
                currentRunKey = null;
                currentRunLastUtc = null;
            }
        }

        foreach (var item in items)
        {
            var msg = item.Primary.Message;
            var day = OperatorLabels.OfficeDate(msg.TimestampUtc);
            var isNewDay = !string.Equals(day, lastDay, StringComparison.Ordinal);
            if (isNewDay)
            {
                FlushRun();
                lastDay = day;
            }

            var isSystemEvent = !item.IsAlbum
                && !msg.Revoked
                && !msg.HasFile
                && OperatorLabels.WhatsApp.IsSystemNoticeType(msg.MessageType);
            if (isSystemEvent)
            {
                FlushRun();
                groups.Add(new WhatsAppThreadGroup(
                    day,
                    isNewDay,
                    IsSystemEvent: true,
                    IsOutbound: false,
                    SenderName: string.Empty,
                    [item]));
                continue;
            }

            var isOutbound = msg.FromMe || msg.IsCollisionEngineersSender;
            var sender = OperatorLabels.WhatsApp.SenderDisplayName(
                msg.FromMe, msg.IsCollisionEngineersSender, msg.SenderName, msg.SenderPhone, chatName);
            var runKey = SenderKey(msg, chatName);
            var canAppend = currentRunItems is not null
                && !isNewDay
                && string.Equals(currentRunKey, runKey, StringComparison.Ordinal)
                && currentRunLastUtc is { } prevUtc
                && (msg.TimestampUtc - prevUtc) <= TimeSpan.FromMinutes(10);

            if (!canAppend)
            {
                FlushRun();
                currentRunKey = runKey;
                currentRunOutbound = isOutbound;
                currentRunSender = sender;
                currentRunDay = day;
                currentRunShowsDay = isNewDay;
                currentRunItems = [item];
            }
            else
            {
                currentRunItems!.Add(item);
            }

            currentRunLastUtc = item.Messages[^1].Message.TimestampUtc;
        }

        FlushRun();
        return groups;
    }

    private static string SenderKey(WhatsAppMessageRow msg, string chatName)
    {
        if (msg.FromMe)
        {
            return "me";
        }

        var side = msg.IsCollisionEngineersSender ? "ce" : "in";
        if (!string.IsNullOrWhiteSpace(msg.SenderPhone))
        {
            return $"{side}:phone:{msg.SenderPhone.Trim()}";
        }

        var name = OperatorLabels.WhatsApp.SenderDisplayName(
            msg.FromMe, msg.IsCollisionEngineersSender, msg.SenderName, msg.SenderPhone, chatName);
        return $"{side}:name:{name}";
    }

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

/// <summary>An in-thread parent message that a quoted reply can jump to.</summary>
public sealed record WhatsAppQuoteTarget(Guid MessageId, string SenderName);

/// <summary>One rendered item in a chat thread: a single message or a multi-image album.</summary>
public sealed record WhatsAppThreadItem(IReadOnlyList<WhatsAppThreadMessage> Messages)
{
    public WhatsAppThreadMessage Primary => Messages[0];
    public bool IsAlbum => Messages.Count > 1;
}

/// <summary>A day-scoped system event or consecutive sender run in the chat thread.</summary>
public sealed record WhatsAppThreadGroup(
    string Day,
    bool ShowDayDivider,
    bool IsSystemEvent,
    bool IsOutbound,
    string SenderName,
    IReadOnlyList<WhatsAppThreadItem> Items);
