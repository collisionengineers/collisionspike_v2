using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Infrastructure.Email;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Pages.Mail;

/// <summary>
/// The mail workspace list: retained messages, newest first, across every
/// mailbox by default.
/// </summary>
/// <remarks>
/// Reading never mutates anything: the read state it shows is the retained one,
/// and opening a message here does not mark it read in the mailbox. The writes
/// on the list are Dismiss (and Restore under the Dismissed scope), from a row
/// or for ticked rows, which moves the retained message to the Dismissed
/// logical folder without classifying or linking it (Inbox, 13 September).
/// Each applies the single-message command to one message at a time; none
/// changes read state or reaches Outlook.
/// </remarks>
public sealed class IndexModel(
    ListRetainedMail listRetainedMail,
    GetRetainedMailFreshness getFreshness,
    DismissRetainedMail dismissRetainedMail,
    RestoreRetainedMail restoreRetainedMail,
    IApprovedMailboxStore approvedMailboxes,
    IStaffMailSend? staffMailSend = null) : StaffPageModel
{
    public bool StaffMailAvailable => staffMailSend is not null
        && staffMailSend is not UnavailableStaffMailSend;

    /// <summary>The approved mailboxes that can send, which a reply from the list may leave from.</summary>
    public IReadOnlyList<ApprovedMailbox> ReplyMailboxes { get; private set; } = [];
    internal const int PageSize = 25;

    /// <summary>The folder route value of the Dismissed scope.</summary>
    public const string DismissedFolderCode = "dismissed";

    /// <summary>
    /// The active scope lives in the query string and nowhere else. Requirements
    /// say a fresh visit resets to the default all-mailboxes view, so a TempData
    /// or cookie memory of the last filter would be a defect, not a convenience.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "mailbox")]
    public string? MailboxFilter { get; set; }

    [BindProperty(SupportsGet = true, Name = "folder")]
    public string? FolderFilter { get; set; }

    /// <summary>
    /// The page, bound as <c>pageNumber</c> because <c>page</c> is the reserved
    /// Razor Pages route key: an <c>asp-route-page</c> is overwritten by
    /// <c>asp-page</c>, so a pager built on it silently emits links with no page
    /// on them at all.
    /// </summary>
    [BindProperty(SupportsGet = true, Name = "pageNumber")]
    public int? PageNumber { get; set; }

    [BindProperty(SupportsGet = true, Name = "search")]
    public string? SearchTerm { get; set; }

    /// <summary>The No Case Found scope; the route key stays <c>queue</c>.</summary>
    [BindProperty(SupportsGet = true, Name = "queue")]
    public string? QueueFilter { get; set; }

    /// <summary>The Principal filter; absent is every Principal.</summary>
    [BindProperty(SupportsGet = true, Name = "principal")]
    public string? PrincipalFilter { get; set; }

    /// <summary>The list's sort toggle: <c>oldest</c>, or absent for newest.</summary>
    [BindProperty(SupportsGet = true, Name = "sort")]
    public string? SortOrder { get; set; }

    /// <summary>The message whose row carries the selection mark; the address names it so a reload or Back lands on it.</summary>
    [BindProperty(SupportsGet = true, Name = "selected")]
    public string? SelectedMessage { get; set; }

    /// <summary>The key a bulk post leaves, for the list it redirects to, naming the messages it could not change.</summary>
    private const string BulkNotChangedKey = "BulkNotChanged";

    /// <summary>
    /// The rows drawn ticked: after a bulk post that could not change some
    /// messages, those messages, so they can be retried; after a refused
    /// correction, every message that was ticked.
    /// </summary>
    public IReadOnlySet<Guid> TickedIds { get; private set; } = new HashSet<Guid>();

    /// <summary>How many ticked messages the last bulk post could not change; the line above the list says so once.</summary>
    public int NotChangedCount { get; private set; }

    /// <summary>The No Case Found scope (<c>queue=no_case_found</c>): received mail with no linked Case.</summary>
    public bool NoCaseFoundFilter { get; private set; }

    public MailFolderScope Folder { get; private set; } = MailFolderScope.Inbox;

    /// <summary>The Dismissed scope: dismissed messages appear there and nowhere else.</summary>
    public bool Dismissed { get; private set; }

    public bool OldestFirst { get; private set; }

    public RetainedMailPage Results { get; private set; } =
        new([], 1, PageSize, 0, false);

    public IReadOnlyList<RetainedMailMailbox> Mailboxes { get; private set; } = [];

    /// <summary>The Principal codes the filter offers, in code order.</summary>
    public IReadOnlyList<string> Principals { get; private set; } = [];

    /// <summary>
    /// The scope rail: one row per operator scope, with the count that clicking
    /// it would page through. An invalid search term withholds the counts rather
    /// than paging an error through seven more queries.
    /// </summary>
    public IReadOnlyList<MailScopeOption> Scopes { get; private set; } = [];

    /// <summary>The message whose row carries the selection mark, when <c>selected</c> names one.</summary>
    public Guid? SelectedMessageId => Guid.TryParse(SelectedMessage, out var selectedId) ? selectedId : (Guid?)null;

    public MailFreshness Freshness { get; private set; } =
        new(MailFreshnessState.Unavailable, null);

    public string? SearchValidationMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }

        if (!TryParseListContext())
        {
            return NotFound();
        }

        // What the last bulk post left for this list, read once: the messages
        // it could not change stay ticked, and the line above the list counts them.
        // (TempData hands a lone Guid-shaped string back as a Guid, so the ids travel as an array.)
        if (TempData[BulkNotChangedKey] is string[] notChanged)
        {
            TickedIds = notChanged
                .Select(value => Guid.TryParse(value, out var parsed) ? parsed : Guid.Empty)
                .Where(value => value != Guid.Empty)
                .ToHashSet();
            NotChangedCount = TickedIds.Count;
        }

        return await LoadAsync(actor, cancellationToken);
    }

    /// <summary>The list as its query string scopes it: the GET, and a refused ticked-row correction.</summary>
    private async Task<IActionResult> LoadAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        var mailbox = Guid.TryParse(MailboxFilter, out var mailboxId) && mailboxId != Guid.Empty
            ? mailboxId
            : (Guid?)null;
        MailboxFilter = mailbox?.ToString("D");
        var page = Math.Clamp(PageNumber ?? 1, 1, 10_000);
        PageNumber = page;
        if (SearchTerm is not null)
        {
            SearchTerm = SearchTerm.Trim();
            SearchValidationMessage = SearchTerm.Length switch
            {
                0 => "Enter a search term.",
                > 200 => "Search terms must be 200 characters or fewer.",
                _ => null
            };
            if (SearchTerm.Length == 0)
            {
                SearchTerm = null;
            }
        }

        try
        {
            // The mailboxes, the list, the scope counts and the freshness each
            // need nothing of the others and each reads on its own database context, so they start
            // together. Each starts inside its own async method, so a reader that
            // throws before its first await still fails through the same catches.
            var mailboxesRead = ReadAsync(() => listRetainedMail.ListMailboxesAsync(actor, cancellationToken));
            var principalsRead = ReadAsync(() => listRetainedMail.ListPrincipalsAsync(actor, cancellationToken));
            // The list and the scope counts share the one match of a search.
            var matchesRead = ReadAsync<RetainedMailSearchMatches?>(async () => SearchTerm is { } term && SearchValidationMessage is null
                ? await listRetainedMail.FindSearchMatchesAsync(actor, term, PrincipalFilter, cancellationToken)
                : null);
            var listRead = ReadListAsync(actor, mailbox, page, matchesRead, cancellationToken);
            var scopesRead = ReadAsync(() => SearchValidationMessage is null
                ? LoadScopeCountsAsync(actor, mailbox, matchesRead, cancellationToken)
                : Task.FromResult<IReadOnlyList<MailScopeOption>>([]));
            var freshnessRead = ReadAsync(() => getFreshness.ExecuteAsync(actor, cancellationToken));
            var replyRead = ReadAsync(() => StaffMailAvailable
                ? approvedMailboxes.ListAsync(cancellationToken)
                : Task.FromResult<IReadOnlyList<ApprovedMailbox>>([]));
            await Task.WhenAll(mailboxesRead, principalsRead, listRead, scopesRead, freshnessRead, replyRead);
            Mailboxes = await mailboxesRead;
            Principals = await principalsRead;
            Scopes = await scopesRead;
            Freshness = await freshnessRead;
            ReplyMailboxes = [.. (await replyRead).Where(item => item.CanSend)];
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            return NotFound();
        }

        return Page();
    }

    private static async Task<T> ReadAsync<T>(Func<Task<T>> read) => await read();

    /// <summary>
    /// Whether a received message offers Reply from the list: a mailbox can
    /// send, which any reply may leave from (<see cref="StaffMailAnswer"/>),
    /// and it has a sender to answer. Reply opens the message record's
    /// own reply.
    /// </summary>
    public bool OffersReply(RetainedMailSummary item) =>
        Folder != MailFolderScope.Sent
        && !Dismissed
        && !string.IsNullOrWhiteSpace(item.SenderAddress)
        && ReplyMailboxes.Count > 0;

    /// <summary>The list itself.</summary>
    private async Task ReadListAsync(
        ActionActor actor,
        Guid? mailbox,
        int page,
        Task<RetainedMailSearchMatches?> matchesRead,
        CancellationToken cancellationToken)
    {
        if (SearchValidationMessage is not null)
        {
            return;
        }

        var matches = await matchesRead;

        Results = await listRetainedMail.ExecuteAsync(
            actor,
            new(
                mailbox,
                Folder,
                SearchTerm,
                PrincipalFilter,
                NoCaseFoundFilter,
                UnreadOnly: false,
                OldestFirst,
                DismissedOnly: Dismissed) { SearchMatches = matches },
            page,
            PageSize,
            cancellationToken);
    }

    /// <summary>Dismiss from the row: the message leaves every incoming scope; nothing is classified, linked or deleted.</summary>
    public async Task<IActionResult> OnPostDismissAsync(
        Guid id,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext())
        {
            return NotFound();
        }

        try
        {
            var result = await dismissRetainedMail.ExecuteAsync(
                new(id, actor, string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey),
                cancellationToken);
            if (result is null)
            {
                return NotFound();
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            return NotFound();
        }

        TempData["Confirmation"] = OperatorLabels.Inbox.DismissedNotice;
        return RedirectToList();
    }

    /// <summary>Restore from the Dismissed scope: the message returns to the incoming scopes it belongs to.</summary>
    public async Task<IActionResult> OnPostRestoreAsync(
        Guid id,
        string? operationKey,
        CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext())
        {
            return NotFound();
        }

        try
        {
            var result = await restoreRetainedMail.ExecuteAsync(
                new(id, actor, string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey),
                cancellationToken);
            if (result is null)
            {
                return NotFound();
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }
        catch (ArgumentException)
        {
            return NotFound();
        }

        TempData["Confirmation"] = OperatorLabels.Inbox.RestoredNotice;
        return RedirectToList();
    }

    /// <summary>Dismiss for the ticked rows of an incoming scope: the row's Dismiss, once per message.</summary>
    public Task<IActionResult> OnPostBulkDismissAsync(
        Guid[]? ids,
        string? operationKey,
        CancellationToken cancellationToken) =>
        BulkDismissalAsync(
            ids,
            operationKey,
            dismissedScope: false,
            (actor, id, key) => dismissRetainedMail.ExecuteAsync(new(id, actor, key), cancellationToken),
            OperatorLabels.Inbox.DismissedNotice);

    /// <summary>Restore for the ticked rows of the Dismissed scope: the row's Restore, once per message.</summary>
    public Task<IActionResult> OnPostBulkRestoreAsync(
        Guid[]? ids,
        string? operationKey,
        CancellationToken cancellationToken) =>
        BulkDismissalAsync(
            ids,
            operationKey,
            dismissedScope: true,
            (actor, id, key) => restoreRetainedMail.ExecuteAsync(new(id, actor, key), cancellationToken),
            OperatorLabels.Inbox.RestoredNotice);

    private async Task<IActionResult> BulkDismissalAsync(
        Guid[]? ids,
        string? operationKey,
        bool dismissedScope,
        Func<ActionActor, Guid, string, Task<RetainedMailDismissal?>> act,
        string notice)
    {
        if (!TryGetActor(out var actor))
        {
            return Forbid();
        }
        if (!TryParseListContext() || !OffersBulk(dismissedScope))
        {
            return NotFound();
        }

        // One key renders with the bulk form; each message's act is keyed by
        // it and the message, so a repeated post replays rather than repeats.
        var formKey = string.IsNullOrWhiteSpace(operationKey) ? NewOperationKey() : operationKey;
        return await ApplyToEachAsync(
            ids,
            async id => await act(actor, id, $"{formKey}:{id:N}") is not null,
            notice);
    }

    /// <summary>
    /// Where the ticked-row acts are offered, as the row's own Dismiss and
    /// Restore are: the incoming scopes, or the Dismissed scope; never Sent
    /// Items or Deleted Items.
    /// </summary>
    private bool OffersBulk(bool dismissedScope) =>
        Folder == MailFolderScope.Inbox && Dismissed == dismissedScope;

    /// <summary>
    /// Applies a single-message command to each ticked message in turn, each
    /// in its own transaction. A message the command refuses, cannot find or
    /// finds changed is named among the failures and the others still apply;
    /// an actor without casework is refused the whole post. An empty selection
    /// writes nothing.
    /// </summary>
    private async Task<IActionResult> ApplyToEachAsync(
        Guid[]? ids,
        Func<Guid, Task<bool>> apply,
        string? confirmation)
    {
        var succeeded = new List<string>();
        var failed = new List<string>();
        try
        {
            foreach (var id in (ids ?? []).Distinct())
            {
                bool applied;
                try
                {
                    applied = await apply(id);
                }
                catch (Exception exception)
                    when (exception is ArgumentException or MailClassificationConcurrencyException)
                {
                    applied = false;
                }
                (applied ? succeeded : failed).Add(id.ToString("D"));
            }
        }
        catch (StaffAuthorizationException)
        {
            return Forbid();
        }

        if (failed.Count > 0)
        {
            TempData[BulkNotChangedKey] = failed.ToArray();
        }
        if (confirmation is not null && succeeded.Count > 0 && failed.Count == 0)
        {
            TempData["Confirmation"] = confirmation;
        }
        return RedirectToList();
    }

    private RedirectToPageResult RedirectToList() => RedirectToPage(new
    {
        mailbox = MailboxFilter,
        folder = FolderRouteValue,
        search = SearchTerm,
        principal = PrincipalFilter,
        queue = QueueFilter,
        sort = OldestFirst ? "oldest" : null,
        pageNumber = PageNumber is > 1 ? PageNumber : null
    });

    private bool TryParseListContext()
    {
        if (!TryParseFolder(FolderFilter, out var folder, out var dismissed)
            || !TryParseSort(SortOrder, out var oldestFirst)
            || !TryParseQueue(QueueFilter, out var normalizedQueue, out var noCaseFound))
        {
            return false;
        }

        Folder = folder;
        Dismissed = dismissed;
        OldestFirst = oldestFirst;
        QueueFilter = normalizedQueue;
        NoCaseFoundFilter = noCaseFound;
        PrincipalFilter = string.IsNullOrWhiteSpace(PrincipalFilter) ? null : PrincipalFilter.Trim();
        return true;
    }

    private async Task<IReadOnlyList<MailScopeOption>> LoadScopeCountsAsync(
        ActionActor actor,
        Guid? mailbox,
        Task<RetainedMailSearchMatches?> matchesRead,
        CancellationToken cancellationToken)
    {
        var matches = await matchesRead;
        var scopes = ScopeDefinitions.Select(definition => new MailWorkspaceScope(
            mailbox,
            definition.Folder,
            SearchTerm,
            PrincipalFilter,
            NoCaseFound: definition.NoCaseFound,
            UnreadOnly: false,
            DismissedOnly: definition.Dismissed) { SearchMatches = matches }).ToArray();
        var counts = await listRetainedMail.CountManyAsync(actor, scopes, cancellationToken);
        var options = new List<MailScopeOption>(ScopeDefinitions.Count);
        for (var index = 0; index < ScopeDefinitions.Count; index++)
        {
            var definition = ScopeDefinitions[index];
            options.Add(new(
                definition,
                definition.Matches(Folder, QueueFilter, Dismissed),
                counts[index],
                mailbox,
                SearchTerm,
                PrincipalFilter));
        }

        return options;
    }

    /// <summary>
    /// What the operator sees where a message has no display name: the address,
    /// or a plain statement rather than an invented name.
    /// </summary>
    public static string SenderLine(RetainedMailSummary item) =>
        item.EffectiveSenderAddress
        ?? item.SenderDisplayName
        ?? item.SenderAddress
        ?? "Sender not recorded";

    /// <summary>
    /// The Graph envelope remains the provenance for an inline forward even
    /// where intake has proved an original sender from its forwarded header.
    /// </summary>
    public static string? ForwarderLine(RetainedMailSummary item)
    {
        if (string.IsNullOrWhiteSpace(item.EffectiveSenderAddress)
            || string.IsNullOrWhiteSpace(item.SenderAddress)
            || string.Equals(
                item.EffectiveSenderAddress,
                item.SenderAddress,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return item.SenderDisplayName is { Length: > 0 } displayName
            ? $"{displayName} <{item.SenderAddress}>"
            : item.SenderAddress;
    }

    public static string SubjectLine(RetainedMailSummary item) => SubjectLine(item.Subject);

    public static string SubjectLine(string? subject) =>
        string.IsNullOrWhiteSpace(subject) ? "No subject" : subject;

    public string? FolderRouteValue => ListFolderCode(Folder, Dismissed);

    /// <summary>The folder route value for a list context: absent for Inbox, <c>dismissed</c> for the Dismissed scope.</summary>
    public static string? ListFolderCode(MailFolderScope folder, bool dismissed) =>
        dismissed ? DismissedFolderCode : folder == MailFolderScope.Inbox ? null : MailListCodes.FolderCode(folder);

    public static string FolderLabel(MailFolderScope folder) => folder switch
    {
        MailFolderScope.Inbox => "Inbox",
        MailFolderScope.Sent => "Sent",
        MailFolderScope.Upload => "Uploaded",
        _ => throw new InvalidOperationException($"Unknown mail folder scope '{(int)folder}'.")
    };

    /// <summary>
    /// The scope the refresh button has to carry back, so refreshing reloads what
    /// the operator is looking at.
    /// </summary>
    public IReadOnlyDictionary<string, string?> RefreshFields => new Dictionary<string, string?>
    {
        ["mailbox"] = MailboxFilter,
        ["folder"] = FolderRouteValue,
        ["search"] = SearchTerm,
        ["principal"] = PrincipalFilter,
        ["queue"] = QueueFilter,
        ["sort"] = OldestFirst ? "oldest" : null,
        ["selected"] = SelectedMessageId?.ToString("D"),
        ["pageNumber"] = Results.Page > 1
            ? Results.Page.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null
    };

    /// <summary>
    /// One scope-rail row: the drawn label and icon well, the pressed state, and
    /// the count that clicking the scope would page through. The submitted form
    /// carries the mailbox and search term so a scope click stays inside the
    /// operator's current view.
    /// </summary>
    public sealed record MailScopeOption(
        MailScopeDefinition Definition,
        bool Pressed,
        int Count,
        Guid? MailboxId,
        string? SearchTerm,
        string? PrincipalCode)
    {
        /// <summary>The hidden inputs the scope's GET form submits.</summary>
        public IReadOnlyDictionary<string, string> HiddenFields
        {
            get
            {
                var fields = new Dictionary<string, string>();
                if (ListFolderCode(Definition.Folder, Definition.Dismissed) is { } folder)
                {
                    fields["folder"] = folder;
                }
                if (MailboxId is { } mailboxId)
                {
                    fields["mailbox"] = mailboxId.ToString("D");
                }
                if (SearchTerm is { } searchTerm)
                {
                    fields["search"] = searchTerm;
                }
                if (PrincipalCode is { } principal)
                {
                    fields["principal"] = principal;
                }
                if (Definition.NoCaseFound)
                {
                    fields["queue"] = NoCaseFoundQueueKey;
                }
                return fields;
            }
        }
    }

    public sealed record MailScopeDefinition(
        string Label,
        string IconId,
        MailFolderScope Folder,
        bool NoCaseFound = false,
        bool Dismissed = false)
    {
        public bool Matches(
            MailFolderScope folder,
            string? queueFilter,
            bool dismissed) =>
            folder == Folder
            && dismissed == Dismissed
            && string.Equals(
                queueFilter,
                NoCaseFound ? NoCaseFoundQueueKey : null,
                StringComparison.Ordinal);
    }

    /// <summary>
    /// The Inbox scopes (operator, 27 October 2026): All, No Case Found and
    /// Dismissed, drawn as the shared tabs. Sent Items and Deleted Items are
    /// not Inbox scopes. The No Case Found scope keeps the <c>queue</c> key.
    /// </summary>
    public static readonly IReadOnlyList<MailScopeDefinition> ScopeDefinitions =
    [
        new(OperatorLabels.Inbox.All, "inbox", MailFolderScope.Inbox),
        new(OperatorLabels.Inbox.NoCaseFound, "search", MailFolderScope.Inbox, NoCaseFound: true),
        new(OperatorLabels.Inbox.DismissedScope, "x", MailFolderScope.Inbox, Dismissed: true)
    ];

    /// <summary>The <c>queue</c> value of the No Case Found scope.</summary>
    public const string NoCaseFoundQueueKey = "no_case_found";

    public sealed record MailViewOption(string Value, string Label);

    /// <summary>
    /// A <c>queue</c> value: absent, or <c>no_case_found</c>. A category is not
    /// an Inbox filter.
    /// </summary>
    internal static bool TryParseQueue(
        string? value,
        out string? normalized,
        out bool noCaseFound)
    {
        normalized = null;
        noCaseFound = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var candidate = value.Trim();
        if (!string.Equals(candidate, NoCaseFoundQueueKey, StringComparison.Ordinal))
        {
            return false;
        }

        normalized = NoCaseFoundQueueKey;
        noCaseFound = true;
        return true;
    }

    public static string MatchLabel(RetainedMailSearchMatch match) => match.Kind switch
    {
        MailSearchMatchKind.MessageBody => "Message body",
        MailSearchMatchKind.AttachmentFileName =>
            $"Attachment name: {AttachmentLabel(match)}",
        MailSearchMatchKind.AttachmentContent =>
            $"Attachment content: {AttachmentLabel(match)}",
        _ => "Message"
    };

    private static string AttachmentLabel(RetainedMailSearchMatch match) =>
        match.AttachmentOrdinal is { } ordinal
            ? $"{match.AttachmentFileName} (attachment {ordinal + 1})"
            : match.AttachmentFileName ?? "Attachment";

    internal static bool TryParseFolder(string? value, out MailFolderScope folder) =>
        TryParseFolder(value, out folder, out _);

    /// <summary>
    /// The list folder address: Inbox (absent or <c>inbox</c>), or
    /// <c>dismissed</c>. Sent and Deleted Items are not Inbox addresses.
    /// </summary>
    internal static bool TryParseFolder(string? value, out MailFolderScope folder, out bool dismissed)
    {
        folder = MailFolderScope.Inbox;
        dismissed = false;
        switch (value)
        {
            case null or "":
            case "inbox":
                return true;
            case DismissedFolderCode:
                dismissed = true;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// The sort toggle is a link with two states, so only the two drawn values
    /// are addresses: absent (newest) and <c>oldest</c>.
    /// </summary>
    internal static bool TryParseSort(string? value, out bool oldestFirst)
    {
        oldestFirst = false;
        switch (value)
        {
            case null or "":
                return true;
            case "oldest":
                oldestFirst = true;
                return true;
            default:
                return false;
        }
    }
}
