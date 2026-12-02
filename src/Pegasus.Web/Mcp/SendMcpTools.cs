using System.ComponentModel;
using System.Net.Mail;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Reports;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Web.Presentation;

namespace Pegasus.Web.Mcp;

internal sealed record ReportSendToolResult(
    [property: Description("The Case the report was sent for.")] Guid CaseId,
    [property: Description("current or inspection: the work whose report was sent.")] string Work,
    [property: Description("The report generation sent.")] Guid GenerationId,
    [property: Description("The send operation; replaying the same operation key returns it.")] Guid OperationId,
    [property: Description("The send state: Submitted once the provider accepted it, Sent once the Sent item is observed, Failed with failureCode, Unknown when the provider outcome is not known (never resend; replay the key), or an in-flight state.")] string State,
    [property: Description("Why a Failed or Unknown send stopped, as recorded.")] string? FailureCode,
    [property: Description("The Case version after the send.")] long CaseVersion,
    [property: Description("The Case's lifecycle state after the send.")] string CaseState,
    string OperationKey,
    [property: Description("The other work's report generation the same e-mail carried, when otherReport was asked for.")] Guid? OtherGenerationId = null,
    [property: Description("The file names the e-mail carries, in order: the report and the companion documents attached, the filed estimates the Principal's rules attach, then the other work's report and its documents when otherReport was asked for. Report what was sent from this list, not from what was asked for.")] IReadOnlyList<string>? Attachments = null);

internal sealed record MailSendToolResult(
    [property: Description("The send operation; replaying the same operation key with the same content returns it.")] Guid OperationId,
    [property: Description("chaser, reply, reply_all, forward or triage_reply.")] string Mode,
    [property: Description("What the send is recorded as: GeneralCorrespondence, CaseChaser, TriageChaser or TriageOutcomeReply.")] string Purpose,
    [property: Description("The send state: Submitted once the provider accepted it, Sent once the Sent item is observed, Failed with failureCode, Unknown when the provider outcome is not known (never resend; replay the key), or an in-flight state.")] string State,
    [property: Description("Why a Failed or Unknown send stopped, as recorded.")] string? FailureCode,
    [property: Description("The Case the mail is filed against (the Triage Case for triage_reply).")] Guid CaseId,
    [property: Description("The retained message answered or forwarded; null for a chaser sent as a new message.")] Guid? MessageId,
    string OperationKey,
    string? AiJobNotCompleted = null);

