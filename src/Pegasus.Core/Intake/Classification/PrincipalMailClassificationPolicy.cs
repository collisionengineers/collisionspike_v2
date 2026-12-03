using System.Text.RegularExpressions;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake.ThirdPartyReports;

namespace Pegasus.Core.Intake;

/// <summary>
/// Principal-bound message classification over selected current instructions.
/// Additional profiles require their explicit inspection/examination request or
/// evidenced template; PCH Audit and credit repair remain distinct. QDOS uses the
/// operator-guaranteed generated tells: Triage tells live in the email or its attached letter and
/// the work-type notification titles live only inside the attached instruction letter. Body
/// keyword matching is deliberately absent — corpus evidence shows "audit" in a body
/// signals an existing case being chased, not a new instruction. When predicates for more
/// than one category match, the result is Unclassified with the candidates named in its
/// reason, never an invented winner; when none match, the message fails closed as Unclassified.
///
/// QDOS sends triage requests in two templates, and the reviewed
/// corpus shows the body-phrase and subject-line templates to be disjoint. Current
/// cohort counts belong to the versioned evidence/evaluation output rather than this
/// policy comment. All supported tells produce one triage candidate.
///
/// Version 4 drops the garage-allocation, repairs-authorised and report-chase
/// notices and automatic-reply detection as categories (operator, 27 October
/// 2026). An automatic reply is Unclassified. The pre-accident-value dispute
/// sentence remains a tell, and sets <see cref="MailClassificationResult.OpensQuery"/>
/// rather than a category.
///
/// Version 5 reads a selected instruction's RE: subject as reply context only
/// when the message carries In-Reply-To or References, or proves no work.
///
/// Version 6 accepts Baker & Coleman's letter sentence "prepare a desktop
/// report" as their instruction tell, beside the DFD and FW template tells;
/// their earlier letters ask to inspect the vehicle and pass the generic
/// request.
///
/// Version 7 takes a selected United Legal Assistance letter as a standalone
/// Audit by its signature alone, with no original report to evaluate.
///
/// Version 8 adds Parkhouse Assist's tell, its letter's sentence that the
/// engineers "will be doing a DESKTOP INSPECTION".
///
/// Version 9 adds Countrywide's tells, "arrange a physical inspection",
/// "arrange a desktop inspection" and "prepare a desktop report".
///
/// Version 10 adds Parkers Solicitors' tell, its letter's instructing sentence
/// to prepare a Desktop Report.
/// </summary>
public sealed partial class PrincipalMailClassificationPolicy(string principalCode) : IMailClassificationPolicy
{
    public const string Key = "principal_mail_classification";
    public const int Version = 10;

    private const string TriagePhrase = "Triage Only Request";
    private const string TriageSubjectPrefix = "Engineer Triage";
    private const string AuditNotificationTitle = "AUDIT REPORT NOTIFICATION";
    private const string EngineerNotificationTitle = "ENGINEER NOTIFICATION";
    private const string ReportPlusAuditMarker = "REPORT + AUDIT REPORT";
    private const string PavDisputeTell = "The client has confirmed that they do not agree with the figure for the pre-accident value of their vehicle.";

    // The extraction is pure and reads text only, so no retained bytes stand
    // behind this reading; the placeholder only satisfies its provenance field.
    private const string ExtractionSha256 = "audit-mail-classification";

    public string PrincipalCode { get; } = principalCode;
    public string PolicyKey => Key;
    public int PolicyVersion => Version;

