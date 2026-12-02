using Pegasus.Core.Identity;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// One page of messages, newest first, read after the last message of the
/// page before it (its time and id). A page with no position is the newest.
/// </summary>
public sealed record WhatsAppPage(DateTimeOffset? BeforeUtc, Guid? BeforeId, int Take)
{
    public const int DefaultTake = 50;
    public const int MaximumTake = 100;

    public static WhatsAppPage Newest { get; } = new(null, null, DefaultTake);

    /// <summary>The page as the store reads it: a size from 1 to 100, and a position only when it has both parts.</summary>
    public WhatsAppPage Normalized() => new(
        BeforeUtc is not null && BeforeId is not null ? BeforeUtc : null,
        BeforeUtc is not null && BeforeId is not null ? BeforeId : null,
        Take <= 0 ? DefaultTake : Math.Min(Take, MaximumTake));
}

/// <summary>A message's standing link to a Case, as a chip on it.</summary>
public sealed record WhatsAppCaseChip(
    Guid LinkId,
    Guid CaseId,
    string CaseReference,
    string LinkReason,
    DateTimeOffset LinkedAtUtc,
    bool LinkedBySystem,
    Guid? PromotedCaseDocumentId,
    Guid? CaseManualChaseId,
    Guid? CaseQueryId);

/// <summary>A link of the message to a Case that staff ended.</summary>
public sealed record WhatsAppEndedLink(
    Guid CaseId,
    string CaseReference,
    DateTimeOffset UnlinkedAtUtc,
    string? UnlinkReason);

/// <summary>
/// One retained message as a page shows it. <see cref="FileKept"/> says the
/// file is held by Pegasus and can be opened; a file the office PC has not
/// cached, or Pegasus has not been sent, is a file with nothing to open.
/// <see cref="LinkAsksForFile"/> says the message's standing link to a Case asks
/// the office PC for the file. <see cref="ChatCollectsFiles"/>
/// is the chat's own file setting, null when it follows the standing one.
/// <see cref="HasThumbnail"/> says a small picture of it can
/// be opened (<see cref="ReadWhatsAppMedia.ThumbnailAsync"/>) whether or not
/// Pegasus holds the file. A revoked message has neither a picture nor a place.
/// </summary>
public sealed record WhatsAppMessageRow(
    Guid MessageId,
    string ProviderMessageId,
    Guid ChatId,
    string ChatName,
    bool ChatIsGroup,
    bool FromMe,
    bool IsCollisionEngineersSender,
    string? SenderName,
    string? SenderPhone,
    DateTimeOffset TimestampUtc,
    string MessageType,
    string? Body,
    string? Caption,
    string? FileName,
    string? MimeType,
    long? FileSize,
    bool HasFile,
    bool FileKept,
    bool CachedOnOfficePc,
    bool LinkAsksForFile,
    bool Revoked,
    DateTimeOffset? EditedAtUtc,
    int? AckStatus,
    string? QuotedBody,
    string? QuotedStanzaId,
    IReadOnlyList<string> Registrations,
    IReadOnlyList<string> QuotedRegistrations,
    IReadOnlyList<WhatsAppReactionView> Reactions,
    IReadOnlyList<WhatsAppCaseChip> Cases,
    IReadOnlyList<WhatsAppEndedLink> EndedLinks,
    bool ChatHasConfirmedContact,
    bool? ChatCollectsFiles)
{
    public bool HasThumbnail { get; init; }

    /// <summary>The words a shared location carries.</summary>
    public string? LocationText { get; init; }

    public double? Latitude { get; init; }

    public double? Longitude { get; init; }

    public string? PollName { get; init; }

    public string? EventName { get; init; }
}

/// <summary>One reaction on a message.</summary>
public sealed record WhatsAppReactionView(string? SenderJid, string? Emoji, DateTimeOffset? TimestampUtc);

/// <summary>Who has been sent, has read or has played an outbound message, per receiver.</summary>
public sealed record WhatsAppReceiptRow(
    string ReceiverJid,
    string? ReceiverName,
    DateTimeOffset? DeliveredAtUtc,
    DateTimeOffset? ReadAtUtc,
    DateTimeOffset? PlayedAtUtc);

public sealed record WhatsAppThreadMessage(WhatsAppMessageRow Message, IReadOnlyList<WhatsAppReceiptRow> Receipts);

