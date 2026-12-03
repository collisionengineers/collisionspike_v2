using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;
using System.Net.Mail;

namespace Pegasus.Core.Reports;

public sealed record ReportSendReadinessRequest(
    ActionActor Actor, Guid CaseId, Guid GenerationId,
    long ExpectedGenerationVersion, IReadOnlyList<StaffMailAttachment> Artifacts);

/// <summary>
/// The last check before a report is sent refused it: the generation is
/// missing, superseded, changed or not Confirmed, or an attachment is no
/// longer what it was. Nothing has been sent.
/// </summary>
public sealed class ReportSendNotReadyException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

public interface IReportSendReadiness
{
    /// <summary>Throws <see cref="ReportSendNotReadyException"/> when the report may not be sent as it stands.</summary>
    Task RequireReadyAsync(ReportSendReadinessRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// One report send as staff submit it (operator, 6 October 2026): the
/// generation, the reviewed recipients, the documents to attach and the
/// covering message, under the Case's edit lease. On an Inspection + Audit
/// Case with its Audit, the same email may carry the other work's report too
/// (operator, 12 October 2026). With them go what the Principal's report
/// sending rules asked of staff on the same form: the holds they ticked as
/// done and a reason for overriding a Stop.
/// </summary>
/// <param name="DispatchFingerprint">The <see cref="ReportDispatchFacts.Fingerprint"/> the form was drawn from.</param>
/// <param name="AcknowledgedHolds">The hold texts staff ticked as done; every hold the plan sets must be among them.</param>
/// <param name="Subject">The subject staff edited (v48 item C); null or blank sends the derived one.</param>
/// <param name="AttachmentNames">The names staff gave this generation's documents for the send (v48 item E), by kind; a kind not named keeps its policy name.</param>
/// <param name="TidiesCaseCorrespondence">The dialog's Delete case correspondence tick; no part of the dispatch fingerprint or record.</param>
/// <param name="OfferedFileIds">The occurrences of the plan's offered Case files staff ticked; one the plan does not offer is refused.</param>
/// <param name="CaseFileNames">The names staff gave the Case's files for the send, filed estimates and ticked offered files alike, by occurrence; a file not named, or named blank, keeps its filed name, and a name for a file the send does not attach is not used.</param>
public sealed record SendCaseReportRequest(
    ActionActor Actor, Guid CaseId, long ExpectedCaseVersion, string LeaseToken,
    Guid GenerationId, long ExpectedGenerationVersion, string OperationKey,
    string CoveringMessage,
    ReportRecipientReview? ReviewedRecipients = null,
    IReadOnlyList<CaseReportArtifactKind>? Attach = null,
    CaseWorkSelector Work = CaseWorkSelector.Current,
    Guid? FromMailboxId = null,
    SecondCaseReport? SecondReport = null,
    string? DispatchFingerprint = null,
    IReadOnlyList<string>? AcknowledgedHolds = null,
    string? StopOverrideReason = null,
    string? Subject = null,
    IReadOnlyDictionary<CaseReportArtifactKind, string>? AttachmentNames = null,
    bool TidiesCaseCorrespondence = false,
    IReadOnlyList<Guid>? OfferedFileIds = null,
    IReadOnlyDictionary<Guid, string>? CaseFileNames = null);

/// <summary>
/// The other work's report one send also carries: its generation at the
/// version staff saw, the documents of it to attach, and the names staff
/// gave them for the send.
/// </summary>
public sealed record SecondCaseReport(
    Guid GenerationId, long ExpectedGenerationVersion,
    IReadOnlyList<CaseReportArtifactKind>? Attach = null,
    IReadOnlyDictionary<CaseReportArtifactKind, string>? AttachmentNames = null);
public interface ISendCaseReport
{
    Task<StaffMailOperation> ExecuteAsync(
        SendCaseReportRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// One delivery's addressing: the To and Cc recipients staff reviewed, with
/// the report subject.
/// </summary>
public sealed record CaseReportDeliveryAddressing(
    IReadOnlyList<StaffMailRecipient> To,
    IReadOnlyList<StaffMailRecipient> Cc,
    string Subject);

/// <summary>The staff-reviewed recipients of one delivery.</summary>
public sealed record ReportRecipientReview(
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc);

public interface IReportRecipientSuggestionQueries
{
    /// <summary>
    /// The dispatch facts for the report of <paramref name="work"/>, whose
    /// reference names the email. The generation's own facts (its confirmed
    /// artifacts) and the send history are left for the caller.
    /// </summary>
    Task<ReportDispatchFacts?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken);
}

/// <summary>
/// The Case's filed documents a report send may attach: its recognised filed
/// estimates (confirmed, current, not removed, not generated by Pegasus, and
/// read by the Worker as an estimate, each with the format it was read in),
/// and the External estimates and Repair invoices a Principal's Offer ticks
/// may offer.
/// </summary>
public interface IFiledEstimateAttachmentQueries
{
    Task<IReadOnlyList<FiledEstimateAttachment>> ListAsync(Guid caseId, CancellationToken cancellationToken);

    /// <summary>
    /// The Case's confirmed, current, kept External estimates and Repair
    /// invoices that Pegasus did not generate, in the Case's file order,
    /// whatever the Principal's rules.
    /// </summary>
    Task<IReadOnlyList<OfferedCaseFile>> ListOfferableAsync(Guid caseId, CancellationToken cancellationToken);
}

/// <summary>One address the delivery form offers, and where it came from (v28 P21).</summary>
public sealed record ReportRecipientCandidate(string Address, string Source);

/// <summary>
/// What the Case's report has already been sent, for the naming a re-send
/// carries (v28 P23): how many times a report of this Case has been sent, the
/// report date of the one sent last, when that send was observed in the Sent
/// folder, and the addresses it went to, To and Cc apart (v41 K5).
/// <paramref name="AcceptedCount"/> also counts the sends the provider
/// accepted whose Sent item is not yet observed; the Next action reads it
/// (operator, 12 October 2026).
/// </summary>
public sealed record CaseReportSendHistory(
    int SentCount,
    DateOnly? LastSentReportDate,
    int AcceptedCount = 0,
    DateTimeOffset? LastSentAtUtc = null,
    IReadOnlyList<string>? LastTo = null,
    IReadOnlyList<string>? LastCc = null)
{
    public static CaseReportSendHistory None { get; } = new(0, null);

    /// <summary>Whether a send of the work's report was accepted, observed or not.</summary>
    public bool Accepted => AcceptedCount > 0 || SentCount > 0;
}

public interface ICaseReportSendHistoryQueries
{
    /// <summary>The sends of <paramref name="work"/>'s reports; a work's re-send suffix counts its own sends only.</summary>
    Task<CaseReportSendHistory> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken);
}

/// <summary>
/// What one delivery supplies to the Case report delivery template
/// (<see cref="EmailTemplatePurpose.CaseReportDelivery"/>). The template, its
/// placeholders and its built-in body belong to <see cref="EmailTemplates"/>.
/// </summary>
/// <remarks>
/// A fact that was not recorded has no value, so its line is left out of the
/// rendered body. The superseded report date has a value only when a report of
/// this Case has already been sent, so a first send carries no "supersedes"
/// line.
/// </remarks>
public sealed record CaseReportDeliveryFacts(
    string CaseReference,
    string? Registration,
    string? Outcome,
    string? PrincipalName,
    CaseReportSendHistory History,
    string? Greeting = null)
{
    /// <summary>The placeholder values this delivery supplies, by placeholder name.</summary>
    public IReadOnlyDictionary<string, string?> Values() =>
        new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [EmailTemplates.CaseReference] = CaseReference,
            [EmailTemplates.Registration] = Registration,
            [EmailTemplates.Outcome] = Outcome,
            [EmailTemplates.PrincipalName] = PrincipalName,
            [EmailTemplates.Greeting] = Greeting,
            [EmailTemplates.SupersededReportDate] = History.SentCount > 0 && History.LastSentReportDate is { } superseded
                ? superseded.ToString("d MMMM yyyy", CultureInfo.GetCultureInfo("en-GB"))
                : null
        };
}

/// <summary>
/// How one delivery names what it sends (v28 P23). The attached report is
/// named for the people who read it — the Case's reference, the registration
/// and the outcome — and a re-issue adds one dot for each report of this Case
/// already sent, the way the firm's own files are named. The covering message
/// is not named here: it is the Case report delivery template
/// (<see cref="EmailTemplatePurpose.CaseReportDelivery"/>), rendered from
/// <see cref="CaseReportDeliveryFacts"/>, reviewed and edited by staff, and
/// sent as submitted.
/// </summary>
public static class CaseReportDeliveryNaming
{
    /// <summary>The outcome as the attached report's name reads it.</summary>
    public static string OutcomeWords(AssessmentReportOutcome outcome) => outcome switch
    {
        AssessmentReportOutcome.TotalLoss => "Total loss",
        AssessmentReportOutcome.CashInLieu => "Cash in lieu",
        AssessmentReportOutcome.ContractRepair => "Contract repair",
        _ => "Repairable",
    };