    public MailClassificationResult Classify(
        IntakeSourceReadResult readResult,
        IReadOnlyList<IntakeContentFragment>? instructionContent = null)
    {
        ArgumentNullException.ThrowIfNull(readResult);

        if (PrincipalCode != QdosInstructionExtractionPolicy.SupportedPrincipalCode)
        {
            return ClassifySelectedInstruction(readResult, instructionContent ?? []);
        }

        var subject = readResult.TransportEvidence
            .FirstOrDefault(item => item.Source == IntakeEvidenceSource.Subject)?.Value ?? string.Empty;
        var currentContent = PrincipalMailRoutePolicy.CurrentInstructionContent(readResult).ToArray();
        var bodyTexts = currentContent.Where(fragment => fragment.Source == IntakeEvidenceSource.EmailBody)
            .Select(fragment => fragment.Text).ToArray();
        var documentFragments = currentContent
            .Where(fragment => fragment.Source
                is IntakeEvidenceSource.DocumentContent
                or IntakeEvidenceSource.PdfContent)
            .ToArray();
        var documentTexts = documentFragments.Select(fragment => fragment.Text).ToArray();

        var isAutomaticReply = AutomaticReplyRegex().IsMatch(subject);
        var isReplyPrefixed = ReplyPrefixRegex().IsMatch(subject);
        // The tells are generated text with one recorded casing each; the
        // casing is part of what makes them discriminating (a human sentence
        // mentioning "this was a triage only request" is not the tell).
        var hasTriagePhrase = bodyTexts.Any(text =>
            text.Contains(TriagePhrase, StringComparison.Ordinal));
        // The second template's tell is its generated subject line. Anchored
        // past any forward or reply prefix, because every QDOS message reaches
        // us as a staff forward — and because a human writing "about your
        // Engineer Triage query" mid-subject is not the tell, exactly as a
        // human sentence mentioning the body phrase is not.
        var hasTriageSubject = TriageSubjectRegex().IsMatch(subject);
        var attachmentTriageCandidates = documentFragments
            .Where(fragment => IsAttachmentTriageLetter(fragment.Text))
            .GroupBy(fragment => fragment.Text, StringComparer.Ordinal)
            .Select(group => string.Join(" + ", group.Select(fragment => fragment.SourceLabel)))
            .ToArray();
        var hasAttachmentTriage = attachmentTriageCandidates.Length > 0;
        // One candidate from all accepted tells. Adding a second candidate for the same
        // category would resolve to Unclassified, so a message carrying both
        // tells would classify worse than one carrying either.
        var isTriageRequest = hasTriagePhrase || hasTriageSubject;
        var hasAuditTitle = documentTexts.Any(text =>
            text.Contains(AuditNotificationTitle, StringComparison.Ordinal));
        var hasReportPlusAudit = documentTexts.Any(text =>
            text.Contains(EngineerNotificationTitle, StringComparison.Ordinal)
            && text.Contains(ReportPlusAuditMarker, StringComparison.Ordinal));
        var hasPlainEngineerTitle = documentTexts.Any(text =>
            text.Contains(EngineerNotificationTitle, StringComparison.Ordinal)
            && !text.Contains(ReportPlusAuditMarker, StringComparison.Ordinal));
        var hasEngineerTitle = hasPlainEngineerTitle || hasReportPlusAudit;
        // The dispute tell is matched case-exactly with only line wrapping tolerated, on the
        // current body alone: a notice quoted under a later reply is not fresh work.
        var hasPavDispute = bodyTexts.Any(text => PavDisputeLetterRegex().IsMatch(text));

        MailClassificationPredicateResult[] predicates =
        [
            new(
                "subject.automatic-reply",
                isAutomaticReply,
                isAutomaticReply
                    ? "The subject carries the generated 'Automatic reply:' prefix."
                    : "The subject carries no 'Automatic reply:' prefix."),
            new(
                "subject.reply-prefix",
                isReplyPrefixed,
                isReplyPrefixed
                    ? "The subject carries a reply prefix; the classification mirrors the underlying category with reply context."
                    : "The subject carries no reply prefix."),
            new(
                "body.triage-only-request",
                hasTriagePhrase,
                hasTriagePhrase
                    ? $"An email body contains the operator-guaranteed phrase '{TriagePhrase}'."
                    : $"No email body contains the phrase '{TriagePhrase}'."),
            new(
                "subject.engineer-triage",
                hasTriageSubject,
                hasTriageSubject
                    ? $"The subject opens with the generated Triage line '{TriageSubjectPrefix}'."
                    : $"The subject does not open with '{TriageSubjectPrefix}'."),
            new(
                "attachment.triage-only-request",
                hasAttachmentTriage,
                hasAttachmentTriage
                    ? $"An attached document contains the generated title '{TriagePhrase}'."
                    : $"No attached document contains the title '{TriagePhrase}'."),
            new(
                "attachment.audit-report-notification",
                hasAuditTitle,
                hasAuditTitle
                    ? $"An attached document contains the generated title '{AuditNotificationTitle}'."
                    : $"No attached document contains the title '{AuditNotificationTitle}'."),
            new(
                "attachment.engineer-notification",
                hasEngineerTitle,
                hasEngineerTitle
                    ? hasReportPlusAudit
                        ? $"An attached document contains the generated title '{EngineerNotificationTitle} ({ReportPlusAuditMarker})'."
                        : $"An attached document contains the generated title '{EngineerNotificationTitle}' without the '{ReportPlusAuditMarker}' marker."
                    : $"No attached document contains the title '{EngineerNotificationTitle}'."),
            new(
                "body.pav-dispute-letter",
                hasPavDispute,
                hasPavDispute
                    ? $"The email body contains the generated dispute sentence '{PavDisputeTell}'."
                    : $"The email body does not contain '{PavDisputeTell}'.")
        ];

        // An automatic reply is correspondence: it is not given a category, even
        // when another tell is also present (operator, 27 October 2026).
        if (isAutomaticReply)
        {
            return MailClassificationResult.Unclassified(
                predicates,
                "The subject carries the generated 'Automatic reply:' prefix; an automatic reply is not classified.",
                Key,
                Version,
                hasPavDispute);
        }

        var candidates = new List<ClassificationCandidate>();
        if (isTriageRequest)
        {
            candidates.Add(new(MailCategory.TriageRequest, null));
        }

        // A body/subject tell and the first attached rendering are evidence for the same
        // request. Further distinct attachment content is a separate candidate.
        foreach (var attachmentIdentity in attachmentTriageCandidates.Skip(isTriageRequest ? 1 : 0))
        {
            candidates.Add(new(MailCategory.TriageRequest, null, attachmentIdentity));
        }

        if (hasAuditTitle)
        {
            candidates.Add(new(MailCategory.NewInstruction, CaseType.Audit));
        }

        if (hasPlainEngineerTitle)
        {
            candidates.Add(new(MailCategory.NewInstruction, CaseType.Inspection));
        }

        if (hasReportPlusAudit)
        {
            candidates.Add(new(MailCategory.NewInstruction, CaseType.InspectionAndAudit));
        }

        if (candidates.Count == 0)
        {
            return MailClassificationResult.Unclassified(
                predicates,
                "No accepted classification predicate matched; the message fails closed for staff review.",
                Key,
                Version,
                hasPavDispute);
        }

        if (candidates.Count > 1)
        {
            var names = string.Join(", ", candidates.Select(candidate => CandidateName(candidate, candidates)));
            return MailClassificationResult.Unclassified(
                predicates,
                $"Predicates for more than one category matched simultaneously; no winner is invented. Candidates: {names}.",
                Key,
                Version,
                hasPavDispute);
        }

        var candidate = candidates[0];
        var category = candidate.Category;
        var caseType = candidate.CaseType;

        var standaloneAuditReport = caseType == CaseType.Audit
            ? EvaluateStandaloneAuditReport(readResult)
            : null;

        return MailClassificationResult.Classified(
            category,
            predicates,
            "Exactly one accepted classification predicate family matched.",
            Key,
            Version,
            caseType,
            standaloneAuditReport,
            isReplyPrefixed,
            hasPavDispute);
    }

