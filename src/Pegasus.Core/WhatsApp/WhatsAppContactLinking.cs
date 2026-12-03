using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.WhatsApp;

/// <summary>The state of a chat's link to a contact.</summary>
public static class WhatsAppLinkStates
{
    public const string Suggested = "Suggested";
    public const string Confirmed = "Confirmed";
    public const string Dismissed = "Dismissed";
}

/// <summary>
/// What a link suggestion rests on, strongest first: a phone number that is
/// the contact's own, group members the contact's confirmed chat also has, a
/// chat named as the contact. A link staff made themselves is <c>staff</c>. A
/// link loaded from the audit of the old system is <c>audit</c> and its summary
/// says what the audit found: <c>contact_details</c> or <c>mail</c> rank with a
/// phone number, <c>messages</c> next, <c>name_only</c> with a name.
/// </summary>
public static class WhatsAppLinkEvidence
{
    public const string Phone = "phone";
    public const string SharedMembers = "shared_members";
    public const string Name = "name";
    public const string Staff = "staff";
    public const string Audit = "audit";

    /// <summary>The order suggestions are offered in: lower is stronger.</summary>
    public static int Rank(string kind, string? summary = null) => kind switch
    {
        Phone => 0,
        SharedMembers => 1,
        Name => 2,
        Audit => summary switch
        {
            "audit=contact_details" or "audit=mail" => 0,
            "audit=messages" => 1,
            "audit=name_only" => 2,
            _ => 3
        },
        _ => 3
    };
}

/// <summary>What the matcher reads of one chat: the phone numbers its other side has.</summary>
public sealed record WhatsAppChatFacts(
    Guid ChatId,
    string DisplayName,
    bool IsGroup,
    string? CounterpartyPhone,
    IReadOnlyList<string> MemberPhones);

/// <summary>What the matcher reads of one active contact.</summary>
public sealed record WhatsAppContactFacts(
    Guid OrganizationId,
    string Name,
    string? Telephone,
    ContactRole Role);

/// <summary>
/// Everything a suggestion pass reads: the chats and the active contacts,
/// every chat-and-contact pair that already has a link in any state, the
/// contact types each chat is already confirmed to, and the member phones
/// of each contact's confirmed chats.
/// </summary>
public sealed record WhatsAppLinkingInput(
    IReadOnlyList<WhatsAppChatFacts> Chats,
    IReadOnlyList<WhatsAppContactFacts> Contacts,
    IReadOnlySet<(Guid ChatId, Guid OrganizationId)> ExistingLinks,
    IReadOnlyDictionary<Guid, IReadOnlySet<ContactRole>> ConfirmedRolesByChat,
    IReadOnlyDictionary<Guid, IReadOnlySet<string>> ConfirmedMemberPhonesByOrganization);

/// <summary>One chat that a contact may own, and what says so.</summary>
public sealed record WhatsAppSuggestion(
    Guid ChatId,
    Guid OrganizationId,
    string EvidenceKind,
    string EvidenceSummary);

/// <summary>
/// Which contact a chat may belong to. A suggestion is only that: staff
/// confirm or dismiss it, it never makes or changes a contact, and no file
/// is received from the chat until a link is confirmed.
/// </summary>
public static class WhatsAppContactMatcher
{
    /// <summary>The shared members that make a chat look like a contact's other chat.</summary>
    public const int SharedMembersNeeded = 2;

    /// <summary>The shortest name key that may match a chat to a contact.</summary>
    public const int MinimumNameKeyLength = 3;

    /// <summary>
    /// The suggestions for every chat, strongest evidence first within a
    /// chat. A pair that already has a link in any state is not suggested
    /// again, so a dismissal stays; nor is a contact of a type the chat is
    /// already confirmed to. Collision Engineers' own numbers are no
    /// evidence.
    /// </summary>
    public static IReadOnlyList<WhatsAppSuggestion> Suggest(WhatsAppLinkingInput input, WhatsAppOwnNumbers ownNumbers)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(ownNumbers);

