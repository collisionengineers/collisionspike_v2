using Pegasus.Core.Cases;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Loads an <see cref="AssessmentReportProjectionInput"/> for a case by
/// reusing the same bounded Assessment workspace query as the screen, then
/// loading confirmed document metadata once. Photograph bytes are opened
/// only when the renderer prints that image, a bounded few at a time; loading
/// the projection, opening the Assessment screen and freezing a generation
/// never read them.
/// </summary>
/// <remarks>
/// The report date is deliberately not set here: a report date is frozen when
/// a generation happens, or stated by a labelled preview. Images are the
/// operator's prepared set (<see cref="ICaseAssetPreparationQueries"/>), never
/// every confirmed image, and each carries its role, order, rotation and crop.
/// </remarks>
internal sealed class EfAssessmentReportProjectionSource(
    IDbContextFactory<PegasusDbContext> contextFactory,
    IGetAssessmentWorkspace getAssessmentWorkspace,
    IDocumentContentStore contentStore,
    IStaffAccountQueries staffAccountQueries,
    ICaseAssetPreparationQueries assetPreparationQueries,
    IListAppliedValuations listAppliedValuations,
    IReadCachedDocumentVersions? cachedVersions = null)
    : IAssessmentReportProjectionSource, ICaseReportSnapshotSource
{
    /// <summary>The preview path: the same facts, with each image openable for print.</summary>
    public async Task<AssessmentReportProjectionInput?> GetAsync(
        Guid caseId, ActionActor actor, CaseWorkSelector work, CancellationToken cancellationToken = default) =>
        (await LoadAsync(caseId, actor, work, reuse: null, cancellationToken))?.Projection;

    /// <summary>
    /// The freeze path: identical facts plus the readiness inputs, so a
    /// generation decides readiness from nothing but persisted state. The
    /// images it carries are never opened: bytes are not frozen.
    /// </summary>
    async Task<CaseReportFreezeInputs?> ICaseReportSnapshotSource.GetAsync(
        Guid caseId, ActionActor actor, CaseWorkSelector work, ReportProjectionReuse? reuse,
        CancellationToken cancellationToken) =>
        await LoadAsync(caseId, actor, work, reuse, cancellationToken);

    private async Task<CaseReportFreezeInputs?> LoadAsync(
        Guid caseId,
        ActionActor actor,
        CaseWorkSelector work,
        ReportProjectionReuse? reuse,
        CancellationToken cancellationToken)
    {
        // Capture the version before any component read. A later workflow read
        // must not relabel an older workspace as if it contained newer facts.
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows
            .AsNoTracking()
            .Where(item => item.CaseId == caseId)
            .Select(item => new
            {
                item.AssignedEngineerId,
                item.SignOffEngineerId,
                item.Version,
                PrincipalCode = item.Case.Principal.Code,
                // The report is addressed to the Principal's organisation.
                PrincipalName = item.Case.Principal.Organization.Name,
                PrincipalAddress = item.Case.Principal.Organization.Address,
                PrincipalPostcode = item.Case.Principal.Organization.Postcode,
                // Whether the report carries vehicle images is the Principal's
                // setting, read with the rest of its row.
                PrincipalReportImages = item.Case.Principal.ReportImages,
                // The VAT number its fee notes print; null is the standard number.
                PrincipalFeeNoteVatNumber = item.Case.Principal.FeeNoteVatNumber,
                // Whether Generate report also makes the Principal's own
                // invoice, and the two values it prints.
                PrincipalInvoiceCode = item.Case.Principal.PrincipalInvoice,
                PrincipalInvoiceVatNumber = item.Case.Principal.InvoiceVatNumber,
                PrincipalInvoicePaymentTerms = item.Case.Principal.InvoicePaymentTerms,
                item.Case.Year,
                item.Case.Sequence,
                item.Case.Reference,
                item.Case.AuditReference,
                item.Case.CustodyRootRemoteId,
                item.Case.AuditCustodyRemoteId,
                // What a Garage authorisation and invoice Audit's report waits for.
                CaseTypeCode = item.Case.Type,
                AuditWorkflowCode = item.Case.AuditWorkflow,
                item.GarageAuthorisedAtUtc,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (workflow is null)
        {
            return null;
        }

        // The report is made from one work, and is referenced as that work's
        // report: a. + the Case/PO for the Audit work (Our Ref, file name,
        // email subject), the Case/PO itself otherwise.
        var works = reuse?.WorksFor(caseId, workflow.Version)
            ?? await CaseWorkScope.LoadSetAsync(context, caseId, cancellationToken);
        var selectedWork = works.Select(work);
        var reportReference = CaseReferenceFormat.ReportReference(
            new CaseIdentity(
                caseId,
                workflow.PrincipalCode,
                workflow.Year,
                workflow.Sequence,
                workflow.Reference,
                workflow.AuditReference),
            selectedWork.Kind);

        // A reused workspace counts only at the version read above; one read at
        // another version is read again rather than trusted.
        var workspace = reuse?.WorkspaceFor(caseId, work) is { } reused
            && reused.Header.Version == workflow.Version
                ? reused
                : await getAssessmentWorkspace.ExecuteAsync(
                    new(caseId, actor, work),
                    cancellationToken);
        if (workspace is null)
        {
            return null;
        }

        CaseEditAuthority.RequireVersion(caseId, workspace.Header.Version, workflow.Version);
        // The component reads are independent of one another and each opens its
        // own context, except the three on this method's context, which stay in
        // order on it. The closing version re-check runs after all of them,
        // unless the caller re-checks the version under its own lock.
        var ownReads = ReadOwnComponentsAsync(context, caseId, selectedWork.Id, cancellationToken);
        var profilesRead = staffAccountQueries.ListSignOffEngineersAsync(cancellationToken);
        var preparationsRead = reuse?.PreparationsFor(caseId) is { } reusedPreparations
            ? Task.FromResult(reusedPreparations)
            : assetPreparationQueries.ListForCaseAsync(caseId, cancellationToken);
        var appliedRead = reuse?.AppliedValuationsFor(caseId, work) is { } reusedApplied
            ? Task.FromResult(reusedApplied)
            : listAppliedValuations.ExecuteAsync(caseId, work, cancellationToken);
        await Task.WhenAll(ownReads, profilesRead, preparationsRead, appliedRead);
        var profiles = profilesRead.Result;
        var (confirmed, guides, guideByCard, wording) = ownReads.Result;
        var signOffEngineer = CaseSignOffEngineerResolver.Resolve(
            workflow.SignOffEngineerId,
            workflow.AssignedEngineerId,
            profiles);
        // The signature read needs the resolved Engineer, so it follows the profiles.
        var signature = signOffEngineer is null
            ? null
            : await staffAccountQueries.GetSignOffSignatureAsync(signOffEngineer.StaffId, cancellationToken);
        var sources = ReportSources(confirmed);

        // Only the operator's prepared images, in the report's own order.
        var preparations = preparationsRead.Result;
        var prepared = CaseAssetPreparationPolicy.ForReport(preparations);
        var photoRows = (
                from image in prepared
                join row in confirmed on image.OccurrenceId equals row.OccurrenceId
                where row.ContentLength is >= 0 and <= int.MaxValue
                select (Image: image, Row: row))
            .ToArray();
        var photos = photoRows
            .Select(pair =>
            {
                var read = new ManagedDocumentContentRead(
                    new ManagedDocumentContentAddress(
                        caseId,
                        workspace.Header.Reference,
                        // A report source is never kept in a subfolder (ConfirmedDocumentsAsync).
                        CaseCustodyFolders.RootOf(
                            pair.Row.Folder,
                            subfolder: null,
                            workflow.CustodyRootRemoteId,
                            workflow.AuditCustodyRemoteId,
                            marketResearchRootRemoteId: null),
                        pair.Row.OccurrenceId,
                        pair.Row.Ordinal,
                        pair.Row.DocumentId,
                        pair.Row.VersionId,
                        pair.Row.Version,
                        pair.Row.FileName,
                        pair.Row.MediaType,
                        pair.Row.BoxFileId,
                        pair.Row.BoxVersionId),
                    pair.Row.Sha256,
                    pair.Row.ContentLength);
                return new ReportImageEvidence(
                    pair.Row.FileName,
                    pair.Row.MediaType,
                    ReportImageContent.Opened(token => ReadImageAsync(read, token)),
                    pair.Row.Sha256,
                    pair.Image.Role,
                    pair.Image.Order,
                    pair.Image.Rotation,
                    pair.Image.Crop,
                    pair.Row.OccurrenceId,
                    pair.Row.VersionId,
                    pair.Row.BoxFileId,
                    pair.Row.BoxVersionId,
                    pair.Image.FullPage);
            })
            .ToArray();

        var latestApplied = appliedRead.Result
            .OrderByDescending(valuation => valuation.AcceptedAtUtc)
            .FirstOrDefault();

        // A Garage authorisation and invoice Audit's facts decide its report's
        // readiness and whether that report is its initial one; any other
        // Case reads nothing here.
        var garage = await CaseGarage.ReadAsync(
            context,
            caseId,
            workflow.CaseTypeCode,
            workflow.AuditWorkflowCode,
            workflow.GarageAuthorisedAtUtc,
            cancellationToken);
        var initialReport = GarageAuthorisationPolicy.MakesInitialReport(garage);

        // Repair costs are never typed here: the projection derives them from
        // the Current estimate (the workspace's accepted specification) through
        // EstimateTotals, and fails closed when there is none.
        var projection = new AssessmentReportProjectionInput(
            workspace.Assessment,
            reportReference,
            // The Principal's organisation, or the claimant for a one-off.
            AssessmentReportWording.ReportAddressee(
                workspace.Assessment.CaseOwned,
                workflow.PrincipalName, workflow.PrincipalAddress, workflow.PrincipalPostcode),
            ReportDate: null,
            photos,
            sources,
            CurrentEstimate: workspace.CurrentSpecification,
            Signatory: signOffEngineer is null || signature is null
                ? null
                : new ReportSignatory(
                    signOffEngineer.PrintedName,
                    signOffEngineer.Qualifications,
                    signature.Content,
                    signature.ContentType),
            Guides: guides,
            ValuationCommentary: AssessmentReportProjection.ValuationCommentaryOf(
                workspace.Assessment, latestApplied?.Reason),
            Wording: wording,
            SignOffEngineersOffered: profiles.Count > 0,
            IncludeVehicleImages: workflow.PrincipalReportImages,
            VatNumber: workflow.PrincipalFeeNoteVatNumber,
            // The Principal's own invoice's facts, only for a Principal whose
            // setting asks for it, so every other snapshot keeps its bytes:
            // issued in the Principal's name, to the claimant as the report
            // records them. An initial report has none: the invoice is made
            // with the report after the repairer's invoice.
            PrincipalInvoice: !initialReport
                && workflow.PrincipalInvoiceCode == PrincipalInvoicePolicy.UlaInvoiceCode
                ? new UlaInvoiceSnapshot(
                    UlaInvoiceSnapshot.IssuerLines(
                        workflow.PrincipalName, workflow.PrincipalAddress, workflow.PrincipalPostcode),
                    AssessmentReportWording.ReportFor(
                        workspace.Assessment.CaseOwned.ClaimantName,
                        workspace.Assessment.CaseOwned.ClaimantAddress,
                        postcode: null),
                    UlaInvoiceCalculation.SubjectVehicle(
                        workspace.Assessment.CaseOwned.Make, workspace.Assessment.CaseOwned.Model),
                    workflow.PrincipalInvoiceVatNumber,
                    workflow.PrincipalInvoicePaymentTerms)
                : null,
            InitialReport: initialReport);

        var readiness = new CaseReportReadinessInput(
            workspace.Assessment,
            workflow.SignOffEngineerId,
            workflow.AssignedEngineerId,
            profiles,
            workspace.CurrentSpecification,
            latestApplied,
            preparations,
            ConfirmedImageSources(confirmed),
            garage);

        if (reuse is not { CallerRechecksVersion: true })
        {
            var currentVersion = await context.CaseWorkflows.AsNoTracking()
                .Where(item => item.CaseId == caseId)
                .Select(item => item.Version)
                .SingleAsync(cancellationToken);
            CaseEditAuthority.RequireVersion(caseId, currentVersion, workflow.Version);
        }

        return new CaseReportFreezeInputs(
            projection, readiness, reportReference, workflow.Version)
        {
            WorkId = selectedWork.Id,
            WorkKind = selectedWork.Kind,
            EngineerValueGuide = latestApplied is not null
                && guideByCard.TryGetValue(latestApplied.GuideValuationId, out var basisGuide)
                    ? basisGuide
                    : null,
        };
    }

    private static async Task<(ConfirmedDocumentRow[] Confirmed, ReportGuideSources Guides, IReadOnlyDictionary<Guid, ValuationSource> GuideByCard, CaseReportWording[] Wording)>
        ReadOwnComponentsAsync(
            PegasusDbContext context, Guid caseId, Guid workId, CancellationToken cancellationToken)
    {
        var confirmed = await ConfirmedDocumentsAsync(context, caseId, cancellationToken);
        var (guides, guideByCard) = await GuidesOfAsync(context, workId, cancellationToken);
        var wording = await context.CaseReportWordings.AsNoTracking()
            .Where(item => item.WorkId == workId)
            .OrderBy(item => item.BlockKey)
            .Select(item => new CaseReportWording(
                item.BlockKey, item.Title, item.Text, item.Order, item.Included, item.Manual))
            .ToArrayAsync(cancellationToken);
        return (confirmed, guides, guideByCard, wording);
    }

    /// <summary>
    /// The valuation guides the Case's accepted values were taken from. Only
    /// these decide the report's source-aware guide wording. Each card's guide
    /// comes back by card too, so the applied valuation's basis card names
    /// its guide without a second read.
    /// </summary>
    private static async Task<(ReportGuideSources Guides, IReadOnlyDictionary<Guid, ValuationSource> ByCard)> GuidesOfAsync(
        PegasusDbContext context, Guid workId, CancellationToken cancellationToken)
    {
        var cards = await context.CaseValuations
            .AsNoTracking()
            .Where(item => item.WorkId == workId)
            .Select(item => new { item.Id, item.Source })
            .ToArrayAsync(cancellationToken);
        var byCard = new Dictionary<Guid, ValuationSource>(cards.Length);
        foreach (var card in cards)
        {
            if (Enum.TryParse<ValuationSource>(card.Source, out var source))
            {
                byCard[card.Id] = source;
            }
        }

        return (new ReportGuideSources([.. byCard.Values.Distinct()]), byCard);
    }

    /// <summary>
    /// One image's verified bytes, read only when the renderer prints it.
    /// The content cache is asked first where it is composed, so a repeat
    /// preview does not ask Box for the same photograph again. The read is of
    /// one version, so no other image is held while it is decoded.
    /// </summary>
    private async Task<byte[]> ReadImageAsync(ManagedDocumentContentRead read, CancellationToken cancellationToken) =>
        DocumentContentCachePublisherExtensions.ArrayOf(
            await ManagedVersionBytes.ReadAsync(contentStore, cachedVersions, read, cancellationToken)
                .ConfigureAwait(false));

    // Projection and transactional freeze use one definition of current source
    // membership. The supplied context decides the transaction, never a new one.
    internal static Task<ConfirmedDocumentRow[]> ConfirmedDocumentsAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken) =>
        (from occurrence in context.Set<DocumentOccurrenceEntity>().AsNoTracking()
         join version in context.Set<DocumentVersionEntity>().AsNoTracking()
             on occurrence.VersionId equals version.Id
         join document in context.Set<CaseDocumentEntity>().AsNoTracking()
             on occurrence.DocumentId equals document.Id
         where occurrence.CaseId == caseId
               && version.DocumentId == occurrence.DocumentId
               && version.IsCurrent
               && !version.IsLogicallyRemoved
               && version.CustodyStatus == DocumentCustodyStatus.Confirmed
               // What is kept in a subfolder is not one of the Case's own
               // documents, so it is no source of the report.
               && document.CustodySubfolder == null
               && !context.Set<GeneratedCaseArtifactEntity>().Any(
                   artifact => artifact.OperationKey == occurrence.OperationKey)
         orderby occurrence.Ordinal
         select new ConfirmedDocumentRow(
             occurrence.Id, occurrence.Ordinal, occurrence.DocumentId,
             version.Id, version.Version, version.FileName, version.MediaType,
             version.ContentLength, version.Sha256, version.BoxFileId, version.BoxVersionId,
             document.CustodyFolder))
        .ToArrayAsync(cancellationToken);

    internal static AcceptedReportSource[] ReportSources(IEnumerable<ConfirmedDocumentRow> confirmed) =>
        confirmed.Select(row => new AcceptedReportSource(
            row.FileName, row.Version.ToString(CultureInfo.InvariantCulture), row.Sha256,
            row.DocumentId, row.VersionId, row.BoxFileId, row.BoxVersionId)).ToArray();

    internal static Dictionary<Guid, DocumentVersion> ConfirmedImageSources(
        IEnumerable<ConfirmedDocumentRow> confirmed) =>
        confirmed.ToDictionary(row => row.OccurrenceId, row => new DocumentVersion(
            row.VersionId, row.DocumentId, row.Version, row.FileName, row.MediaType,
            row.ContentLength, row.Sha256, DocumentCustodyStatus.Confirmed,
            default, string.Empty, true, false, null));

    internal sealed record ConfirmedDocumentRow(
        Guid OccurrenceId,
        int Ordinal,
        Guid DocumentId,
        Guid VersionId,
        int Version,
        string FileName,
        string MediaType,
        long ContentLength,
        string Sha256,
        string? BoxFileId,
        string? BoxVersionId,
        string Folder);
}
