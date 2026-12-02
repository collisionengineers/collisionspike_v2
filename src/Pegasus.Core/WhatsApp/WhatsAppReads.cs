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
    IReadOnlyList<string> Registrations,
    IReadOnlyList<string> QuotedRegistrations,
    IReadOnlyList<WhatsAppCaseChip> Cases);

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
