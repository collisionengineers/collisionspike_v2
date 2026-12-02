using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.WhatsApp;

/// <summary>Where a WhatsApp file is filed on a Case: with the images, or with the documents.</summary>
public enum WhatsAppFileTarget
{
    Image,
    Document
}

/// <summary>
/// A message that stands linked to a Case, as an action on it reads it: the
/// file Pegasus holds for it and what has already been made from it.
/// </summary>
public sealed record WhatsAppLinkedMessage(
    Guid LinkId,
    Guid MessageId,
    DateTimeOffset TimestampUtc,
    string MessageType,
    string? StagedBlobKey,
    string? FileName,
    string? MimeType,
    bool Revoked,
    Guid? PromotedCaseDocumentId,
    Guid? CaseManualChaseId,
    Guid? CaseQueryId);

/// <summary>
/// What a message's Case link records of the work staff did from it: the
/// Case file made from its file, the chase and the query recorded about it.
/// Each is set once; setting the same value again changes nothing.
/// </summary>
public interface IWhatsAppCaseActionLinks
{
    /// <summary>The message's standing link to the Case, or null when it has none.</summary>
    Task<WhatsAppLinkedMessage?> ReadAsync(Guid caseId, Guid messageId, CancellationToken cancellationToken);

    Task RecordFiledAsync(
        ActionActor actor,
        Guid caseId,
        Guid messageId,
        Guid documentOccurrenceId,
        string operationKey,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    /// <summary>Records the chase the Case made under the operation key.</summary>
    Task RecordChaseAsync(
        ActionActor actor,
        Guid caseId,
        Guid messageId,
        string chaseOperationKey,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task RecordQueryAsync(
        ActionActor actor,
        Guid caseId,
        Guid messageId,
        Guid queryId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

public sealed record WhatsAppFileToCase(
    ActionActor Actor,
    Guid CaseId,
    Guid MessageId,
    WhatsAppFileTarget Target,
    string OperationKey,
    long ExpectedCaseVersion,
    string EditLeaseToken);

/// <param name="DocumentOccurrenceId">The Case file the message's file became.</param>
/// <param name="AlreadyFiled">True when the message's file was filed before and nothing was added.</param>
public sealed record WhatsAppFileToCaseResult(Guid DocumentOccurrenceId, bool AlreadyFiled);

/// <summary>The shared checks of the three actions a message's link offers.</summary>
internal static class WhatsAppCaseActionRules
{
    public static void RequireRequest(ActionActor actor, Guid caseId, Guid messageId, string operationKey)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (caseId == Guid.Empty
            || messageId == Guid.Empty
            || string.IsNullOrWhiteSpace(operationKey)
            || operationKey.Trim().Length > LinkWhatsAppMessagesToCase.MaximumOperationKeyLength)
        {
            throw new ArgumentException("An action needs a Case, a message and an operation key of at most 60 characters.");
        }
    }

    public static async Task<WhatsAppLinkedMessage> RequireLinkAsync(
        IWhatsAppCaseActionLinks links, Guid caseId, Guid messageId, CancellationToken cancellationToken) =>
        await links.ReadAsync(caseId, messageId, cancellationToken)
            ?? throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.LinkNotFound);
}

/// <summary>
/// Staff file the file of a message that stands linked to a Case onto the
/// Case, as an image or as a document. The file is read from where Pegasus
/// keeps it and added through the Case's one way of adding a document; the
/// Case file's id is then kept on the message's link. Asking again with the
/// same operation key, or for a message already filed, adds nothing.
/// </summary>
public sealed class FileWhatsAppMediaToCase(
    IWhatsAppCaseActionLinks links,
    IWhatsAppMediaStaging staging,
    IAddCaseDocument addCaseDocument,
    TimeProvider timeProvider)
{
    public async Task<WhatsAppFileToCaseResult> ExecuteAsync(
        WhatsAppFileToCase request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        WhatsAppCaseActionRules.RequireRequest(request.Actor, request.CaseId, request.MessageId, request.OperationKey);
        if (!Enum.IsDefined(request.Target) || string.IsNullOrWhiteSpace(request.EditLeaseToken))
        {
            throw new ArgumentException("A filing needs a target and the Case's edit lease.");
        }

        var operationKey = request.OperationKey.Trim();
        var message = await WhatsAppCaseActionRules.RequireLinkAsync(
            links, request.CaseId, request.MessageId, cancellationToken);
        if (message.PromotedCaseDocumentId is { } filed)
        {
            return new(filed, true);
        }

        if (message.Revoked || message.StagedBlobKey is null || message.MimeType is null)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.NoFileToFile);
        }

        if (request.Target == WhatsAppFileTarget.Image
            && !InstructionEvidenceImages.IsImage(message.MimeType.Trim()))
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.NotAnImage);
        }

        var content = await staging.ReadAsync(message.StagedBlobKey, cancellationToken)
            ?? throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.NoFileToFile);
        var added = await addCaseDocument.ExecuteAsync(
            new(
                request.CaseId,
                FileNameOf(message),
                message.MimeType,
                content,
                request.Target == WhatsAppFileTarget.Image ? DocumentSemanticRole.Image : DocumentSemanticRole.Other,
                request.Actor.Kind == ActorKind.Automation ? DocumentSource.Automation : DocumentSource.StaffUpload,
                $"whatsapp:{message.MessageId:N}",
                request.Actor,
                $"{operationKey}-document",
                request.ExpectedCaseVersion,
                request.EditLeaseToken),
            cancellationToken);
        await links.RecordFiledAsync(
            request.Actor,
            request.CaseId,
            request.MessageId,
            added.Occurrence.Id,
            operationKey,
            timeProvider.GetUtcNow(),
            cancellationToken);
        return new(added.Occurrence.Id, added.IsReplay);
    }

    private const int MaximumFileNameLength = 255;

    /// <summary>The name WhatsApp gave the file, or one made from when the message was sent.</summary>
    internal static string FileNameOf(WhatsAppLinkedMessage message)
    {
        // The name WhatsApp gave is kept when the Case's document store accepts
        // it: at most 255 characters, no control character, not a path or a dot.
        var given = message.FileName?.Trim();
        if (!string.IsNullOrWhiteSpace(given)
            && given.Length <= MaximumFileNameLength
            && given is not ("." or "..")
            && !given.Any(char.IsControl)
            && !given.Contains('/', StringComparison.Ordinal)
            && !given.Contains('\\', StringComparison.Ordinal))
        {
            return given;
        }

        var extension = message.MimeType?.ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/webp" => ".webp",
            "application/pdf" => ".pdf",
            _ => string.Empty
        };
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"whatsapp-{message.TimestampUtc.UtcDateTime:yyyyMMdd-HHmmss}-{message.MessageId.ToString("N")[^8..]}{extension}");
    }
}