/// <summary>A chat's link to a contact that is suggested or confirmed (a dismissed one is not shown).</summary>
public sealed record WhatsAppContactChip(
    Guid LinkId,
    Guid OrganizationId,
    string ContactName,
    string ContactRole,
    string State,
    string EvidenceKind,
    string? EvidenceSummary,
    string? Note,
    long Version);

/// <summary>Which chats a list holds.</summary>
public enum WhatsAppChatScope
{
    All,
    Groups,
    Direct,

    /// <summary>Chats with at least one suggested contact link.</summary>
    SuggestedLinks,

    /// <summary>Chats with at least one message that is not revoked, is undecided and has no Case link in any state.</summary>
    NeedsCase,

    /// <summary>Chats the office PC reports unread messages in, or marked unread.</summary>
    Unread
}

/// <summary>Which contact a chat has, among its suggested and confirmed links.</summary>
public enum WhatsAppContactFilter
{
    Any,

    /// <summary>A confirmed Principal contact.</summary>
    Principal,

    /// <summary>A confirmed Claim Source contact.</summary>
    ClaimSource,

    /// <summary>A confirmed Repairer contact.</summary>
    Repairer,

    /// <summary>A suggested contact and none confirmed.</summary>
    Suggested,

    /// <summary>No suggested and no confirmed contact.</summary>
    NoContact
}

/// <summary>The audit categories a chat may carry, as the audit seeded them.</summary>
public static class WhatsAppAuditCategories
{
    public const string Business = "Business";
    public const string CeInternal = "CE internal";
    public const string Private = "Private";

    /// <summary>Asks for every chat whatever its category, those hidden by default included.</summary>
    public const string All = "All";

    /// <summary>Whether a chat of the category is left out of the chat list unless the list asks for a category.</summary>
    public static bool HiddenByDefault(string? category) =>
        string.Equals(category, CeInternal, StringComparison.Ordinal)
        || string.Equals(category, Private, StringComparison.Ordinal);
}

/// <summary>
/// A page of the chat list: newest activity first, by position. With no
/// <see cref="AuditSeedCategory"/>, chats whose audit category is Private or
/// CE internal are left out and chats with no category are kept; with one,
/// the list holds the chats of that category, and with
/// <see cref="WhatsAppAuditCategories.All"/> every chat.
/// </summary>
public sealed record WhatsAppChatQuery(
    WhatsAppChatScope Scope,
    string? Search,
    int Skip,
    int Take,
    WhatsAppContactFilter Contact = WhatsAppContactFilter.Any,
    string? AuditSeedCategory = null)
{
    public const int MaximumSearchLength = 100;

    public WhatsAppChatQuery Normalized() => new(
        Scope,
        string.IsNullOrWhiteSpace(Search)
            ? null
            : Search.Trim()[..Math.Min(Search.Trim().Length, MaximumSearchLength)],
        Math.Max(Skip, 0),
        Take <= 0 ? WhatsAppPage.DefaultTake : Math.Min(Take, WhatsAppPage.MaximumTake),
        Contact,
        string.IsNullOrWhiteSpace(AuditSeedCategory) ? null : AuditSeedCategory.Trim());
}

public sealed record WhatsAppChatRow(
    Guid ChatId,
    string Name,
    bool IsGroup,
    int? MemberCount,
    DateTimeOffset? LastActivityUtc,
    int UnreadCount,
    int MessageCount,
    int NeedsCaseCount,
    string? LastMessageText,
    bool? LastMessageFromMe,
    DateTimeOffset? LastMessageAtUtc,
    IReadOnlyList<WhatsAppContactChip> Contacts);

/// <summary>A page of the chat list and how many chats match in all.</summary>
public sealed record WhatsAppChatPage(IReadOnlyList<WhatsAppChatRow> Chats, int Total);

/// <summary>
/// A chat as a contact's own page shows it. <see cref="State"/>, the evidence
/// and <see cref="LinkVersion"/> are the link's between the two; all are null
/// where there is none.
/// </summary>
public sealed record WhatsAppContactChat(
    Guid ChatId,
    string Name,
    bool IsGroup,
    int? MemberCount,
    DateTimeOffset? LastActivityUtc,
    string? State,
    string? EvidenceKind,
    string? EvidenceSummary,
    long? LinkVersion)
{
    /// <summary>The most chats one search by name answers.</summary>
    public const int MaximumFound = 15;
}