    private static string CandidateName(
        ClassificationCandidate candidate,
        IReadOnlyList<ClassificationCandidate> candidates)
    {
        var name = MailCategories.Code(candidate.Category);
        var sameCategoryCount = candidates.Count(item => item.Category == candidate.Category);
        if (sameCategoryCount <= 1)
        {
            return name;
        }

        return candidate.CaseType is not null
            ? $"{name}/{candidate.CaseType}"
            : candidate.Identity is not null
                ? $"{name}/{candidate.Identity}"
                : name;
    }

    private MailClassificationResult ClassifySelectedInstruction(
        IntakeSourceReadResult readResult,
        IReadOnlyList<IntakeContentFragment> instructionContent)
    {
        var subject = readResult.TransportEvidence
            .FirstOrDefault(item => item.Source == IntakeEvidenceSource.Subject)?.Value ?? string.Empty;
        var texts = instructionContent
            .Select(fragment => StaffForwardBodyCleaner.SplitForwardedHeader(fragment.Text).Body)
            .ToArray();
        // Every ULA instruction is a standalone Audit: the selected content is
        // the letter the ULA signature matched, and it carries no wording tell.
        // A ULA message no letter
        // was selected from proves no work.
        var standaloneUlaAudit = PrincipalCode == UlaInstructionExtractionPolicy.SupportedPrincipalCode
            && texts.Length > 0;
        var audit = standaloneUlaAudit
            || (PrincipalCode == PchInstructionExtractionPolicy.SupportedPrincipalCode
                && texts.Any(text => text.Contains("NEW INSTRUCTION (Connexus Audit Report)", StringComparison.OrdinalIgnoreCase)));
        var creditRepair = PrincipalCode == PchInstructionExtractionPolicy.SupportedPrincipalCode
            && texts.Any(text => text.Contains("CREDIT REPAIR", StringComparison.OrdinalIgnoreCase)
                && text.Contains("Inspection Request", StringComparison.OrdinalIgnoreCase));
        // DFD's tell is the title of its attached instruction form, "Engineer
        // instruction request"; FW's is its template's "New INSTRUCTIONS:"
        // heading; Parkhouse Assist's is its letter's sentence about the
        // desktop inspection; Countrywide's is the request its e-mail opens
        // with; Parkers Solicitors' is its letter's instructing sentence to
        // prepare a Desktop Report.
        var inspection = creditRepair || (!audit && texts.Any(text =>
            ExplicitInspectionRequestRegex().IsMatch(text)
            || (PrincipalCode == "DFD" && text.Contains("Engineer instruction request", StringComparison.OrdinalIgnoreCase))
            || (PrincipalCode == "FW" && text.Contains("New INSTRUCTIONS:", StringComparison.OrdinalIgnoreCase))
            || (PrincipalCode == BcInstructionExtractionPolicy.SupportedPrincipalCode
                && text.Contains("prepare a desktop report", StringComparison.OrdinalIgnoreCase))
            || (PrincipalCode == CwInstructionExtractionPolicy.SupportedPrincipalCode
                && CountrywideRequestRegex().IsMatch(text))
            || (PrincipalCode == ParkersInstructionExtractionPolicy.SupportedPrincipalCode
                && ParkersDesktopReportRegex().IsMatch(text))
            || (PrincipalCode == PhouseInstructionExtractionPolicy.SupportedPrincipalCode
                && text.Contains("will be doing a DESKTOP INSPECTION", StringComparison.OrdinalIgnoreCase))));
        // In-Reply-To and References establish reply context and a RE: subject
        // is only the fallback. A RE: subject on a message that carries
        // neither header does not stop an instruction that proves its work:
        // Robert James Solicitors write "Re:<file number>/<client>", meaning
        // "regarding", on fresh instructions.
        // A reader that could not tell (no root e-mail, or no reply identities)
        // keeps the prefix as reply context.
        var isReplyContext = ReplyPrefixRegex().IsMatch(subject)
            && (readResult.RootEmail?.ReplyIdentities is not { Count: 0 } || (!audit && !inspection));
        MailClassificationPredicateResult[] predicates =
        [
            new("instruction.explicit-audit", audit, standaloneUlaAudit
                ? "The selected ULA instruction is a standalone Audit."
                : "The selected PCH instruction explicitly requests a Connexus Audit Report."),
            new("instruction.explicit-inspection", inspection, "The selected instruction contains an evidenced inspection request."),
            new("subject.reply-context", isReplyContext, "The subject identifies correspondence in a reply thread.")
        ];
        if (AutomaticReplyRegex().IsMatch(subject) || isReplyContext
            || (!audit && !inspection))
        {
            return MailClassificationResult.Unclassified(predicates,
                "No unambiguous current inspection or Audit request was proved by the selected instruction.", Key, Version);
        }
        if (audit && inspection)
        {
            return MailClassificationResult.Unclassified(predicates,
                "Separate Audit and credit-repair requests compete; no work type is selected. Candidates: audit, inspection.", Key, Version);
        }
        return MailClassificationResult.Classified(
            MailCategory.NewInstruction,
            predicates, "The selected instruction explicitly identifies the requested work.", Key, Version,
            audit ? CaseType.Audit : CaseType.Inspection,
            // A ULA Audit has no original engineer's report to evaluate: its
            // work waits for the garage's estimate instead.
            audit && !standaloneUlaAudit ? EvaluateStandaloneAuditReport(readResult, instructionContent) : null);
    }