        var contactsByPhone = input.Contacts
            .Select(contact => (Contact: contact, Phone: WhatsAppIngestPolicy.NormalizePhone(contact.Telephone)))
            .Where(item => item.Phone.Length > 0)
            .ToLookup(item => item.Phone, item => item.Contact, StringComparer.Ordinal);
        var contactsByNameKey = input.Contacts
            .Select(contact => (Contact: contact, Key: NameKey(contact.Name)))
            .Where(item => item.Key.Length >= MinimumNameKeyLength)
            .ToLookup(item => item.Key, item => item.Contact, StringComparer.Ordinal);

        // Stored numbers may carry a "+", a "00" or a leading "0"; both sides are compared as normalized.
        var confirmedMembers = input.ConfirmedMemberPhonesByOrganization.ToDictionary(
            item => item.Key,
            item => item.Value
                .Select(WhatsAppIngestPolicy.NormalizePhone)
                .Where(phone => phone.Length > 0)
                .ToHashSet(StringComparer.Ordinal));

        var suggestions = new List<WhatsAppSuggestion>();
        foreach (var chat in input.Chats)
        {
            var phones = ChatPhones(chat, ownNumbers);
            var found = new Dictionary<Guid, WhatsAppSuggestion>();
            void Offer(WhatsAppContactFacts contact, string kind, string summary)
            {
                if (found.TryGetValue(contact.OrganizationId, out var current)
                    && WhatsAppLinkEvidence.Rank(current.EvidenceKind) <= WhatsAppLinkEvidence.Rank(kind))
                {
                    return;
                }

                found[contact.OrganizationId] = new(chat.ChatId, contact.OrganizationId, kind, summary);
            }

            foreach (var phone in phones)
            {
                foreach (var contact in contactsByPhone[phone])
                {
                    Offer(contact, WhatsAppLinkEvidence.Phone, $"phone={phone}");
                }
            }

            foreach (var (organizationId, memberPhones) in confirmedMembers)
            {
                var shared = phones.Count(memberPhones.Contains);
                var contact = input.Contacts.FirstOrDefault(item => item.OrganizationId == organizationId);
                if (shared >= SharedMembersNeeded && contact is not null)
                {
                    Offer(
                        contact,
                        WhatsAppLinkEvidence.SharedMembers,
                        "shared_members=" + shared.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            foreach (var chatKey in ChatNameKeys(chat.DisplayName))
            {
                var named = contactsByNameKey[chatKey].ToList();
                if (named.Count == 1)
                {
                    Offer(named[0], WhatsAppLinkEvidence.Name, $"name={chatKey}");
                    break;
                }
            }

            var confirmedRoles = input.ConfirmedRolesByChat.TryGetValue(chat.ChatId, out var roles) ? roles : null;
            suggestions.AddRange(found.Values
                .Where(item => !input.ExistingLinks.Contains((item.ChatId, item.OrganizationId)))
                .Where(item => confirmedRoles is null
                    || !confirmedRoles.Contains(input.Contacts.First(contact => contact.OrganizationId == item.OrganizationId).Role))
                .OrderBy(item => WhatsAppLinkEvidence.Rank(item.EvidenceKind))
                .ThenBy(item => item.OrganizationId));
        }

        return suggestions;
    }

    /// <summary>
    /// The keys a chat's name is compared by: for <c>Person (Contact name)</c>,
    /// which is how people are saved in WhatsApp, the part in brackets first,
    /// then the whole name. Only keys long enough to compare are returned.
    /// </summary>
    public static IReadOnlyList<string> ChatNameKeys(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return [];
        }

        var keys = new List<string>();
        var open = displayName.LastIndexOf('(');
        var close = displayName.LastIndexOf(')');
        if (open >= 0 && close > open)
        {
            keys.Add(NameKey(displayName[(open + 1)..close]));
        }

        keys.Add(NameKey(displayName));
        return [.. keys.Where(key => key.Length >= MinimumNameKeyLength).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// A name as chats and contacts are compared by it: the contact name key
    /// (<see cref="NamedInText.NameKey"/>) without the words "Collision
    /// Engineers", so "Smith Engineers" keeps its own. Empty when nothing is left.
    /// </summary>
    public static string NameKey(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? string.Empty
            : NamedInText.NameKey(name).Replace("COLLISIONENGINEERS", string.Empty, StringComparison.Ordinal);

    private static List<string> ChatPhones(WhatsAppChatFacts chat, WhatsAppOwnNumbers ownNumbers) =>
        [.. chat.MemberPhones
            .Append(chat.CounterpartyPhone ?? string.Empty)
            .Select(WhatsAppIngestPolicy.NormalizePhone)
            .Where(phone => phone.Length > 0 && !ownNumbers.IsCollisionEngineers(false, phone))
            .Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// The hourly pass that offers each chat's likely contacts as
/// <c>Suggested</c> links. It runs in the sweep, not at ingest, because a
/// contact added or given a number later may match chats already read.
/// </summary>
public sealed class SuggestWhatsAppContactLinks(
    IWhatsAppContactLinks store,
    WhatsAppOwnNumbers ownNumbers,
    TimeProvider timeProvider)
{
    /// <summary>The most suggestions one pass records; the rest wait for the next.</summary>
    public const int MaximumPerPass = 500;

    public async Task<int> ExecuteAsync(CancellationToken cancellationToken)
    {
        var input = await store.ReadLinkingInputAsync(cancellationToken);
        var suggestions = WhatsAppContactMatcher.Suggest(input, ownNumbers);
        return suggestions.Count == 0
            ? 0
            : await store.AddSuggestionsAsync(
                [.. suggestions.Take(MaximumPerPass)],
                timeProvider.GetUtcNow(),
                cancellationToken);
    }
}

/// <summary>What staff do to a chat's link to a contact.</summary>
public enum WhatsAppLinkAction
{
    /// <summary>Make the link confirmed, making it first if staff pick a contact nobody suggested.</summary>
    Confirm,

    /// <summary>Turn a suggestion down, so it is not suggested again.</summary>
    Dismiss,

    /// <summary>End a confirmed link; it is then dismissed, so it is not suggested again.</summary>
    Unlink,

    /// <summary>Change the note on the link, for example that the chat is a person at the firm.</summary>
    SetNote
}

public enum WhatsAppLinkError
{
    ChatNotFound,
    ContactNotFound,
    LinkNotFound,
    StaleVersion,
    InvalidTransition,
    RoleAlreadyLinked,
    OperationConflict
}

public sealed class WhatsAppLinkException(WhatsAppLinkError error)
    : Exception("The chat's link to the contact could not be changed.")
{
    public WhatsAppLinkError Error { get; } = error;
}

/// <summary>
/// One decision on a chat's link. <paramref name="ExpectedVersion"/> is the
/// link's version the caller read; a link that does not exist yet has none.
/// <paramref name="Note"/> is the relationship note: null leaves it, empty
/// clears it.
/// </summary>
public sealed record WhatsAppLinkDecision(
    ActionActor Actor,
    Guid ChatId,
    Guid OrganizationId,
    WhatsAppLinkAction Action,
    long? ExpectedVersion,
    string? Note,
    string OperationKey);

public sealed record WhatsAppLinkDecisionResult(Guid LinkId, string State, long Version, bool Replayed);

/// <summary>What each action may do to a link in each state.</summary>
public static class WhatsAppLinkRules
{
    public const int MaximumNoteLength = 300;

    /// <summary>
    /// The state after <paramref name="action"/> on a link now in
    /// <paramref name="current"/> (null when there is no link), or null when
    /// the action is not allowed there. A note changes in any state.
    /// </summary>
    public static string? Next(string? current, WhatsAppLinkAction action) => (current, action) switch
    {
        (null, WhatsAppLinkAction.Confirm) => WhatsAppLinkStates.Confirmed,
        (WhatsAppLinkStates.Suggested or WhatsAppLinkStates.Dismissed, WhatsAppLinkAction.Confirm) =>
            WhatsAppLinkStates.Confirmed,
        (WhatsAppLinkStates.Suggested, WhatsAppLinkAction.Dismiss) => WhatsAppLinkStates.Dismissed,
        (WhatsAppLinkStates.Confirmed, WhatsAppLinkAction.Unlink) => WhatsAppLinkStates.Dismissed,
        (not null, WhatsAppLinkAction.SetNote) => current,
        _ => null
    };

    /// <summary>A note trimmed and cut to its column; null when it is blank.</summary>
    public static string? NormalizeNote(string? note) => WhatsAppIngestPolicy.Clip(note?.Trim(), MaximumNoteLength);
}

/// <summary>
/// Administrators confirm, dismiss and unlink a chat's contact, and note the
/// link. Each is one change with its history, safe to send twice with the
/// same operation key.
/// </summary>
public sealed class DecideWhatsAppChatContactLink(IWhatsAppContactLinks store, TimeProvider timeProvider)
{
    public const int MaximumOperationKeyLength = 100;

    public async Task<WhatsAppLinkDecisionResult> ExecuteAsync(
        WhatsAppLinkDecision decision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(decision);
        StaffAuthorization.Require(decision.Actor, StaffAccessRight.ManageOrganizationsAndPrincipals);
        if (string.IsNullOrWhiteSpace(decision.OperationKey)
            || decision.OperationKey.Length > MaximumOperationKeyLength
            || decision.ChatId == Guid.Empty
            || decision.OrganizationId == Guid.Empty)
        {
            throw new ArgumentException("A link decision needs a chat, a contact and an operation key of at most 100 characters.");
        }

        if (decision.Action == WhatsAppLinkAction.SetNote && decision.Note is null)
        {
            throw new ArgumentException("Changing a note needs the note; send it blank to clear it.");
        }

        // A note sent blank clears the note; one not sent leaves it.
        var note = decision.Note is null ? null : WhatsAppLinkRules.NormalizeNote(decision.Note) ?? string.Empty;
        return await store.DecideAsync(
            decision with { OperationKey = decision.OperationKey.Trim(), Note = note },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }

    /// <summary>The current version of every link row (including dismissed) for one chat, so relinking sends the right version.</summary>
    public Task<IReadOnlyDictionary<Guid, long>> ReadLinkVersionsAsync(
        ActionActor actor,
        Guid chatId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.ManageOrganizationsAndPrincipals);
        if (chatId == Guid.Empty)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, long>>(new Dictionary<Guid, long>());
        }

        return store.ReadLinkVersionsAsync(chatId, cancellationToken);
    }
}

/// <summary>
/// Chat-to-contact links as the suggestion pass and staff's decisions use
/// them. Links are never deleted: a link staff end is dismissed.
/// </summary>
public interface IWhatsAppContactLinks
{
    Task<WhatsAppLinkingInput> ReadLinkingInputAsync(CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, long>> ReadLinkVersionsAsync(Guid chatId, CancellationToken cancellationToken);

    /// <summary>
    /// Records the suggestions as <c>Suggested</c> links with their history,
    /// skipping any pair a link now exists for. Returns how many it added.
    /// </summary>
    Task<int> AddSuggestionsAsync(
        IReadOnlyList<WhatsAppSuggestion> suggestions,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Applies the decision under <see cref="WhatsAppLinkRules"/>, with its
    /// history, or throws <see cref="WhatsAppLinkException"/>. A contact may
    /// be confirmed to a chat only while no other contact of its type is.
    /// </summary>
    Task<WhatsAppLinkDecisionResult> DecideAsync(
        WhatsAppLinkDecision decision,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}
