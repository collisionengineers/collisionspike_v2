namespace Pegasus.Core.WhatsApp;

/// <summary>
/// What Pegasus knows about the message a file is sent for: whether it holds
/// the message, whether its chat's files are wanted, and whether this one file
/// was asked for: by staff, or by the message's standing link to a Case.
/// </summary>
public sealed record WhatsAppMediaTarget(
    bool ChatWantsMedia,
    bool FileRequested,
    string? FileHash);

/// <summary>
/// What an hourly purge removed: the messages deleted and the staged files
/// no remaining message names, for the caller to delete.
/// </summary>
public sealed record WhatsAppPurgeResult(
    int DeletedMessages,
    IReadOnlyList<string> UnreferencedMediaKeys);

/// <summary>
/// Pegasus's WhatsApp tables as the reader and the purge use them. Every
/// write is an upsert on the provider message id or the chat jid, so a batch
/// sent twice stores once.
/// </summary>
public interface IWhatsAppStore
{
    /// <summary>Stores the batch's directory, messages, receipts and cached-file flags.</summary>
    Task<WhatsAppApplyResult> ApplyBatchAsync(
        WhatsAppIngestBatch batch,
        WhatsAppOwnNumbers ownNumbers,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>The retention days, the chats whose files are wanted and the files asked for.</summary>
    Task<WhatsAppBridgeInstructions> GetInstructionsAsync(CancellationToken cancellationToken);

    /// <summary>The message's media target, or null when Pegasus holds no such message.</summary>
    Task<WhatsAppMediaTarget?> FindMediaTargetAsync(
        string providerMessageId,
        CancellationToken cancellationToken);

    /// <summary>Records the staged file on the message; false when the message is gone.</summary>
    Task<bool> RecordStagedMediaAsync(
        string providerMessageId,
        string storageKey,
        string sha256,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>The days messages not linked to a Case are kept.</summary>
    Task<int> GetRetentionDaysAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Deletes up to <paramref name="maximumMessages"/> messages sent before
    /// <paramref name="cutoffUtc"/> that no Case link and no Image Intake item
    /// names, oldest first, and says which staged files nothing now names.
    /// </summary>
    Task<WhatsAppPurgeResult> PurgeExpiredAsync(
        DateTimeOffset cutoffUtc,
        int maximumMessages,
        CancellationToken cancellationToken);
}

/// <summary>
/// The files the reader sends, kept in the intake staging container under
/// <c>whatsapp-staging/{sha256}</c>: one object per content, written once.
/// </summary>
public interface IWhatsAppMediaStaging
{
    /// <summary>Keeps the content under its hash and returns its key; content already kept is left as it is.</summary>
    Task<string> StoreAsync(
        string sha256,
        ReadOnlyMemory<byte> content,
        string contentType,
        CancellationToken cancellationToken);

    Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken);

    /// <summary>Deletes the staged file; one already gone is not an error.</summary>
    Task DeleteAsync(string storageKey, CancellationToken cancellationToken);
}

/// <summary>The one owner of the staged files' names.</summary>
public static class WhatsAppMediaKeys
{
    public const string Prefix = "whatsapp-staging/";

    private static readonly System.Buffers.SearchValues<char> UpperHexDigits =
        System.Buffers.SearchValues.Create("0123456789ABCDEF");

    public static string KeyOf(string sha256) => Prefix + sha256;

    /// <summary>True for a key this store wrote: the prefix and 64 upper-case hex digits.</summary>
    public static bool IsKey(string? key) =>
        key is not null
        && key.StartsWith(Prefix, StringComparison.Ordinal)
        && key.Length == Prefix.Length + 64
        && key.AsSpan(Prefix.Length).IndexOfAnyExcept(UpperHexDigits) < 0;
}