    private sealed record ClassificationCandidate(
        MailCategory Category,
        CaseType? CaseType,
        string? Identity = null);

    private static bool IsAttachmentTriageLetter(string text) =>
        text.Contains(TriagePhrase, StringComparison.Ordinal)
        && text.Contains("Our Ref", StringComparison.Ordinal)
        && text.Contains("Our Client", StringComparison.Ordinal)
        && text.Contains("Registration", StringComparison.Ordinal)
        && InitialAssessmentRequestRegex().IsMatch(text)
        && OfficialInspectionWillFollowRegex().IsMatch(text);

    private static StandaloneAuditReportEvaluation? EvaluateStandaloneAuditReport(
        IntakeSourceReadResult readResult,
        IReadOnlyList<IntakeContentFragment>? instructionContent = null)
    {
        var attachments = PrincipalMailRoutePolicy.CurrentInstructionContent(readResult)
            .Where(fragment => fragment.Source is IntakeEvidenceSource.DocumentContent or IntakeEvidenceSource.PdfContent)
            .Where(fragment => fragment.SourceLabel.Contains(", attachment ", StringComparison.Ordinal))
            .GroupBy(fragment => AssetSourceLabel(fragment.SourceLabel), StringComparer.Ordinal)
            .Select(group => new
            {
                AssetSourceLabel = group.Key,
                HasInstruction = instructionContent is null
                    ? group.Any(fragment => fragment.Text.Contains(AuditNotificationTitle, StringComparison.Ordinal))
                    : instructionContent.Any(fragment => string.Equals(
                        InstructionExtractionPolicySelector.DocumentIdentity(fragment.SourceLabel), group.Key,
                        StringComparison.Ordinal)),
                HasRepairable = group.Any(fragment => ContainsRepairable(fragment.Text)),
                HasTotalLoss = group.Any(fragment => ContainsTotalLoss(fragment.Text)),
                Fragments = group.ToArray()
            })
            .ToArray();

        // An Audit is not inferred from the email body or from a lone
        // notification.  It requires two distinct document attachments: the
        // generated Audit instruction and the original report being audited.
        // The report itself must say one, and only one, of the two outcomes.
        // A report that prints both words (a repairable supplement citing a
        // previous total loss) is read by the report extraction instead (#864).
        if (attachments.Length < 2 || attachments.Count(group => group.HasInstruction) != 1)
        {
            return null;
        }

        var outcomes = attachments
            .Where(group => !group.HasInstruction)
            .Select(group => (
                group.AssetSourceLabel,
                Assessment: group.HasRepairable != group.HasTotalLoss
                    ? group.HasRepairable ? AuditAssessment.Repairable : AuditAssessment.TotalLoss
                    : group.HasRepairable
                        ? ExtractedAssessment(group.Fragments)
                        : (AuditAssessment?)null))
            .Where(group => group.Assessment is not null)
            .ToArray();

        return outcomes.Length == 1
            ? new(outcomes[0].AssetSourceLabel, outcomes[0].Assessment!.Value)
            : null;
    }