public sealed record WhatsAppMemberRow(string Jid, string? Name, string? Phone, bool IsAdmin);

public sealed record WhatsAppChatHeader(
    WhatsAppChatRow Chat,
    long Version,
    string? GroupDescription,
    string? AuditSeedCategory,
    bool? AutoIngestImagesOverride,
    IReadOnlyList<WhatsAppMemberRow> Members);

/// <summary>What a contact's feed is narrowed to; every part is optional.</summary>
public sealed record WhatsAppContactFeedFilter(
    DateTimeOffset? SinceUtc,
    string? Text,
    Guid? NotOnCaseId,
    string? Registration = null)
{
    public static WhatsAppContactFeedFilter None { get; } = new(null, null, null);

    /// <summary>
    /// The text and the registration cut to the search length; a blank one is
    /// none. A registration is kept as typed: the store reads it without its
    /// spaces and hyphens, and without regard to case.
    /// </summary>
    public WhatsAppContactFeedFilter Normalized() => this with
    {
        Text = string.IsNullOrWhiteSpace(Text)
            ? null
            : Text.Trim()[..Math.Min(Text.Trim().Length, WhatsAppChatQuery.MaximumSearchLength)],
        Registration = string.IsNullOrWhiteSpace(Registration)
            ? null
            : Registration.Trim()[..Math.Min(Registration.Trim().Length, WhatsAppChatQuery.MaximumSearchLength)]
    };
}

/// <summary>
/// A contact a Case names: its Principal's organisation, its Claim Source or
/// its Repairer. <see cref="Role"/> is the directory's own code: principal,
/// claim_source or repairer.
/// </summary>
public sealed record WhatsAppCaseContact(Guid OrganizationId, string Name, string Role);

/// <summary>A chat and its newest page of messages.</summary>
public sealed record WhatsAppThread(WhatsAppChatHeader Header, IReadOnlyList<WhatsAppThreadMessage> Messages);

/// <summary>
/// A message and the messages sent just before and after it in its chat,
/// oldest first.
/// </summary>
public sealed record WhatsAppMessageWindow(
    Guid ChatId,
    string ChatName,
    Guid TargetMessageId,
    IReadOnlyList<WhatsAppThreadMessage> Messages)
{
    /// <summary>The most messages asked for on either side of the one.</summary>
    public const int MaximumSide = 20;

    public const int DefaultSide = 5;

    public static int NormalizedSide(int? side) =>
        side is null ? DefaultSide : Math.Clamp(side.Value, 0, MaximumSide);
}

/// <summary>Where a message's kept file is, for opening it.</summary>
public sealed record WhatsAppMediaReference(string StorageKey, string? MimeType, string? FileName);

/// <summary>A message's file, as it is opened.</summary>
public sealed record WhatsAppMediaFile(ReadOnlyMemory<byte> Content, string ContentType, string? FileName);

/// <summary>What the Case page and the WhatsApp page read. Reads change nothing.</summary>
public interface IWhatsAppReads
{
    /// <summary>How many messages stand linked to the Case.</summary>
    Task<int> CountForCaseAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>The contacts the Case names that have a confirmed chat, Principal first, then Claim Source, then Repairer; none for an unknown Case.</summary>
    Task<IReadOnlyList<WhatsAppCaseContact>> ListCaseContactsAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>The messages that stand linked to the Case.</summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> ListForCaseAsync(
        Guid caseId,
        WhatsAppPage page,
        CancellationToken cancellationToken);

