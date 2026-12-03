using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Pegasus.Core.AiWork;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Operations;

public static class StaffMailStatePolicy
{
    public static void RequireTransition(StaffMailState current, StaffMailState next)
    {
        var valid = (current, next) switch
        {
            (StaffMailState.Prepared, StaffMailState.DraftCreating or StaffMailState.Failed or StaffMailState.Unknown or StaffMailState.Cancelled) => true,
            (StaffMailState.DraftCreating, StaffMailState.DraftReady or StaffMailState.Failed or StaffMailState.Unknown) => true,
            (StaffMailState.DraftReady, StaffMailState.DraftReady or StaffMailState.Sending or StaffMailState.Failed or StaffMailState.Unknown or StaffMailState.Cancelled) => true,
            (StaffMailState.Sending, StaffMailState.Submitted or StaffMailState.Sent or StaffMailState.Failed or StaffMailState.Unknown) => true,
            (StaffMailState.Submitted, StaffMailState.Sent) => true,
            (StaffMailState.Unknown, StaffMailState.Sent or StaffMailState.Cancelled) => true,
            _ => false
        };
        if (!valid)
        {
            throw new InvalidOperationException($"Staff mail cannot transition from {current} to {next}.");
        }
    }
}

public sealed record ApprovedStaffSendMailbox(
    Guid Id, string GraphMailboxId, long Generation, long EncodedMessageSizeLimit)
{
    /// <summary>
    /// The one encoded-message ceiling every Outgoing mailbox sends under: 35 MB,
    /// the operator's ruling of 12 October 2026 in place of a per-mailbox value.
    /// </summary>
    public const long OutgoingEncodedMessageSizeLimit = 36_700_160;
}

public interface IApprovedStaffSendMailboxQueries
{
    Task<ApprovedStaffSendMailbox?> GetAsync(Guid mailboxId, CancellationToken cancellationToken);
}

public interface IStaffMailExecutionLock
{
    Task<IAsyncDisposable> AcquireAsync(Guid operationId, CancellationToken cancellationToken);
}

public sealed record StaffMailDraftResult(string ImmutableDraftId);
public sealed record StaffMailDraftLookupResult(
    StaffMailDraftResult? Draft, string? Continuation, bool Complete);
public sealed record StaffMailSubmitResult(DateTimeOffset SubmittedAtUtc);
public sealed record StaffMailAttachmentContent(StaffMailAttachment Attachment, Stream Content);
public sealed class StaffMailTransportRejectedException(string failureCode) : Exception
{
    public string FailureCode { get; } = failureCode;
}

/// <summary>
/// A staff send whose outcome the provider left ambiguous: a Graph server
/// error, 408 or 429, a timeout, or any other fault that is not a refusal.
/// <see cref="StaffMailSend"/> has recorded <see cref="Operation"/> Unknown
/// (<c>provider_outcome_unknown</c>) before throwing this, and the fault
/// itself is the <see cref="Exception.InnerException"/>. It is the one sign
/// that a send's result is not yet known: the caller shows that state on the
/// page the send came from, never a plain failure.
/// </summary>
public sealed class StaffMailOutcomeUnknownException(
    StaffMailOperation operation, Exception innerException)
    : Exception("The staff mail provider outcome is unknown.", innerException)
{
    public StaffMailOperation Operation { get; } = operation;
}
/// <summary>
/// A prepared send as its execution reads it. <paramref name="SecondContextId"/>
/// is the second report generation a Case report send carries, if any.
/// <paramref name="InitialReport"/> is whether a Case report send carries an
/// initial report, whose Sent item is not Report sent evidence.
/// </summary>
public sealed record StaffMailExecution(
    string ActorSubjectId, StaffMailOperation Operation, string? DraftImmutableId,
    IReadOnlyList<StaffMailAttachment> Attachments, StaffMailPurpose Purpose,
    Guid ContextId, long ContextVersion, Guid? CaseId,
    Guid? SecondContextId = null,
    bool InitialReport = false);