    /// <summary>
    /// The outcome the third-party report extraction reads off one attachment
    /// that prints both literals, through the same reading the Original report
    /// cells use. Null when no report signature matches or the report prints
    /// no single readable outcome, so the attachment stays out of the verdict.
    /// </summary>
    private static AuditAssessment? ExtractedAssessment(IReadOnlyList<IntakeContentFragment> fragments)
    {
        var extraction = ThirdPartyReportExtraction.Extract(
            new(IntakeSourceReadStatus.Readable, fragments, [], [], RequiresOcr: false),
            new(Guid.Empty, ExtractionSha256, Occurrence: 0));
        return OriginalReportPrefillPolicy.Read(extraction.Candidate, ExtractionSha256) is
            { OutcomeUnreadable: false, Outcome: { } code }
            ? AuditAssessmentCode.Parse(code)
            : null;
    }

    private static string AssetSourceLabel(string sourceLabel) =>
        InstructionExtractionPolicySelector.DocumentIdentity(sourceLabel);

    private static bool ContainsRepairable(string text) =>
        RepairableLiteralRegex().IsMatch(text)
        && !NegatedRepairableLiteralRegex().IsMatch(text);

    private static bool ContainsTotalLoss(string text) =>
        TotalLossLiteralRegex().IsMatch(text)
        && !NegatedTotalLossLiteralRegex().IsMatch(text);

