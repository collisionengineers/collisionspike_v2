using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Documents;

/// <summary>
/// Marks a filed document as the Audit's original report and fills the
/// Original report cells from its own reading (v28 P51). The document is read
/// before the store's transaction opens; a document that cannot be read is
/// still marked, and its cells stay hand-entered.
/// </summary>
public sealed class MarkAsOriginalReport(IMarkAsOriginalReportStore store, IReadOriginalReport originalReport)
{
    private readonly IMarkAsOriginalReportStore _store =
        store ?? throw new ArgumentNullException(nameof(store));

    private readonly IReadOriginalReport _originalReport =
        originalReport ?? throw new ArgumentNullException(nameof(originalReport));

    public async Task<OriginalReportRecorded> ExecuteAsync(
        MarkAsOriginalReportCommand command,
        CancellationToken cancellationToken = default)
    {
        OriginalReportPolicy.ValidateRequest(command);
        var reading = await _originalReport.ForDocumentAsync(
            command.Actor,
            command.CaseId,
            command.DocumentOccurrenceId,
            command.DocumentVersionId,
            cancellationToken);
        return await _store.MarkAsOriginalReportAsync(command, reading, cancellationToken);
    }
}

public static class OriginalReportPolicy
{
    /// <summary>
    /// <b>Original report missing</b>: an Audit of an original
    /// engineer's report with neither a filed original report nor
    /// standalone-Audit evidence kept at intake.
    /// </summary>
    public static bool IsMissing(
        CaseType caseType,
        AuditWorkflowKind auditWorkflow,
        Guid? standaloneAuditEvidenceId,
        bool hasCurrentAuditReport) =>
        ReadsTheDocuments(caseType, auditWorkflow, standaloneAuditEvidenceId)
        && !hasCurrentAuditReport;

    /// <summary>
    /// Whether <see cref="IsMissing"/> turns on the Case's filed documents: an
    /// Audit with no standalone-Audit evidence kept at intake. Any other Case
    /// is never missing its original report, so a caller that has not read its
    /// documents need not. A Garage authorisation and invoice Audit has no
    /// original report to file or to recognise.
    /// </summary>
    public static bool ReadsTheDocuments(
        CaseType caseType,
        AuditWorkflowKind auditWorkflow,
        Guid? standaloneAuditEvidenceId) =>
        caseType == CaseType.Audit
        && auditWorkflow == AuditWorkflowKind.OriginalEngineerReport
        && standaloneAuditEvidenceId is null;

    /// <summary>
    /// Whether a report filed on the Case now is recognised as its original
    /// report: the report is missing and the Audit is still open,
    /// the same Cases staff may mark one on.
    /// </summary>
    public static bool AwaitsRecognition(
        CaseType caseType,
        AuditWorkflowKind auditWorkflow,
        CaseLifecycleState state,
        bool isArchived,
        Guid? standaloneAuditEvidenceId,
        bool hasCurrentAuditReport) =>
        IsMissing(caseType, auditWorkflow, standaloneAuditEvidenceId, hasCurrentAuditReport)
        && !isArchived
        && !CaseLifecycleRules.IsTerminal(state);

    /// <summary>
    /// A retained file that may be the original report: the uploaded file
    /// itself or a message's attachment, never a photograph and never the
    /// message, whose instruction letter prints dates and references of its own.
    /// </summary>
    public static bool IsRecognitionCandidate(IntakeAssetRecord asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return (asset.Kind == IntakeAssetKind.Source && asset.Disposition == IntakeAssetDisposition.Source
                || asset.Kind == IntakeAssetKind.Attachment && asset.Disposition == IntakeAssetDisposition.Attachment)
            && !InstructionEvidenceImages.IsImage(asset.MediaType)
            && !EmailSourceFormat.IsMailMessage(asset.FileName, asset.MediaType);
    }

    public static void ValidateRequest(MarkAsOriginalReportCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        StaffAuthorization.Require(command.Actor, StaffAccessRight.PerformCasework);
        if (command.CaseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(command));
        }
        if (command.DocumentOccurrenceId == Guid.Empty)
        {
            throw new ArgumentException("A document occurrence is required.", nameof(command));
        }
        if (command.DocumentVersionId == Guid.Empty)
        {
            throw new ArgumentException("A document version is required.", nameof(command));
        }
        if (command.ExpectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(command),
                "The expected case version cannot be negative.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(command.OperationKey);
        if (command.OperationKey.Trim().Length > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(command),
                "The operation key cannot exceed 100 characters.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(command.EditLeaseToken);
    }

    public static void RequireEligible(
        CaseType caseType,
        AuditWorkflowKind auditWorkflow,
        CaseLifecycleState state,
        DocumentSemanticRole currentRole)
    {
        if (caseType != CaseType.Audit)
        {
            throw new InvalidOperationException(
                "An original report can be recorded only for an Audit case.");
        }
        if (auditWorkflow != AuditWorkflowKind.OriginalEngineerReport)
        {
            throw new InvalidOperationException(PrincipalAuditWorkflowPolicy.NoOriginalReport);
        }
        if (CaseLifecycleRules.IsTerminal(state))
        {
            throw new InvalidOperationException(
                "An original report can be recorded only for an open Audit case.");
        }
        if (currentRole == DocumentSemanticRole.Image)
        {
            throw new InvalidOperationException(
                "An image cannot be marked as the original report.");
        }
    }
}
