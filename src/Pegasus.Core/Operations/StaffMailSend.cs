using System.Text.Json.Serialization;
using Pegasus.Core.AiWork;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;

namespace Pegasus.Core.Operations;

public enum StaffMailPurpose { CaseReport, GeneralCorrespondence, TriageChaser, TriageOutcomeReply, CaseChaser, PhotoLink }
public enum StaffMailComposeMode { New, Reply, ReplyAll, Forward }
public enum StaffMailState { Prepared, DraftCreating, DraftReady, Sending, Submitted, Sent, Failed, Unknown, Cancelled }
public enum StaffMailAttemptStage { CreateDraft, Attach, Send, ObserveSent }

public sealed record StaffMailRecipient(string Address, string? DisplayName);
public sealed record StaffMailOriginalMessage(
    Guid RetainedMessageId, Guid ApprovedMailboxId, string ImmutableMessageId,
    string? InternetMessageId, string? ConversationId);
public sealed record StaffMailAttachment(
    Guid? DocumentId, Guid? VersionId, string Sha256, long ContentLength,
    string FileName, string MediaType,
    Guid? IntakeAssetId = null, Guid? IntakeReceiptId = null);
public static class StaffMailCorrelationHeaders
{
    public const string OperationId = "X-Pegasus-Operation-Id";
    public const string MailboxId = "X-Pegasus-Mailbox-Id";
    public const string MailboxGeneration = "X-Pegasus-Mailbox-Generation";
    public const string PayloadSha256 = "X-Pegasus-Payload-Sha256";

    /// <summary>
    /// The domain of the Message-ID Pegasus assigns to every staff send:
    /// <c>&lt;{operationId:N}@pegasus.invalid&gt;</c>. The provider keeps the
    /// Message-ID on the Sent item where it drops the custom X- headers, so
    /// the Sent-evidence poll reads the operation from either.
    /// </summary>
    public const string MessageIdDomain = "pegasus.invalid";

    public static string MessageId(Guid operationId) => $"{operationId:N}@{MessageIdDomain}";

    /// <summary>
    /// The operation a Message-ID names, or null when it is not one Pegasus
    /// assigned. Accepts the bare and the angle-bracketed form.
    /// </summary>
    public static Guid? TryReadOperationId(string? messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return null;
        }
        var value = messageId.Trim().TrimStart('<').TrimEnd('>');
        var suffix = "@" + MessageIdDomain;
        if (!value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var local = value[..^suffix.Length];
        return local.Length == 32
            && Guid.TryParseExact(local, "N", out var operationId)
            && operationId != Guid.Empty
                ? operationId
                : null;
    }
}
/// <summary>
/// One staff send. <paramref name="MarksQueryDone"/> is the composer's
/// "Mark query done" tick on a reply to a message that holds an open query
/// (operator, 27 October 2026): that message's query is marked done when the
/// Sent item is observed. It is left out of the payload hash while false so a
/// plain send's replay key is unchanged.
/// <paramref name="SecondReport"/> is the other work's report a Case report
/// send also carries on an Inspection + Audit Case (operator, 12 October
/// 2026); it is left out of the payload hash while absent, for the same
/// reason. <paramref name="AiJobId"/> is the Draft ready Query response job
/// whose draft the reply was composed on: a send that the provider
/// accepts completes that job, as **Use repair spec** completes an Estimate
/// job. It is left out of the payload hash while absent, for the same reason.
/// <paramref name="TidiesCaseCorrespondence"/> is the **Delete case
/// correspondence** tick of Send report, a query reply and the Triage
/// outcome reply: once
/// the Sent item is observed, the Worker moves the Case's received e-mails to
/// Deleted Items. It is left out of the payload hash while false, for the
/// same reason.
/// </summary>
public sealed record StaffMailSendCommand(
    ActionActor Actor, Guid ApprovedMailboxId, long ExpectedMailboxGeneration,
    StaffMailPurpose Purpose, Guid ContextId, long ExpectedContextVersion,
    StaffMailComposeMode ComposeMode, StaffMailOriginalMessage? OriginalMessage,
    IReadOnlyList<StaffMailRecipient> To, IReadOnlyList<StaffMailRecipient> Cc,
    string Subject, string Body, IReadOnlyList<StaffMailAttachment> Attachments,
    string OperationKey,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool MarksQueryDone = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    StaffMailSecondReport? SecondReport = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? AiJobId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool TidiesCaseCorrespondence = false)
{
    /// <summary>
    /// Whether a send of this purpose and compose mode may carry the Delete
    /// case correspondence tick: a report send, a reply or reply-all to
    /// Case correspondence, and the Triage outcome reply. A chaser, a forward
    /// and a photo link never do.
    /// </summary>
    public static bool MayTidyCaseCorrespondence(StaffMailPurpose purpose, StaffMailComposeMode mode) =>
        purpose switch
        {
            StaffMailPurpose.CaseReport or StaffMailPurpose.TriageOutcomeReply => true,
            StaffMailPurpose.GeneralCorrespondence =>
                mode is StaffMailComposeMode.Reply or StaffMailComposeMode.ReplyAll,
            _ => false
        };

    /// <summary>
    /// What a report send records with its operation; null for every other
    /// purpose, and then left out of the payload hash like the two above.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReportDispatchRecord? ReportDispatch { get; init; }
}

