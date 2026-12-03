using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Mcp;

internal sealed record ReportArtifactToolItem(
    Guid ArtifactId,
    string Kind,
    string Status,
    string Filing,
    string? FileName,
    string? MediaType,
    string? Sha256,
    long? ContentLength,
    Guid? DocumentId,
    Guid? DocumentVersionId,
    bool IsApproved);

internal sealed record ReportGenerationToolItem(
    Guid GenerationId,
    string WorkKind,
    string State,
    bool IsCurrent,
    bool IsStale,
    DateTimeOffset GeneratedAtUtc,
    long CaseVersion,
    Guid? SupersededById,
    IReadOnlyList<ReportArtifactToolItem> Artifacts,
    [property: Description("Whether the generation is a Garage authorisation and invoice Audit's initial report: made once the garage is authorised and before the repairer's invoice, with no fee note and no ULA Invoice.")]
    bool Initial);

internal sealed record ReportApprovalToolItem(
    Guid ApprovalId,
    string ArtifactIdentity,
    string ArtifactSha256,
    string ApprovedByKind,
    string ApprovedBy,
    DateTimeOffset ApprovedAtUtc);

internal sealed record ReportSentEvidenceToolItem(
    Guid EvidenceId,
    string MailboxIdentity,
    string InternetMessageIdentity,
    DateTimeOffset SentAtUtc,
    DateTimeOffset? LinkedAtUtc);

internal sealed record ReportListToolResult(
    Guid CaseId,
    string Work,
    long CaseVersion,
    string State,
    IReadOnlyList<ReportGenerationToolItem> Generations,
    ReportApprovalToolItem? Approval,
    ReportSentEvidenceToolItem? SentEvidence,
    IReadOnlyList<ReportSentEvidenceToolItem> AvailableSentEvidence,
    string CorrelationId);

internal sealed record ReportReadinessToolItem(
    string Requirement,
    string Source,
    string WhyOutstanding,
    string HowToResolve);

internal sealed record ReportActionToolResult(
    Guid CaseId,
    string Action,
    string Outcome,
    long CaseVersion,
    string State,
    Guid? GenerationId,
    IReadOnlyList<ReportArtifactToolItem> Artifacts,
    IReadOnlyList<ReportReadinessToolItem> NotReadyReasons,
    string? FeeNoteOutcome,
    [property: Description("The Principal's own invoice (the ULA Invoice), made after the report for a Principal whose setting asks for it, on a Repairable or Contract repair outcome.")]
    string? PrincipalInvoiceOutcome,
    [property: Description("The images document, made after the report when the Principal's rules require it at send.")]
    string? ImagePackOutcome,
    [property: Description("The Repair Spec (the figure breakdown), made after the report when the Principal's rules require it at send.")]
    string? RepairSpecOutcome,
    string OperationKey);

