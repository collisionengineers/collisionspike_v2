using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The stored garage facts of a Case (<see cref="CaseGarageFacts"/>), read
/// once for every owner that asks: the Review gate, the authorisation acts,
/// the report blockers, the repair invoice hold and the Worker's
/// reconciliation. A Case that is not a
/// Garage authorisation and invoice Audit costs no read.
/// </summary>
internal static class CaseGarage
{
    /// <summary>
    /// The facts of a Case being created: nothing is filed or authorised yet,
    /// so a Garage authorisation and invoice Audit starts Not ready until its
    /// External estimate arrives.
    /// </summary>
    internal static CaseGarageFacts ForNewCase(CaseEntity caseEntity) =>
        new(Applies(caseEntity), false, false, false, false);

    /// <summary>The same, before the Case row exists: its type and its Principal's Audit workflow.</summary>
    internal static CaseGarageFacts ForNewCase(CaseType caseType, string principalAuditWorkflowCode) =>
        new(
            GarageAuthorisationPolicy.Applies(
                caseType,
                PrincipalAuditWorkflowPolicy.ForNewCase(
                    caseType, PrincipalAuditWorkflowPolicy.Parse(principalAuditWorkflowCode))),
            false,
            false,
            false,
            false);

    internal static bool Applies(CaseEntity caseEntity) => Applies(caseEntity.Type, caseEntity.AuditWorkflow);

    internal static bool Applies(string caseTypeCode, string auditWorkflowCode) =>
        GarageAuthorisationPolicy.Applies(
            CaseTypeCodes.Parse(caseTypeCode),
            PrincipalAuditWorkflowPolicy.Parse(auditWorkflowCode));

    /// <summary>The Case's stored facts. Unsaved changes in <paramref name="db"/> are not read.</summary>
    internal static Task<CaseGarageFacts> ReadAsync(
        PegasusDbContext db,
        CaseEntity caseEntity,
        DateTimeOffset? garageAuthorisedAtUtc,
        CancellationToken cancellationToken) =>
        ReadAsync(
            db, caseEntity.Id, caseEntity.Type, caseEntity.AuditWorkflow, garageAuthorisedAtUtc, cancellationToken);

    /// <summary>The same, for a reader that projected the Case's type and Audit workflow codes.</summary>
    internal static async Task<CaseGarageFacts> ReadAsync(
        PegasusDbContext db,
        Guid caseId,
        string caseTypeCode,
        string auditWorkflowCode,
        DateTimeOffset? garageAuthorisedAtUtc,
        CancellationToken cancellationToken)
    {
        if (!Applies(caseTypeCode, auditWorkflowCode))
        {
            return CaseGarageFacts.None;
        }

        var outcome = await db.CaseAssessmentFields.AsNoTracking()
            .Where(field => field.WorkId == caseId && field.FieldPath == AssessmentVocabulary.Outcome)
            .Select(field => field.Value)
            .SingleOrDefaultAsync(cancellationToken);
        return new(
            true,
            garageAuthorisedAtUtc is not null,
            GarageAuthorisationPolicy.IsWaived(outcome),
            await HasConfirmedAsync(db, caseId, DocumentSemanticRole.ExternalEstimate, cancellationToken),
            await HasConfirmedAsync(db, caseId, DocumentSemanticRole.RepairInvoice, cancellationToken),
            await EfCaseReportSendHistoryQueries.InitialReportSentAsync(db, caseId, cancellationToken));
    }

    /// <summary>The same, for a caller that holds only the Case's id.</summary>
    internal static async Task<CaseGarageFacts> ReadAsync(
        PegasusDbContext db,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var workflow = await db.CaseWorkflows.AsNoTracking()
            .Include(item => item.Case)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        return workflow is null
            ? CaseGarageFacts.None
            : await ReadAsync(db, workflow.Case, workflow.GarageAuthorisedAtUtc, cancellationToken);
    }

    /// <summary>
    /// Whether the Case holds a filed document of <paramref name="role"/> that
    /// is current, not removed and confirmed in custody: the files the Case's
    /// own Files list shows as kept.
    /// </summary>
    internal static Task<bool> HasConfirmedAsync(
        PegasusDbContext db,
        Guid caseId,
        DocumentSemanticRole role,
        CancellationToken cancellationToken) =>
        Confirmed(db, role).AnyAsync(occurrence => occurrence.CaseId == caseId, cancellationToken);