/// <summary>
/// The second report generation one Case report send carries, at the version
/// the send froze: the other work's report of an Inspection + Audit Case.
/// </summary>
public sealed record StaffMailSecondReport(Guid ContextId, long ExpectedContextVersion);

/// <summary>
/// A Case report send: the mail and the readiness of each report it carries,
/// the second only when the mail carries the other work's report too.
/// </summary>
public sealed record StaffReportSendCommand(
    StaffMailSendCommand Mail, ReportSendReadinessRequest Report,
    ReportSendReadinessRequest? SecondReport = null);
public sealed record StaffMailOperation(
    Guid Id, StaffMailState State, StaffMailAttemptStage? AttemptStage, long Version,
    DateTimeOffset PreparedAtUtc, DateTimeOffset? SubmittedAtUtc,
    DateTimeOffset? ObservedSentAtUtc, string? FailureCode,
    Guid ApprovedMailboxId, long MailboxGeneration, string PayloadHash,
    DateTimeOffset? AttemptRequestedAtUtc, DateTimeOffset? UploadSessionExpiresAtUtc,
    StaffMailPurpose Purpose, Guid ContextId, long ExpectedContextVersion,
    Guid? OriginalRetainedMessageId,
    string? ReconciliationContinuation = null,
    string? DraftImmutableId = null)
{
    /// <summary>
    /// Why the AI draft job a reply was composed on was left as it was once
    /// the mail had gone. Set only on the
    /// operation a send returns, never stored; null when the send completed
    /// the job or named none.
    /// </summary>
    public AiJobConfirmRefusal? AiJobRefusal { get; init; }

    /// <summary>
    /// The file names a Case report send's e-mail carries, in order.
    /// Set only on the operation a report send returns, never stored; null
    /// for every other send.
    /// </summary>
    public IReadOnlyList<string>? AttachmentFileNames { get; init; }
}

public interface IStaffMailSend
{
    Task<StaffMailOperation> SendAsync(StaffMailSendCommand command, CancellationToken cancellationToken);
    Task<StaffMailOperation?> GetAsync(ActionActor actor, Guid operationId, CancellationToken cancellationToken);
    Task<StaffMailOperation?> GetLatestForOriginalAsync(
        ActionActor actor, Guid retainedMessageId, CancellationToken cancellationToken);
    Task<StaffMailOperation> CancelAsync(ActionActor actor, Guid operationId,
        long expectedVersion, CancellationToken cancellationToken);
}
public interface IStaffReportSend
{
    Task<StaffMailOperation> SendAsync(StaffReportSendCommand command, CancellationToken cancellationToken);
}