    /// <summary>
    /// A report's own name for one generation, without its extension, after
    /// <paramref name="sentCount"/> sends of its work, in the Principal's own
    /// name for this report when it has one. It names the filed copy
    /// and the attachment alike. An initial report takes the initial name.
    /// </summary>
    public static string ReportName(
        CaseReportGenerationSnapshot snapshot,
        int sentCount,
        PrincipalReportNames names,
        CaseType? caseType,
        CaseWorkKind workKind)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(names);
        var initial = snapshot.Report.InitialReport;
        return ReportName(
            snapshot.CaseReference,
            snapshot.Report.Vehicle.Registration,
            OutcomeWords(snapshot.Report.Outcome),
            sentCount,
            names.For(caseType, workKind, sentCount, initial),
            initial);
    }

    /// <summary>
    /// A report's own name, without its extension. The Principal's
    /// <paramref name="name"/> has its tokens filled; a token with no value
    /// leaves nothing and the spaces around it close up. Without one, or when
    /// every token in it is empty, the standard name applies: the reference,
    /// the registration and the outcome, with one dot for each earlier send,
    /// which an initial report is never given;
    /// an <paramref name="initial"/> report reads "initial report" where any
    /// other reads "report".
    /// A character no file name can hold becomes <c>_</c>, as custody files
    /// it, so the filed copy and the attachment share one name.
    /// </summary>
    public static string ReportName(
        string caseReference, string? registration, string? outcome, int sentCount,
        string? name = null, bool initial = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(caseReference);
        ArgumentOutOfRangeException.ThrowIfNegative(sentCount);
        if (!string.IsNullOrWhiteSpace(name))
        {
            var text = PrincipalReportNames.Fill(name, caseReference, registration, outcome);
            var named = string.Join(" ", text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (named.Length > 0)
            {
                return FileSafe(named);
            }
            // A name whose every token is empty names nothing, so the
            // standard name below applies.
        }
        // The registration is dropped whenever the reference already contains
        // it: a one-off, its -p suffix, a repeat and an a. Audit print it once.
        var reference = caseReference.Trim();
        var registrationText = registration?.Trim();
        var parts = new[]
        {
            reference,
            string.IsNullOrEmpty(registrationText)
                || reference.Contains(registrationText, StringComparison.OrdinalIgnoreCase)
                ? null
                : registrationText,
            string.IsNullOrWhiteSpace(outcome) ? null : outcome.Trim(),
            initial ? "initial report" : "report",
        };
        return FileSafe(string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)))
            + new string('.', initial ? 0 : sentCount));
    }

    /// <summary>
    /// The characters custody replaces in a file name (<c>CustodyNames</c>),
    /// replaced the same way here.
    /// </summary>
    private static string FileSafe(string name) =>
        new(name.Select(character =>
            character < ' ' || character is '"' or '<' or '>' or '|' or ':' or '*' or '?' or '\\' or '/'
                ? '_'
                : character).ToArray());

    /// <summary>The extension every generated document keeps.</summary>
    public const string Extension = ".pdf";

    /// <summary>
    /// The longest name a delivered document may carry, its extension
    /// included: custody's bound for a file name.
    /// </summary>
    public const int MaximumFileNameLength = 120;

    /// <summary>The refusal of a staff name past <see cref="MaximumFileNameLength"/>.</summary>
    public static readonly string FileNameTooLong =
        $"A file name cannot exceed {MaximumFileNameLength} characters.";

    /// <summary>
    /// A name staff gave a document for one send (operator, 4 November 2026,
    /// v48 item E): trimmed, ending in <paramref name="extension"/> (a
    /// generated document's <see cref="Extension"/>, a Case file's own)
    /// with something before it, each character no file name can hold
    /// made <c>_</c> as custody makes it, and at most
    /// <see cref="MaximumFileNameLength"/> characters. A name without the
    /// extension is refused; one too long is
    /// refused with <see cref="FileNameTooLong"/>, which staff are shown.
    /// </summary>
    public static string StaffName(string name, string extension = Extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(extension);
        var trimmed = name.Trim();
        if (!trimmed.EndsWith(extension, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(trimmed[..^extension.Length]))
        {
            throw new ArgumentException($"A delivered document's name ends in {extension}.", nameof(name));
        }
        if (trimmed.Length > MaximumFileNameLength)
        {
            throw new InvalidOperationException(FileNameTooLong);
        }
        return FileSafe(trimmed);
    }

    /// <summary>
    /// A Case file the send attaches (a filed estimate or an offered file)
    /// under the name staff gave it for this send, which keeps the file's own
    /// extension; without one, under
    /// its filed name.
    /// </summary>
    public static StaffMailAttachment CaseFileNamed(StaffMailAttachment file, string? staffName)
    {
        ArgumentNullException.ThrowIfNull(file);
        return string.IsNullOrWhiteSpace(staffName)
            ? file
            : file with { FileName = StaffName(staffName, Path.GetExtension(file.FileName)) };
    }

    /// <summary>
    /// The attachments of one send with no two sharing a name, case ignored:
    /// a later document whose name an
    /// earlier attachment already carries gains " (2)", " (3)" and so on
    /// before its extension, its stem cut so the name stays within
    /// <see cref="MaximumFileNameLength"/>. An attachment
    /// <paramref name="keepsName"/> marks (a filed estimate) is never
    /// renamed; a document whose name it carries is numbered instead.
    /// </summary>
    public static IReadOnlyList<StaffMailAttachment> Distinct(
        IReadOnlyList<StaffMailAttachment> attachments,
        Func<int, bool> keepsName)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentNullException.ThrowIfNull(keepsName);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < attachments.Count; index++)
        {
            if (keepsName(index))
            {
                taken.Add(attachments[index].FileName);
            }
        }
        var named = new StaffMailAttachment[attachments.Count];
        for (var index = 0; index < attachments.Count; index++)
        {
            var attachment = attachments[index];
            if (keepsName(index) || taken.Add(attachment.FileName))
            {
                named[index] = attachment;
                continue;
            }
            var name = attachment.FileName;
            var extension = Path.GetExtension(name);
            var stem = name[..^extension.Length];
            string numbered;
            var number = 2;
            do
            {
                var suffix = string.Create(CultureInfo.InvariantCulture, $" ({number++})") + extension;
                numbered = stem[..Math.Min(stem.Length, MaximumFileNameLength - suffix.Length)].TrimEnd() + suffix;
            }
            while (!taken.Add(numbered));
            named[index] = attachment with { FileName = numbered };
        }
        return named;
    }

    /// <summary>
    /// The attachments as the recipient sees them: the generation's documents
    /// first, in <paramref name="kinds"/> order, the report leading under the
    /// name above unless staff named it, each companion under the name staff
    /// gave it, else the name custody gave it; any attachment past the
    /// documents is left as it is (a Case file is named by
    /// <see cref="CaseFileNamed"/>). Without
    /// <paramref name="kinds"/> the list is the report and its companions.
    /// </summary>
    public static IReadOnlyList<StaffMailAttachment> Named(
        IReadOnlyList<StaffMailAttachment> attachments,
        string reportName,
        IReadOnlyList<CaseReportArtifactKind>? kinds = null,
        IReadOnlyDictionary<CaseReportArtifactKind, string>? staffNames = null)
    {
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentException.ThrowIfNullOrWhiteSpace(reportName);
        var documents = kinds?.Count ?? attachments.Count;
        if (documents > attachments.Count)
        {
            throw new ArgumentException("Every document kind names an attachment.", nameof(kinds));
        }
        return
        [
            .. attachments.Select((attachment, index) =>
            {
                if (index >= documents)
                {
                    return attachment;
                }
                var kind = kinds is null
                    ? index == 0 ? CaseReportArtifactKind.AssessmentReport : (CaseReportArtifactKind?)null
                    : kinds[index];
                if (kind is { } named && staffNames is not null && staffNames.TryGetValue(named, out var staffName))
                {
                    return attachment with { FileName = StaffName(staffName) };
                }
                return index == 0
                    ? attachment with { FileName = reportName + Extension }
                    : attachment;
            })
        ];
    }
}