/// <summary>
/// Automation Actor report tools: the Case's report
/// generations, and the acts staff take on them — Generate report (which goes
/// on to make the separate fee note, then the Principal's own invoice for a
/// Principal whose setting asks for it, then the companions the
/// Principal's rules require), the Repair Spec and images companion
/// documents, recording report approval, and linking or unlinking retained
/// report-Sent evidence — through the same Core commands, lease and version
/// guards as the Case page. The operator approved report generation and
/// approval for the Automation Actor (7 October 2026). Nothing here sends:
/// sending is <c>pegasus_report_send</c>, under <c>automation.send</c>.
/// </summary>
[McpServerToolType]
internal sealed class ReportMcpTools(
    ICaseReportGenerationStore reportGenerations,
    IGenerateCaseReport generateReport,
    IRecordCaseReportApproval recordApproval,
    ILinkReportEvidence linkEvidence,
    IUnlinkReportEvidence unlinkEvidence,
    IGetCaseHeader getCaseHeader,
    IAvailableReportSentEvidenceQueries availableEvidence,
    CaseReportActs reportActs,
    ICaseWorkflowQueries workflowQueries,
    AutomationMcpAuditor auditor,
    Pegasus.Web.Presentation.OneCommandEdit leases)
{
    private static readonly string[] Actions =
    [
        "generate_report", "generate_repair_spec", "generate_image_pack",
        "record_approval", "link_sent_evidence", "unlink_sent_evidence",
    ];

    [McpServerTool(
        Name = "pegasus_report_list",
        Title = "List case reports",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Lists a Case's report generations for one work, as the Case page reads them: each generation's identifier, state (Pending, Confirmed or Stale), whether it is the work's current one, when it was generated and at which case version, whether it is a Garage authorisation and invoice Audit's initial report (initial), and its artifacts (AssessmentReport, FeeNote, PrincipalInvoice, RepairSpecification, ImagePack) with filing state, file name, SHA-256 and whether the recorded report approval names it. Also returns the work's recorded report approval, its linked report-Sent evidence, and the retained Sent evidence available to link.")]
    public async Task<ReportListToolResult> ListAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description("current (the default; the Audit once a Case has one) or inspection (the Inspection report of a Case that has its Audit).")] string? work = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_report_list",
            AutomationMcpAuditor.Resource(caseId),
            async context =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var selector = ParseWork(work);
                var header = await getCaseHeader.ExecuteAsync(new(caseId, context.Actor), cancellationToken)
                    ?? throw new McpException("The case was not found.");
                var (approval, sent) = WorkEvidence(header, selector);
                var generations = await reportGenerations.ListAsync(context.Actor, caseId, selector, cancellationToken);
                var current = generations.FirstOrDefault(generation => generation.SupersededById is null);
                var available = await availableEvidence.ListAsync(cancellationToken);
                return new ReportListToolResult(
                    caseId,
                    WorkName(selector),
                    header.Workflow.Version,
                    header.Workflow.State.ToString(),
                    generations
                        .Select(generation => MapGeneration(generation, current?.Id, approval))
                        .ToArray(),
                    approval is null
                        ? null
                        : new ReportApprovalToolItem(
                            approval.ApprovalId,
                            approval.ArtifactIdentity,
                            approval.ArtifactSha256,
                            approval.ApprovedBy.Kind.ToString(),
                            approval.ApprovedBy.SubjectId,
                            approval.ApprovedAtUtc),
                    sent is null
                        ? null
                        : new ReportSentEvidenceToolItem(sent.EvidenceId, sent.MailboxIdentity, sent.InternetMessageIdentity,
                            sent.SentAtUtc, sent.LinkedAtUtc),
                    available
                        .Select(evidence => new ReportSentEvidenceToolItem(
                            evidence.EvidenceId,
                            evidence.MailboxIdentity,
                            evidence.InternetMessageIdentity,
                            evidence.SentAtUtc,
                            null))
                        .ToArray(),
                    context.TraceIdentifier);
            },
            cancellationToken);
    }

    [McpServerTool(
        Name = "pegasus_report_action",
        Title = "Act on case report",
        ReadOnly = false,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Takes one report act a member of staff takes on the Case page: generate_report (freezes the Case's accepted facts and renders the immutable report, filed to the Case; once it is confirmed the separate fee note is made from the same generation, then the Principal's own invoice (the ULA Invoice), made after the report for a Principal whose setting asks for it, on a Repairable or Contract repair outcome, then the images document and the Repair Spec when the Principal's rules require them at send; a Garage authorisation and invoice Audit's initial report, made once the garage is authorised and before the repairer's invoice, makes no fee note and no ULA Invoice), generate_repair_spec or generate_image_pack (a companion document of a confirmed generation, generationId defaulting to the work's current one), record_approval (records approval of one stored generated artifact, artifactId from pegasus_report_list; while the Case is With Engineer, or on the Inspection report of a Case that has its Audit; this is not a send), link_sent_evidence (links retained report-Sent evidence, evidenceId from pegasus_report_list; the current work's report moves the Case to Post report) or unlink_sent_evidence (reason; the currently linked evidence unless evidenceId names it). Nothing here sends a report; pegasus_report_send does. A generation that is not ready answers outcome NotReady with the reasons and records nothing. Needs the expected case version. A generation keeps the lease; approval and the evidence acts end it.")]
    public async Task<ReportActionToolResult> ActAsync(
        [Description(AutomationToolText.CaseId)] Guid caseId,
        [Description(AutomationToolText.ExpectedCaseVersion)] long expectedVersion,
        [Description("Caller idempotency key prefixed 'mcp:'; replaying the same key returns the same outcome without rendering again.")] string operationKey,
        [Description("The act: generate_report, generate_repair_spec, generate_image_pack, record_approval, link_sent_evidence or unlink_sent_evidence.")] string action,
        [Description("current (the default; the Audit once a Case has one) or inspection (the Inspection report of a Case that has its Audit). unlink_sent_evidence acts on the current work only.")] string? work = null,
        [Description("generate_repair_spec and generate_image_pack: the confirmed generation the companion document extends; omit for the work's current generation.")] Guid? generationId = null,
        [Description("record_approval: the stored generated artifact approved (pegasus_report_list).")] Guid? artifactId = null,
        [Description("link_sent_evidence: the retained report-Sent evidence to link; unlink_sent_evidence: the linked evidence, defaulting to the one linked now.")] Guid? evidenceId = null,
        [Description("Why (case history reason, at most 500 characters). Required for record_approval, link_sent_evidence and unlink_sent_evidence.")] string? reason = null,
        [Description(AutomationToolText.EditLeaseToken)] string? editLeaseToken = null,
        CancellationToken cancellationToken = default)
    {
        return await auditor.CallAsync(
            "pegasus_report_action",
            AutomationMcpAuditor.Resource(caseId),
            operationKey,
            async (context, key) =>
            {
                AutomationMcpErrors.RequireId(caseId, "case identifier");
                var verb = action?.Trim() ?? string.Empty;
                if (!Actions.Contains(verb, StringComparer.Ordinal))
                {
                    throw new McpException("The action must be one of: " + string.Join(", ", Actions) + ".");
                }
                var selector = ParseWork(work);
                var result = verb switch
                {
                    "generate_report" => await GenerateAsync(
                        context, caseId, expectedVersion, key, CaseReportArtifactKind.AssessmentReport,
                        null, selector, editLeaseToken, cancellationToken),
                    "generate_repair_spec" => await GenerateAsync(
                        context, caseId, expectedVersion, key, CaseReportArtifactKind.RepairSpecification,
                        generationId, selector, editLeaseToken, cancellationToken),
                    "generate_image_pack" => await GenerateAsync(
                        context, caseId, expectedVersion, key, CaseReportArtifactKind.ImagePack,
                        generationId, selector, editLeaseToken, cancellationToken),
                    _ => await RecordAsync(
                        context, verb, caseId, expectedVersion, key, selector, artifactId, evidenceId,
                        RequireReason(verb, reason), editLeaseToken, cancellationToken),
                };
                var workflow = await workflowQueries.GetAsync(caseId, cancellationToken)
                    ?? throw new McpException("The case was not found.");
                return new ReportActionToolResult(
                    caseId,
                    verb,
                    result.Outcome,
                    workflow.Version,
                    workflow.State.ToString(),
                    result.Generation?.Id,
                    (result.Generation?.Artifacts ?? [])
                        .Select(artifact => MapArtifact(artifact, approvedSha256: null))
                        .ToArray(),
                    result.Reasons
                        .Select(item => new ReportReadinessToolItem(
                            item.Requirement, item.Source, item.WhyOutstanding, item.HowToResolve))
                        .ToArray(),
                    result.FeeNoteOutcome,
                    result.PrincipalInvoiceOutcome,
                    result.ImagePackOutcome,
                    result.RepairSpecOutcome,
                    key);
            },
            cancellationToken);
    }

    /// <summary>
    /// One Generate, as the Case page's: the Case must be open in a state its
    /// assessment can be read in. The report goes on to
    /// make its separate fee note from the generation it confirmed, under the
    /// same lease, and then the Principal's own invoice; a report not
    /// yet confirmed leaves both to the next generate_report, which replays
    /// the report's operation key.
    /// </summary>
    private async Task<ActOutcome> GenerateAsync(
        AutomationActorContext context,
        Guid caseId,
        long expectedVersion,
        string key,
        CaseReportArtifactKind kind,
        Guid? targetGenerationId,
        CaseWorkSelector selector,
        string? editLeaseToken,
        CancellationToken cancellationToken)
    {
        var actor = context.Actor;
        if (await reportActs.GetAccessAsync(actor, caseId, cancellationToken) == CaseReportActAccess.NotOpen)
        {
            throw new McpException("The case was not found or its report cannot be generated in its state.");
        }
        if (kind != CaseReportArtifactKind.AssessmentReport && targetGenerationId is null)
        {
            targetGenerationId = (await reportGenerations.GetCurrentAsync(actor, caseId, selector, cancellationToken))?.Id
                ?? throw new McpException("The work has no current report generation to extend; generate the report first.");
        }

        return await leases.RunCaseAsync(
            caseId,
            expectedVersion,
            editLeaseToken,
            actor,
            key,
            async token =>
            {
                // One custody batch around the report and its companions: the
                // Case folder is proved once for them all (#1952).
                await using var batch = generateReport.BeginBatch();
                var request = CaseReportActs.RequestFor(
                    actor, caseId, expectedVersion, token, key, kind, targetGenerationId, selector);
                var result = await GenerateOneAsync(request, cancellationToken);
                string? feeNote = null;
                if (CaseReportActs.FeeNoteRequestAfter(
                    request, result, OneCommandEditAuthority.DeriveOperationKey(key, ":fee-note")) is { } feeNoteRequest)
                {
                    // The report stands whatever the fee note's outcome (a
                    // fee note's failure still fails this call, as it did).
                    var feeNoteResult = await GenerateOneAsync(feeNoteRequest, cancellationToken);
                    feeNote = feeNoteResult.Outcome.ToString();
                    if (feeNoteResult.Generation is { } withFeeNote)
                    {
                        result = result with { Generation = withFeeNote };
                    }
                }
                // The Principal's own invoice follows the fee note from the
                // generation as the fee note left it.
                string? principalInvoice = null;
                if (CaseReportActs.PrincipalInvoiceRequestAfter(
                    request, result, OneCommandEditAuthority.DeriveOperationKey(key, ":principal-invoice")) is { } invoiceRequest)
                {
                    var invoiceResult = await GenerateOneAsync(invoiceRequest, cancellationToken);
                    principalInvoice = invoiceResult.Outcome.ToString();
                    if (invoiceResult.Generation is { } withInvoice)
                    {
                        result = result with { Generation = withInvoice };
                    }
                }
                // Then each companion the Principal's rules require at send,
                // from the generation as the invoice left it.
                string? imagePack = null;
                string? repairSpec = null;
                var companions = await reportActs.RequiredCompanionRequestsAfterAsync(
                    request,
                    result,
                    companion => OneCommandEditAuthority.DeriveOperationKey(
                        key, companion == CaseReportArtifactKind.ImagePack ? ":image-pack" : ":repair-spec"),
                    cancellationToken);
                foreach (var companionRequest in companions)
                {
                    var companionResult = await GenerateOneAsync(companionRequest, cancellationToken);
                    if (companionRequest.Kind == CaseReportArtifactKind.ImagePack)
                    {
                        imagePack = companionResult.Outcome.ToString();
                    }
                    else
                    {
                        repairSpec = companionResult.Outcome.ToString();
                    }
                    if (companionResult.Generation is { } withCompanion)
                    {
                        result = result with { Generation = withCompanion };
                    }
                }
                return new ActOutcome(
                    result.Outcome.ToString(), result.Generation, result.Reasons, feeNote, principalInvoice,
                    imagePack, repairSpec);
            },
            cancellationToken);
    }

    private async Task<CaseReportGenerationResult> GenerateOneAsync(
        GenerateCaseReportRequest request,
        CancellationToken cancellationToken)
    {
        CaseReportGenerationResult result;
        try
        {
            result = await generateReport.ExecuteAsync(request, cancellationToken);
        }
        catch (ReportRenderRejectedException refusal)
        {
            // A render refusal says what stopped it, as the Case page shows it.
            throw new McpException(refusal.Message);
        }
        return result.Outcome == CaseReportGenerationOutcome.NotFound
            ? throw new McpException("The case or report generation was not found.")
            : result;
    }

    private async Task<ActOutcome> RecordAsync(
        AutomationActorContext context,
        string verb,
        Guid caseId,
        long expectedVersion,
        string key,
        CaseWorkSelector selector,
        Guid? artifactId,
        Guid? evidenceId,
        string reason,
        string? editLeaseToken,
        CancellationToken cancellationToken)
    {
        var actor = context.Actor;
        ReportApprovalSubmission? submission = null;
        CaseReportGenerationRecord? approved = null;
        Guid evidence = Guid.Empty;
        switch (verb)
        {
            case "record_approval":
                var id = artifactId is { } requested && requested != Guid.Empty
                    ? requested
                    : throw new McpException("The record_approval action needs artifactId.");
                var generations = await reportGenerations.ListAsync(actor, caseId, selector, cancellationToken);
                approved = generations.FirstOrDefault(generation => generation.Artifacts.Any(item => item.Id == id))
                    ?? throw new McpException("The artifact is not a report artifact of this work.");
                var artifact = approved.Artifacts.Single(item => item.Id == id);
                if (artifact.Status != CaseReportArtifactStatus.Confirmed || string.IsNullOrWhiteSpace(artifact.Sha256))
                {
                    throw new McpException("Only a stored generated artifact can be approved.");
                }
                // The approval identity is derived from the call, so a replay
                // of the same operation key records the same approval once.
                submission = new(ApprovalId(caseId, key), artifact.Id.ToString("D"), artifact.Sha256);
                break;
            case "link_sent_evidence":
                evidence = evidenceId is { } link && link != Guid.Empty
                    ? link
                    : throw new McpException("The link_sent_evidence action needs evidenceId.");
                break;
            default:
                evidence = evidenceId is { } named && named != Guid.Empty
                    ? named
                    : (await workflowQueries.GetAsync(caseId, cancellationToken))?.ReportSentEvidence?.EvidenceId
                        ?? throw new McpException("The case has no linked report-Sent evidence to unlink.");
                break;
        }

        // Linking also returns the tasks Report sent created; the tool reads the workflow alone.
        async Task<CaseWorkflowRecord> LinkAsync(LinkReportEvidenceRequest request) =>
            (await linkEvidence.ExecuteAsync(request, cancellationToken)).Workflow;

        await leases.RunCaseAsync(
            caseId,
            expectedVersion,
            editLeaseToken,
            actor,
            key,
            token => verb switch
            {
                "record_approval" => recordApproval.ExecuteAsync(
                    new(caseId, expectedVersion, actor, key, reason, token, submission!, selector),
                    cancellationToken),
                "link_sent_evidence" => LinkAsync(
                    new(caseId, expectedVersion, actor, key, reason, token, evidence, selector)),
                _ => unlinkEvidence.ExecuteAsync(
                    new(caseId, expectedVersion, actor, key, reason, token, evidence),
                    cancellationToken),
            },
            cancellationToken);
        return new ActOutcome("Recorded", approved, [], null, null);
    }

    private static string RequireReason(string verb, string? reason) =>
        string.IsNullOrWhiteSpace(reason)
            ? throw new McpException($"The {verb} action needs a reason.")
            : reason;

    internal static CaseWorkSelector ParseWork(string? work) => work?.Trim() switch
    {
        null or "" or "current" => CaseWorkSelector.Current,
        "inspection" => CaseWorkSelector.Primary,
        _ => throw new McpException("The work must be current or inspection."),
    };

    /// <summary>The selected work's name, as <see cref="ParseWork"/> reads it.</summary>
    internal static string WorkName(CaseWorkSelector selector) =>
        selector == CaseWorkSelector.Primary ? "inspection" : "current";

    /// <summary>
    /// The selected work's recorded approval and linked Sent evidence. The
    /// Case's current work keeps them on the Case's workflow; only the
    /// Inspection work of a Case that has its Audit, a past work, keeps its
    /// own, as the workflow store records them.
    /// </summary>
    private static (ReportApprovalEvidence? Approval, ApprovedMailboxReportSentEvidence? Sent) WorkEvidence(
        CaseHeader header,
        CaseWorkSelector selector) =>
        selector == CaseWorkSelector.Primary && header.Works is { HasAudit: true } works
            ? (works.Primary.ReportApproval, works.Primary.ReportSentEvidence)
            : (header.Workflow.ReportApproval, header.Workflow.ReportSentEvidence);

    private static ReportGenerationToolItem MapGeneration(
        CaseReportGenerationRecord generation,
        Guid? currentId,
        ReportApprovalEvidence? approval) => new(
        generation.Id,
        generation.WorkKind.ToString(),
        generation.State.ToString(),
        generation.Id == currentId,
        generation.State == CaseReportGenerationState.Stale || generation.SupersededById is not null,
        generation.GeneratedAtUtc,
        generation.CaseVersion,
        generation.SupersededById,
        generation.Artifacts.Select(artifact => MapArtifact(artifact, approval?.ArtifactSha256)).ToArray(),
        generation.IsInitial);

    private static ReportArtifactToolItem MapArtifact(CaseReportArtifactRecord artifact, string? approvedSha256) => new(
        artifact.Id,
        artifact.Kind.ToString(),
        artifact.Status.ToString(),
        artifact.Filing.ToString(),
        artifact.FileName,
        artifact.MediaType,
        artifact.Sha256,
        artifact.ContentLength,
        artifact.DocumentId,
        artifact.VersionId,
        approvedSha256 is not null
            && artifact.Sha256 is not null
            && string.Equals(artifact.Sha256, approvedSha256, StringComparison.OrdinalIgnoreCase));

    /// <summary>A stable approval identity for one Case and operation key.</summary>
    private static Guid ApprovalId(Guid caseId, string operationKey) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"report-approval:{caseId:D}:{operationKey}")).AsSpan(0, 16));

    /// <summary>One act's outcome before the Case's new version is read back.</summary>
    private sealed record ActOutcome(
        string Outcome,
        CaseReportGenerationRecord? Generation,
        IReadOnlyList<AssessmentReadinessItem> Reasons,
        string? FeeNoteOutcome,
        string? PrincipalInvoiceOutcome,
        string? ImagePackOutcome = null,
        string? RepairSpecOutcome = null);
}