    /// <summary>The confirmed, current, kept occurrences of one type, for a query to join.</summary>
    internal static IQueryable<DocumentOccurrenceEntity> Confirmed(PegasusDbContext db, DocumentSemanticRole role) =>
        Confirmed(db).Where(occurrence => occurrence.SemanticRole == role);

    /// <summary>
    /// The confirmed, current, kept occurrences of every type that Pegasus did
    /// not generate: the one definition the typed reads above and the report
    /// send's offered External estimates and Repair invoices share.
    /// </summary>
    internal static IQueryable<DocumentOccurrenceEntity> Confirmed(PegasusDbContext db) =>
        Kept(db).Where(occurrence => occurrence.Source != DocumentSource.Generated);

    /// <summary>
    /// The confirmed, current, kept occurrences of every type, those Pegasus
    /// filed itself included: a Glass's session's CE estimates are filed so.
    /// </summary>
    internal static IQueryable<DocumentOccurrenceEntity> Kept(PegasusDbContext db) =>
        db.Set<DocumentOccurrenceEntity>().AsNoTracking()
            .Where(occurrence => db.Set<DocumentVersionEntity>().Any(version =>
                version.Id == occurrence.VersionId
                && version.IsCurrent
                && !version.IsLogicallyRemoved
                && version.CustodyStatus == DocumentCustodyStatus.Confirmed));

    /// <summary>
    /// The Garage authorisation and invoice Audits a stored fact may now move
    /// on: one Held on its automatic hold for the repair invoice that has a
    /// confirmed Repair invoice, and one Not ready on its way into Review,
    /// with no Engineer, whose instruction and images are complete and whose
    /// External estimate is confirmed. A Case somebody is editing is left for
    /// the next run, so the session's version does not move under it. The
    /// page after <paramref name="after"/> in Case id order, so a run passes
    /// over a candidate it could not move.
    /// </summary>
    internal static async Task<IReadOnlyList<Guid>> CandidatesAsync(
        PegasusDbContext db,
        DateTimeOffset nowUtc,
        bool customised,
        Guid? after,
        Guid? until,
        int limit,
        CancellationToken cancellationToken)
    {
        var switches = CaseReviewGate.Switches(await CaseReviewGate.ReadCustomisedAsync(
            db, await EfWorkflowConfigurationStore.ReadAsync(db, cancellationToken), cancellationToken));
        if (customised && switches.Customised.Count == 0)
        {
            return [];
        }

        var afterId = after ?? Guid.Empty;
        var untilId = until ?? Guid.Empty;
        var notReady = nameof(CaseLifecycleState.NotReady);
        var held = nameof(CaseLifecycleState.Held);
        var audit = CaseTypeCodes.ToCode(CaseType.Audit);
        var estimates = Confirmed(db, DocumentSemanticRole.ExternalEstimate);
        var invoices = Confirmed(db, DocumentSemanticRole.RepairInvoice);
        var garageAudits = db.CaseWorkflows.AsNoTracking()
            .Where(workflow => workflow.ArchivedAtUtc == null
                && (after == null || workflow.CaseId.CompareTo(afterId) > 0)
                && (until == null || workflow.CaseId.CompareTo(untilId) <= 0)
                && (workflow.EditLeaseExpiresAtUtc == null || workflow.EditLeaseExpiresAtUtc <= nowUtc)
                && workflow.Case.Type == audit
                && workflow.Case.AuditWorkflow == PrincipalAuditWorkflowPolicy.GarageAuthorisationAndInvoiceCode);
        // A customised Principal's Not ready Case may meet its own
        // requirements without the standard's two flags; the standard's
        // Cases, and every Case on a repair-invoice hold, are read as before.
        var candidates = customised
            ? CaseReviewGate.MayMeetOwnRequirements(db, garageAudits, switches)
                .Where(workflow => workflow.State == notReady
                    && workflow.AssignedEngineerId == null
                    && estimates.Any(estimate => estimate.CaseId == workflow.CaseId))
            : garageAudits.Where(workflow =>
                (workflow.State == held
                    && workflow.HoldAwaitsRepairInvoice
                    && invoices.Any(invoice => invoice.CaseId == workflow.CaseId))
                || (workflow.State == notReady
                    && !switches.Customised.Contains(workflow.Case.PrincipalId)
                    && workflow.AssignedEngineerId == null
                    && workflow.Case.InstructionComplete
                    && workflow.Case.ImagesComplete
                    && estimates.Any(estimate => estimate.CaseId == workflow.CaseId)));
        return await candidates
            .OrderBy(workflow => workflow.CaseId)
            .Select(workflow => workflow.CaseId)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}