/// <summary>
/// The one owner of how a generated report is addressed, which artifacts go,
/// and when a generation is sendable. Every rule reads persisted facts
/// only. Generation is not delivery: nothing here records a Sent state.
/// </summary>
public static class CaseReportDeliveryPolicy
{
    /// <summary>
    /// Report delivery is a casework act: a member of staff or the Automation
    /// Actor sends the report. The system worker
    /// and a Principal never send one.
    /// </summary>
    public static void RequireSender(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        if (actor.Kind is not (ActorKind.Staff or ActorKind.Automation))
        {
            throw new StaffAuthorizationException(StaffAccessRight.PerformCasework);
        }
    }

    /// <summary>
    /// The covering message staff reviewed, as one delivery sends it: line
    /// endings made plain and trailing space trimmed. A blank message, or one
    /// past <see cref="EmailTemplates.MaximumBodyLength"/>, is refused.
    /// </summary>
    public static string CoveringMessage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("A covering message is required.", nameof(text));
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        if (normalized.Length > EmailTemplates.MaximumBodyLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(text),
                $"A covering message cannot exceed {EmailTemplates.MaximumBodyLength} characters.");
        }

        return normalized;
    }

    /// <summary>
    /// The most a staff-edited subject may run to (operator, 4 November 2026,
    /// v48): the Triage composer's bound, under the mail command's own.
    /// </summary>
    public const int MaximumSubjectLength = 500;

    /// <summary>The refusal of a changed subject past <see cref="MaximumSubjectLength"/>, which staff are shown.</summary>
    public static readonly string SubjectTooLong =
        $"A subject cannot exceed {MaximumSubjectLength} characters.";

    /// <summary>
    /// The subject one delivery leaves under (v48 item C): the one staff
    /// edited, trimmed, when they gave one; else the subject the send
    /// derives. Every line break or other control character becomes one
    /// space. The <see cref="MaximumSubjectLength"/> bound is on a subject
    /// staff changed: a subject sent as derived, blank or submitted as it was
    /// prefilled, keeps only the mail command's ceiling. A changed subject
    /// past the bound is refused with <see cref="SubjectTooLong"/>.
    /// </summary>
    public static string Subject(string? edited, string derived)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(derived);
        var derivedLine = OneLine(derived);
        if (string.IsNullOrWhiteSpace(edited))
        {
            return derivedLine;
        }
        var line = OneLine(edited);
        if (string.Equals(line, derivedLine, StringComparison.Ordinal))
        {
            return derivedLine;
        }
        if (line.Length > MaximumSubjectLength)
        {
            throw new InvalidOperationException(SubjectTooLong);
        }
        return line;
    }

    /// <summary>A subject on one line: each run of control characters one space, trimmed.</summary>
    private static string OneLine(string subject)
    {
        var builder = new System.Text.StringBuilder(subject.Length);
        var inBreak = false;
        foreach (var character in subject)
        {
            if (char.IsControl(character))
            {
                if (!inBreak)
                {
                    builder.Append(' ');
                }
                inBreak = true;
                continue;
            }
            inBreak = false;
            builder.Append(character);
        }
        return builder.ToString().Trim();
    }

    /// <summary>
    /// The subject the send derives before staff edit it: a reply's "Re:" and
    /// the instruction's subject, else a new message's "{REG} Report", never
    /// an instruction's subject on a new message. The form prefills from this
    /// and the send reads it when staff leave the field as it was.
    /// </summary>
    public static string DerivedSubject(CaseInstructionEmail? replyTo, ReportDispatchFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return OneLine(replyTo?.ReplySubject ?? ReportDispatchPolicy.Subject(facts with { Instruction = null }));
    }

    /// <summary>
    /// Validates the staff-reviewed To and Cc fields of one delivery. The
    /// plan seeds the review only; it never overwrites the staff choice and
    /// Claim Source is not an implicit recipient.
    /// </summary>
    public static CaseReportDeliveryAddressing ReviewedAddress(
        ReportDispatchFacts facts,
        ReportRecipientReview review)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(review);
        var to = Recipients(review.To, nameof(review.To));
        if (to.Length == 0)
        {
            throw new InvalidOperationException(
                $"Case '{facts.CaseReference}' has no reviewed report recipients.");
        }
        var cc = Recipients(review.Cc, nameof(review.Cc))
            .Where(candidate => !to.Any(recipient => SameAddress(recipient, candidate)))
            .ToArray();
        return new(to, cc, ReportDispatchPolicy.Subject(facts));
    }

    /// <summary>
    /// The addresses the delivery form offers beside its recipient fields
    /// (v28 P21): the sender of the instruction that opened the Case, the
    /// addresses that instruction copied, and the Send to and Cc addresses
    /// the Principal's rules name for every Case.
    /// Nothing else is suggested, and the operator's typed address is never
    /// overwritten.
    /// </summary>
    public static IReadOnlyList<ReportRecipientCandidate> AddressBook(ReportDispatchFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var candidates = new List<ReportRecipientCandidate>();
        if (Recipient(facts.Sender, null) is { } original)
        {
            candidates.Add(new(original.Address, "This case"));
        }
        candidates.AddRange((facts.Instruction?.Cc ?? [])
            .Select(address => Recipient(address, null))
            .OfType<StaffMailRecipient>()
            .Select(recipient => new ReportRecipientCandidate(recipient.Address, "This case")));
        candidates.AddRange(facts.Rules.EveryCase
            .Where(action => action.Kind is ReportSendingActionKind.SendTo or ReportSendingActionKind.Cc)
            .SelectMany(action => action.Addresses ?? [])
            .Select(address => Recipient(address, null))
            .OfType<StaffMailRecipient>()
            .Select(recipient => new ReportRecipientCandidate(recipient.Address, "Principal")));
        return
        [
            .. candidates
                .GroupBy(candidate => candidate.Address, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
        ];
    }

    /// <summary>The plan's To and Cc, as the form seeds its recipient fields.</summary>
    public static ReportRecipientReview SuggestedReview(ReportDispatchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new(
            [.. plan.To.Select(recipient => recipient.Address)],
            [.. plan.Cc.Select(recipient => recipient.Address)]);
    }

    /// <summary>
    /// What a send may go ahead on: the form was drawn from the rules and
    /// facts as they are now, a rule's Stop is overridden with a reason, and
    /// every hold is ticked.
    /// </summary>
    public static void RequireDispatchDecided(
        ReportDispatchFacts facts,
        ReportDispatchPlan plan,
        string? dispatchFingerprint,
        string? stopOverrideReason,
        IReadOnlyList<string>? acknowledgedHolds)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(plan);
        if (!string.Equals(dispatchFingerprint, facts.Fingerprint, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(DispatchChanged);
        }
        if (plan.Stop is not null && string.IsNullOrWhiteSpace(stopOverrideReason))
        {
            throw new InvalidOperationException(
                $"This delivery is stopped: {plan.Stop} Give a reason to override the stop.");
        }
        var done = acknowledgedHolds ?? [];
        if (plan.Holds.Any(hold => !done.Contains(hold, StringComparer.Ordinal)))
        {
            throw new InvalidOperationException(
                "Tick Done against every hold before sending this report.");
        }
    }

    /// <summary>
    /// The refusal when the rules or the Case's facts changed after the form
    /// was drawn, so what it showed may no longer be what the rules do.
    /// </summary>
    public const string DispatchChanged =
        "The report was not sent. This Principal's report sending rules or the Case's facts changed; check the form and send again.";

    /// <summary>
    /// Which generated documents one send attaches. The operator's choice
    /// stands (no choice, null, means every confirmed document; an empty
    /// choice is the report alone), and every companion the Principal
    /// requires is added to it and never removed. A required companion that
    /// is not confirmed refuses.
    /// </summary>
    public static IReadOnlyList<CaseReportArtifactKind>? AttachChoice(
        ReportDispatchPlan plan,
        IReadOnlyList<CaseReportArtifactKind>? requested,
        IReadOnlyCollection<CaseReportArtifactKind> confirmed)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(confirmed);
        var missing = plan.RequiredCompanions.Where(kind => !confirmed.Contains(kind)).ToArray();
        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                "This Principal requires documents that are not generated yet: "
                + string.Join(", ", missing.Select(CompanionWords))
                + ". Generate them before sending the report.");
        }
        return requested is null
            ? null
            : [.. requested.Concat(plan.RequiredCompanions).Distinct()];
    }

    /// <summary>
    /// The offered Case files staff ticked, in the plan's order. An
    /// identifier the plan does not offer now (a page drawn before the file
    /// was removed or the Principal's tick turned off, or another Case's
    /// file) refuses the send as an attachment no longer available.
    /// </summary>
    public static IReadOnlyList<OfferedCaseFile> OfferedChoice(
        ReportDispatchPlan plan,
        IReadOnlyList<Guid>? ticked)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (ticked is not { Count: > 0 } ids)
        {
            return [];
        }
        if (ids.Any(id => !plan.OfferedFiles.Any(file => file.OccurrenceId == id)))
        {
            throw new StaffMailAttachmentSelectionException(StaffMailAttachmentResolver.SelectionChanged);
        }
        return
        [
            .. plan.OfferedFiles.Where(file => ids.Contains(file.OccurrenceId))
        ];
    }

    /// <summary>A companion document as staff read it.</summary>
    public static string CompanionWords(CaseReportArtifactKind kind) => kind switch
    {
        CaseReportArtifactKind.ImagePack => "images document",
        CaseReportArtifactKind.RepairSpecification => "figure breakdown",
        CaseReportArtifactKind.FeeNote => "fee note",
        CaseReportArtifactKind.PrincipalInvoice => "ULA Invoice",
        _ => "report"
    };

    /// <summary>
    /// A generation is deliverable only while it is its work's current one,
    /// fully confirmed, and at the version the caller last saw. The Inspection
    /// report of a Case that has its Audit stays deliverable on its own work
    /// (operator, 1 October 2026).
    /// </summary>
    public static void RequireDeliverable(
        Guid generationId,
        CaseReportGenerationState state,
        bool isCurrent,
        long version,
        long expectedVersion)
    {
        if (!isCurrent || state != CaseReportGenerationState.Confirmed)
        {
            throw new InvalidOperationException(
                $"Case report generation '{generationId}' is {(isCurrent ? state.ToString() : "superseded")} and cannot be delivered.");
        }

        if (version != expectedVersion)
        {
            throw new InvalidOperationException(
                $"Case report generation '{generationId}' is at version {version}, not expected version {expectedVersion}.");
        }
    }

    /// <summary>
    /// The attachments one generation delivers: the assessment report and the
    /// companion documents the operator chose to attach (v28 P22), each
    /// Confirmed, taken exactly from the confirmed rows. Without a choice every
    /// artifact the generation holds attaches. With a choice, the one
    /// assessment report is always included and exactly the chosen companion
    /// kinds must be present and Confirmed; an empty choice is the report
    /// alone.
    /// </summary>
    public static IReadOnlyList<StaffMailAttachment> Attachments(
        Guid generationId,
        IReadOnlyList<CaseReportArtifactRecord> artifacts,
        IReadOnlyList<CaseReportArtifactKind>? attach = null) =>
        Chosen(generationId, artifacts, attach).Select(AttachmentOf).ToArray();

    /// <summary>
    /// The kinds of the documents <see cref="Attachments"/> delivers, in the
    /// same order, so a name staff gave a kind reaches its attachment.
    /// </summary>
    public static IReadOnlyList<CaseReportArtifactKind> AttachedKinds(
        Guid generationId,
        IReadOnlyList<CaseReportArtifactRecord> artifacts,
        IReadOnlyList<CaseReportArtifactKind>? attach = null) =>
        Chosen(generationId, artifacts, attach).Select(artifact => artifact.Kind).ToArray();

    private static IEnumerable<CaseReportArtifactRecord> Chosen(
        Guid generationId,
        IReadOnlyList<CaseReportArtifactRecord> artifacts,
        IReadOnlyList<CaseReportArtifactKind>? attach)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        var reports = artifacts
            .Where(artifact => artifact.Kind == CaseReportArtifactKind.AssessmentReport)
            .ToArray();
        if (reports.Length != 1
            || reports[0].Status != CaseReportArtifactStatus.Confirmed)
        {
            throw new InvalidOperationException(
                $"Case report generation '{generationId}' must have exactly one confirmed assessment report to deliver.");
        }

        var chosen = attach is not null
            ? artifacts.Where(artifact => artifact.Kind == CaseReportArtifactKind.AssessmentReport
                || attach.Contains(artifact.Kind)).ToArray()
            : artifacts;
        if (chosen.Count == 0
            || chosen.Any(artifact => artifact.Status != CaseReportArtifactStatus.Confirmed))
        {
            throw new InvalidOperationException(
                $"Case report generation '{generationId}' has no fully confirmed artifacts to deliver.");
        }
        if (attach is not null
            && attach.Distinct().Any(kind => !chosen.Any(artifact => artifact.Kind == kind)))
        {
            throw new InvalidOperationException(
                $"Case report generation '{generationId}' does not hold every document the delivery attaches.");
        }

        return chosen.OrderBy(artifact => artifact.Kind);
    }

    /// <summary>
    /// The send boundary's re-check, made again just before the mail is
    /// submitted: a casework sender, the generation still its work's current one
    /// and confirmed at the version the send named, and every attachment
    /// byte-identical to a confirmed artifact row as it is now. A delivery may
    /// attach a subset of the generation's documents (v28 P22), so each
    /// attachment is matched, not the two lists compared. A send may also
    /// attach the Case's recognised filed estimates and the offered Case
    /// files staff ticked, each matched against that document as it
    /// is filed now; which files the send offered is the plan's to decide
    /// (<see cref="OfferedChoice"/>).
    /// </summary>
    public static void RequireReady(
        ReportSendReadinessRequest request,
        CaseReportGenerationRecord generation,
        IReadOnlyList<StaffMailAttachment>? filedEstimates = null,
        IReadOnlyList<StaffMailAttachment>? offeredFiles = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(generation);
        RequireSender(request.Actor);
        if (request.CaseId != generation.CaseId || request.GenerationId != generation.Id)
        {
            throw new InvalidOperationException(
                "The case report generation does not belong to the named Case.");
        }

        RequireDeliverable(
            generation.Id,
            generation.State,
            generation.SupersededById is null,
            generation.Version,
            request.ExpectedGenerationVersion);
        var confirmed = generation.Artifacts
            .Where(artifact => artifact.Status == CaseReportArtifactStatus.Confirmed)
            .Select(AttachmentOf)
            .Concat(filedEstimates ?? [])
            .Concat(offeredFiles ?? [])
            .ToArray();
        if (request.Artifacts.Count == 0
            || request.Artifacts.Any(attachment => !confirmed.Contains(attachment)))
        {
            throw new InvalidOperationException(
                $"An attachment of case report generation '{generation.Id}' no longer matches its confirmed artifact's hash, length or identity.");
        }
    }

    public static StaffMailAttachment AttachmentOf(CaseReportArtifactRecord artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        if (artifact.Status != CaseReportArtifactStatus.Confirmed)
        {
            throw new InvalidOperationException(
                $"Generated artifact '{artifact.Id}' is {artifact.Status}, not Confirmed.");
        }

        return new(
            artifact.DocumentId ?? throw Missing(artifact, "document identity"),
            artifact.VersionId ?? throw Missing(artifact, "version identity"),
            artifact.Sha256 ?? throw Missing(artifact, "content hash"),
            artifact.ContentLength ?? throw Missing(artifact, "content length"),
            artifact.FileName ?? throw Missing(artifact, "file name"),
            artifact.MediaType ?? throw Missing(artifact, "media type"));
    }

    private static InvalidOperationException Missing(CaseReportArtifactRecord artifact, string fact) =>
        new($"Confirmed generated artifact '{artifact.Id}' carries no {fact}.");

    private static StaffMailRecipient? Recipient(string? address, string? displayName)
    {
        var trimmed = address?.Trim();
        if (string.IsNullOrEmpty(trimmed) || !MailAddress.TryCreate(trimmed, out _))
        {
            return null;
        }

        var name = displayName?.Trim();
        return new(trimmed, string.IsNullOrEmpty(name) ? null : name);
    }

    private static bool SameAddress(StaffMailRecipient left, StaffMailRecipient right) =>
        string.Equals(left.Address, right.Address, StringComparison.OrdinalIgnoreCase);

    private static StaffMailRecipient[] Recipients(
        IReadOnlyList<string>? values,
        string parameterName) => (values ?? [])
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Select(value => Recipient(value, null)
            ?? throw new ArgumentException("Each reviewed recipient must be a valid e-mail address.", parameterName))
        .GroupBy(recipient => recipient.Address, StringComparer.OrdinalIgnoreCase)
        .Select(group => group.First())
        .ToArray();
}