    [GeneratedRegex(
        @"\b(?:inspect|examine)\b|\b(?:urgent\s+desktop\s+inspection|inspection\s+request|arrange\s+(?:(?:an?|the)\s+)?(?:inspection|examination))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex ExplicitInspectionRequestRegex();

    [GeneratedRegex(
        @"\b(?:arrange\s+a\s+(?:physical|desktop)\s+inspection|prepare\s+a\s+desktop\s+report)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex CountrywideRequestRegex();

    [GeneratedRegex(
        @"\binstruct\s+you\s+to\s+prepare\s+a\s+desktop\s+report\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        100)]
    private static partial Regex ParkersDesktopReportRegex();

    [GeneratedRegex(@"^\s*Automatic reply\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AutomaticReplyRegex();

    // A reply reaches us behind the forward, not in front of it. The comment
    // on TriageSubjectRegex already records why — "every QDOS message reaches
    // us as a staff forward" — so the ordinary shape of a reply in this
    // mailbox is "FW: RE: ...", and an anchor that only accepts a leading
    // "RE:" reads that as a brand-new message. For a Triage request the
    // consequence was a second Triage opened for ordinary thread
    // correspondence: reply context is what makes Triage opening ask whether
    // the thread already holds a Case or Triage.
    //
    // Matching a reply anywhere in the chain needs no new anchor shape: any
    // chain containing "RE:" either opens with it, or reaches it past
    // forwards. Written with the same must-consume-a-literal iteration as
    // TriageSubjectRegex, so it inherits that regex's linear-time argument
    // rather than restating it.
    [GeneratedRegex(
        @"^\s*(?:(?i:FW|FWD)\s*:\s*)*(?i:RE)\s*:",
        RegexOptions.CultureInvariant)]
    private static partial Regex ReplyPrefixRegex();

    // The forward and reply prefixes are matched case-insensitively because
    // mail clients disagree about them; "Engineer Triage" is not, because the
    // casing of a generated line is part of what makes it discriminating.
    //
    // Leading whitespace is consumed once, before the group, and never inside
    // it. Written as `(?:\s*(?:RE|FW|FWD)\s*:\s*)*` the trailing \s* of one
    // iteration and the leading \s* of the next match the same spaces, so a
    // subject that ultimately fails to match has exponentially many parses to
    // enumerate: "Re:  " twenty times — an 85-character subject — took over
    // five seconds here, against zero for this form. Every iteration must now
    // consume a literal prefix, so the match is linear. The subject is
    // third-party input from an approved mailbox, and this runs on every
    // received message.
    [GeneratedRegex(
        @"^\s*(?:(?i:RE|FW|FWD)\s*:\s*)*Engineer Triage\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex TriageSubjectRegex();

    [GeneratedRegex(
        @"(?im)^[ \t]*Please\s+provide\s+an\s+initial\s+assessment\s+of\s+whether\s+the\s+vehicle\s+is\s+roadworthy\s+(?:and|and/or)\s+repairable\.[ \t]*\r?$",
        RegexOptions.CultureInvariant,
        100)]
    private static partial Regex InitialAssessmentRequestRegex();

    [GeneratedRegex(
        @"(?im)^[ \t]*(?:An?\s+)?official\s+inspection\s+instruction\s+will\s+follow\.[ \t]*\r?$",
        RegexOptions.CultureInvariant,
        100)]
    private static partial Regex OfficialInspectionWillFollowRegex();

    // The dispute sentence, verbatim, with each space allowed to be a line wrap. Case is
    // significant: a handler typing the same words is not the tell.
    [GeneratedRegex(
        @"The\s+client\s+has\s+confirmed\s+that\s+they\s+do\s+not\s+agree\s+with\s+the\s+figure\s+for\s+the\s+pre-accident\s+value\s+of\s+their\s+vehicle\.",
        RegexOptions.CultureInvariant,
        100)]
    private static partial Regex PavDisputeLetterRegex();

    // A word occurrence is not automatically a report outcome: "unrepairable",
    // "not repairable", and "not a total loss" must never allocate a permanent
    // Audit identity. The report is accepted only on an unnegated literal.
    [GeneratedRegex(@"\brepairable\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepairableLiteralRegex();

    [GeneratedRegex(@"\b(?:not|no)\b(?:\s+(?:a|the))?[\s-]+repairable\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NegatedRepairableLiteralRegex();

    [GeneratedRegex(@"\btotal[\s-]+loss\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TotalLossLiteralRegex();

    [GeneratedRegex(@"\b(?:not|no)\b(?:\s+(?:a|the))?[\s-]+total[\s-]+loss\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NegatedTotalLossLiteralRegex();
}