    /// <summary>Every message of the chats confirmed to the contact, linked to a Case or not, narrowed by the filter.</summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
        Guid organizationId,
        WhatsAppContactFeedFilter filter,
        WhatsAppPage page,
        CancellationToken cancellationToken);

    /// <summary>The kept file of a message that is not revoked, or null when it has none.</summary>
    Task<WhatsAppMediaReference?> FindMediaAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>The small JPEG a message that is not revoked carries, or null when it has none.</summary>
    Task<byte[]?> FindThumbnailAsync(Guid messageId, CancellationToken cancellationToken);

    Task<WhatsAppChatPage> ListChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// The chats confirmed to the contact, newest activity first, then those
    /// suggested for it, the best evidence first.
    /// </summary>
    Task<IReadOnlyList<WhatsAppContactChat>> ListContactChatsAsync(
        Guid organizationId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Chats whose name holds the text and that are not confirmed to the
    /// contact, newest activity first, each with its link to the contact when
    /// it has one. A chat the audit called private or CE internal is left out.
    /// </summary>
    Task<IReadOnlyList<WhatsAppContactChat>> FindChatsForContactAsync(
        Guid organizationId,
        string text,
        CancellationToken cancellationToken);

    /// <summary>How many chats are confirmed to each of the contacts; a contact with none is absent.</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountConfirmedChatsAsync(
        IReadOnlyList<Guid> organizationIds,
        CancellationToken cancellationToken);

    /// <summary>The chat's header, or null when there is no such chat.</summary>
    Task<WhatsAppChatHeader?> ReadChatAsync(Guid chatId, CancellationToken cancellationToken);

    /// <summary>
    /// The message and up to <paramref name="before"/> messages before it and
    /// <paramref name="after"/> after it in its chat, or null when there is no
    /// such message.
    /// </summary>
    Task<WhatsAppMessageWindow?> ReadWindowAsync(
        Guid messageId,
        int before,
        int after,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<WhatsAppThreadMessage>> ListThreadAsync(
        Guid chatId,
        WhatsAppPage page,
        CancellationToken cancellationToken);

    /// <summary>Messages, newest first, whose text, caption or file name holds the text.</summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> SearchMessagesAsync(
        string text,
        WhatsAppPage page,
        CancellationToken cancellationToken);
}

/// <summary>The chats and threads of the WhatsApp page, and a contact's own chats.</summary>
public sealed class ReadWhatsAppChats(IWhatsAppReads reads)
{
    public Task<WhatsAppChatPage> ListAsync(
        ActionActor actor, WhatsAppChatQuery? query, CancellationToken cancellationToken)
    {
        Authorize(actor);
        return reads.ListChatsAsync(
            (query ?? new WhatsAppChatQuery(WhatsAppChatScope.All, null, 0, WhatsAppPage.DefaultTake)).Normalized(),
            cancellationToken);
    }

    /// <summary>The chat and its newest page of messages, or null when there is no such chat.</summary>
    public async Task<WhatsAppThread?> ThreadAsync(
        ActionActor actor, Guid chatId, WhatsAppPage? page, CancellationToken cancellationToken)
    {
        Authorize(actor);
        if (chatId == Guid.Empty)
        {
            throw new ArgumentException("A chat is needed.");
        }

        var header = await reads.ReadChatAsync(chatId, cancellationToken);
        return header is null
            ? null
            : new WhatsAppThread(
                header,
                await reads.ListThreadAsync(chatId, (page ?? WhatsAppPage.Newest).Normalized(), cancellationToken));
    }

    /// <summary>The chats confirmed to the contact, then those suggested for it.</summary>
    public Task<IReadOnlyList<WhatsAppContactChat>> ForContactAsync(
        ActionActor actor, Guid organizationId, CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireContact(organizationId);
        return reads.ListContactChatsAsync(organizationId, cancellationToken);
    }

    /// <summary>The chats, by name, that may be linked to the contact; a blank name finds none.</summary>
    public Task<IReadOnlyList<WhatsAppContactChat>> FindForContactAsync(
        ActionActor actor, Guid organizationId, string? text, CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireContact(organizationId);
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length == 0
            ? Task.FromResult<IReadOnlyList<WhatsAppContactChat>>([])
            : reads.FindChatsForContactAsync(
                organizationId,
                trimmed[..Math.Min(trimmed.Length, WhatsAppChatQuery.MaximumSearchLength)],
                cancellationToken);
    }

    /// <summary>How many chats are confirmed to each of the contacts; a contact with none is absent.</summary>
    public Task<IReadOnlyDictionary<Guid, int>> CountConfirmedAsync(
        ActionActor actor, IReadOnlyList<Guid> organizationIds, CancellationToken cancellationToken)
    {
        Authorize(actor);
        ArgumentNullException.ThrowIfNull(organizationIds);
        return organizationIds.Count == 0
            ? Task.FromResult<IReadOnlyDictionary<Guid, int>>(new Dictionary<Guid, int>())
            : reads.CountConfirmedChatsAsync(organizationIds, cancellationToken);
    }

    /// <summary>The message and the messages around it in its chat, or null when there is no such message.</summary>
    public Task<WhatsAppMessageWindow?> WindowAsync(
        ActionActor actor, Guid messageId, int? before, int? after, CancellationToken cancellationToken)
    {
        Authorize(actor);
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("A message is needed.");
        }