public sealed record WhatsAppChaseOnMessage(Guid MessageId, ManualChaseRecord Chase);

/// <summary>
/// Staff record a chase made by WhatsApp about a message linked to the Case.
/// The Case's own manual chase does the recording, with the channel
/// WhatsApp; the chase is then kept on the message's link.
/// </summary>
public sealed class RecordWhatsAppCaseChase(
    IWhatsAppCaseActionLinks links,
    IRecordManualCaseChase recordChase,
    TimeProvider timeProvider)
{
    public const string Channel = "WhatsApp";

    public async Task<CaseDueWork> ExecuteAsync(
        WhatsAppChaseOnMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Chase);
        var chase = request.Chase;
        WhatsAppCaseActionRules.RequireRequest(chase.Actor, chase.CaseId, request.MessageId, chase.OperationKey);
        var message = await WhatsAppCaseActionRules.RequireLinkAsync(
            links, chase.CaseId, request.MessageId, cancellationToken);
        if (message.CaseManualChaseId is not null)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.AlreadyRecorded);
        }

        var recorded = await recordChase.ExecuteAsync(
            chase with { Channel = Channel, OperationKey = chase.OperationKey.Trim() },
            cancellationToken);
        await links.RecordChaseAsync(
            chase.Actor,
            chase.CaseId,
            request.MessageId,
            chase.OperationKey.Trim(),
            timeProvider.GetUtcNow(),
            cancellationToken);
        return recorded;
    }
}

public sealed record WhatsAppQueryOnMessage(
    ActionActor Actor,
    Guid CaseId,
    Guid MessageId,
    string OperationKey,
    string? Details);

/// <summary>
/// Staff open a query on a Case from a WhatsApp message linked to it. The
/// Case's own query does the opening, with the channel WhatsApp; the query is
/// then kept on the message's link.
/// </summary>
public sealed class OpenWhatsAppCaseQuery(
    IWhatsAppCaseActionLinks links,
    IOpenCaseQuery openQuery,
    TimeProvider timeProvider)
{
    public async Task<Guid> ExecuteAsync(WhatsAppQueryOnMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        WhatsAppCaseActionRules.RequireRequest(request.Actor, request.CaseId, request.MessageId, request.OperationKey);
        var message = await WhatsAppCaseActionRules.RequireLinkAsync(
            links, request.CaseId, request.MessageId, cancellationToken);
        if (message.CaseQueryId is not null)
        {
            throw new WhatsAppCaseLinkException(WhatsAppCaseLinkError.AlreadyRecorded);
        }

        var queryId = await openQuery.ExecuteAsync(
            new(
                request.CaseId,
                request.Actor,
                request.OperationKey.Trim(),
                null,
                CaseQueryChannel.WhatsApp,
                request.Details),
            cancellationToken);
        await links.RecordQueryAsync(
            request.Actor,
            request.CaseId,
            request.MessageId,
            queryId,
            timeProvider.GetUtcNow(),
            cancellationToken);
        return queryId;
    }
}