/// <summary>
/// Outward sending for the Automation Actor behind its own <c>automation.send</c> scope so a grant can
/// hold casework without sending. Each tool calls the command the staff page
/// calls: the report send of the Case page's Send report
/// (<see cref="ISendCaseReport"/>), and the staff mail send of Send chaser,
/// the message page's Reply, Reply all and Forward, and the Triage Case's
/// reply (<see cref="IStaffMailSend"/>). Mail leaves the same approved
/// mailbox a staff send would, and the send is recorded as the Automation
/// Actor's.
/// </summary>
[McpServerToolType]
internal sealed class SendMcpTools(
    ISendCaseReport sendCaseReport,
    ICaseReportGenerationStore reportGenerations,
    CaseReportActs reportActs,
    IGetCaseHeader getCaseHeader,
    ISearchCases searchCases,
    ICaseWorkflowQueries workflowQueries,
    IStaffMailSend staffMailSend,
    IStaffMailAttachmentResolver attachmentResolver,
    IApprovedMailboxStore approvedMailboxes,
    ResolveCaseMailSender senders,
    ICaseInstructionEmailQueries caseSendFrom,
    GetRetainedMail getRetainedMail,
    IGetTriage getTriage,
    ICaseQueryStore caseQueries,
    AutomationMcpAuditor auditor,
    OneCommandEdit leases,
    ILogger<SendMcpTools> logger)
{
    private static readonly string[] Modes = ["chaser", "reply", "reply_all", "forward", "triage_reply"];

    [McpServerTool(
        Name = "pegasus_report_send",
        Title = "Send case report",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Sends a Case's generated report to the Principal, as Send report on the Case page does: the work's current confirmed generation (or generationId), the reviewed To and Cc recipients, the companion documents chosen and the covering message. It is a reply to the Case's instruction e-mail; a Case with no instruction e-mail to reply to sends a new message. It leaves from the Outgoing mailbox named by fromMailbox; a reply from another mailbox than the one holding the e-mail is sent as a new message. A Collision Engineers staff forward held in instructions@ is answered as though the original had arrived directly, to the original sender. The Principal's report sending rules apply as on the Case page; this tool ticks no hold and overrides no Stop, so a send the rules hold or stop is refused. The report attaches under its delivery name. The Case must be open in a state its report can be sent in. On a Case that has its Audit, otherReport also attaches the other work's current confirmed report (the Inspection report beside the Audit's, or the Audit's beside the Inspection's) to the same e-mail, under its own delivery name, as the Case page's send form offers it. Needs automation.send and the expected case version. The result is the send's state and attachments, the file names the e-mail carries: report what was sent from attachments, not from what was asked for. Submitted is accepted, not yet Sent; Unknown must never be resent, replay the same operation key instead. An accepted send of a Garage authorisation and invoice Audit's initial report puts the Case on hold awaiting the repair invoice, in the sender's name.")]
    public async Task<ReportSendToolResult> SendReportAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.ExpectedCaseVersion)] long expectedVersion,
        [Description("Caller idempotency key prefixed 'mcp:'; replaying the same key returns the same send without sending again.")] string operationKey,
        [Description("The covering message sent with the report, as written (plain text, line breaks kept).")] string coveringMessage,
        [Description("current (the default; the Audit once a Case has one) or inspection (the Inspection report of a Case that has its Audit).")] string? work = null,
        [Description("The confirmed generation to send (pegasus_report_list); omit for the work's current generation. Only the work's current generation is sendable.")] Guid? generationId = null,
        [Description("The generation version the caller observed; omit to send the generation as it stands now.")] long? expectedGenerationVersion = null,
        [Description("To recipients, plain e-mail addresses; omit both to and cc for the Principal's suggested recipients.")] string[]? to = null,
        [Description("Cc recipients, plain e-mail addresses. An address also in To is sent once, in To.")] string[]? cc = null,
        [Description("The companion documents to attach beside the report: FeeNote, PrincipalInvoice, RepairSpecification and/or ImagePack. Each must be confirmed on the generation. Omit for every confirmed document the generation holds, the fee note included; an empty list sends the report alone, with any companion the Principal requires.")] string[]? attach = null,
        [Description("true to send the other work's current confirmed report in the same e-mail; only on a Case that has its Audit.")] bool? otherReport = null,
        [Description("The other report's companion documents, as attach takes them; omit for every confirmed document its generation holds, or give an empty list for its report alone. Read only with otherReport.")] string[]? otherAttach = null,
        [Description("Edit lease token from pegasus_edit_begin for multi-step work, presented on every write until pegasus_edit_end; omit it and the tool holds the lease for this one send.")] string? editLeaseToken = null,
        [Description("The address of the Outgoing approved mailbox to send from; omit for the default: the approved mailbox the instruction e-mail arrived in (for a staff forward held in instructions@, the mailbox that forwarded it), else the Principal's Send from.")] string? fromMailbox = null,
        [Description("The e-mail's subject, as the Case page's Subject field takes it: a subject other than the derived one is at most 500 characters, and a line break becomes a space; omit for the derived subject: Re: and the instruction's subject, else the registration and Report.")] string? subject = null,
        [Description("Names for this report's documents in the send, keyed by kind (AssessmentReport, FeeNote, PrincipalInvoice, RepairSpecification, ImagePack), each ending in .pdf and at most 120 characters with it; a character no file name can hold becomes _. A kind not named, or named blank, attaches under its delivery name. The Case's files are named by caseDocumentNames; a document given a name another attachment of the send already carries is numbered, as Name (2).pdf.")] Dictionary<string, string>? attachmentNames = null,
        [Description("Names for the other report's documents, as attachmentNames takes them. Read only with otherReport.")] Dictionary<string, string>? otherAttachmentNames = null,
        [Description("true to move the Case's received e-mails to Deleted Items once the Sent item is observed, as the send form's Delete case correspondence tick does. The move is recoverable and leaves Pegasus's copies, links and history as they are.")] bool deleteCaseCorrespondence = false,
        [Description("The occurrence identifiers of offered Case files to attach as well: the Case's confirmed External estimates and Repair invoices that the Principal's report sending rules offer, and on an initial report's send the Case's confirmed CE estimates. Only the files named are attached. An identifier that is not offered is refused.")] Guid[]? caseDocumentIds = null,
        [Description("Names for the Case's files the send attaches, the filed estimates the Principal's rules attach and the offered files in caseDocumentIds, keyed by occurrence identifier. Each keeps the file's own extension (.pdf, .jpg, .docx and so on) and is at most 120 characters with it; a character no file name can hold becomes _. A file not named, or named blank, attaches under its filed name, and a name for a file the send does not attach is not used. A renamed file given a name another attachment already carries is numbered, as Name (2).pdf.")] Dictionary<string, string>? caseDocumentNames = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_report_send",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var actor = context.Actor;
                var selector = ReportMcpTools.ParseWork(work);
                var kinds = ParseAttach(attach);
                var names = ParseAttachmentNames(attachmentNames);
                var fileNames = ParseCaseDocumentNames(caseDocumentNames);
                ReportRecipientReview? review = to is null && cc is null
                    ? null
                    : new(
                        Recipients(to, "To").Select(recipient => recipient.Address).ToArray(),
                        Recipients(cc, "Cc").Select(recipient => recipient.Address).ToArray());
                await RequireReportSendableAsync(actor, caseId, cancellationToken);
                // With no mailbox named, the send itself takes the default.
                var from = fromMailbox is null
                    ? null
                    : Named((await senders.OptionsAsync(caseId, cancellationToken)).Mailboxes, fromMailbox);
                var requested = generationId is { } named
                    ? AutomationMcpErrors.RequireId(named, "generation identifier")
                    : (Guid?)null;
                var generation = requested is { } wanted
                    ? (await reportGenerations.ListAsync(actor, caseId, selector, cancellationToken))
                        .FirstOrDefault(item => item.Id == wanted)
                        ?? throw new McpException("The generation is not a report generation of this work.")
                    : await reportGenerations.GetCurrentAsync(actor, caseId, selector, cancellationToken)
                        ?? throw new McpException("The work has no report generation to send; generate the report first.");
                SecondCaseReport? second = null;
                if (otherReport == true)
                {
                    var otherSelector = selector == CaseWorkSelector.Primary
                        ? CaseWorkSelector.Current
                        : CaseWorkSelector.Primary;
                    var other = await reportGenerations.GetCurrentAsync(actor, caseId, otherSelector, cancellationToken);
                    if (other is null || other.Id == generation.Id)
                    {
                        throw new McpException("The Case has no other work's report to send; otherReport needs a Case that has its Audit and the other work's generated report.");
                    }
                    second = new(other.Id, other.Version, ParseAttach(otherAttach), ParseAttachmentNames(otherAttachmentNames));
                }

                StaffMailOperation operation;
                try
                {
                    operation = await leases.RunCaseAsync(
                        caseId,
                        expectedVersion,
                        editLeaseToken,
                        actor,
                        key,
                        token => sendCaseReport.ExecuteAsync(
                            new(
                                actor,
                                caseId,
                                expectedVersion,
                                token,
                                generation.Id,
                                expectedGenerationVersion ?? generation.Version,
                                key,
                                coveringMessage,
                                review,
                                kinds,
                                selector,
                                from?.Id,
                                second,
                                Subject: subject,
                                AttachmentNames: names,
                                TidiesCaseCorrespondence: deleteCaseCorrespondence,
                                // Offered Case files, refused unless offered,
                                // and the names given the Case's files.
                                OfferedFileIds: caseDocumentIds,
                                CaseFileNames: fileNames),
                            cancellationToken),
                        cancellationToken);
                }
                catch (StaffMailOutcomeUnknownException unknown)
                {
                    // Recorded Unknown: answered as a returned Unknown is.
                    operation = OutcomeUnknown(unknown);
                }
                catch (KeyNotFoundException)
                {
                    throw new McpException("The case was not found.");
                }

                var workflow = await workflowQueries.GetAsync(caseId, cancellationToken)
                    ?? throw new McpException("The case was not found.");
                return new ReportSendToolResult(
                    caseId,
                    ReportMcpTools.WorkName(selector),
                    generation.Id,
                    operation.Id,
                    operation.State.ToString(),
                    operation.FailureCode,
                    workflow.Version,
                    workflow.State.ToString(),
                    key,
                    second?.GenerationId,
                    operation.AttachmentFileNames ?? []);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_mail_send",
        Title = "Send e-mail",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true)]
    [Description("Sends e-mail as staff do, filed against a Case. mode chaser is the Case's Send chaser, recorded as a chase once it is Sent: a reply to the Case's instruction e-mail, or, for a Case with no instruction e-mail to reply to, a new message; it goes to the To and Cc given. reply, reply_all and forward answer one retained message (messageId from pegasus_mail_list): reply goes to its Reply-To or sender and reply_all adds its other recipients, so neither takes to or cc; forward takes to and cc and leaves from the approved mailbox that holds the message. Every other send leaves from the Outgoing mailbox named by fromMailbox; a reply from another mailbox than the one holding the e-mail is sent as a new message. A Collision Engineers staff forward held in instructions@ is answered as though the original had arrived directly, to the original sender. triage_reply is the Triage Case's reply to the e-mail the Triage was opened from: the chaser until the outcome is recorded, the outcome reply once Completed, none once Cancelled. Needs automation.send, the expected version and a mcp:-prefixed operation key; replaying the key with the same content returns the same send. The result is the send's state: Submitted is accepted, not yet Sent; Unknown must never be resent.")]
    public async Task<MailSendToolResult> SendMailAsync(
        [Description("chaser, reply, reply_all, forward or triage_reply.")] string mode,
        [Description("The Case the mail is filed against: an instruction Case (pegasus_case_search) for chaser, reply, reply_all and forward; the Triage Case (pegasus_triage_list) for triage_reply.")] Guid caseId,
        [Description("The version the caller observed: the Case's version for chaser, reply, reply_all and forward; the Triage version for triage_reply. A stale value fails closed.")] long expectedVersion,
        [Description("The subject, sent as written.")] string subject,
        [Description("The message body, plain text, sent as written.")] string body,
        [Description(AutomationToolText.OperationKey)] string operationKey,
        [Description("reply, reply_all and forward: the retained message answered or forwarded (pegasus_mail_list).")] Guid? messageId = null,
        [Description("To recipients, plain e-mail addresses: required for chaser and forward; triage_reply defaults to the original sender; reply and reply_all take none.")] string[]? to = null,
        [Description("Cc recipients, plain e-mail addresses: chaser, forward and triage_reply only.")] string[]? cc = null,
        [Description("Not for forward. The address of the Outgoing approved mailbox to send from; omit for the default: the approved mailbox the e-mail answered arrived in (for a staff forward held in instructions@, the mailbox that forwarded it), else the Principal's Send from.")] string? fromMailbox = null,
        [Description("Files to attach: Case document version ids (documentVersionId from pegasus_case_get), or for triage_reply the origin item's assetIds (pegasus_intake_get).")] Guid[]? attachments = null,
        [Description("reply and reply_all only: mark the replied message's open query done once the Sent item is observed, as the composer's Mark query done tick does.")] bool markQueryDone = false,
        [Description("reply and reply_all only: the Draft ready QueryResponse job (pegasus_ai_job_list) whose draft this reply was composed on; an accepted send completes it, as the staff composer's Send does. A job that is not that message's Draft ready reply is left as it is.")] Guid? aiJobId = null,
        [Description("reply, reply_all and triage_reply only: true to move the Case's received e-mails to Deleted Items once the Sent item is observed, as the composer's Delete case correspondence tick does. A reply takes it only when the message holds an open query on the Case; triage_reply only for the outcome reply, not the chaser. The move is recoverable and leaves Pegasus's copies, links and history as they are.")] bool deleteCaseCorrespondence = false,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_mail_send",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var verb = mode?.Trim() ?? string.Empty;
                if (!Modes.Contains(verb, StringComparer.Ordinal))
                {
                    throw new McpException("The mode must be one of: " + string.Join(", ", Modes) + ".");
                }
                if (string.IsNullOrWhiteSpace(subject))
                {
                    throw new McpException("A subject is required.");
                }
                if (string.IsNullOrWhiteSpace(body))
                {
                    throw new McpException("A message body is required.");
                }
                if (fromMailbox is not null && verb == "forward")
                {
                    throw new McpException("fromMailbox does not apply to forward, which leaves from the mailbox that holds the message.");
                }
                if (messageId is not null && verb is "chaser" or "triage_reply")
                {
                    throw new McpException($"{verb} takes no messageId.");
                }
                if (markQueryDone && verb is not ("reply" or "reply_all"))
                {
                    throw new McpException("markQueryDone applies to reply and reply_all only.");
                }
                if (aiJobId is not null && verb is not ("reply" or "reply_all"))
                {
                    throw new McpException("aiJobId applies to reply and reply_all only.");
                }
                if (deleteCaseCorrespondence && verb is not ("reply" or "reply_all" or "triage_reply"))
                {
                    throw new McpException("deleteCaseCorrespondence applies to reply, reply_all and triage_reply only.");
                }

                var (command, message) = verb switch
                {
                    "chaser" => await ChaserAsync(
                        context.Actor, caseId, expectedVersion, to, cc, fromMailbox, attachments, cancellationToken),
                    "triage_reply" => await TriageReplyAsync(
                        context.Actor, caseId, expectedVersion, to, cc, fromMailbox, attachments, cancellationToken),
                    _ => await RetainedReplyAsync(
                        context.Actor, verb, caseId, expectedVersion, messageId, to, cc, fromMailbox, attachments, cancellationToken),
                };

                // The tick is taken where the composers offer it: a reply to a
                // message that holds an open query on the Case, and the outcome reply.
                if (deleteCaseCorrespondence && command is not null)
                {
                    if (command.Purpose == StaffMailPurpose.TriageChaser)
                    {
                        throw new McpException("deleteCaseCorrespondence applies to the Triage outcome reply, not the chaser.");
                    }
                    if (command.Purpose == StaffMailPurpose.GeneralCorrespondence
                        && !(message is { } replied
                            && await CaseQueryRules.HoldsOpenQueryAsync(
                                caseQueries, command.ContextId, replied, cancellationToken)))
                    {
                        throw new McpException("deleteCaseCorrespondence applies to a reply to a message that holds an open query on the Case.");
                    }
                }

                StaffMailOperation operation;
                if (command is null)
                {
                    // The outcome reply for this completion is already Sent.
                    operation = message is { } answered
                        ? await staffMailSend.GetLatestForOriginalAsync(context.Actor, answered, cancellationToken)
                            ?? throw new McpException("The outcome reply has already been sent.")
                        : throw new McpException("The outcome reply has already been sent.");
                }
                else
                {
                    try
                    {
                        operation = await staffMailSend.SendAsync(
                            command with
                            {
                                Subject = subject.Trim(),
                                Body = body.Trim(),
                                OperationKey = key,
                                MarksQueryDone = markQueryDone,
                                TidiesCaseCorrespondence = deleteCaseCorrespondence,
                                AiJobId = aiJobId is { } cited
                                    ? AutomationMcpErrors.RequireId(cited, "AI job identifier")
                                    : null,
                            },
                            cancellationToken);
                    }
                    catch (StaffMailOutcomeUnknownException unknown)
                    {
                        // Recorded Unknown: answered as a returned Unknown is.
                        operation = OutcomeUnknown(unknown);
                    }
                }
                return new MailSendToolResult(
                    operation.Id,
                    verb,
                    operation.Purpose.ToString(),
                    operation.State.ToString(),
                    operation.FailureCode,
                    caseId,
                    message,
                    key,
                    operation.AiJobRefusal is { } refusal
                        ? OperatorLabels.QueryResponseJobs.NotCompleted(refusal)
                        : null);
            },
            cancellationToken);
    }

    /// <summary>
    /// A send the engine recorded Unknown and threw: its fault is
    /// logged, and the tool answers the Unknown operation as it answers a
    /// returned one, never as a failed call.
    /// </summary>
    private StaffMailOperation OutcomeUnknown(StaffMailOutcomeUnknownException unknown)
    {
        Pegasus.Web.Pages.Mail.StaffMailSendLog.OutcomeUnknown(
            logger, unknown.Operation.Id, unknown.Operation.ApprovedMailboxId, unknown);
        return unknown.Operation;
    }

    /// <summary>
    /// Send chaser's send: a reply to the Case's instruction e-mail, or a new
    /// message when there is none to reply to, from the named Outgoing
    /// mailbox or else the default (<see cref="ResolveCaseMailSender"/>).
    /// </summary>
    private async Task<(StaffMailSendCommand? Command, Guid? MessageId)> ChaserAsync(
        ActionActor actor,
        Guid caseId,
        long expectedVersion,
        string[]? to,
        string[]? cc,
        string? fromMailbox,
        Guid[]? attachments,
        CancellationToken cancellationToken)
    {
        var recipients = Recipients(to, "To");
        if (recipients.Length == 0)
        {
            throw new McpException("At least one To recipient is required.");
        }
        var header = await RequireCorrespondenceCaseAsync(actor, caseId, expectedVersion, cancellationToken);
        var options = await senders.OptionsAsync(header.Summary.CaseId, cancellationToken);
        var sender = (fromMailbox is null ? options.Default : options.Sender(Named(options.Mailboxes, fromMailbox).Id))
            ?? throw new McpException(new CaseMailSenderRequiredException().Message);
        return (
            new(
                actor,
                sender.Mailbox.Id,
                sender.Mailbox.Generation,
                StaffMailPurpose.CaseChaser,
                header.Summary.CaseId,
                header.Workflow.Version,
                sender.Mode,
                sender.ReplyTo?.Original,
                recipients,
                Recipients(cc, "Cc"),
                Subject: string.Empty,
                Body: string.Empty,
                await CaseAttachmentsAsync(actor, header.Summary.CaseId, attachments, cancellationToken),
                OperationKey: string.Empty),
            sender.ReplyTo?.RetainedMessageId);
    }

    /// <summary>The send-ready Outgoing mailbox among <paramref name="sending"/> at <paramref name="address"/>.</summary>
    private static ApprovedMailbox Named(IReadOnlyList<ApprovedMailbox> sending, string address) =>
        sending.SingleOrDefault(mailbox =>
            string.Equals(mailbox.Address, address.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new McpException("fromMailbox is not an Outgoing approved mailbox.");

    /// <summary>
    /// The mailbox a reply leaves from: the Outgoing mailbox
    /// <paramref name="address"/> names, else the default, which is the
    /// Principal's Send from of <paramref name="caseId"/>'s Case when no other
    /// mailbox is; null when no mailbox can answer.
    /// </summary>
    private async Task<ApprovedMailbox?> AnswerFromAsync(
        StaffMailAnswer answer, string? address, Guid? caseId, CancellationToken cancellationToken)
    {
        if (!answer.CanSend)
        {
            return null;
        }
        if (address is not null)
        {
            return Named(answer.Choices, address);
        }
        return (await answer.OrSendFromAsync(caseSendFrom, caseId, cancellationToken)).Default
            ?? throw new McpException(new CaseMailSenderRequiredException().Message);
    }

    /// <summary>The message page's Reply, Reply all or Forward of one retained message.</summary>
    private async Task<(StaffMailSendCommand? Command, Guid? MessageId)> RetainedReplyAsync(
        ActionActor actor,
        string verb,
        Guid caseId,
        long expectedVersion,
        Guid? messageId,
        string[]? to,
        string[]? cc,
        string? fromMailbox,
        Guid[]? attachments,
        CancellationToken cancellationToken)
    {
        var id = messageId is { } named
            ? AutomationMcpErrors.RequireId(named, "retained message identifier")
            : throw new McpException($"{verb} needs messageId.");
        var mode = verb switch
        {
            "reply" => StaffMailComposeMode.Reply,
            "reply_all" => StaffMailComposeMode.ReplyAll,
            _ => StaffMailComposeMode.Forward,
        };
        if (mode != StaffMailComposeMode.Forward && (to is not null || cc is not null))
        {
            throw new McpException($"{verb} goes to the message's own recipients and takes no to or cc.");
        }

        var detail = await getRetainedMail.ExecuteAsync(actor, id, cancellationToken)
            ?? throw new McpException("The retained message was not found.");
        var (holding, answer) = await StaffMailAnswer.ForMessageAsync(detail, approvedMailboxes, cancellationToken);
        var mailbox = (mode == StaffMailComposeMode.Forward
                ? holding
                : await AnswerFromAsync(answer, fromMailbox, detail.Summary.CaseId, cancellationToken))
            ?? throw new McpException("Correspondence is unavailable for this message: no send-ready approved mailbox can answer it.");
        var (toRecipients, ccRecipients) = mode switch
        {
            StaffMailComposeMode.Reply => StaffMailReplyRecipients.Reply(detail),
            StaffMailComposeMode.ReplyAll => StaffMailReplyRecipients.ReplyAll(detail, mailbox.Address),
            _ => (Recipients(to, "To"), Recipients(cc, "Cc")),
        };
        if (toRecipients.Length == 0)
        {
            throw new McpException(mode == StaffMailComposeMode.Forward
                ? "At least one To recipient is required."
                : "The message has no address to reply to.");
        }

        var header = await RequireCorrespondenceCaseAsync(actor, caseId, expectedVersion, cancellationToken);
        return (
            new(
                actor,
                mailbox.Id,
                mailbox.Generation,
                StaffMailPurpose.GeneralCorrespondence,
                header.Summary.CaseId,
                header.Workflow.Version,
                mode,
                new(
                    detail.Summary.Id,
                    detail.Summary.MailboxId,
                    detail.ImmutableMessageId,
                    detail.InternetMessageId,
                    detail.ConversationId),
                toRecipients,
                ccRecipients,
                Subject: string.Empty,
                Body: string.Empty,
                await CaseAttachmentsAsync(actor, header.Summary.CaseId, attachments, cancellationToken),
                OperationKey: string.Empty),
            detail.Summary.Id);
    }

    /// <summary>
    /// The Triage Case's reply to its origin e-mail: the chaser until the
    /// outcome is recorded, Reply with outcome once Completed. A command of
    /// null means the outcome reply of the current completion is already Sent,
    /// which a repeated call reads back rather than sending twice.
    /// </summary>
    private async Task<(StaffMailSendCommand? Command, Guid? MessageId)> TriageReplyAsync(
        ActionActor actor,
        Guid caseId,
        long expectedVersion,
        string[]? to,
        string[]? cc,
        string? fromMailbox,
        Guid[]? attachments,
        CancellationToken cancellationToken)
    {
        var triage = await getTriage.ExecuteAsync(new(caseId, actor), cancellationToken)
            ?? throw new McpException("The Triage record was not found.");
        if (triage.Record.Origin is not { } origin
            || origin.SourceIdentity.Channel != IntakeSourceChannel.Mailbox)
        {
            throw new McpException("A Triage reply answers the e-mail the Triage was opened from; this Triage has none.");
        }
        if (TriageLifecycleRules.ReplyPurpose(triage.Record.State) is not { } purpose)
        {
            throw new McpException("A cancelled Triage takes no reply.");
        }

        var detail = await getRetainedMail.ExecuteByOriginReceiptAsync(actor, origin.ReceiptId, cancellationToken)
            ?? throw new McpException("The Triage's originating retained message was not found.");
        if (TriageLifecycleRules.OutcomeReplySent(triage))
        {
            return (null, detail.Summary.Id);
        }
        if (triage.Record.Version != expectedVersion)
        {
            throw new McpException(
                $"Refused: the Triage changed since it was read. It is at version {triage.Record.Version}, not {expectedVersion}; reload it with pegasus_triage_get.");
        }

        var answer = (await StaffMailAnswer.ForMessageAsync(detail, approvedMailboxes, cancellationToken)).Reply;
        var mailbox = await AnswerFromAsync(answer, fromMailbox, triage.Record.CaseId, cancellationToken)
            ?? throw new McpException("No approved mailbox with staff send capability is available for this origin.");
        var toRecipients = Recipients(to, "To");
        if (toRecipients.Length == 0)
        {
            toRecipients = StaffMailReplyRecipients.TriageReply(detail);
        }
        if (toRecipients.Length == 0)
        {
            throw new McpException("At least one To recipient is required.");
        }

        var resolved = attachments is { Length: > 0 }
            ? await attachmentResolver.ResolveIntakeAsync(
                actor,
                origin.ReceiptId,
                Selections(
                    await attachmentResolver.ListIntakeAsync(actor, origin.ReceiptId, cancellationToken),
                    attachments,
                    "Triage's origin item"),
                cancellationToken)
            : [];
        return (
            new(
                actor,
                mailbox.Id,
                mailbox.Generation,
                purpose,
                triage.Record.CaseId,
                triage.Record.Version,
                StaffMailComposeMode.Reply,
                new(
                    detail.Summary.Id,
                    detail.Summary.MailboxId,
                    detail.ImmutableMessageId,
                    detail.InternetMessageId,
                    detail.ConversationId),
                toRecipients,
                Recipients(cc, "Cc"),
                Subject: string.Empty,
                Body: string.Empty,
                resolved,
                OperationKey: string.Empty),
            detail.Summary.Id);
    }

    /// <summary>
    /// The instruction Case correspondence is filed against, found as the
    /// composer finds it: by its Case/PO reference, which a Triage Case's
    /// t. reference never resolves. The version the caller saw must stand.
    /// </summary>
    private async Task<CaseHeader> RequireCorrespondenceCaseAsync(
        ActionActor actor,
        Guid caseId,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        var header = await getCaseHeader.ExecuteAsync(new(caseId, actor), cancellationToken)
            ?? throw new McpException("The case was not found.");
        var matches = await searchCases.ExecuteAsync(
            new(actor, new CaseSearchFilters(CaseReference: header.Summary.Reference), PageSize: 2),
            cancellationToken);
        if (!matches.Items.Any(item => item.CaseId == header.Summary.CaseId))
        {
            throw new McpException(
                "Correspondence is filed against an instruction Case; a Triage Case is answered with triage_reply.");
        }
        if (header.Workflow.Version != expectedVersion)
        {
            throw new McpException(
                $"Refused: the case changed since it was read. The case is at version {header.Workflow.Version}, not {expectedVersion}; reload it and retry.");
        }
        return header;
    }

    private async Task<IReadOnlyList<StaffMailAttachment>> CaseAttachmentsAsync(
        ActionActor actor,
        Guid caseId,
        Guid[]? attachments,
        CancellationToken cancellationToken)
    {
        if (attachments is not { Length: > 0 })
        {
            return [];
        }
        var options = await attachmentResolver.ListCaseAsync(actor, caseId, cancellationToken);
        return await attachmentResolver.ResolveCaseAsync(
            actor, caseId, Selections(options, attachments, "Case"), cancellationToken);
    }

    /// <summary>The composer's selections for the files the caller named by id.</summary>
    private static string[] Selections(
        IReadOnlyList<StaffMailAttachmentOption> options,
        Guid[]? ids,
        string source) =>
        (ids ?? [])
            .Select(id => options.FirstOrDefault(option => id != Guid.Empty && option.SourceId == id)?.Selection
                ?? throw new McpException($"Attachment {id:D} is not a sendable file of this {source}."))
            .ToArray();

    /// <summary>The Case page's Send report gate: an open assessment.</summary>
    private async Task RequireReportSendableAsync(
        ActionActor actor,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        if (await reportActs.GetAccessAsync(actor, caseId, cancellationToken) == CaseReportActAccess.NotOpen)
        {
            throw new McpException("The case was not found or its report cannot be sent in its state.");
        }
    }

    private static StaffMailRecipient[] Recipients(string[]? values, string field) =>
        (values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Select(value => MailAddress.TryCreate(value, out var parsed)
                && string.Equals(parsed.Address, value, StringComparison.OrdinalIgnoreCase)
                    ? new StaffMailRecipient(value, DisplayName: null)
                    : throw new McpException($"Each {field} recipient must be a plain e-mail address."))
            .DistinctBy(recipient => recipient.Address, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static CaseReportArtifactKind[]? ParseAttach(string[]? attach) =>
        attach is null
            ? null
            : attach
                .Select(value => value is not null
                    && Enum.GetNames<CaseReportArtifactKind>().Contains(value.Trim(), StringComparer.Ordinal)
                        ? Enum.Parse<CaseReportArtifactKind>(value.Trim())
                        : throw new McpException("attach takes FeeNote, PrincipalInvoice, RepairSpecification and ImagePack."))
                .Distinct()
                .ToArray();

    /// <summary>
    /// The names a caller gave a report's documents, as the Case page posts
    /// them: a blank name keeps the document's delivery name, and one kind is
    /// named once.
    /// </summary>
    private static Dictionary<CaseReportArtifactKind, string>? ParseAttachmentNames(Dictionary<string, string>? names)
    {
        if (names is null)
        {
            return null;
        }
        var parsed = new Dictionary<CaseReportArtifactKind, string>();
        foreach (var (key, name) in names)
        {
            var kind = key is not null
                && Enum.GetNames<CaseReportArtifactKind>().Contains(key.Trim(), StringComparer.Ordinal)
                    ? Enum.Parse<CaseReportArtifactKind>(key.Trim())
                    : throw new McpException("attachmentNames is keyed by AssessmentReport, FeeNote, PrincipalInvoice, RepairSpecification and ImagePack.");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }
            if (!parsed.TryAdd(kind, name))
            {
                throw new McpException($"attachmentNames names {kind} more than once.");
            }
        }
        return parsed.Count == 0 ? null : parsed;
    }

    private static Dictionary<Guid, string>? ParseCaseDocumentNames(Dictionary<string, string>? names)
    {
        if (names is null)
        {
            return null;
        }
        var parsed = new Dictionary<Guid, string>();
        foreach (var (key, name) in names)
        {
            if (!Guid.TryParse(key?.Trim(), out var occurrenceId) || occurrenceId == Guid.Empty)
            {
                throw new McpException("caseDocumentNames is keyed by the occurrence identifiers of the Case's files.");
            }
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }
            if (!parsed.TryAdd(occurrenceId, name))
            {
                throw new McpException($"caseDocumentNames names {occurrenceId:D} more than once.");
            }
        }
        return parsed.Count == 0 ? null : parsed;
    }
}
