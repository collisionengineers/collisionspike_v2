using System.Text.Json;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// What the reader on the office PC says about itself. It is the wire shape
/// of the <c>health</c> object on a batch and on a heartbeat.
/// </summary>
public sealed record WhatsAppHealthInput(
    string? HostMachineName,
    bool WhatsAppProcessRunning,
    long? ManifestFileNumber,
    int LiveSstableCount,
    int LoadedKeyCount,
    int DecryptionFailureCount,
    int ProtobufFailureCount,
    int UndecodedRecordCount,
    IReadOnlyList<string>? UnresolvedKeyIds,
    bool StoreResetDetected,
    DateTimeOffset? LastWalWriteUtc,
    long? DiskFreeBytes)
{
    /// <summary>The report Pegasus records, with the unresolved key ids kept as a short JSON list.</summary>
    public WhatsAppBridgeHealthReport ToReport() => new(
        WhatsAppIngestPolicy.Clip(HostMachineName, WhatsAppIngestPolicy.HostNameLength),
        WhatsAppProcessRunning,
        ManifestFileNumber,
        LoadedKeyCount,
        DecryptionFailureCount,
        ProtobufFailureCount,
        UndecodedRecordCount,
        WhatsAppIngestPolicy.JsonList(UnresolvedKeyIds, WhatsAppIngestPolicy.UnresolvedKeyIdsLength),
        StoreResetDetected,
        LastWalWriteUtc,
        DiskFreeBytes);
}

public sealed record WhatsAppIdentityInput(
    string? LidJid,
    string? PhoneJid,
    string? NormalizedUkPhone,
    string? DisplayName,
    string? PushName,
    string? VerifiedBusinessName,
    bool IsAddressBookContact);

public sealed record WhatsAppChatInput(
    string? ChatJid,
    string? DisplayName,
    bool IsGroup,
    string? CounterpartyPhoneNormalized,
    string? GroupSubject,
    string? GroupDescription,
    string? GroupOwnerJid,
    int? MemberCount,
    bool IsAnnounceOnly,
    DateTimeOffset? LastActivityUtc,
    int UnreadCount,
    int UnreadMentionCount,
    DateTimeOffset? LastChatOpenedUtc,
    bool IsArchived,
    bool IsMuted);

public sealed record WhatsAppParticipantInput(
    string? ParticipantJid,
    string? DisplayName,
    string? PhoneNormalized,
    bool IsAdmin,
    bool IsSuperAdmin);

public sealed record WhatsAppRosterInput(
    string? GroupChatJid,
    bool ReplaceRoster,
    IReadOnlyList<WhatsAppParticipantInput>? Members);

public sealed record WhatsAppReactionInput(
    string? SenderJid,
    string? Emoji,
    DateTimeOffset? TimestampUtc);

public sealed record WhatsAppMessageInput(
    string? ProviderMessageId,
    long? RowId,
    string? ChatJid,
    bool FromMe,
    string? AuthorJid,
    string? SenderDisplayName,
    string? SenderPhoneNormalized,
    DateTimeOffset TimestampUtc,
    string? MessageType,
    string? Subtype,
    int? AckStatus,
    bool IsUnreadInChat,
    string? Body,
    string? Caption,
    string? FileName,
    string? MimeType,
    long? FileSize,
    string? FileHash,
    bool IsMediaLocallyCached,
    string? ParentAlbumMessageKey,
    string? QuotedStanzaId,
    string? QuotedParticipantJid,
    string? QuotedBody,
    IReadOnlyList<string>? FreshRegistrations,
    IReadOnlyList<string>? QuotedRegistrations,
    IReadOnlyList<WhatsAppReactionInput>? Reactions,
    DateTimeOffset? LatestEditTimestampUtc,
    DateTimeOffset? RevokedAtUtc)
{
    /// <summary>The small JPEG WhatsApp keeps in the message itself, as base64.</summary>
    public string? InlineThumbnailBase64 { get; init; }

    /// <summary>The words a shared location carries.</summary>
    public string? LocationText { get; init; }

    public double? Latitude { get; init; }

    public double? Longitude { get; init; }

    public string? PollName { get; init; }

    public string? EventName { get; init; }
}

public sealed record WhatsAppReceiptInput(
    string? ProviderMessageId,
    string? ReceiverJid,
    string? ReceiverDisplayName,
    DateTimeOffset? DeliveredAtUtc,
    DateTimeOffset? ReadAtUtc,
    DateTimeOffset? PlayedAtUtc);

public sealed record WhatsAppMediaCachedInput(
    string? FileHash,
    DateTimeOffset? CachedAtUtc,
    long? ByteSize);

public sealed record WhatsAppDeletedInput(
    string? StoreName,
    string? PrimaryKey);

