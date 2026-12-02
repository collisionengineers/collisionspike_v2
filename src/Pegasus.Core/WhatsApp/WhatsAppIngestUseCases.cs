using System.Security.Cryptography;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// Takes one chunk from the reader: stores its directory, messages, receipts
/// and cached-file flags, records the reader's report as accepted, and
/// answers with what Pegasus wants next. A chunk sent twice stores once.
/// </summary>
public sealed class IngestWhatsAppBatch(
    IWhatsAppStore store,
    IWhatsAppBridgeStates bridgeStates,
    WhatsAppOwnNumbers ownNumbers,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppIngestAnswer> ExecuteAsync(
        WhatsAppIngestBatch batch,
        CancellationToken cancellationToken)
    {
        WhatsAppIngestPolicy.Validate(batch);
        if (batch.Health is null)
        {
            throw new ArgumentException("The batch needs the reader's health report.");
        }

        var nowUtc = timeProvider.GetUtcNow();
        var applied = await store.ApplyBatchAsync(batch, ownNumbers, nowUtc, cancellationToken);
        await bridgeStates.RecordAsync(batch.Health.ToReport(), batchAccepted: true, nowUtc, cancellationToken);
        var instructions = await store.GetInstructionsAsync(cancellationToken);
        return new(
            applied.AcceptedMessages,
            applied.UpdatedMessages,
            instructions.RetentionDays,
            instructions.MediaEligibleChatJids,
            instructions.RequestedMedia);
    }
}

/// <summary>
/// Records the reader's idle report, so Service health stays current when no
/// batch is due, and answers with what Pegasus wants next.
/// </summary>
public sealed class RecordWhatsAppHeartbeat(
    IWhatsAppStore store,
    IWhatsAppBridgeStates bridgeStates,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppBridgeInstructions> ExecuteAsync(
        WhatsAppHealthInput? health,
        CancellationToken cancellationToken)
    {
        if (health is null)
        {
            throw new ArgumentException("The heartbeat needs the reader's health report.");
        }

        await bridgeStates.RecordAsync(
            health.ToReport(),
            batchAccepted: false,
            timeProvider.GetUtcNow(),
            cancellationToken);
        return await store.GetInstructionsAsync(cancellationToken);
    }
}

public enum WhatsAppMediaOutcome
{
    Stored,
    UnknownMessage,
    NotWanted,
    UnsupportedType,
    HashMismatch
}

public sealed record WhatsAppMediaResult(WhatsAppMediaOutcome Outcome, string? StorageKey = null);

/// <summary>
/// Keeps one file the reader sends for a message: only a kind of file staff
/// can view, only for a chat whose files are wanted or a file asked for (by
/// staff, or by its message's link to a Case), and only when its content is the
/// content the reader named.
/// </summary>
public sealed class StageWhatsAppMedia(
    IWhatsAppStore store,
    IWhatsAppMediaStaging staging,
    TimeProvider timeProvider)
{
    public const long MaximumBytes = 25L * 1024 * 1024;

    /// <summary>The kinds of file Pegasus takes.</summary>
    public static IReadOnlyList<string> AllowedTypes { get; } =
        ["image/jpeg", "image/png", "image/webp", "application/pdf"];

    /// <summary>The kinds of message whose file is never asked for one by one.</summary>
    public static IReadOnlyList<string> NeverRequestedMessageTypes { get; } =
        ["audio", "ptt", "video", "sticker"];

    /// <summary>
    /// Whether staff can ask for a message's file: not of a kind of message
    /// or file the reader never sends, and not larger than Pegasus takes. A
    /// file whose type is not known can be asked for.
    /// </summary>
    public static bool CanBeRequested(string messageType, string? mimeType, long? fileSize) =>
        fileSize is not > MaximumBytes
        && !NeverRequestedMessageTypes.Contains(messageType, StringComparer.OrdinalIgnoreCase)
        && (mimeType is null || AllowedTypes.Contains(mimeType, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// <paramref name="fileHash"/> is the file hash WhatsApp gave the message,
    /// base64 of the SHA-256; <paramref name="contentSha256"/> is the same
    /// digest in hex and may be missing.
    /// </summary>
    public async Task<WhatsAppMediaResult> ExecuteAsync(
        string providerMessageId,
        string? contentType,
        string? fileHash,
        string? contentSha256,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerMessageId);
        var type = TypeOf(contentType);
        if (!AllowedTypes.Contains(type, StringComparer.Ordinal))
        {
            return new(WhatsAppMediaOutcome.UnsupportedType);
        }

        var target = await store.FindMediaTargetAsync(providerMessageId, cancellationToken);
        if (target is null)
        {
            return new(WhatsAppMediaOutcome.UnknownMessage);
        }

        if (!target.ChatWantsMedia && !target.FileRequested)
        {
            return new(WhatsAppMediaOutcome.NotWanted);
        }

        var digest = SHA256.HashData(content.Span);
        var hex = Convert.ToHexString(digest);
        var expected = Convert.ToBase64String(digest);
        if (content.IsEmpty
            || !string.Equals(fileHash, expected, StringComparison.Ordinal)
            || (!string.IsNullOrEmpty(contentSha256)
                && !string.Equals(contentSha256, hex, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(target.FileHash)
                && !string.Equals(target.FileHash, expected, StringComparison.Ordinal)))
        {
            return new(WhatsAppMediaOutcome.HashMismatch);
        }

        var key = await staging.StoreAsync(hex, content, type, cancellationToken);
        return await store.RecordStagedMediaAsync(
            providerMessageId,
            key,
            hex,
            timeProvider.GetUtcNow(),
            cancellationToken)
            ? new(WhatsAppMediaOutcome.Stored, key)
            : new(WhatsAppMediaOutcome.UnknownMessage);
    }

    /// <summary>The media type without its parameters, lower case.</summary>
    private static string TypeOf(string? contentType)
    {
        var type = (contentType ?? string.Empty).Split(';')[0].Trim();
        return type.ToLowerInvariant();
    }
}

public sealed record WhatsAppPurgeSummary(int DeletedMessages, int DeletedFiles);

/// <summary>
/// The hourly purge: deletes up to 500 messages older than the retention
/// days that no Case link and no Image Intake item names, then the staged
/// files no remaining message names.
/// </summary>
public sealed class PurgeExpiredWhatsAppData(
    IWhatsAppStore store,
    IWhatsAppMediaStaging staging,
    TimeProvider timeProvider)
{
    public const int BatchSize = 500;

    public async Task<WhatsAppPurgeSummary> ExecuteAsync(CancellationToken cancellationToken)
    {
        var days = await store.GetRetentionDaysAsync(cancellationToken);
        var cutoffUtc = timeProvider.GetUtcNow() - TimeSpan.FromDays(days);
        var purged = await store.PurgeExpiredAsync(cutoffUtc, BatchSize, cancellationToken);
        foreach (var key in purged.UnreferencedMediaKeys)
        {
            await staging.DeleteAsync(key, cancellationToken);
        }

        return new(purged.DeletedMessages, purged.UnreferencedMediaKeys.Count);
    }
}
