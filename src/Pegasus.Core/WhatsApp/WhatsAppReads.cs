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
    bool LinkedBySystem);

/// <summary>
/// One retained message as a page shows it. <see cref="FileKept"/> says the
/// file is held by Pegasus and can be opened; a file the office PC has not
/// cached, or Pegasus has not been sent, is a file with nothing to open.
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
    bool Revoked,
    DateTimeOffset? EditedAtUtc,
    int? AckStatus,
    string? QuotedBody,
    string? QuotedStanzaId,
    IReadOnlyList<string> Registrations,
    IReadOnlyList<string> QuotedRegistrations,
    IReadOnlyList<WhatsAppReactionView> Reactions,
    IReadOnlyList<WhatsAppCaseChip> Cases);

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

    /// <summary>Chats with at least one message that is not revoked and has no Case link in any state.</summary>
    NeedsCase
}

/// <summary>A page of the chat list: newest activity first, by position.</summary>
public sealed record WhatsAppChatQuery(WhatsAppChatScope Scope, string? Search, int Skip, int Take)
{
    public const int MaximumSearchLength = 100;

    public WhatsAppChatQuery Normalized() => new(
        Scope,
        string.IsNullOrWhiteSpace(Search)
            ? null
            : Search.Trim()[..Math.Min(Search.Trim().Length, MaximumSearchLength)],
        Math.Max(Skip, 0),
        Take <= 0 ? WhatsAppPage.DefaultTake : Math.Min(Take, WhatsAppPage.MaximumTake));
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

public sealed record WhatsAppMemberRow(string Jid, string? Name, string? Phone, bool IsAdmin);

public sealed record WhatsAppChatHeader(
    WhatsAppChatRow Chat,
    string? GroupDescription,
    IReadOnlyList<WhatsAppMemberRow> Members);

/// <summary>A chat and its newest page of messages.</summary>
public sealed record WhatsAppThread(WhatsAppChatHeader Header, IReadOnlyList<WhatsAppThreadMessage> Messages);

/// <summary>Where a message's kept file is, for opening it.</summary>
public sealed record WhatsAppMediaReference(string StorageKey, string? MimeType, string? FileName);

/// <summary>A message's file, as it is opened.</summary>
public sealed record WhatsAppMediaFile(ReadOnlyMemory<byte> Content, string ContentType, string? FileName);

/// <summary>What the Case page and the WhatsApp page read. Reads change nothing.</summary>
public interface IWhatsAppReads
{
    /// <summary>How many messages stand linked to the Case.</summary>
    Task<int> CountForCaseAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>The messages that stand linked to the Case.</summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> ListForCaseAsync(
        Guid caseId,
        WhatsAppPage page,
        CancellationToken cancellationToken);

    /// <summary>Every message of the chats confirmed to the contact, linked to a Case or not.</summary>
    Task<IReadOnlyList<WhatsAppMessageRow>> ListFromContactAsync(
        Guid organizationId,
        WhatsAppPage page,
        CancellationToken cancellationToken);

    /// <summary>The kept file of a message that is not revoked, or null when it has none.</summary>
    Task<WhatsAppMediaReference?> FindMediaAsync(Guid messageId, CancellationToken cancellationToken);

    Task<IReadOnlyList<WhatsAppChatRow>> ListChatsAsync(WhatsAppChatQuery query, CancellationToken cancellationToken);

    /// <summary>The chat's header, or null when there is no such chat.</summary>
    Task<WhatsAppChatHeader?> ReadChatAsync(Guid chatId, CancellationToken cancellationToken);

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

/// <summary>The chats and threads of the WhatsApp page.</summary>
public sealed class ReadWhatsAppChats(IWhatsAppReads reads)
{
    public Task<IReadOnlyList<WhatsAppChatRow>> ListAsync(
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

    public Task<IReadOnlyList<WhatsAppMessageRow>> FromContactAsync(
        ActionActor actor,
        Guid organizationId,
        WhatsAppPage? page,
        CancellationToken cancellationToken)
    {
        Authorize(actor);
        RequireId(organizationId, "contact");
        return reads.ListFromContactAsync(organizationId, (page ?? WhatsAppPage.Newest).Normalized(), cancellationToken);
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

/// <summary>Opens the file Pegasus keeps for a message.</summary>
public sealed class ReadWhatsAppMedia(IWhatsAppReads reads, IWhatsAppMediaStaging staging)
{
    public const string FallbackContentType = "application/octet-stream";

    /// <summary>The file, or null when the message has none kept (or is revoked, or the file is gone).</summary>
    public async Task<WhatsAppMediaFile?> ExecuteAsync(
        ActionActor actor,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (messageId == Guid.Empty)
        {
            throw new ArgumentException("A message is needed.");
        }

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
}