        return reads.ReadWindowAsync(
            messageId,
            WhatsAppMessageWindow.NormalizedSide(before),
            WhatsAppMessageWindow.NormalizedSide(after),
            cancellationToken);
    }

    /// <summary>Messages that hold the text; a blank text finds none.</summary>
    public Task<IReadOnlyList<WhatsAppMessageRow>> SearchAsync(
        ActionActor actor, string? text, WhatsAppPage? page, CancellationToken cancellationToken)
    {
        Authorize(actor);
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length == 0
            ? Task.FromResult<IReadOnlyList<WhatsAppMessageRow>>([])
            : reads.SearchMessagesAsync(
                trimmed[..Math.Min(trimmed.Length, WhatsAppChatQuery.MaximumSearchLength)],
                (page ?? WhatsAppPage.Newest).Normalized(),
                cancellationToken);
    }

    private static void RequireContact(Guid organizationId)
    {
        if (organizationId == Guid.Empty)
        {
            throw new ArgumentException("A contact is needed.");
        }
    }

    private static void Authorize(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
    }
}

/// <summary>
/// The WhatsApp messages on a Case's page: the ones linked to it, and, for
/// one of its contacts, everything that contact's chats said.
/// </summary>
public sealed class ReadCaseWhatsApp(IWhatsAppReads reads)
{
    public Task<int> CountAsync(ActionActor actor, Guid caseId, CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(caseId, "Case");
        return reads.CountForCaseAsync(caseId, cancellationToken);
    }

    public Task<IReadOnlyList<WhatsAppMessageRow>> LinkedAsync(
        ActionActor actor,
        Guid caseId,
        WhatsAppPage? page,
        CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(caseId, "Case");
        return reads.ListForCaseAsync(caseId, (page ?? WhatsAppPage.Newest).Normalized(), cancellationToken);
    }

    /// <summary>The contacts the Case names that have a confirmed chat: whose feeds the Case can read.</summary>
    public Task<IReadOnlyList<WhatsAppCaseContact>> ContactsAsync(
        ActionActor actor, Guid caseId, CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(caseId, "Case");
        return reads.ListCaseContactsAsync(caseId, cancellationToken);
    }

    public Task<IReadOnlyList<WhatsAppMessageRow>> FromContactAsync(
        ActionActor actor,
        Guid organizationId,
        WhatsAppContactFeedFilter? filter,
        WhatsAppPage? page,
        CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(organizationId, "contact");
        return reads.ListFromContactAsync(
            organizationId,
            (filter ?? WhatsAppContactFeedFilter.None).Normalized(),
            (page ?? WhatsAppPage.Newest).Normalized(),
            cancellationToken);
    }

    private static void Authorize(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
    }

    private static void RequireId(Guid id, string what)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException($"A {what} is needed.");
        }
    }
}

/// <summary>Opens the file Pegasus keeps for a message, or the small picture the message itself carries.</summary>
public sealed class ReadWhatsAppMedia(IWhatsAppReads reads, IWhatsAppMediaStaging staging)
{
    public const string FallbackContentType = "application/octet-stream";

    /// <summary>The file, or null when the message has none kept (or is revoked, or the file is gone).</summary>
    public async Task<WhatsAppMediaFile?> ExecuteAsync(
        ActionActor actor,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        Authorize(actor, messageId);
        var reference = await reads.FindMediaAsync(messageId, cancellationToken);
        if (reference is null)
        {
            return null;
        }

        var content = await staging.ReadAsync(reference.StorageKey, cancellationToken);
        return content is { } bytes
            ? new WhatsAppMediaFile(
                bytes,
                string.IsNullOrWhiteSpace(reference.MimeType) ? FallbackContentType : reference.MimeType,
                reference.FileName)
            : null;
    }

    /// <summary>The small picture, or null when the message carries none (or is revoked).</summary>
    public async Task<WhatsAppMediaFile?> ThumbnailAsync(
        ActionActor actor,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        Authorize(actor, messageId);
        return await reads.FindThumbnailAsync(messageId, cancellationToken) is { } content
            ? new WhatsAppMediaFile(content, "image/jpeg", null)
            : null;
    }

    private static void Authorize(ActionActor actor, Guid messageId)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("A message is needed.");
        }
    }
}
