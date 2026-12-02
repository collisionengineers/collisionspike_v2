using Pegasus.Core.Operations;

namespace Pegasus.Core.WhatsApp;

/// <summary>
/// How long a message not linked to a Case is kept: whole days from 1 to 14,
/// 14 unless an Administrator changes it. Messages linked to a Case, messages
/// an Image Intake item was made from and the files filed from them are kept
/// for good.
/// </summary>
public static class WhatsAppRetention
{
    public const int MinimumDays = 1;
    public const int MaximumDays = 14;
    public const int DefaultDays = 14;

    public static bool Accepts(int? days) => days >= MinimumDays && days <= MaximumDays;
}

/// <summary>
/// What the reader on the office PC says about itself with every batch and
/// every heartbeat: whether WhatsApp is open, how many keys it could load and
/// how many records it could not decrypt or decode.
/// </summary>
public sealed record WhatsAppBridgeHealthReport(
    string? HostMachineName,
    bool WhatsAppProcessRunning,
    long? ManifestFileNumber,
    int LoadedKeyCount,
    int DecryptionFailureCount,
    int ProtobufFailureCount,
    int UndecodedRecordCount,
    string? UnresolvedKeyIdsJson,
    bool StoreResetDetected,
    DateTimeOffset? LastWalWriteUtc,
    long? DiskFreeBytes);

/// <summary>The reader's last report, as Pegasus recorded it.</summary>
public sealed record WhatsAppBridgeState(
    WhatsAppBridgeHealthReport Report,
    DateTimeOffset? LastHeartbeatUtc,
    DateTimeOffset? LastSuccessfulBatchUtc,
    string? LastFailureCode);

/// <summary>
/// The one row Pegasus keeps about the reader. A heartbeat or a batch writes
/// it; the Service health table reads it.
/// </summary>
public interface IWhatsAppBridgeStates
{
    /// <summary>The recorded state, or null when the reader has never reported.</summary>
    Task<WhatsAppBridgeState?> GetAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Records a report received at <paramref name="nowUtc"/>; a batch the
    /// reader sent and Pegasus accepted also moves the last-batch time.
    /// </summary>
    Task RecordAsync(
        WhatsAppBridgeHealthReport report,
        bool batchAccepted,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// The one owner of how the reader's report becomes a health state. The row
/// is evidence for the Service health table and nothing else: it raises no
/// alert and starts no work.
/// </summary>
public static class WhatsAppBridgeHealthPolicy
{
    /// <summary>The row is current while the reader has reported within this long.</summary>
    public static readonly TimeSpan CurrentWithin = TimeSpan.FromMinutes(5);

    public const string DecryptFailureCode = "decrypt_failures";
    public const string UndecodedRecordsCode = "undecoded_records";

    /// <summary>
    /// The failure the report carries, or null: records the reader could not
    /// decrypt (or has no key for), then records it could not decode.
    /// </summary>
    public static string? FailureCode(WhatsAppBridgeHealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.DecryptionFailureCount > 0 || HasUnresolvedKeys(report.UnresolvedKeyIdsJson))
        {
            return DecryptFailureCode;
        }

        return report.ProtobufFailureCount > 0 || report.UndecodedRecordCount > 0
            ? UndecodedRecordsCode
            : null;
    }

    /// <summary>True when the list of key ids has at least one; null, blank and an empty list have none.</summary>
    private static bool HasUnresolvedKeys(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array
                || document.RootElement.GetArrayLength() > 0;
        }
        catch (System.Text.Json.JsonException)
        {
            return true;
        }
    }

    /// <summary>
    /// Failed when the reader reports faults; partial when it has not reported
    /// for five minutes or WhatsApp is closed on the office PC; current
    /// otherwise; no recorded activity when it has never reported.
    /// </summary>
    public static ServiceHealthState State(WhatsAppBridgeState? state, DateTimeOffset nowUtc)
    {
        if (state?.LastHeartbeatUtc is not { } heartbeat)
        {
            return ServiceHealthState.Configured;
        }

        if (FailureCode(state.Report) is not null)
        {
            return ServiceHealthState.Failed;
        }

        return nowUtc - heartbeat > CurrentWithin || !state.Report.WhatsAppProcessRunning
            ? ServiceHealthState.Partial
            : ServiceHealthState.Current;
    }
}