/// <summary>
/// B's half of the send boundary contract: A invokes it with the actor, Case
/// and generation versions and the exact attachment identities it is about to
/// send. It reloads the generation and refuses; it never sends.
/// </summary>
public sealed class ReportSendReadiness(
    ICaseReportGenerationStore generations,
    IFiledEstimateAttachmentQueries filedEstimates) : IReportSendReadiness
{
    public async Task RequireReadyAsync(
        ReportSendReadinessRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CaseReportDeliveryPolicy.RequireSender(request.Actor);
        var generation = await generations
            .GetAsync(request.Actor, request.CaseId, request.GenerationId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new ReportSendNotReadyException(
                $"Case report generation '{request.GenerationId}' is unavailable on case '{request.CaseId}'.");
        var filed = await filedEstimates.ListAsync(request.CaseId, cancellationToken).ConfigureAwait(false);
        StaffMailAttachment[] filedAttachments = [.. filed.Select(estimate => estimate.Attachment)];
        // The Case's offerable files are read only when the send carries a
        // file neither the generation nor a filed estimate accounts for: an
        // offered file staff ticked.
        var carriesOther = request.Artifacts.Any(attachment =>
            !filedAttachments.Contains(attachment)
            && !generation.Artifacts.Any(artifact =>
                artifact.Status == CaseReportArtifactStatus.Confirmed
                && artifact.VersionId == attachment.VersionId));
        IReadOnlyList<OfferedCaseFile> offerable = carriesOther
            ? await filedEstimates.ListOfferableAsync(request.CaseId, cancellationToken).ConfigureAwait(false)
            : [];
        try
        {
            CaseReportDeliveryPolicy.RequireReady(
                request,
                generation,
                filedAttachments,
                [.. offerable.Select(file => file.Attachment)]);
        }
        catch (InvalidOperationException refusal)
        {
            throw new ReportSendNotReadyException(refusal.Message, refusal);
        }
    }
}

/// <summary>
/// Sends one generation's report (operator, 6 October 2026): a member of
/// staff or the Automation Actor, the generation read under the
/// Case's edit lease, the
/// recipients staff reviewed, the documents they chose and the message they
/// submitted. The Principal's report sending rules are read here once, as
/// <see cref="ReportDispatchPolicy.Plan"/>: the same click overrides a Stop
/// and ticks their holds. It is the one
/// production caller of A's staff report send and hands it one command under
/// the caller's operation key, so the same key replays the same send. A's
/// returned state is the outcome; an Unknown or pending result is returned as
/// such and never retried here. An initial report's accepted send puts a
/// Garage authorisation and invoice Audit on hold for the repairer's invoice
/// (<see cref="PlaceRepairInvoiceHold"/>).
/// </summary>
public sealed class SendCaseReport(
    ICaseReportGenerationStore generations,
    ICaseReportSendHistoryQueries sendHistory,
    IReportRecipientSuggestionQueries recipientSuggestions,
    ResolveCaseMailSender senders,
    IStaffReportSend send,
    TimeProvider timeProvider,
    PlaceRepairInvoiceHold repairInvoiceHold) : ISendCaseReport
{
    public async Task<StaffMailOperation> ExecuteAsync(
        SendCaseReportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.LeaseToken);
        if (request.CaseId == Guid.Empty || request.GenerationId == Guid.Empty)
        {
            throw new ArgumentException("A Case and a generation are required.", nameof(request));
        }

        CaseReportDeliveryPolicy.RequireSender(request.Actor);

        // The message staff reviewed and possibly edited is what is sent; the
        // template only pre-filled it.
        var message = CaseReportDeliveryPolicy.CoveringMessage(request.CoveringMessage);

        // The store reloads the lease and requires the generation deliverable.
        var generation = await generations.GetForDeliveryAsync(request, cancellationToken).ConfigureAwait(false);

        // v28 P23: what the work has already sent decides the report's name,
        // read with the generation this delivery sends.
        var history = await sendHistory.GetAsync(request.CaseId, request.Work, cancellationToken).ConfigureAwait(false);
        var confirmed = generation.Artifacts
            .Where(artifact => artifact.Status == CaseReportArtifactStatus.Confirmed)
            .Select(artifact => artifact.Kind)
            .ToArray();
        var facts = (await recipientSuggestions.GetAsync(request.CaseId, request.Work, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found."))
            with { History = history, ConfirmedArtifacts = confirmed, InitialReport = generation.IsInitial };

        // The plan is the one reading of the Principal's rules: a rule's
        // Stop needs a stated reason, and each hold is ticked as done.
        var now = timeProvider.GetUtcNow();
        var plan = ReportDispatchPolicy.Plan(facts, now);
        var overrideReason = string.IsNullOrWhiteSpace(request.StopOverrideReason)
            ? null
            : request.StopOverrideReason.Trim();
        // A caller that drew no form (the Automation Actor's pegasus_report_send)
        // ticks no hold and overrides no Stop, so it sends under the rules as
        // they are now and is refused wherever they hold or stop the send.
        var drewNoForm = request.DispatchFingerprint is null
            && request.AcknowledgedHolds is not { Count: > 0 }
            && overrideReason is null;
        CaseReportDeliveryPolicy.RequireDispatchDecided(
            facts,
            plan,
            drewNoForm ? facts.Fingerprint : request.DispatchFingerprint,
            overrideReason,
            request.AcknowledgedHolds);

        // The plan seeds the review only: what staff submitted is what the
        // delivery is addressed to, once the rules' removals are applied to
        // it.
        var (review, _) = ReportDispatchPolicy.Reconcile(
            plan, request.ReviewedRecipients ?? CaseReportDeliveryPolicy.SuggestedReview(plan));
        var addressing = CaseReportDeliveryPolicy.ReviewedAddress(facts, review);

        // The generation's documents first, the report leading; then the
        // Case's filed estimates the Principal's rules attach, and the offered
        // Case files staff ticked, in the offered order. Staff may
        // name each document for the send (v48 item E), and each Case file,
        // its own extension kept; one not named keeps the name
        // it was filed under.
        var attachChoice = CaseReportDeliveryPolicy.AttachChoice(plan, request.Attach, confirmed);
        var offered = CaseReportDeliveryPolicy.OfferedChoice(plan, request.OfferedFileIds);
        (Guid OccurrenceId, StaffMailAttachment File)[] caseFiles =
        [
            .. plan.FiledEstimates.Select(estimate => (estimate.OccurrenceId, estimate.Attachment)),
            .. offered.Select(file => (file.OccurrenceId, file.Attachment))
        ];
        var documents = CaseReportDeliveryPolicy.Attachments(generation.Id, generation.Artifacts, attachChoice);
        StaffMailAttachment[] attachments = [.. documents, .. caseFiles.Select(file => file.File)];
        var attachedKinds = CaseReportDeliveryPolicy.AttachedKinds(generation.Id, generation.Artifacts, attachChoice);
        var caseFileNames = caseFiles
            .Select(file => request.CaseFileNames?.GetValueOrDefault(file.OccurrenceId))
            .ToArray();
        IReadOnlyList<StaffMailAttachment> named =
        [
            .. CaseReportDeliveryNaming.Named(
                documents,
                CaseReportDeliveryNaming.ReportName(
                    generation.Snapshot, history.SentCount, facts.ReportNames, facts.CaseType, generation.WorkKind),
                attachedKinds,
                request.AttachmentNames),
            .. caseFiles.Select((file, index) => CaseReportDeliveryNaming.CaseFileNamed(file.File, caseFileNames[index]))
        ];

        // The other work's report the same email carries: deliverable on its
        // own work under the same lease, and named by its own work's sends
        // and the Principal's name for that report.
        CaseReportGenerationRecord? second = null;
        IReadOnlyList<StaffMailAttachment> secondAttachments = [];
        if (request.SecondReport is { } secondReport)
        {
            if (secondReport.GenerationId == Guid.Empty || secondReport.GenerationId == generation.Id)
            {
                throw new ArgumentException("The second report must be another generation.", nameof(request));
            }
            var otherWork = request.Work == CaseWorkSelector.Primary
                ? CaseWorkSelector.Current
                : CaseWorkSelector.Primary;
            second = await generations.GetForDeliveryAsync(
                request with
                {
                    GenerationId = secondReport.GenerationId,
                    ExpectedGenerationVersion = secondReport.ExpectedGenerationVersion,
                    Attach = secondReport.Attach,
                    Work = otherWork,
                    SecondReport = null
                },
                cancellationToken).ConfigureAwait(false);
            // The Principal's attachment rules hold for this report too: its
            // required companions must be confirmed and go with it.
            var secondConfirmed = second.Artifacts
                .Where(artifact => artifact.Status == CaseReportArtifactStatus.Confirmed)
                .Select(artifact => artifact.Kind)
                .ToArray();
            var secondChoice = CaseReportDeliveryPolicy.AttachChoice(plan, secondReport.Attach, secondConfirmed);
            secondAttachments = CaseReportDeliveryPolicy.Attachments(second.Id, second.Artifacts, secondChoice);
            var secondHistory = await sendHistory.GetAsync(request.CaseId, otherWork, cancellationToken).ConfigureAwait(false);
            named =
            [
                .. named,
                .. CaseReportDeliveryNaming.Named(
                    secondAttachments,
                    CaseReportDeliveryNaming.ReportName(
                        second.Snapshot, secondHistory.SentCount, facts.ReportNames, facts.CaseType, second.WorkKind),
                    CaseReportDeliveryPolicy.AttachedKinds(second.Id, second.Artifacts, secondChoice),
                    secondReport.AttachmentNames)
            ];
        }

        // No two attachments share a name: a later document is
        // numbered, and a Case file staff did not rename, between the two
        // reports' documents, keeps the name it was filed under; one
        // staff renamed is numbered as a renamed document is.
        var firstCaseFile = documents.Count;
        named = CaseReportDeliveryNaming.Distinct(
            named,
            index => index >= firstCaseFile
                && index < firstCaseFile + caseFiles.Length
                && string.IsNullOrWhiteSpace(caseFileNames[index - firstCaseFile]));

        // A reply to the instruction email, or a new message when there is
        // none, from the mailbox staff chose or else the default.
        var sender = await senders.ExecuteAsync(request.CaseId, request.FromMailboxId, cancellationToken).ConfigureAwait(false);
        var mail = new StaffMailSendCommand(
            request.Actor,
            sender.Mailbox.Id,
            // The transport's generation guard is the mailbox's Generation
            // (G14), never the administration row's concurrency Version.
            sender.Mailbox.Generation,
            StaffMailPurpose.CaseReport,
            // A03's report context is the immutable generation, not the Case:
            // the generation's version is what the transport re-checks.
            generation.Id,
            generation.Version,
            sender.Mode,
            sender.ReplyTo?.Original,
            addressing.To,
            addressing.Cc,
            // The subject staff edited, else the derived one (v48 item C); a
            // new message never carries the instruction's subject.
            CaseReportDeliveryPolicy.Subject(request.Subject, CaseReportDeliveryPolicy.DerivedSubject(sender.ReplyTo, facts)),
            Body: message,
            // Custody keeps its own name for the same bytes.
            named,
            request.OperationKey,
            SecondReport: second is null ? null : new(second.Id, second.Version),
            TidiesCaseCorrespondence: request.TidiesCaseCorrespondence)
        {
            ReportDispatch = new(
                plan.Holds,
                plan.Stop,
                plan.Stop is null ? null : overrideReason,
                plan.AfterSendTasks)
        };
        var report = new ReportSendReadinessRequest(
            request.Actor, request.CaseId, generation.Id, generation.Version, attachments);
        var secondReadiness = second is null
            ? null
            : new ReportSendReadinessRequest(
                request.Actor, request.CaseId, second.Id, second.Version, secondAttachments);
        // What the e-mail carries, as the recipient sees it. A replayed
        // key returns its operation only when the payload, attachments
        // included, is the same, so these are the names it was sent with.
        IReadOnlyList<string> fileNames = [.. named.Select(attachment => attachment.FileName)];
        StaffMailOperation operation;
        try
        {
            operation = await send.SendAsync(new(mail, report, secondReadiness), cancellationToken).ConfigureAwait(false);
        }
        catch (StaffMailOutcomeUnknownException unknown)
        {
            // An Unknown send carries the same names a returned one does.
            throw new StaffMailOutcomeUnknownException(
                unknown.Operation with { AttachmentFileNames = fileNames },
                unknown.InnerException ?? unknown);
        }

        if (generation.IsInitial && operation.State is StaffMailState.Submitted or StaffMailState.Sent)
        {
            await HoldForRepairInvoiceAsync(operation.Id, cancellationToken).ConfigureAwait(false);
        }

        return operation with { AttachmentFileNames = fileNames };
    }

    /// <summary>
    /// The automatic hold, in the same act as the send. The e-mail has gone,
    /// so a hold that fails never fails the send: the Sent Items poll asks
    /// again when it observes the Sent item, and the hold, keyed by the send,
    /// is placed once.
    /// </summary>
    private async Task HoldForRepairInvoiceAsync(Guid operationId, CancellationToken cancellationToken)
    {
        try
        {
            await repairInvoiceHold.ExecuteAsync(operationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Left to the Sent Items poll, as above.
        }
    }
}