public interface IStaffMailTransport
{
    Task ValidateEncodedSizeAsync(
        ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
        StaffMailSendCommand command,
        IReadOnlyList<StaffMailAttachmentContent> attachments, CancellationToken cancellationToken);
    Task<StaffMailDraftLookupResult> FindDraftAsync(
        ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
        CancellationToken cancellationToken);
    Task<StaffMailDraftResult> CreateDraftAsync(
        ApprovedStaffSendMailbox mailbox, StaffMailOperation operation,
        StaffMailSendCommand command,
        CancellationToken cancellationToken);
    Task AttachAsync(
        ApprovedStaffSendMailbox mailbox, Guid operationId, string immutableDraftId,
        StaffMailAttachment attachment, Stream content, CancellationToken cancellationToken);
    Task<StaffMailSubmitResult> SendDraftAsync(
        ApprovedStaffSendMailbox mailbox, string immutableDraftId, CancellationToken cancellationToken);
}

public interface IStaffMailSendStore
{
    Task<StaffMailOperation> PrepareAsync(
        StaffMailSendCommand command, string payloadHash, DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
    Task<StaffMailOperation?> GetAsync(
        string actorSubjectId, Guid operationId, CancellationToken cancellationToken);
    Task<StaffMailOperation?> GetLatestForOriginalAsync(
        string actorSubjectId, Guid retainedMessageId, CancellationToken cancellationToken);
    Task<StaffMailExecution?> GetExecutionAsync(
        string actorSubjectId, Guid operationId, CancellationToken cancellationToken);
    Task<StaffMailExecution?> GetExecutionForObservationAsync(
        ActionActor systemActor, Guid operationId, CancellationToken cancellationToken);

    /// <summary>
    /// The staff account behind a send is still enabled and still holds a
    /// casework role, read from the database. The Automation Actor's
    /// equivalent is its client registration's kill switch, which
    /// <see cref="StaffMailSend"/> reads through
    /// <see cref="IAutomationIngressStatusQueries"/>.
    /// </summary>
    Task RequireCurrentStaffAsync(string actorSubjectId, CancellationToken cancellationToken);
    Task<StaffMailOperation> TransitionAsync(
        string actorSubjectId, Guid operationId, long expectedVersion,
        StaffMailState state, StaffMailAttemptStage? stage, string? draftImmutableId,
        DateTimeOffset? submittedAtUtc, DateTimeOffset? observedSentAtUtc,
        string? failureCode, CancellationToken cancellationToken);
    Task<StaffMailOperation> SetReconciliationContinuationAsync(
        string actorSubjectId, Guid operationId, long expectedVersion,
        string? continuation, CancellationToken cancellationToken);
    Task TransitionObservedSentAsync(
        ActionActor systemActor, Guid operationId, long expectedVersion,
        string immutableMessageId, DateTimeOffset providerSentAtUtc,
        DateTimeOffset observedAtUtc, CancellationToken cancellationToken);
}

public sealed class StaffReportSend(
    IReportSendReadiness readiness,
    StaffMailSend mailSend) : IStaffReportSend
{
    public async Task<StaffMailOperation> SendAsync(
        StaffReportSendCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var mailSecond = command.Mail.SecondReport;
        var second = command.SecondReport;
        // The mail carries each report's attachments in turn, and each report
        // leads its own; any of them may travel under a delivery name
        // (v48 item E), the same bytes under a .pdf name.
        IReadOnlyList<StaffMailAttachment> frozen = second is null
            ? command.Report.Artifacts
            : [.. command.Report.Artifacts, .. second.Artifacts];
        if (command.Mail.Purpose != StaffMailPurpose.CaseReport
            || !DescribesTheMail(command.Report, command.Mail, command.Mail.ContextId, command.Mail.ExpectedContextVersion)
            || (second is null) != (mailSecond is null)
            || (second is not null
                && !DescribesTheMail(second, command.Mail, mailSecond!.ContextId, mailSecond.ExpectedContextVersion))
            || !AttachmentsMatch(frozen, command.Mail.Attachments))
        {
            throw new ArgumentException("The report readiness and staff mail command do not describe the same frozen send.", nameof(command));
        }
        return await mailSend.SendValidatedAsync(
            command.Mail,
            async token =>
            {
                await readiness.RequireReadyAsync(command.Report, token);
                if (second is not null)
                {
                    await readiness.RequireReadyAsync(second, token);
                }
            },
            cancellationToken);
    }

    private static bool DescribesTheMail(
        ReportSendReadinessRequest report, StaffMailSendCommand mail, Guid contextId, long contextVersion) =>
        report.Actor.Kind == mail.Actor.Kind
        && report.Actor.SubjectId == mail.Actor.SubjectId
        && report.GenerationId == contextId
        && report.ExpectedGenerationVersion == contextVersion;

    /// <summary>
    /// The mail carries the frozen attachments in order, each under its own
    /// name or a delivery name: a generated document's ends in <c>.pdf</c>,
    /// and a Case file staff renamed keeps its own extension, each
    /// with a stem and within custody's bound.
    /// </summary>
    private static bool AttachmentsMatch(
        IReadOnlyList<StaffMailAttachment> frozen,
        IReadOnlyList<StaffMailAttachment> prepared)
    {
        return frozen.Count == prepared.Count
            && frozen.Zip(prepared).All(pair =>
                pair.First with { FileName = pair.Second.FileName } == pair.Second
                && (string.Equals(pair.First.FileName, pair.Second.FileName, StringComparison.Ordinal)
                    || DeliveryName(pair.Second.FileName, CaseReportDeliveryNaming.Extension)
                    || DeliveryName(pair.Second.FileName, Path.GetExtension(pair.First.FileName))));
    }

    private static bool DeliveryName(string name, string extension) =>
        name.Length <= CaseReportDeliveryNaming.MaximumFileNameLength
        && name.EndsWith(extension, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(name[..^extension.Length]);
}

/// <summary>
/// The failure code of a send whose attachment's version Box no longer holds:
/// it carries the version, for the sentence staff read.
/// </summary>
public static class StaffMailFailureCodes
{
    private const string RetainedVersionPrefix = "retained_version_unavailable_";

    public static string ForRetainedVersion(int version) =>
        RetainedVersionPrefix + version.ToString(CultureInfo.InvariantCulture);

    /// <summary>The version the code names, or null for any other code.</summary>
    public static int? RetainedVersion(string? failureCode) =>
        failureCode is not null
        && failureCode.StartsWith(RetainedVersionPrefix, StringComparison.Ordinal)
        && int.TryParse(
            failureCode.AsSpan(RetainedVersionPrefix.Length),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var version)
            ? version
            : null;
}

/// <summary>
/// The one staff mail send: a member of staff or the Automation Actor
/// sends from the approved mailbox under one
/// operation key. The sender must still be current at every step that
/// reaches the provider: a staff account still enabled with a casework role,
/// or the Automation client registration still enabled (its Administrator
/// kill switch). A host that composes no Automation ingress reads the
/// Automation Actor as disabled.
/// </summary>
public sealed class StaffMailSend(
    IStaffMailSendStore store,
    IApprovedStaffSendMailboxQueries mailboxes,
    IReadLogicalDocumentVersion contentReader,
    IStaffMailTransport transport,
    TimeProvider timeProvider,
    IStaffMailExecutionLock executionLock,
    IAiJobStore aiJobs,
    IConfirmAiJob confirmAiJob,
    IAutomationIngressStatusQueries? automationIngress = null) : IStaffMailSend
{
    public async Task<StaffMailOperation> SendAsync(
        StaffMailSendCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Purpose == StaffMailPurpose.CaseReport)
        {
            throw new InvalidOperationException("Case-report mail must pass the frozen report-readiness boundary.");
        }
        var operation = await SendValidatedAsync(command, _ => Task.CompletedTask, cancellationToken);
        return await CompleteDraftReplyJobAsync(command, operation, cancellationToken);
    }

    /// <summary>
    /// A reply composed on an AI draft completes its Query response job once
    /// the provider has the send: the staff act that consumes the
    /// draft is the send, as **Use repair spec** is for an Estimate job, and
    /// both make the one confirm (<see cref="AiJobConsumption"/>). Only a
    /// Submitted or Sent operation counts; a refused, cancelled or Unknown
    /// send leaves the job Draft ready, and a job that is not this message's
    /// Query response on this Case is not the send's to complete. The mail has
    /// gone whatever the ledger answers, so a refused confirm is carried on
    /// the returned operation (operator, 16 October 2026); any other failure
    /// propagates.
    /// </summary>
    private async Task<StaffMailOperation> CompleteDraftReplyJobAsync(
        StaffMailSendCommand command,
        StaffMailOperation operation,
        CancellationToken cancellationToken)
    {
        if (command.AiJobId is not { } jobId
            || operation.State is not (StaffMailState.Submitted or StaffMailState.Sent)
            || command.OriginalMessage is not { } original)
        {
            return operation;
        }
        var job = await aiJobs.GetAsync(jobId, cancellationToken);
        if (job is null
            || !AiJobPolicy.IsQueryResponseFor(job, original.RetainedMessageId, command.ContextId))
        {
            return operation;
        }
        return operation with
        {
            AiJobRefusal = await AiJobConsumption.ConfirmAsync(
                aiJobs, confirmAiJob, job, command.Actor, command.OperationKey,
                timeProvider.GetUtcNow(), cancellationToken)
        };
    }

    internal async Task<StaffMailOperation> SendValidatedAsync(
        StaffMailSendCommand command,
        Func<CancellationToken, Task> beforeSubmit,
        CancellationToken cancellationToken)
    {
        Validate(command);
        await RequireCurrentSenderAsync(command.Actor, cancellationToken);
        var hash = PayloadHash(command);
        var operation = await store.PrepareAsync(command, hash, timeProvider.GetUtcNow(), cancellationToken);
        await using var heldExecutionLock = await executionLock.AcquireAsync(
            operation.Id, cancellationToken);
        operation = await store.GetAsync(command.Actor.SubjectId, operation.Id, cancellationToken)
            ?? throw new InvalidOperationException("The prepared staff mail operation is unavailable.");
        if (operation.State is StaffMailState.Sending or StaffMailState.Submitted
            or StaffMailState.Sent or StaffMailState.Failed
            or StaffMailState.Unknown or StaffMailState.Cancelled)
        {
            return operation;
        }

        var contents = new List<(StaffMailAttachment Attachment, LogicalDocumentContent Content)>();
        try
        {
            var mailbox = await RequireMailboxAsync(command, cancellationToken);
            var attachmentCaseId = command.Purpose == StaffMailPurpose.CaseReport
                ? (await store.GetExecutionAsync(command.Actor.SubjectId, operation.Id, cancellationToken)
                        ?? throw new InvalidOperationException("The prepared staff mail execution is unavailable."))
                    .CaseId
                    ?? throw new InvalidOperationException("The report generation is not linked to an exact Case.")
                // Any other send is filed under its own Case, which the command names.
                : command.ContextId;
            contents = await OpenAttachmentsAsync(command, mailbox, attachmentCaseId, cancellationToken);
            await transport.ValidateEncodedSizeAsync(mailbox, operation, command,
                contents.Select(value => new StaffMailAttachmentContent(
                    value.Attachment, value.Content.Content)).ToArray(), cancellationToken);
            _ = await RequireCurrentSenderAndMailboxAsync(command, cancellationToken);
            var mayCreateDraft = operation.State == StaffMailState.Prepared;
            if (mayCreateDraft)
            {
                operation = await store.TransitionAsync(
                    command.Actor.SubjectId, operation.Id, operation.Version,
                    StaffMailState.DraftCreating, StaffMailAttemptStage.CreateDraft,
                    null, null, null, null, cancellationToken);
            }
            var draftResult = await CreateOrRecoverDraftAsync(
                command, operation, mailbox, mayCreateDraft, cancellationToken);
            operation = draftResult.Operation;
            var draft = draftResult.Draft;
            if (draft is null)
            {
                return operation;
            }
            operation = await store.TransitionAsync(
                command.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.DraftReady, StaffMailAttemptStage.Attach, draft.ImmutableDraftId,
                null, null, null, cancellationToken);
            foreach (var (attachment, content) in contents)
            {
                _ = await RequireCurrentSenderAndMailboxAsync(command, cancellationToken);
                await transport.AttachAsync(
                    mailbox, operation.Id, draft.ImmutableDraftId, attachment, content.Content, cancellationToken);
            }
            RequireSender(command.Actor);
            _ = await RequireMailboxAsync(command, cancellationToken);
            await beforeSubmit(cancellationToken);
            await RequireCurrentSenderAsync(command.Actor, cancellationToken);
            operation = await store.TransitionAsync(
                command.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.Sending, StaffMailAttemptStage.Send, draft.ImmutableDraftId,
                null, null, null, cancellationToken);
            var submitted = await transport.SendDraftAsync(mailbox, draft.ImmutableDraftId, cancellationToken);
            return await store.TransitionAsync(
                command.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.Submitted, StaffMailAttemptStage.ObserveSent, draft.ImmutableDraftId,
                submitted.SubmittedAtUtc, null, null, cancellationToken);
        }
        // The caller left: the operation is recorded Unknown and the
        // cancellation propagates. A timeout is not this; it is ambiguous.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkUnknownAsync(command.Actor.SubjectId, operation, CancellationToken.None);
            throw;
        }
        // A known refusal is an outcome, not a fault: the operation is
        // recorded Failed with its exact code and returned, so every caller
        // shows the failure through the same state mapping as Submitted or
        // Sent. Only an ambiguous provider outcome, recorded Unknown, is
        // thrown, as StaffMailOutcomeUnknownException carrying the operation:
        // it must be reconciled, never read as a plain failure.
        catch (StaffMailTransportRejectedException exception)
        {
            return await MarkFailedAsync(command.Actor.SubjectId, operation, exception.FailureCode, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return await MarkFailedAsync(
                command.Actor.SubjectId, operation, "staff_send_authorization_lost", cancellationToken);
        }
        catch (InvalidDataException)
        {
            return await MarkFailedAsync(command.Actor.SubjectId, operation,
                "staff_send_content_invalid", cancellationToken);
        }
        catch (ReportSendNotReadyException)
        {
            return await MarkFailedAsync(command.Actor.SubjectId, operation,
                "report_not_ready", cancellationToken);
        }
        // Attachments are opened before anything reaches the provider.
        catch (RetainedVersionUnavailableException exception)
        {
            return await MarkFailedAsync(command.Actor.SubjectId, operation,
                StaffMailFailureCodes.ForRetainedVersion(exception.Version), cancellationToken);
        }
        catch (Exception exception)
        {
            throw new StaffMailOutcomeUnknownException(
                await MarkUnknownAsync(command.Actor.SubjectId, operation, cancellationToken),
                exception);
        }
        finally
        {
            foreach (var (_, content) in contents)
            {
                await content.DisposeAsync();
            }
        }
    }

    public Task<StaffMailOperation?> GetAsync(
        ActionActor actor, Guid operationId, CancellationToken cancellationToken)
    {
        RequireSender(actor);
        return store.GetAsync(actor.SubjectId, operationId, cancellationToken);
    }

    public async Task<StaffMailOperation?> GetLatestForOriginalAsync(
        ActionActor actor, Guid retainedMessageId, CancellationToken cancellationToken)
    {
        RequireSender(actor);
        if (retainedMessageId == Guid.Empty)
        {
            throw new ArgumentException(
                "A retained message identifier is required.", nameof(retainedMessageId));
        }
        await RequireCurrentSenderAsync(actor, cancellationToken);
        return await store.GetLatestForOriginalAsync(
            actor.SubjectId, retainedMessageId, cancellationToken);
    }

    public async Task<StaffMailOperation> CancelAsync(
        ActionActor actor, Guid operationId, long expectedVersion,
        CancellationToken cancellationToken)
    {
        RequireSender(actor);
        var operation = await store.GetAsync(actor.SubjectId, operationId, cancellationToken)
            ?? throw new KeyNotFoundException("The staff mail operation was not found.");
        if (operation.State is StaffMailState.Sending or StaffMailState.Submitted or StaffMailState.Sent)
        {
            throw new InvalidOperationException("A submitted staff mail operation cannot be cancelled.");
        }
        return await store.TransitionAsync(
            actor.SubjectId, operationId, expectedVersion, StaffMailState.Cancelled,
            operation.AttemptStage, null, operation.SubmittedAtUtc,
            operation.ObservedSentAtUtc, null, cancellationToken);
    }

    private async Task<(StaffMailOperation Operation, StaffMailDraftResult? Draft)> CreateOrRecoverDraftAsync(
        StaffMailSendCommand command, StaffMailOperation operation,
        ApprovedStaffSendMailbox mailbox, bool mayCreate, CancellationToken cancellationToken)
    {
        if (mayCreate)
        {
            // A Prepared entry has not yet recorded DraftCreating, so no draft
            // carrying this operation can exist to be found.
            return (operation, await transport.CreateDraftAsync(
                mailbox, operation, command, cancellationToken));
        }
        var lookup = await transport.FindDraftAsync(mailbox, operation, cancellationToken);
        if (!string.Equals(operation.ReconciliationContinuation, lookup.Continuation,
                StringComparison.Ordinal))
        {
            operation = await store.SetReconciliationContinuationAsync(
                command.Actor.SubjectId, operation.Id, operation.Version,
                lookup.Continuation, cancellationToken);
        }
        if (!lookup.Complete)
        {
            operation = await store.TransitionAsync(
                command.Actor.SubjectId, operation.Id, operation.Version,
                StaffMailState.Unknown, StaffMailAttemptStage.CreateDraft,
                null, null, null, "staff_mail_draft_lookup_incomplete", cancellationToken);
            return (operation, null);
        }
        if (lookup.Draft is not null)
        {
            return (operation, lookup.Draft);
        }
        if (operation.State == StaffMailState.DraftReady)
        {
            throw new InvalidOperationException("The recorded draft is unavailable for reconciliation.");
        }
        if (operation.State == StaffMailState.DraftCreating)
        {
            throw new InvalidOperationException(
                "Draft creation could not be reconciled; a replacement draft was not created.");
        }
        return (operation, await transport.CreateDraftAsync(
            mailbox, operation, command, cancellationToken));
    }

    private async Task<ApprovedStaffSendMailbox> RequireCurrentSenderAndMailboxAsync(
        StaffMailSendCommand command, CancellationToken cancellationToken)
    {
        await RequireCurrentSenderAsync(command.Actor, cancellationToken);
        return await RequireMailboxAsync(command, cancellationToken);
    }

    private async Task<ApprovedStaffSendMailbox> RequireMailboxAsync(
        StaffMailSendCommand command, CancellationToken cancellationToken)
    {
        var mailbox = await mailboxes.GetAsync(command.ApprovedMailboxId, cancellationToken)
            ?? throw new UnauthorizedAccessException("The approved mailbox cannot send staff mail.");
        if (mailbox.Generation != command.ExpectedMailboxGeneration)
        {
            throw new UnauthorizedAccessException("The approved mailbox generation changed.");
        }
        return mailbox;
    }

    private async Task<List<(StaffMailAttachment Attachment, LogicalDocumentContent Content)>>
        OpenAttachmentsAsync(StaffMailSendCommand command, ApprovedStaffSendMailbox mailbox,
            Guid caseId,
            CancellationToken cancellationToken)
    {
        var result = new List<(StaffMailAttachment, LogicalDocumentContent)>();
        try
        {
            foreach (var attachment in command.Attachments)
            {
                result.Add((attachment, await contentReader.OpenAsync(
                    new(command.Actor, attachment.DocumentId, attachment.VersionId,
                        attachment.IntakeAssetId,
                        attachment.IntakeAssetId is null ? caseId : null,
                        attachment.IntakeReceiptId,
                        attachment.Sha256, attachment.ContentLength),
                    cancellationToken)));
            }
            return result;
        }
        catch
        {
            foreach (var (_, content) in result)
            {
                await content.DisposeAsync();
            }
            throw;
        }
    }

    private async Task<StaffMailOperation> MarkUnknownAsync(
        string actorSubjectId, StaffMailOperation operation, CancellationToken cancellationToken)
    {
        return await store.TransitionAsync(
            actorSubjectId, operation.Id, operation.Version, StaffMailState.Unknown,
            operation.AttemptStage, null, operation.SubmittedAtUtc,
            operation.ObservedSentAtUtc, "provider_outcome_unknown", cancellationToken);
    }

    private async Task<StaffMailOperation> MarkFailedAsync(
        string actorSubjectId, StaffMailOperation operation, string failureCode,
        CancellationToken cancellationToken)
    {
        return await store.TransitionAsync(
            actorSubjectId, operation.Id, operation.Version, StaffMailState.Failed,
            operation.AttemptStage, null, operation.SubmittedAtUtc,
            operation.ObservedSentAtUtc, failureCode, cancellationToken);
    }

    private static void Validate(StaffMailSendCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        RequireSender(command.Actor);
        if (command.ApprovedMailboxId == Guid.Empty || command.ExpectedMailboxGeneration <= 0
            || command.ContextId == Guid.Empty || command.ExpectedContextVersion <= 0
            || string.IsNullOrWhiteSpace(command.OperationKey) || command.OperationKey.Length > 100
            || string.IsNullOrWhiteSpace(command.Subject) || command.Subject.Length > 998
            || command.Body is null
            || (string.IsNullOrWhiteSpace(command.Body) && command.Attachments.Count == 0)
            || command.To.Count + command.Cc.Count == 0
            || command.Attachments.Any(value =>
                (value.DocumentId is null) != (value.VersionId is null)
                || (value.IntakeAssetId is null) != (value.IntakeReceiptId is null)
                || ((value.DocumentId is null || value.VersionId is null)
                    == (value.IntakeAssetId is null || value.IntakeReceiptId is null))
                || value.DocumentId == Guid.Empty || value.VersionId == Guid.Empty
                || value.IntakeAssetId == Guid.Empty || value.IntakeReceiptId == Guid.Empty
                || value.ContentLength <= 0
                || value.Sha256.Length != 64 || string.IsNullOrWhiteSpace(value.FileName)))
        {
            throw new ArgumentException("The staff mail command is invalid.", nameof(command));
        }
        if (command.ComposeMode == StaffMailComposeMode.New ^ command.OriginalMessage is null)
        {
            throw new ArgumentException("Reply, reply-all and forward require an original message; new mail must not name one.", nameof(command));
        }
        // A reply may leave another mailbox than the one holding the original;
        // (staff choose any send-ready mailbox); a forward carries the
        // original itself, so only its own mailbox sends it.
        if (command.ComposeMode == StaffMailComposeMode.Forward
            && command.OriginalMessage!.ApprovedMailboxId != command.ApprovedMailboxId)
        {
            throw new ArgumentException("A forward leaves from the mailbox that holds the original message.", nameof(command));
        }
        if (command.MarksQueryDone
            && (command.Purpose != StaffMailPurpose.GeneralCorrespondence
                || command.ComposeMode is not (StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll)))
        {
            throw new ArgumentException("Only a reply to Case correspondence can mark its query done.", nameof(command));
        }
        if (command.AiJobId is { } aiJobId
            && (aiJobId == Guid.Empty
                || command.Purpose != StaffMailPurpose.GeneralCorrespondence
                || command.ComposeMode is not (StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll)))
        {
            throw new ArgumentException("Only a reply to Case correspondence is composed on an AI draft.", nameof(command));
        }
        if (command.TidiesCaseCorrespondence
            && !StaffMailSendCommand.MayTidyCaseCorrespondence(command.Purpose, command.ComposeMode))
        {
            throw new ArgumentException("Only a report send, a reply to Case correspondence and a Triage outcome reply can delete case correspondence.", nameof(command));
        }
        // A report send is a reply to the instruction e-mail whenever its mailbox
        // can send (#1304), so the second report rides on either compose mode.
        if (command.SecondReport is { } second
            && (command.Purpose != StaffMailPurpose.CaseReport
                || second.ContextId == Guid.Empty
                || second.ContextId == command.ContextId
                || second.ExpectedContextVersion <= 0))
        {
            throw new ArgumentException("Only a Case report send carries a second, distinct report.", nameof(command));
        }
    }

    /// <summary>
    /// Staff mail is sent by a casework actor: a member of staff or the
    /// Automation Actor. The system worker and a Principal never
    /// send it.
    /// </summary>
    private static void RequireSender(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (actor.Kind is not (ActorKind.Staff or ActorKind.Automation))
            throw new StaffAuthorizationException(StaffAccessRight.PerformCasework);
    }

    /// <summary>
    /// The sender is still current: a staff account still enabled with a
    /// casework role, or the Automation client registration still enabled, or
    /// both for a member of staff sending through their connector.
    /// Either refusal is an <see cref="UnauthorizedAccessException"/>, so a
    /// send already under way records <c>staff_send_authorization_lost</c>.
    /// </summary>
    private async Task RequireCurrentSenderAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        if ((actor.Kind == ActorKind.Automation || actor.ViaConnector)
            && (automationIngress is null || !await automationIngress.IsEnabledAsync(cancellationToken)))
        {
            throw new UnauthorizedAccessException("The Automation client registration is disabled.");
        }
        if (actor.Kind == ActorKind.Staff)
        {
            await store.RequireCurrentStaffAsync(actor.SubjectId, cancellationToken);
        }
    }

    private static string PayloadHash(StaffMailSendCommand command)
    {
        var json = JsonSerializer.Serialize(command, JsonSerializerOptions.Web);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }
}