/// <summary>
/// One bounded chunk of what the reader found: the first load of the
/// retention window in several chunks, then what changed since. Every list
/// may be missing; a batch sent twice stores once.
/// </summary>
public sealed record WhatsAppIngestBatch(
    Guid BatchId,
    bool IsBootstrapChunk,
    DateTimeOffset SentAtUtc,
    WhatsAppHealthInput? Health,
    IReadOnlyList<WhatsAppIdentityInput>? Identities,
    IReadOnlyList<WhatsAppChatInput>? Chats,
    IReadOnlyList<WhatsAppRosterInput>? Participants,
    IReadOnlyList<WhatsAppMessageInput>? Messages,
    IReadOnlyList<WhatsAppReceiptInput>? Receipts,
    IReadOnlyList<WhatsAppMediaCachedInput>? MediaCached,
    IReadOnlyList<WhatsAppDeletedInput>? Deleted);

/// <summary>What a batch changed, counted by message.</summary>
public sealed record WhatsAppApplyResult(int AcceptedMessages, int UpdatedMessages);

/// <summary>One message whose link to a Case asks the reader to send its file.</summary>
public sealed record WhatsAppRequestedMedia(string ProviderMessageId, string FileHash);

/// <summary>
/// What Pegasus tells the reader with every answer: how long messages are
/// kept, which chats' files it should send, and the single files asked for by
/// a message's standing link to a Case.
/// </summary>
public sealed record WhatsAppBridgeInstructions(
    int RetentionDays,
    IReadOnlyList<string> MediaEligibleChatJids,
    IReadOnlyList<WhatsAppRequestedMedia> RequestedMedia);

/// <summary>The answer to a batch: what changed, and the instructions.</summary>
public sealed record WhatsAppIngestAnswer(
    int AcceptedMessages,
    int UpdatedMessages,
    int RetentionDays,
    IReadOnlyList<string> MediaEligibleChatJids,
    IReadOnlyList<WhatsAppRequestedMedia> RequestedMedia);

/// <summary>
/// The one owner of what a batch may carry and how the reader's text is held:
/// identifiers must fit their columns, descriptive text is cut to its column,
/// a batch is bounded, and one phone number has one shape.
/// </summary>
public static class WhatsAppIngestPolicy
{
    public const int MaximumMessagesPerBatch = 250;
    public const int MaximumDirectoryItemsPerBatch = 500;
    public const int JidLength = 128;
    public const int ProviderMessageIdLength = 200;
    public const int DisplayNameLength = 300;
    public const int PhoneLength = 32;
    public const int HostNameLength = 128;
    public const int UnresolvedKeyIdsLength = 200;
    public const int RegistrationsLength = 500;
    public const int GroupDescriptionLength = 2000;
    public const int QuotedBodyLength = 2000;
    public const int MessageTypeLength = 32;
    public const int SubtypeLength = 64;
    public const int FileNameLength = 300;
    public const int MimeTypeLength = 128;
    public const int FileHashLength = 64;
    public const int AlbumKeyLength = 200;
    public const int LocationTextLength = 500;

    /// <summary>The largest inline picture kept; a larger one is left out of the message.</summary>
    public const int MaximumThumbnailBytes = 16 * 1024;

    /// <summary>A batch Pegasus refuses whole, with the reason for the reader's log.</summary>
    public static void Validate(WhatsAppIngestBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.BatchId == Guid.Empty)
        {
            throw new ArgumentException("The batch needs a batch id.");
        }

        var messages = batch.Messages ?? [];
        if (messages.Count > MaximumMessagesPerBatch)
        {
            throw new ArgumentException(
                $"A batch carries at most {MaximumMessagesPerBatch} messages.");
        }

        var directoryItems = (batch.Identities?.Count ?? 0)
            + (batch.Chats?.Count ?? 0)
            + (batch.Participants ?? []).Sum(roster => roster.Members?.Count ?? 0);
        if (directoryItems > MaximumDirectoryItemsPerBatch)
        {
            throw new ArgumentException(
                $"A batch carries at most {MaximumDirectoryItemsPerBatch} directory items.");
        }

        foreach (var identity in batch.Identities ?? [])
        {
            RequireKey(identity.LidJid, JidLength, "an identity's lid");
            RequireFits(identity.PhoneJid, JidLength, "an identity's phone jid");
        }

        foreach (var chat in batch.Chats ?? [])
        {
            RequireKey(chat.ChatJid, JidLength, "a chat's jid");
        }

        foreach (var roster in batch.Participants ?? [])
        {
            RequireKey(roster.GroupChatJid, JidLength, "a roster's group jid");
            foreach (var member in roster.Members ?? [])
            {
                RequireKey(member.ParticipantJid, JidLength, "a group member's jid");
            }
        }

        foreach (var message in messages)
        {
            RequireKey(message.ProviderMessageId, ProviderMessageIdLength, "a message's provider id");
            RequireKey(message.ChatJid, JidLength, "a message's chat jid");
            RequireKey(message.MessageType, MessageTypeLength, "a message's type");
            RequireFits(message.AuthorJid, JidLength, "a message's author jid");
            RequireFits(message.QuotedParticipantJid, JidLength, "a quoted participant jid");
            RequireFits(message.FileHash, FileHashLength, "a message's file hash");
            if (message.TimestampUtc == default)
            {
                throw new ArgumentException("A message needs its time.");
            }
        }

        foreach (var receipt in batch.Receipts ?? [])
        {
            RequireKey(receipt.ProviderMessageId, ProviderMessageIdLength, "a receipt's provider id");
            RequireKey(receipt.ReceiverJid, JidLength, "a receipt's receiver jid");
        }
    }

    /// <summary>The text cut to <paramref name="length"/> characters; blank is null.</summary>
    public static string? Clip(string? value, int length) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : value.Length <= length ? value : value[..length];

    /// <summary>The inline picture's bytes, or null when it is missing, too large or not a JPEG.</summary>
    public static byte[]? Thumbnail(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64) || base64.Length > MaximumThumbnailBytes / 3 * 4 + 4)
        {
            return null;
        }

        var buffer = new byte[MaximumThumbnailBytes + 3];
        return Convert.TryFromBase64String(base64, buffer, out var length)
            && length is > 3 and <= MaximumThumbnailBytes
            && buffer[0] == 0xFF && buffer[1] == 0xD8 && buffer[2] == 0xFF
                ? buffer[..length]
                : null;
    }

    /// <summary>Both coordinates of a place on the globe, or null when either is missing or out of range.</summary>
    public static (double Latitude, double Longitude)? Coordinates(double? latitude, double? longitude) =>
        latitude is { } north and >= -90 and <= 90 && longitude is { } east and >= -180 and <= 180
            ? (north, east)
            : null;

    /// <summary>
    /// A JSON list of the strings that fits <paramref name="length"/>
    /// characters, dropping the last ones until it does; null when empty.
    /// </summary>
    public static string? JsonList(IReadOnlyList<string>? values, int length)
    {
        var kept = (values ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
        while (kept.Count > 0)
        {
            var json = JsonSerializer.Serialize(kept);
            if (json.Length <= length)
            {
                return json;
            }

            kept.RemoveAt(kept.Count - 1);
        }

        return null;
    }

    /// <summary>
    /// Digits only, with a leading international prefix (00) removed and a
    /// single leading 0 read as the UK's 44, so a number configured as
    /// 07700 900123 and one the reader sends as 447700900123 are the same.
    /// Blank when the text holds no digit.
    /// </summary>
    public static string NormalizePhone(string? value)
    {
        var digits = new string((value ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal))
        {
            return digits[2..];
        }

        return digits.StartsWith('0') ? "44" + digits[1..] : digits;
    }

    private static void RequireKey(string? value, int length, string what)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{Capitalise(what)} is missing.");
        }

        RequireFits(value, length, what);
    }

    private static void RequireFits(string? value, int length, string what)
    {
        if (value is not null && value.Length > length)
        {
            throw new ArgumentException($"{Capitalise(what)} is longer than {length} characters.");
        }
    }

    private static string Capitalise(string text) =>
        $"{char.ToUpperInvariant(text[0])}{text[1..]}";
}

/// <summary>
/// Collision Engineers' own numbers, so a message a staff member sent from
/// another phone in a group counts as Collision Engineers'. Each configured
/// value may hold several numbers separated by commas or semicolons; they
/// are compared by <see cref="WhatsAppIngestPolicy.NormalizePhone"/>.
/// </summary>
public sealed class WhatsAppOwnNumbers
{
    private readonly HashSet<string> numbers;

    public WhatsAppOwnNumbers(IEnumerable<string?> configured)
    {
        ArgumentNullException.ThrowIfNull(configured);
        numbers = [.. configured
            .SelectMany(value => (value ?? string.Empty).Split(',', ';'))
            .Select(WhatsAppIngestPolicy.NormalizePhone)
            .Where(number => number.Length > 0)];
    }

    public static WhatsAppOwnNumbers None { get; } = new([]);

    /// <summary>True for a message the office account sent, or one sent from a configured number.</summary>
    public bool IsCollisionEngineers(bool fromMe, string? senderPhone) =>
        fromMe || (senderPhone is not null && numbers.Contains(WhatsAppIngestPolicy.NormalizePhone(senderPhone)));
}
