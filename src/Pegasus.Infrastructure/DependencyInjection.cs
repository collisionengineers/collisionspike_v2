using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Address;
using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.CaseExport;
using Pegasus.Core.Identity;
using Pegasus.Infrastructure.Assessment;
using Pegasus.Infrastructure.Custody;
using Pegasus.Infrastructure.Cazana;
using Pegasus.Infrastructure.Brego;
using Pegasus.Infrastructure.Experian;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Intake.ThirdPartyReports;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Reports;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Notifications;
using Pegasus.Core.Tasks;
using Pegasus.Core.Workflow;
using Pegasus.Core.Triage;
using Pegasus.Core.Operations;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Vehicle;
using Pegasus.Core.WhatsApp;
using Pegasus.Infrastructure.Intake;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure.Glass;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Infrastructure.Vehicle;
using Pegasus.Infrastructure.Vision;
using Pegasus.Infrastructure.Reports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Azure.Core;

namespace Pegasus.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddPegasusInfrastructure(
        this IServiceCollection services,
        Action<IServiceProvider, DbContextOptionsBuilder> configureDatabase,
        Func<IServiceProvider, string>? localArtifactRootFactory = null,
        Action<IServiceCollection>? documentStorage = null)
    {
        ArgumentNullException.ThrowIfNull(configureDatabase);
        if (localArtifactRootFactory is not null && documentStorage is not null)
        {
            throw new InvalidOperationException(
                "A runtime profile supplies either a local artifact root or an external document storage registration, never both.");
        }

        // One pool of contexts: a store's `await using` hands its context back
        // for the next caller instead of building one (service scope, change
        // tracker, internal services) per use. The pooled registration also
        // registers the scoped context Identity and OpenIddict take from their
        // own scope, leased from the same pool and returned when the scope ends.
        services.AddPooledDbContextFactory<PegasusDbContext>((serviceProvider, options) =>
        {
            configureDatabase(serviceProvider, options);
        });

        services.AddLogging();
        services.AddScoped<IActionLogQueries, EfActionLogQueries>();
        services.AddScoped<ListActionLogs>();
        // The classifier's runs. The live runs' read
        // is the hosted test instance's alone and is added by its Web.
        services.AddScoped<IClassifierRunStore, EfClassifierRunStore>();
        services.AddScoped<RecordClassifierRun>();
        services.AddScoped<ListClassifierRuns>();
        services.AddScoped<IV1ActivityReportQueries, EfV1ActivityReportQueries>();
        services.AddScoped<GetV1ActivityReport>();
        services.AddScoped<IMonthlyReportActivityQueries, EfMonthlyReportActivityQueries>();
        services.AddScoped<GetMonthlyReportActivity>();
        services.AddScoped<IReportOutcomeQueries, EfReportOutcomeQueries>();
        services.AddScoped<GetReportOutcomes>();
        services.AddSingleton<IWorkbookWriter, Pegasus.Infrastructure.Reports.OpenXmlWorkbookWriter>();
        services.AddScoped<ExportAdministrationReports>();
        services.AddScoped<ICaseListQueries, EfCaseListQueries>();
        services.AddScoped<GetCaseList>();
        services.AddScoped<ExportCaseList>();
        services.AddScoped<ICaseListPresetStore, EfCaseListPresetStore>();
        services.AddScoped<ListCaseListPresets>();
        services.AddScoped<SaveCaseListPreset>();
        services.AddScoped<RemoveCaseListPreset>();
        services.AddScoped<IAdministrationAiJobQueries, EfAdministrationAiJobQueries>();
        services.AddScoped<GetAdministrationAiJobs>();
        services.AddSingleton<DocumentContentCacheMetrics>();
        services.AddSingleton<IDocumentContentCacheMetrics>(provider =>
            provider.GetRequiredService<DocumentContentCacheMetrics>());
        services.AddSingleton(TimeProvider.System);
        services.TryAddSingleton<IDocumentContentCacheCleanup, NoDocumentContentCacheCleanup>();
        services.TryAddSingleton<IDocumentContentCachePublisher, NoDocumentContentCachePublisher>();
        services.TryAddSingleton<IListDocumentThumbnailCandidates, NoDocumentThumbnailCandidates>();
        services.TryAddSingleton(VehicleLookupAvailability.Unavailable);
        services.AddScoped<EfIntakeReceiptStore>();
        services.AddScoped<EfIntakeSubmissionGroupStore>();
        services.AddScoped<IIntakeSubmissionGroupStore>(provider =>
            provider.GetRequiredService<EfIntakeSubmissionGroupStore>());
        services.AddScoped<IIntakeStoreClock, EfIntakeStoreClock>();
        services.AddScoped<ICaseFilingReplayStore, EfCaseFilingReplayStore>();
        services.AddScoped<IThreadSiblingAssociationCandidates, EfThreadSiblingAssociationCandidates>();
        services.AddScoped<IQueuedIntakeStatusQueries, EfQueuedIntakeStatusQueries>();
        services.AddScoped<IIntakeReceiptStore>(provider => provider.GetRequiredService<EfIntakeReceiptStore>());
        services.AddScoped<IIntakeReceiptQueries>(provider => provider.GetRequiredService<EfIntakeReceiptStore>());
        // Composed once for both hosts: the audit writer, the intake work store
        // and its staged-artifact authority, the two committed-work dispatchers
        // and the intake submissions. Each host adds its own enqueuers and the
        // Web its deferred external-work publisher.
        services.AddScoped<EfIdentityAuditStore>();
        services.AddScoped<IActionHistoryWriter>(provider => provider.GetRequiredService<EfIdentityAuditStore>());
        services.AddScoped<EfIntakeWorkStore>();
        services.AddScoped<IIntakeWorkStore>(provider => provider.GetRequiredService<EfIntakeWorkStore>());
        services.AddScoped<IStagedArtifactAuthority>(provider => provider.GetRequiredService<EfIntakeWorkStore>());
        services.AddScoped<DispatchPendingIntakeWork>();
        services.AddScoped<ICommittedIntakeWorkPublisher>(provider => provider.GetRequiredService<DispatchPendingIntakeWork>());
        services.AddScoped<DispatchPendingExternalWork>();
        services.AddScoped<ReceiveIntake>();
        services.AddScoped<IIntakeSubmission>(provider => provider.GetRequiredService<ReceiveIntake>());
        services.AddScoped<SubmitGroupedIntake>();
        services.AddScoped<IGroupedIntakeSubmission>(provider => provider.GetRequiredService<SubmitGroupedIntake>());
        services.AddScoped<IIntakeAssociationDestinationQueries, EfIntakeAssociationDestinations>();
        services.AddScoped<EfIntakeAllocationStore>();
        services.AddScoped<IIntakeAllocationStore>(
            provider => provider.GetRequiredService<EfIntakeAllocationStore>());
        services.AddScoped<IAllocateIntake, AllocateIntake>();
        services.AddScoped<ListIntakeByCursor>();
        services.AddScoped<IGetIntake, GetIntake>();
        services.AddScoped<GetIntakeSourceMetadata>();
        // The read half of retained mail only. The write port is registered by the
        // poll compositions below, so nothing in Web can add a retained message.
        services.AddScoped<EfRetainedMailboxMessageStore>();
        services.AddScoped<IRetainedMailQueries>(
            provider => provider.GetRequiredService<EfRetainedMailboxMessageStore>());
        services.AddScoped<IRetainedMailClassificationStore>(
            provider => provider.GetRequiredService<EfRetainedMailboxMessageStore>());
        // The write side is shared: the mailbox poll retains polled messages and
        // intake retains an uploaded email, on whichever host runs it.
        services.AddScoped<IRetainedMailboxMessageStore>(
            provider => provider.GetRequiredService<EfRetainedMailboxMessageStore>());
        services.AddScoped<ListRetainedMail>();
        services.AddScoped<ListRetainedMailByCursor>();
        services.AddScoped<GetRetainedMail>();
        services.AddScoped<GetRetainedMailPreview>();
        services.AddScoped<CorrectRetainedMailClassification>();
        services.AddScoped<IRetainedMailDismissalStore, EfRetainedMailDismissalStore>();
        services.AddScoped<DismissRetainedMail>();
        services.AddScoped<RestoreRetainedMail>();
        services.AddScoped<GetRetainedMailFreshness>();
        services.AddScoped<GetRetainedMailAttachmentText>();
        services.AddScoped<GetRetainedMailPhotoRegistrations>();
        // The read-only old-system lookups: Unavailable until a host
        // composes the Graph and Box adapters, and the MCP tools say so.
        services.TryAddSingleton<IApprovedMailboxSearchSource, UnavailableApprovedMailboxSearchSource>();
        services.TryAddSingleton<IOldSystemCaseFolderSearch, UnavailableOldSystemCaseFolderSearch>();
        services.AddScoped<SearchApprovedMailboxes>();
        services.AddScoped<SearchOldSystemCaseFolders>();
        services.AddScoped<IDownloadIntakeSource, DownloadIntakeSource>();
        // An e-mail as it was sent: its kept original, rendered safe.
        services.AddSingleton<IRenderMailAsSent, MimeKitMailAsSentRenderer>();
        services.AddScoped<GetMailAsSent>();
        services.AddScoped<ReadUploadedImage>();
        services.AddScoped<IDownloadIntakeAsset, DownloadIntakeAsset>();
        services.AddScoped<EfIntakeMutationStore>();
        services.AddScoped<IIntakeMutationStore>(provider =>
            provider.GetRequiredService<EfIntakeMutationStore>());
        services.AddScoped<IAutomaticCaseAssociationStore>(provider =>
            provider.GetRequiredService<EfIntakeMutationStore>());
        services.AddScoped<IAutomaticMailCaseAssociationEvidenceQueries>(provider =>
            provider.GetRequiredService<EfIntakeMutationStore>());
        services.AddScoped<IAutomaticCaseEvidencePromotionStore>(provider =>
            provider.GetRequiredService<EfIntakeMutationStore>());
        services.AddScoped<AssociateRetainedMailWithCase>();
        services.AddScoped<PromoteAssociatedIntakeCaseEvidence>();
        services.AddScoped<IOriginalReportRecognitionDeferrals, EfOriginalReportRecognitionDeferrals>();
        services.AddScoped<ResolveIntake>();
        services.AddScoped<IReevaluateIntake, ReevaluateIntake>();
        services.AddScoped<IRetryIntakeOcr, RetryIntakeOcr>();
        services.AddScoped<ILinkIntake, LinkIntake>();
        services.AddScoped<IReverseIntakeLink, ReverseIntakeLink>();
        services.AddScoped<EfImageIntakeStore>();
        services.AddScoped<IImageIntakeStore>(provider => provider.GetRequiredService<EfImageIntakeStore>());
        services.AddScoped<IImageIntakeQueries>(provider => provider.GetRequiredService<EfImageIntakeStore>());
        services.AddScoped<ListAwaitingImageIntakesByCursor>();
        services.AddScoped<IImageIntakeOriginResolver, EfImageIntakeOriginResolver>();
        services.AddScoped<IImageIntakeCaseCandidates, EfImageIntakeCaseCandidates>();
        services.AddScoped<IRegisterImageIntake, RegisterImageIntake>();
        services.AddScoped<IVrmSuggestionStore, EfImageVrmSuggestionStore>();
        services.TryAddSingleton<IVrmRecognitionEngine, OnnxVrmRecognitionEngine>();
        services.AddScoped<IImageIntakeAutomation, ImageIntakeAutomation>();
        services.AddScoped<IImageIntakeCasePairing, ImageIntakeCasePairing>();
        services.AddScoped<CorrectImageIntakeRegistration>();
        // Photo links. Registered for both hosts: the Web gates its
        // endpoints and pages, the Worker its settle sweep.
        services.AddScoped<IPhotoCaptureStore, EfPhotoCaptureStore>();
        services.AddScoped<IPhotoCaptureQueries, EfPhotoCaptureQueries>();
        services.AddScoped<IStandingPhotoLinkStore, EfStandingPhotoLinkStore>();
        services.AddScoped<IPhotoCaptureCaseWriter, EfPhotoCaptureCaseWriter>();
        services.AddScoped<IPhotoCaptureCaseReader, EfPhotoCaptureCaseReader>();
        // Case custody is composed by the host's document storage; without it
        // an original is never filed and the phone is told to send it later.
        services.AddScoped<IFilePhotoCaptureOriginal>(provider => new EfFilePhotoCaptureOriginal(
            provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            provider.GetService<ICaseArtifactCustody>()));
        services.AddScoped<PhotoCaptureAccess>();
        services.AddScoped<IssuePhotoLink>();
        services.AddScoped<MintFromStandingLink>();
        services.AddScoped<HandOnCaseLink>();
        services.AddScoped<RecordPhotoCaptureDetails>();
        services.AddScoped<RoutePhotoCapture>();
        services.AddScoped<ReceivePhotoCaptureItem>();
        services.AddScoped<CompletePhotoCapture>();
        services.AddScoped<PhotoLinkActions>();
        // A photo link text: unavailable unless the host composes the
        // Azure Communication Services send over a configured number.
        services.AddScoped<SendPhotoLinkText>();
        services.TryAddSingleton<IPhotoLinkTextSend, Pegasus.Infrastructure.TextMessages.UnavailablePhotoLinkTextSend>();
        services.AddScoped<StandingPhotoLinkAdministration>();
        // A factory, because IProcessQueuedIntake is the Worker's own: the
        // Web never resolves the settle, and its build-time validation does
        // not ask for a dependency only the Worker composes.
        services.AddScoped(provider => new SettlePhotoCaptures(
            provider.GetRequiredService<IPhotoCaptureStore>(),
            provider.GetRequiredService<IStandingPhotoLinkStore>(),
            provider.GetRequiredService<RoutePhotoCapture>(),
            provider.GetRequiredService<IIntakeMutationStore>(),
            provider.GetRequiredService<IProcessQueuedIntake>(),
            provider.GetRequiredService<IPhotoCaptureCaseWriter>(),
            provider.GetRequiredService<IAddCaseNote>(),
            provider.GetRequiredService<AddTriageNote>(),
            provider.GetRequiredService<ICaseStaffNotifier>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IIntakeStoreClock>()));
        services.AddScoped<EfUnidentifiedStore>();
        services.AddScoped<IUnidentifiedStore>(provider => provider.GetRequiredService<EfUnidentifiedStore>());
        services.AddScoped<ListUnidentifiedQueueByCursor>();
        services.AddScoped<IRegisterUnidentified, RegisterUnidentified>();
        services.AddScoped<IResolveUnidentified, ResolveUnidentified>();
        services.AddScoped<ICloseUnidentified, CloseUnidentified>();
        services.AddScoped<ReopenUnidentified>();
        services.AddScoped<IGetRetainedMailOutcome, GetRetainedMailOutcome>();
        services.AddScoped<IPreCaseImagePreparationStore, EfPreCaseImagePreparationStore>();
        services.AddScoped<PreCaseImagePreparations>();
        services.AddScoped<IGetPreCaseImagePreparations>(provider => provider.GetRequiredService<PreCaseImagePreparations>());
        services.AddScoped<ISavePreCaseImageCrop>(provider => provider.GetRequiredService<PreCaseImagePreparations>());
        services.AddScoped<ITagPreCaseImage>(provider => provider.GetRequiredService<PreCaseImagePreparations>());
        // The prepared tile of a pre-Case image: the Case gallery's rendering over
        // the authorised intake read (Download and Open file keep the original).
        services.AddSingleton<IRenderImageThumbnail, ImageThumbnailRenderer>();
        // What the Automation MCP download tools hand a client: a photograph
        // re-encoded to its byte budget, and a PDF's page text. The originals
        // stay in custody behind the authenticated content URL.
        services.AddSingleton<IRenderImageForDelivery, ImageDeliveryRenderer>();
        services.AddSingleton<IExtractPdfPageText, PdfPigPageTextExtractor>();
        services.AddScoped<ReadPreCaseImageThumbnail>();
        services.AddScoped<GetUnidentifiedItemContext>();
        services.AddScoped<DismissRegistrationReading>();
        services.AddScoped<GetIntakeOfferedActions>();
        services.AddScoped<ReconcileUnidentifiedDestinations>();
        services.AddScoped<EfTriageStore>();
        services.AddScoped<ITriageStore>(provider => provider.GetRequiredService<EfTriageStore>());
        services.AddScoped<ITriageQueries>(provider => provider.GetRequiredService<EfTriageStore>());
        services.AddScoped<ITriagePrincipalGate>(provider => provider.GetRequiredService<EfTriageStore>());
        services.AddScoped<ITriageResponseEvidenceCandidateQueries>(
            provider => provider.GetRequiredService<EfTriageStore>());
        services.AddScoped<IListTriage, ListTriage>();
        services.AddScoped<ListTriagePage>();
        services.AddScoped<IGetTriage, GetTriage>();
        services.AddScoped<ICreateTriageFromIntake, CreateTriageFromIntake>();
        services.AddScoped<ITriageCasePairing, TriageCasePairing>();
        services.AddScoped<IAssignTriage, AssignTriage>();
        services.AddScoped<AddTriageNote>();
        services.AddScoped<UnassignTriage>();
        services.AddScoped<IAwaitTriageInformation, AwaitTriageInformation>();
        services.AddScoped<IRecordTriageFinding, RecordTriageFinding>();
        services.AddScoped<ISupersedeTriageFinding, SupersedeTriageFinding>();
        services.AddScoped<ILinkTriageResponseEvidence, LinkTriageResponseEvidence>();
        services.AddScoped<IUnlinkTriageResponseEvidence, UnlinkTriageResponseEvidence>();
        services.AddScoped<ICompleteTriage, CompleteTriage>();
        services.AddScoped<ICancelTriage, CancelTriage>();
        services.AddScoped<IReopenTriage, ReopenTriage>();
        services.AddScoped<ILinkTriageCase, LinkTriageCase>();
        services.AddScoped<IUnlinkTriageCase, UnlinkTriageCase>();
        services.AddScoped<EfEmailEvidenceStore>();
        services.AddScoped<IRecordSentEmailEvidence>(
            provider => provider.GetRequiredService<EfEmailEvidenceStore>());
        services.AddScoped<IRecordEmailResponseEvidence>(
            provider => provider.GetRequiredService<EfEmailEvidenceStore>());
        services.AddScoped<IExactEmailResponseEvidenceQueries>(
            provider => provider.GetRequiredService<EfEmailEvidenceStore>());
        services.AddScoped<ISentEvidencePollOutcomeQueries, EfSentEvidencePollOutcomeQueries>();
        services.AddSingleton<IMailRoutePolicy, PrincipalMailRoutePolicy>();
        services.AddScoped<IIntermediaryRegistry, EfIntermediaryRegistry>();
        services.AddScoped<IPrincipalSenderDirectory, EfPrincipalSenderDirectory>();
        services.AddScoped<IIntakeMailText, EfIntakeMailText>();
        services.AddSingleton<IEnumerable<IMailClassificationPolicy>>(provider =>
            provider.GetServices<IInstructionExtractionPolicy>()
                .Select(policy => (IMailClassificationPolicy)new PrincipalMailClassificationPolicy(policy.PrincipalCode))
                .ToArray());
        services.AddSingleton<IEnumerable<IPrincipalCaseMatchPolicy>>(provider =>
            provider.GetServices<IInstructionExtractionPolicy>()
                .Select(policy => (IPrincipalCaseMatchPolicy)new PrincipalCaseMatchPolicy(policy))
                .ToArray());
        services.AddScoped<ICaseMatchCandidateQueries, EfCaseMatchIndex>();
        services.AddScoped<EvaluateIntakeCaseMatch>();
        services.AddScoped<ThirdPartyReportCaseSuggestions>();
        services.AddSingleton<QdosInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy>(provider =>
            provider.GetRequiredService<QdosInstructionExtractionPolicy>());
        services.AddSingleton<IInstructionExtractionPolicy, AbrahamsInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, AlisonInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, AllInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, AlsInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, AmsInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, AxInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, BcInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, BlackInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, CwInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, DfdInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, FwInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, KbsInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, KerrInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, KmrInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, MattInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, MpInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, NorthoneInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, OakInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, ParkersInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, PchInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, PhouseInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, PwInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, QclInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, RcInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, RjsInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, RlInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, SblInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, SsInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, SwanInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, TenInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, TpInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, UlaInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, WilInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, WlsInstructionExtractionPolicy>();
        services.AddSingleton<IInstructionExtractionPolicy, YmlInstructionExtractionPolicy>();
        services.AddScoped<InstructionExtractionPolicySelector>();
        services.AddScoped<EfRetainedInstructionAnalysisStore>();
        services.AddScoped<IRetainedInstructionAnalysisStore>(provider =>
            provider.GetRequiredService<EfRetainedInstructionAnalysisStore>());
        services.AddScoped<RecordThirdPartyReportReading>();
        services.AddScoped<RecordedVehicleCaptureReading>();
        services.AddScoped<IFillCaseFromVehicleCapture, EfVehicleCaptureFill>();
        services.AddScoped<FillCaseFromVehicleCapture>();
        services.AddScoped<AnalyzeRetainedInstruction>();
        services.AddScoped<IAnalyzeRetainedInstruction>(provider =>
            provider.GetRequiredService<AnalyzeRetainedInstruction>());
        services.AddScoped<EfIntakeOcrOperationStore>();
        services.AddScoped<IIntakeOcrOperationStore>(provider =>
            provider.GetRequiredService<EfIntakeOcrOperationStore>());
        services.AddScoped<ICaseAcceptanceStore, EfCaseAcceptanceStore>();
        services.AddScoped<IManualCaseCreationStore, EfManualCaseCreationStore>();
        services.AddScoped<ICreateManualCase, CreateManualCase>();

        // Registered here rather than only in the Web composition root, because
        // allocation is no longer a staff action: the Worker's processing path
        // creates the case for a definitive instruction, and it composes only
        // Infrastructure.
        services.AddScoped<IAcceptIntake, AcceptIntake>();
        services.AddScoped<IPrincipalInspectionModeStore, EfPrincipalInspectionModeStore>();
        services.AddScoped<IReportRecipientSuggestionQueries, EfReportRecipientSuggestionQueries>();
        services.AddScoped<ICaseInstructionEmailQueries, EfCaseInstructionEmailQueries>();
        services.AddScoped<ResolveCaseMailSender>();
        services.AddScoped<ICaseChaserRecipientQueries, EfCaseChaserRecipientQueries>();
        services.AddScoped<ICaseReportSendHistoryQueries, EfCaseReportSendHistoryQueries>();
        services.AddScoped<IFiledEstimateAttachmentQueries, EfFiledEstimateAttachmentQueries>();
        // UserManager-free: safe for hosts (the Worker; Infrastructure-only test
        // hosts) that never compose ASP.NET Identity. The administration and
        // per-user credential surfaces live in AddPegasusStaffIdentity. The
        // queries keep display names in StaffAccountReads, so the Worker that
        // shares them composes it here too.
        services.AddSingleton<StaffAccountReads>();
        services.AddScoped<EfStaffAccountQueries>();
        services.AddScoped<IStaffAccountQueries>(provider => provider.GetRequiredService<EfStaffAccountQueries>());
        services.AddScoped<ICaseEngineerChoices>(provider => provider.GetRequiredService<EfStaffAccountQueries>());
        services.AddScoped<ListStaffAccounts>();
        services.AddScoped<IGetStaffAccount, GetStaffAccount>();
        services.AddScoped<IDescribeCaseEditAuthorityHolder, DescribeCaseEditAuthorityHolder>();
        services.AddScoped<EfOrganizationAdministration>();
        services.AddScoped<IOrganizationAdministrationStore>(
            provider => provider.GetRequiredService<EfOrganizationAdministration>());
        services.AddScoped<IOrganizationAdministrationQueries>(
            provider => provider.GetRequiredService<EfOrganizationAdministration>());
        services.AddScoped<EfPrincipalCredentialStore>();
        services.AddScoped<IPrincipalCredentialStore>(
            provider => provider.GetRequiredService<EfPrincipalCredentialStore>());
        services.AddScoped<IPrincipalCredentialQueries>(
            provider => provider.GetRequiredService<EfPrincipalCredentialStore>());
        services.AddScoped<IIssuePrincipalCredential, IssuePrincipalCredential>();
        services.AddScoped<IPausePrincipalCredential, PausePrincipalCredential>();
        services.AddScoped<IResumePrincipalCredential, ResumePrincipalCredential>();
        services.AddScoped<IRevokePrincipalCredential, RevokePrincipalCredential>();
        services.AddScoped<IGetPrincipalCredential, GetPrincipalCredential>();
        services.AddScoped<IAuthenticatePrincipalCredential, AuthenticatePrincipalCredential>();
        // The submission row is both the idempotency record and the
        // Principal binding processing reads, so the Worker composes the
        // bindings port too.
        services.AddScoped<EfPrincipalSubmissionStore>();
        services.AddScoped<IPrincipalSubmissionStore>(
            provider => provider.GetRequiredService<EfPrincipalSubmissionStore>());
        services.AddScoped<IPrincipalSubmissionBindings>(
            provider => provider.GetRequiredService<EfPrincipalSubmissionStore>());
        services.AddScoped<MimeKitPdfPigOpenXmlIntakeSourceReader>();
        services.AddScoped<IPrincipalAttachmentAdmission, PrincipalAttachmentAdmission>();
        services.AddScoped<SubmitPrincipalInstruction>();
        services.AddScoped<GetPrincipalSubmissionResult>();
        services.AddScoped<IGetPrincipal, GetPrincipal>();
        services.AddScoped<IReplacePrincipal, ReplacePrincipal>();
        services.AddScoped<IUpdatePrincipalReportSettings, UpdatePrincipalReportSettings>();
        services.AddScoped<IUpdatePrincipalReportSending, UpdatePrincipalReportSending>();
        services.AddScoped<EfStandaloneAuditEvidenceStore>();
        services.AddScoped<IRecordAutomaticStandaloneAuditEvidence>(
            provider => provider.GetRequiredService<EfStandaloneAuditEvidenceStore>());
        services.AddScoped<IStandaloneAuditEvidenceQueries>(
            provider => provider.GetRequiredService<EfStandaloneAuditEvidenceStore>());
        services.AddScoped<PrefetchedExternalWork>();
        services.AddScoped<EfExternalWorkStore>();
        services.AddScoped<IExternalWorkStore>(
            provider => provider.GetRequiredService<EfExternalWorkStore>());
        services.AddScoped<IQueuedExternalWorkReader>(
            provider => provider.GetRequiredService<EfExternalWorkStore>());
        services.AddScoped<ICustodyRecoveryPersistence>(
            provider => provider.GetRequiredService<EfExternalWorkStore>());
        services.AddScoped<IRetryCaseCustody, RetryCaseCustody>();
        services.AddScoped<EfVehicleWorkflowStore>();
        services.AddScoped<IRequestVehicleLookupStore>(
            provider => provider.GetRequiredService<EfVehicleWorkflowStore>());
        services.AddScoped<IVehicleEvidenceQueries>(
            provider => provider.GetRequiredService<EfVehicleWorkflowStore>());
        services.AddScoped<IAutomaticVehicleLookupStore>(
            provider => provider.GetRequiredService<EfVehicleWorkflowStore>());
        services.AddScoped<ReconcileAutomaticVehicleLookups>();
        services.AddScoped<ReconcilePrincipalSubmissions>();
        services.AddScoped<IRequestVehicleLookup, RequestVehicleLookup>();
        services.AddScoped<IVehicleLookupWorkStore, EfVehicleLookupWorkStore>();
        services.AddScoped<EfOperationsStore>();
        services.AddScoped<IRequestOperationsProjectionStore>(
            provider => provider.GetRequiredService<EfOperationsStore>());
        services.AddScoped<GetRequestOperations>();
        services.AddScoped<IDashboardQueries, EfDashboardQueries>();
        services.AddScoped<GetOperationsSnapshot>();
        services.AddScoped<IGetOperationsSnapshot>(provider =>
            provider.GetRequiredService<GetOperationsSnapshot>());
        services.AddScoped<IRecentCaseQueries, EfRecentCaseQueries>();
        services.AddScoped<IWorkCentreVisitStore, EfWorkCentreVisitStore>();
        services.AddScoped<IListRecentCases, ListRecentCases>();
        services.AddScoped<IWorkCentreDismissalStore, EfWorkCentreDismissalStore>();
        services.AddScoped<DismissWorkCentreItem>();
        services.AddScoped<ListWorkCentreAiJobs>();
        services.AddScoped<IAiDraftAdoptionQueries, EfAiDraftAdoptionQueries>();
        services.AddScoped<ISystemActionQueries, EfSystemActionQueries>();
        services.AddScoped<IListSystemActions, ListSystemActions>();
        services.AddScoped<IWorkCentreActivityQueries, EfWorkCentreActivityQueries>();
        services.AddScoped<IGetWorkCentreActivity, GetWorkCentreActivity>();
        services.AddScoped<IIntakeLogQueries, EfIntakeLogQueries>();
        services.AddScoped<IListIntakeLog, ListIntakeLog>();
        services.AddScoped<IServiceHealthQueries, EfServiceHealthQueries>();
        services.AddScoped<IEngineerActivityQueries, EfEngineerActivityQueries>();
        services.AddScoped<GetEngineerActivityReport>();
        services.AddScoped<EfWorkflowConfigurationStore>();
        services.AddScoped<IWorkflowConfigurationStore>(
            provider => provider.GetRequiredService<EfWorkflowConfigurationStore>());
        services.AddScoped<ICaseWorkflowConfiguration>(
            provider => provider.GetRequiredService<EfWorkflowConfigurationStore>());
        services.AddScoped<GetWorkflowConfiguration>();
        services.AddScoped<UpdateWorkflowConfiguration>();
        services.AddScoped<ILabourRateCardStore, EfLabourRateCardStore>();
        services.AddScoped<LabourRateCardAdministration>();
        services.AddScoped<EfEditScopeStore>();
        services.AddScoped<IEditScopeLeases>(provider => provider.GetRequiredService<EfEditScopeStore>());
        services.AddScoped<IEditScopeRequests>(provider => provider.GetRequiredService<EfEditScopeStore>());
        services.AddScoped<EfContactDirectoryAdministration>();
        services.AddScoped<IContactDirectoryAdministration>(provider => provider.GetRequiredService<EfContactDirectoryAdministration>());
        services.AddScoped<IContactDirectoryQueries>(provider => provider.GetRequiredService<EfContactDirectoryAdministration>());
        services.AddScoped<IInspectionLocationAdministration, EfInspectionLocationAdministration>();
        services.AddScoped<EfApprovedMailboxStore>();
        services.AddScoped<IApprovedMailboxStore>(
            provider => provider.GetRequiredService<EfApprovedMailboxStore>());
        services.AddScoped<IApprovedMailboxPolicy>(
            provider => provider.GetRequiredService<EfApprovedMailboxStore>());
        services.AddScoped<IApprovedIntakeMailboxes>(
            provider => provider.GetRequiredService<EfApprovedMailboxStore>());
        services.AddScoped<IApprovedMailboxPollStatusQueries, EfApprovedMailboxPollStatusQueries>();
        services.AddScoped<IApprovedMailboxSubscriptionStore, EfApprovedMailboxSubscriptionStore>();
        services.AddScoped<ListApprovedMailboxes>();
        services.AddScoped<UpdateApprovedMailbox>();
        services.AddScoped<EfCaseWorkflowStore>();
        services.AddScoped<ICaseWorkflowStore>(provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        // The garage authorisation milestone of a Garage authorisation and
        // invoice Audit: its two acts, the automatic hold the initial
        // report's send places, and the reconciliation the Worker's sweep runs.
        services.AddScoped<IGarageAuthorisationStore>(
            provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<IGarageWaitStore>(provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<AuthoriseGarage>();
        services.AddScoped<UndoGarageAuthorisation>();
        services.AddScoped<ReconcileGarageWaits>();
        services.AddScoped<PlaceRepairInvoiceHold>();
        services.AddScoped<IRelaxedRequirementStore>(provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<ReconcileRelaxedRequirements>();
        services.AddScoped<IAutomationSwitchStore, EfAutomationSwitchStore>();
        services.AddScoped<IAutoLinkReportEvidenceStore>(
            provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<ICaseWorkflowQueries>(provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<ICaseClosureReasonQueries>(provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<IStaffNotificationStore, EfStaffNotificationStore>();
        // The WhatsApp tables for the reader's endpoints and the hourly purge. Nothing
        // reads them where WhatsApp is not composed.
        services.AddScoped<IWhatsAppStore, EfWhatsAppStore>();
        services.AddScoped<IWhatsAppContactLinks, EfWhatsAppContactLinks>();
        services.AddScoped<IWhatsAppCaseAssociationStore, EfWhatsAppCaseAssociationStore>();
        services.AddScoped<IWhatsAppBurstStore, EfWhatsAppBurstStore>();
        services.AddScoped<IWhatsAppPartyFillStore, EfWhatsAppPartyFillStore>();
        services.AddScoped<IWhatsAppReads, EfWhatsAppReads>();
        services.AddScoped<IWhatsAppTriageStore, EfWhatsAppTriageStore>();
        services.AddScoped<ReadWhatsAppChats>();
        services.AddScoped<ReadCaseWhatsApp>();
        services.AddScoped<LinkWhatsAppMessagesToCase>();
        services.AddScoped<UnlinkWhatsAppMessageFromCase>();
        services.AddScoped<RecordWhatsAppCaseChase>();
        services.AddScoped<OpenWhatsAppCaseQuery>();
        services.AddScoped<MarkWhatsAppMessagesNoCase>();
        services.AddScoped<IWhatsAppCaseActionLinks, EfWhatsAppCaseActionLinks>();
        services.AddScoped<EfWhatsAppChatCommands>();
        services.AddScoped<IWhatsAppChatFileIntake>(provider => provider.GetRequiredService<EfWhatsAppChatCommands>());
        services.AddScoped<RaiseStaffNotification>();
        services.AddScoped<ICaseStaffNotifier, CaseStaffNotifier>();
        services.AddScoped<IMyStaffNotifications, MyStaffNotifications>();
        services.AddScoped<PurgeStaffNotifications>();
        AddPegasusMemoryCache(services);
        services.AddScoped<Pegasus.Core.ReleaseNotes.IReleaseNoteStore, EfReleaseNoteStore>();
        services.AddScoped<Pegasus.Core.ReleaseNotes.IMyReleaseNotes, Pegasus.Core.ReleaseNotes.MyReleaseNotes>();
        services.AddScoped<Pegasus.Core.Support.IProblemReportStore, EfProblemReportStore>();
        services.AddScoped<Pegasus.Core.Support.ListProblemReports>();
        services.AddScoped<Pegasus.Core.Operations.IEmailTemplateStore, EfEmailTemplateStore>();
        services.AddScoped<Pegasus.Core.Operations.GetEmailTemplate>();
        services.AddScoped<Pegasus.Core.Operations.UpdateEmailTemplate>();
        services.AddScoped<Pegasus.Core.Operations.RenderEmailTemplate>();
        services.AddScoped<RenderCaseRejectionEmail>();
        services.AddScoped<ILeaseCaseForEdit>(provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<ICaseArchiveStore>(
            provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddSingleton<ICaseEditSignal, InProcessCaseEditSignal>();
        services.AddScoped<CaseEditLeases>();
        services.AddScoped<CaseEditRequestWatch>();
        services.AddScoped<EditScopeRequestWatch>();
        services.AddScoped<OneCommandEditAuthority>();
        services.AddScoped<ICaseDueWorkStore>(provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<ICaseDueWorkQueries>(provider => provider.GetRequiredService<EfCaseWorkflowStore>());
        services.AddScoped<EfCaseQueryStore>();
        services.AddScoped<ICaseQueryStore>(
            provider => provider.GetRequiredService<EfCaseQueryStore>());
        services.AddScoped<ICaseKindQueries>(
            provider => provider.GetRequiredService<EfCaseQueryStore>());
        services.AddScoped<ICaseCircumstancesQueries>(
            provider => provider.GetRequiredService<EfCaseQueryStore>());
        services.AddScoped<ICaseDocumentQueries>(
            provider => provider.GetRequiredService<EfCaseQueryStore>());
        services.AddScoped<INotReadyCaseQueries>(
            provider => provider.GetRequiredService<EfCaseQueryStore>());
        services.AddScoped<IAvailableReportSentEvidenceQueries>(
            provider => provider.GetRequiredService<EfCaseQueryStore>());
        services.AddScoped<IGetCaseKind, GetCaseKind>();
        services.AddScoped<ISearchCases, SearchCases>();
        services.AddScoped<IGetCaseCircumstances, GetCaseCircumstances>();
        services.AddScoped<SearchCasesByCursor>();
        services.AddScoped<IListCaseDocumentsByCursor, ListCaseDocumentsByCursor>();
        services.AddScoped<IListCaseHistoryByCursor, ListCaseHistoryByCursor>();
        services.AddScoped<IGetCaseHeader, GetCaseHeader>();
        services.AddScoped<IGetCaseEditBasis, GetCaseEditBasis>();
        services.AddScoped<IGetCaseSectionFrame, GetCaseSectionFrame>();
        services.AddScoped<IGetCasePageFrame, GetCasePageFrame>();
        services.AddScoped<IGetCaseVehicleSection, GetCaseVehicleSection>();
        services.AddScoped<IGetCaseValuationSection, GetCaseValuationSection>();
        services.AddScoped<IGetCaseNotesSection, GetCaseNotesSection>();
        services.AddScoped<IGetCaseQueriesSection, GetCaseQueriesSection>();
        services.AddScoped<IGetCaseTasksSection, GetCaseTasksSection>();
        services.AddScoped<IGetCaseFilesSection, GetCaseFilesSection>();
        services.AddScoped<IValidateCaseRenderLease, ValidateCaseRenderLease>();
        services.AddScoped<ListCaseReferences>();
        services.AddScoped<ICaseDataQueries, EfCaseDataStore>();
        services.AddScoped<IInspectionAddressChoicesQueries, InspectionAddressChoicesQueries>();
        services.AddScoped<ICaseNoteStore, EfCaseNoteStore>();
        services.AddScoped<IAddCaseNote, AddCaseNote>();
        services.AddScoped<SetCaseNotePin>();
        services.AddScoped<ICaseAlertStore, EfCaseAlertStore>();
        services.AddScoped<RaiseCaseAlert>();
        services.AddScoped<AcknowledgeCaseAlert>();
        services.AddScoped<CancelCaseAlert>();
        services.AddScoped<GetCaseAlertsSection>();
        services.AddScoped<ICaseWorkspaceStore, EfCaseWorkspaceStore>();
        services.AddScoped<ISaveCaseWorkspace, SaveCaseWorkspace>();
        services.AddScoped<IRepairSpecificationStore, EfRepairSpecificationStore>();
        services.AddScoped<IRepairSpecificationSnapshotStore, EfRepairSpecificationSnapshotStore>();
        services.AddScoped<IUnroadworthyReasonBankStore, EfUnroadworthyReasonBankStore>();
        services.AddScoped<ISaveUnroadworthyReason, SaveUnroadworthyReason>();
        services.AddScoped<RewordUnroadworthyReason>();
        services.AddScoped<RemoveUnroadworthyReason>();
        services.AddScoped<IScaleRepairSpecification, ScaleRepairSpecification>();
        services.AddScoped<RemoveRepairSpecificationScaling>();
        services.AddScoped<RestoreRepairSpecificationSnapshot>();
        // Every retained-source caller uses this same format set. One PDF
        // container detects Glass's or Audatex from the document itself.
        services.AddSingleton<JsonEstimateParser>();
        services.AddSingleton<IEstimateDocumentParser>(provider =>
            provider.GetRequiredService<JsonEstimateParser>());
        services.AddSingleton<IEstimateDocumentParser, GlassEstimateXmlParser>();
        services.AddSingleton<IEstimateDocumentParser, PdfEstimateDocumentParser>();
        services.AddScoped<EfGlassRepairEstimateSessionStore>();
        services.AddScoped<IGlassRepairEstimateSessionStore>(provider =>
            provider.GetRequiredService<EfGlassRepairEstimateSessionStore>());
        services.AddScoped<IGlassRepairEstimateSessionReader>(provider =>
            provider.GetRequiredService<EfGlassRepairEstimateSessionStore>());
        services.AddScoped<IGlassSessionHelpStore>(provider =>
            provider.GetRequiredService<EfGlassRepairEstimateSessionStore>());
        // The Glass's gateway itself is composed by the host, which decides
        // whether this process reaches the provider at all (AddGlassRepairEstimates
        // or AddUnavailableGlassRepairEstimates). The session store and the
        // Case authority stay here: the Case record reads sessions in every profile.
        services.AddScoped<IGlassRepairEstimateCaseAuthority, EfGlassRepairEstimateCaseAuthority>();
        services.AddScoped<IImportRawEstimate, ImportRawEstimate>();
        services.AddScoped<ISaveEstimate, SaveEstimate>();
        services.AddScoped<IDuplicateEstimate, DuplicateEstimate>();
        services.AddScoped<IDiscardEstimate, DiscardEstimate>();
        services.AddScoped<ISetCurrentEstimate, SetCurrentEstimate>();
        services.AddScoped<IListCaseEstimates, ListCaseEstimates>();
        services.AddScoped<IListCaseEstimatesByCursor, ListCaseEstimatesByCursor>();
        services.AddScoped<EfCaseAssetPreparationStore>();
        services.AddScoped<ICaseAssetPreparationQueries>(provider =>
            provider.GetRequiredService<EfCaseAssetPreparationStore>());
        // The tag vocabulary is a read of the database alone, so the Case
        // workspace has its picker wherever it has a Case.
        services.AddScoped<IReadImageTagVocabulary, EfImageTagVocabularyReader>();
        services.AddScoped<EfValuationStore>();
        services.AddScoped<IValuationStore>(provider =>
            provider.GetRequiredService<EfValuationStore>());
        services.AddScoped<IAppliedValuationStore>(provider =>
            provider.GetRequiredService<EfValuationStore>());
        services.AddScoped<IAutomaticRequestStore, EfAutomaticRequestStore>();
        services.AddScoped<IGuideValuationFetchLedger, EfGuideValuationFetchLedger>();
        services.AddScoped<EfValuationPresetStore>();
        services.AddScoped<IValuationPresetStore>(provider =>
            provider.GetRequiredService<EfValuationPresetStore>());
        services.AddScoped<IListValuationPresets, ListValuationPresets>();
        services.AddScoped<ISaveValuationPreset, SaveValuationPreset>();
        services.AddScoped<IRemoveValuationPreset, RemoveValuationPreset>();
        services.AddScoped<IPreviewValuationCalculation, PreviewValuationCalculation>();
        services.AddScoped<IListAppliedValuations, ListAppliedValuations>();
        services.AddScoped<IListCaseValuations, ListCaseValuations>();
        // The Valuation section's market research space (issue 2166): read
        // wherever the Case page is, whoever files the submissions.
        services.AddScoped<IMarketResearchSubmissionQueries, EfMarketResearchSubmissionQueries>();
        services.AddScoped<ListCaseMarketResearch>();
        services.AddScoped<ICaseAssessmentStore, EfCaseAssessmentStore>();
        services.AddScoped<IGetCaseAssessment, GetCaseAssessment>();
        services.AddScoped<IAssessmentAccessSource, EfAssessmentAccessSource>();
        services.AddScoped<IGetAssessmentAccess, GetAssessmentAccess>();
        services.AddScoped<IAssessmentWorkspaceSource, EfAssessmentWorkspaceSource>();
        services.AddScoped<IGetAssessmentWorkspace, GetAssessmentWorkspace>();
        services.AddScoped<IGetAssessmentWorkspaceVersion, GetAssessmentWorkspaceVersion>();
        services.AddScoped<SaveAssessment>();
        // Run Experian check: offered only where a host has called
        // AddExperianVehicleHistoryCheck; with no provider it says Experian is
        // not connected.
        services.AddScoped<RunVehicleHistoryCheck>();
        services.AddScoped<ISendToAiControl, EfSendToAiControlStore>();
        services.AddScoped<IAutomaticRequestControl, EfSendToAiControlStore>();
        services.AddScoped<Pegasus.Core.Cases.ICaseReferenceSuffixControl, EfSendToAiControlStore>();
        services.AddScoped<EfAiJobStore>();
        services.AddScoped<IAiJobStore>(provider => provider.GetRequiredService<EfAiJobStore>());
        services.AddScoped<IAiJobQueries>(provider => provider.GetRequiredService<EfAiJobStore>());
        services.AddScoped<ICreateAiJob, CreateAiJob>();
        services.AddScoped<StartQueryResponse>();
        services.AddScoped<MarketResearchQueries>();
        services.AddScoped<IStartMarketResearch, StartMarketResearch>();
        // Guide providers register beside their adapter (Glass's through
        // AddGlassGuideValuation, Cazana through AddCazanaGuideValuation); a host that composes none answers Get
        // valuation with the card's notice. A fetched valuation's report is
        // filed by the host's own scheduler, so the fetch use case is
        // registered beside that scheduler (Web), not here: the Worker has
        // none, and its host validates every registration at build.
        services.AddScoped<IFillGlassVin, EfGlassVinFill>();
        services.AddScoped<IFileGuideValuationReport, FileGuideValuationReport>();
        services.AddScoped<IWorkAiJob, WorkAiJob>();
        services.AddScoped<CancelAiJob>();
        services.AddScoped<ListOpenAiJobsByCursor>();
        services.AddScoped<ConfirmAiJob>();
        services.AddScoped<IConfirmAiJob>(provider => provider.GetRequiredService<ConfirmAiJob>());
        services.AddScoped<EfCaseTaskStore>();
        services.AddScoped<ICaseTaskStore>(
            provider => provider.GetRequiredService<EfCaseTaskStore>());
        services.AddScoped<ICaseTaskQueries>(
            provider => provider.GetRequiredService<EfCaseTaskStore>());
        services.AddScoped<ICaseTaskAssigneeDirectory>(
            provider => provider.GetRequiredService<EfCaseTaskStore>());
        services.AddScoped<ICreateCaseTask, CreateCaseTask>();
        services.AddScoped<IAssignCaseTask, AssignCaseTask>();
        services.AddScoped<ICompleteCaseTask, CompleteCaseTask>();
        services.AddScoped<ICancelCaseTask, CancelCaseTask>();
        services.AddScoped<EfCaseDueChaserStore>();
        services.AddScoped<ICaseDueChaserQueries>(
            provider => provider.GetRequiredService<EfCaseDueChaserStore>());
        services.AddScoped<ICaseDueChaserStore>(
            provider => provider.GetRequiredService<EfCaseDueChaserStore>());
        services.AddScoped<RunDueChasers>();
        services.AddScoped<EfCaseReportSentEvidenceStore>();
        services.AddScoped<IApprovedMailboxReportSentEvidenceStore>(
            provider => provider.GetRequiredService<EfCaseReportSentEvidenceStore>());
        services.AddScoped<IRetainApprovedMailboxReportSentEvidence, RetainApprovedMailboxReportSentEvidence>();
        services.AddScoped<EfLinkedCaseReplacementStore>();
        services.AddScoped<ILinkedCaseReplacementStore>(
            provider => provider.GetRequiredService<EfLinkedCaseReplacementStore>());
        services.AddScoped<ICreateLinkedReplacement, CreateLinkedReplacement>();
        services.AddScoped<ICreateAuditStore, EfCreateAuditStore>();
        services.AddScoped<ICreateAudit, CreateAudit>();
        services.AddScoped<IPutCaseOnHold, PutCaseOnHold>();
        services.AddScoped<ReleaseCaseHold>();
        services.AddScoped<ReturnCaseToReview>();
        services.AddScoped<IAssignCaseEngineer, AssignCaseEngineer>();
        services.AddScoped<StartCaseWork>();
        services.AddScoped<IHoldCase, HoldCase>();
        services.AddScoped<IReleaseCase, ReleaseCase>();
        services.AddScoped<ITransitionCase, TransitionCase>();
        services.AddScoped<IRecordCaseReportApproval, RecordCaseReportApproval>();
        services.AddScoped<ILinkReportEvidence, LinkReportEvidence>();
        services.AddScoped<IAutoLinkReportEvidence, AutoLinkReportEvidence>();
        services.AddScoped<IUnlinkReportEvidence, UnlinkReportEvidence>();
        services.AddScoped<ICloseCase, CloseCase>();
        services.AddScoped<IReopenCase, ReopenCase>();
        services.AddScoped<ReturnCaseToEngineer>();
        services.AddScoped<IOpenCaseQuery, OpenCaseQuery>();
        services.AddScoped<IMarkCaseQueryDone, MarkCaseQueryDone>();
        services.AddScoped<IReopenCaseQuery, ReopenCaseQuery>();
        services.AddScoped<IAssignCaseQuery, AssignCaseQuery>();
        services.AddScoped<IArchiveCase, ArchiveCase>();
        services.AddScoped<IRecordManualCaseChase, RecordManualCaseChase>();

        // The document, export and custody surface is composed for every profile that
        // has durable content storage. Only the implementations differ; a profile
        // must never silently resolve a different service set.
        var composesDocumentSurface = localArtifactRootFactory is not null || documentStorage is not null;

        if (localArtifactRootFactory is not null)
        {
            services.AddSingleton(provider =>
                new FileSystemIntakeArtifactStore(localArtifactRootFactory(provider)));
            services.AddSingleton<IIntakeArtifactStore>(provider =>
                provider.GetRequiredService<FileSystemIntakeArtifactStore>());
            services.AddSingleton<IIntakeQuarantineArtifactStore>(provider =>
                provider.GetRequiredService<FileSystemIntakeArtifactStore>());
            services.AddSingleton<IDocumentUploadStaging>(provider =>
                new FileSystemDocumentUploadStaging(localArtifactRootFactory(provider)));
            services.AddSingleton<IWhatsAppMediaStaging>(provider =>
                new Pegasus.Infrastructure.WhatsApp.FileSystemWhatsAppMediaStaging(localArtifactRootFactory(provider)));

            services.AddSingleton(provider =>
                new LocalDocumentContentStore(Path.Combine(localArtifactRootFactory(provider), "custody")));
            services.AddSingleton<IDocumentContentStore>(provider =>
                provider.GetRequiredService<LocalDocumentContentStore>());
            services.AddScoped<IReadLogicalDocumentVersion, LocalLogicalDocumentVersionReader>();
            services.AddScoped<ReconcilePendingArtifactCustody>();
            services.AddScoped<ISettleFiledCaseReportArtifacts, EfSettleFiledCaseReportArtifacts>();
            services.AddScoped(provider => new EfCaseArtifactCustody(
                provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                provider.GetRequiredService<IDocumentContentStore>(),
                provider.GetRequiredService<IIntakeQuarantineArtifactStore>(),
                provider.GetRequiredService<TimeProvider>()));
            services.AddScoped<ICaseArtifactCustody>(provider =>
                provider.GetRequiredService<EfCaseArtifactCustody>());
            services.AddScoped<ICaseArtifactCustodyStatus>(provider =>
                provider.GetRequiredService<EfCaseArtifactCustody>());
            services.AddSingleton<ICaseCustody>(provider =>
                new LocalCaseCustody(
                    Path.Combine(localArtifactRootFactory(provider), "custody"),
                    provider.GetRequiredService<IIntakeArtifactStore>()));
        }
        else if (documentStorage is not null)
        {
            documentStorage(services);
        }
        else
        {
            services.AddSingleton<ICaseCustody, UnavailableCaseCustody>();
        }

        services.AddScoped<IProcessQueuedCustody, EfQueuedCustodyProcessor>();

        if (composesDocumentSurface)
        {
            services.AddScoped<IProcessQueuedTriageCaseFiles, EfTriageCaseFilesCopy>();
            services.AddScoped<IIncomingArtifactRetentionStore, EfIncomingArtifactRetentionStore>();
            services.AddScoped<RetainIncomingArtifact>();
            // The Principal API reader decorates the ordinary one: it answers for
            // its own channel and defers for every other.
            services.AddScoped<IIntakeSourceReader>(provider =>
                new PrincipalApiIntakeSourceReader(
                    provider.GetRequiredService<MimeKitPdfPigOpenXmlIntakeSourceReader>()));
            services.AddScoped<ProcessIntake>();
            services.AddScoped<RegisterUnidentifiedSubmissionGroup>();

            services.AddScoped<CaseExportImageReader>();
            services.AddScoped<EfCaseExportStore>();
            services.AddScoped<IExportCaseBundle>(provider =>
                provider.GetRequiredService<EfCaseExportStore>());

            services.AddScoped<EfDocumentCustodyStore>();
            services.AddScoped<IAddCaseDocument>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<ReadWhatsAppMedia>();
            services.AddScoped<FileWhatsAppMediaToCase>();
            services.AddScoped<ISnapshotCaseVideo>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<IDownloadCaseDocument>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<IGetCaseDocumentMetadata>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<IOpenCaseDocumentBatch>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<IReadCaseDocumentPreview>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            // The gallery's derived rendering. The cache variant is
            // composed only where the content cache is, so a local profile
            // derives on each read rather than resolving a different port set.
            services.AddScoped<IReadCaseDocumentThumbnail>(provider =>
                new CaseDocumentThumbnailReader(
                    provider.GetRequiredService<IReadLogicalDocumentVersion>(),
                    provider.GetService<DocumentThumbnailCache>(),
                    provider.GetService<ILogger<CaseDocumentThumbnailReader>>()));
            // The viewer's PDF rendering of a Word document: Box's own, kept
            // as a variant of the same cache. A profile without Box custody
            // and the content cache has none, and a Word document there stays
            // a download.
            services.AddScoped<IRenderDocumentAsPdf>(provider =>
                provider.GetService<CachedDocumentContentStore>() is { } store
                && provider.GetService<DocumentThumbnailCache>() is { } renderings
                    ? new CaseDocumentPdfRenditionReader(
                        store,
                        renderings,
                        provider.GetService<ILogger<CaseDocumentPdfRenditionReader>>())
                    : new NoDocumentPdfRenderer());
            // The Worker's sweep makes plain thumbnails through that same
            // reader before the first view.
            services.AddScoped<PrepareDocumentThumbnails>();
            // The Worker reads each filed version once for whether it is an
            // estimate; the Files row offers the import only where it is.
            // One candidate list per process, because it remembers deferrals.
            services.AddSingleton<IEstimateRecognitionCandidates>(provider =>
                new EfEstimateRecognitionCandidates(
                    provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                    provider.GetRequiredService<TimeProvider>()));
            services.AddScoped<RecogniseFiledEstimates>();
            services.AddScoped<ILogicallyRemoveDocument>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<IMarkAsOriginalReportStore>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            // Reads a filed original report for the Audit's Original report
            // cells; acceptance takes it where it is composed (v28 P51).
            services.AddScoped<IReadOriginalReport, ReadOriginalReport>();
            services.AddScoped<RecordedOriginalReportReading>();
            services.AddScoped<MarkAsOriginalReport>();
            // A document's type changed afterwards; a change to Audit
            // report reads the document first, as the Mark above does.
            services.AddScoped<ISetDocumentTypeStore>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<ISetDocumentType, SetDocumentType>();
            // The intake filer recognises the original report among what it
            // filed on an Audit awaiting one, where this surface is composed.
            services.AddScoped<IRecogniseOriginalReportStore>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<RecogniseFiledOriginalReport>();
            services.AddScoped<ITagCaseImage>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<IUntagCaseImage>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<ISetCaseImageInReport>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<ICreateImageTag>(provider =>
                provider.GetRequiredService<EfDocumentCustodyStore>());
            services.AddScoped<IMarketResearchAiJobCompletionStore, EfMarketResearchAiJobCompletionStore>();
            services.AddScoped<ICompleteMarketResearchAiJob, CompleteMarketResearchAiJob>();
            // A document staged in parts for the call that adds it.
            services.AddScoped<DocumentUploads>();
            // Market research submitted from Pegasus Desktop (issue 2166).
            services.AddScoped<IMarketResearchSubmissionStore, EfMarketResearchSubmissionStore>();
            services.AddScoped<SubmitMarketResearch>();
        }
        return services;
    }

    /// <summary>
    /// The WhatsApp reader's state row. Web composes it only where
    /// <c>WhatsApp:BridgeToken</c> is configured, so a deployment without the
    /// reader has no WhatsApp row in Service health.
    /// </summary>
    public static IServiceCollection AddWhatsAppBridgeState(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddScoped<IWhatsAppBridgeStates, EfWhatsAppBridgeStateStore>();
        return services;
    }

    /// <summary>
    /// The staff-identity surfaces only a host with ASP.NET Identity and Data
    /// Protection can construct: account administration and password change
    /// over <c>UserManager</c>, and the per-staff vendor credentials protected
    /// with the host's key ring. Web composes this after
    /// <see cref="AddPegasusInfrastructure"/>; the Worker never does, and its
    /// host validates every registration at build in Development, so leaving
    /// these in the shared set made the Worker process exit before its first
    /// function.
    /// </summary>
    public static IServiceCollection AddPegasusStaffIdentity(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<EfStaffAccountAdministration>();
        services.AddScoped<ICreateStaffAccountStore>(provider =>
            provider.GetRequiredService<EfStaffAccountAdministration>());
        services.AddScoped<IDisableStaffAccountStore>(provider =>
            provider.GetRequiredService<EfStaffAccountAdministration>());
        services.AddScoped<IUpdateStaffAccountSettingsStore>(provider =>
            provider.GetRequiredService<EfStaffAccountAdministration>());
        services.AddScoped<IEnableStaffAccountStore>(provider =>
            provider.GetRequiredService<EfStaffAccountAdministration>());
        services.AddScoped<IForceStaffLogoutStore>(provider =>
            provider.GetRequiredService<EfStaffAccountAdministration>());
        services.AddScoped<IResetStaffPasswordStore>(provider =>
            provider.GetRequiredService<EfStaffAccountAdministration>());
        services.AddScoped<IDeleteStaffAccountStore>(provider =>
            provider.GetRequiredService<EfStaffAccountAdministration>());
        services.AddScoped<ICreateStaffAccount, CreateStaffAccount>();
        services.AddScoped<IDisableStaffAccount, DisableStaffAccount>();
        services.AddScoped<IUpdateStaffAccountSettings, UpdateStaffAccountSettings>();
        services.AddScoped<EnableStaffAccount>();
        services.AddScoped<IForceStaffLogout, ForceStaffLogout>();
        services.AddScoped<IResetStaffPassword, ResetStaffPassword>();
        services.AddScoped<IDeleteStaffAccount, DeleteStaffAccount>();
        services.AddScoped<IStaffPasswordChangeStore, EfStaffPasswordChange>();
        services.AddScoped<ChangeStaffPassword>();
        services.AddScoped<EfPerUserExternalCredentialStore>();
        services.AddScoped<IPerUserExternalCredentialReader>(provider =>
            provider.GetRequiredService<EfPerUserExternalCredentialStore>());
        services.AddScoped<IPerUserExternalCredentialAdministration>(provider =>
            provider.GetRequiredService<EfPerUserExternalCredentialStore>());
        AddIntegrationLoginStore(services);
        return services;
    }

    /// <summary>
    /// The integrations' logins, protected with the host's
    /// key ring, so only a host with Data Protection composes them: the Web.
    /// One singleton over the context factory, because the valuation and
    /// Experian providers that read it on each call are singletons too.
    /// </summary>
    private static void AddIntegrationLoginStore(IServiceCollection services)
    {
        services.TryAddSingleton<EfIntegrationLoginStore>();
        services.TryAddSingleton<IIntegrationLoginAdministration>(provider =>
            provider.GetRequiredService<EfIntegrationLoginStore>());
    }

    public static IServiceCollection AddPegasusReportRendering(this IServiceCollection services)
    {
        // The report engine is a library in this process. Its
        // Community licence is declared once here, at composition, and the
        // renderer registers its own embedded faces, so no host font is read.
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        QuestPDF.Settings.UseEnvironmentFonts = false;
        // The renderer keeps prepared signatures in the process's one
        // IMemoryCache, added here too so this profile stands up on its own.
        AddPegasusMemoryCache(services);
        services.AddSingleton<ReportRenderGate>();
        services.AddSingleton<IAssessmentReportRenderer, QuestPdfAssessmentReportRenderer>();
        services.AddSingleton<IEstimateDocumentRenderer, QuestPdfEstimateDocumentRenderer>();
        services.AddSingleton<IWarmReportRenderer, QuestPdfReportWarmer>();
        services.AddScoped<GenerateAssessmentReportDraft>();
        services.AddScoped<EfAssessmentReportProjectionSource>();
        services.AddScoped<IAssessmentReportProjectionSource>(provider =>
            provider.GetRequiredService<EfAssessmentReportProjectionSource>());
        services.AddScoped<ICaseReportSnapshotSource>(provider =>
            provider.GetRequiredService<EfAssessmentReportProjectionSource>());
        services.AddScoped<EfCaseReportGenerationStore>();
        services.AddScoped<ICaseReportGenerationStore>(provider =>
            provider.GetRequiredService<EfCaseReportGenerationStore>());
        services.AddScoped<IGeneratedCaseArtifactStore>(provider =>
            provider.GetRequiredService<EfCaseReportGenerationStore>());
        services.AddScoped<IEstimateDocumentPresentationStore>(provider =>
            provider.GetRequiredService<EfCaseReportGenerationStore>());
        services.AddScoped<ICaseReportContentSource, EfCaseReportContentSource>();
        services.AddScoped<IGenerateCaseReport, GenerateCaseReport>();
        services.AddScoped<CaseReportActs>();
        services.AddScoped<IReportSendReadiness, ReportSendReadiness>();
        services.AddScoped<ISendCaseReport, SendCaseReport>();
        services.AddScoped<GenerateCaseAssessmentReportDraft>();
        services.AddScoped<IRenderCaseEstimateDocument, RenderCaseEstimateDocument>();
        return services;
    }
    public static IServiceCollection AddLocalApprovedInbox(
        this IServiceCollection services,
        Func<IServiceProvider, LocalApprovedInboxOptions> optionsFactory)
    {
        ArgumentNullException.ThrowIfNull(optionsFactory);
        services.AddSingleton<LocalApprovedInboxOptions>(optionsFactory);
        services.AddSingleton<IApprovedInboxSource, LocalDurableApprovedInboxSource>();
        services.AddScoped<IApprovedInboxPollStore, EfApprovedInboxPollStore>();
        services.AddSingleton<IOwnReplyDropLog>(provider => new OwnReplyDropLog(
            provider.GetService<ILogger<OwnReplyDropLog>>() ?? NullLogger<OwnReplyDropLog>.Instance));
        services.AddScoped<PollApprovedInbox>();
        return services;
    }

    public static IServiceCollection AddLocalApprovedSent(
        this IServiceCollection services,
        Func<IServiceProvider, LocalApprovedSentOptions> optionsFactory)
    {
        ArgumentNullException.ThrowIfNull(optionsFactory);
        services.AddSingleton<LocalApprovedSentOptions>(optionsFactory);
        services.AddSingleton<IApprovedSentSource, LocalDurableApprovedSentSource>();
        services.AddScoped<ISentEvidencePollStore, EfSentEvidencePollStore>();
        services.AddScoped<PollSentEvidence>();
        return services;
    }

    /// <summary>
    /// The production durable-storage profile: blob-backed intake artifacts plus the
    /// approved Box custody root for case custody and managed document content. Web
    /// and Worker both compose this, so both hosts read and write one storage truth.
    /// </summary>
    public static IServiceCollection AddProductionDocumentStorage(
        this IServiceCollection services,
        Func<IServiceProvider, Azure.Storage.Blobs.BlobContainerClient> intakeContainerFactory,
        Func<IServiceProvider, bool> allowContainerCreateIfNotExists,
        Func<IServiceProvider, BoxCustodyOptions> boxOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(intakeContainerFactory);
        ArgumentNullException.ThrowIfNull(allowContainerCreateIfNotExists);

        services.AddSingleton(provider => new AzureBlobIntakeArtifactStore(
            intakeContainerFactory(provider),
            allowContainerCreateIfNotExists(provider),
            provider.GetService<Microsoft.Extensions.Logging.ILogger<AzureBlobIntakeArtifactStore>>()));
        services.AddSingleton<IIntakeArtifactStore>(provider =>
            provider.GetRequiredService<AzureBlobIntakeArtifactStore>());
        services.AddSingleton<IIntakeQuarantineArtifactStore>(provider =>
            provider.GetRequiredService<AzureBlobIntakeArtifactStore>());
        services.AddSingleton<IDocumentUploadStaging>(provider => new AzureBlobDocumentUploadStaging(
            intakeContainerFactory(provider),
            allowContainerCreateIfNotExists(provider)));
        services.AddSingleton<IWhatsAppMediaStaging>(provider =>
            new Pegasus.Infrastructure.WhatsApp.AzureBlobWhatsAppMediaStaging(
                intakeContainerFactory(provider),
                allowContainerCreateIfNotExists(provider)));
        services.AddScoped(provider => new CachedDocumentContentStore(
            provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            intakeContainerFactory(provider),
            provider.GetRequiredService<BoxContentClient>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IDocumentContentCacheMetrics>(),
            provider.GetService<ILogger<CachedDocumentContentStore>>(),
            provider.GetRequiredService<IIntakeArtifactStore>()));
        services.AddScoped<IReadLogicalDocumentVersion>(provider =>
            provider.GetRequiredService<CachedDocumentContentStore>());
        // The export and the report read their photographs cache first.
        services.AddScoped<IReadCachedDocumentVersions>(provider =>
            provider.GetRequiredService<CachedDocumentContentStore>());
        services.AddScoped<IDocumentContentCacheCleanup>(provider =>
            provider.GetRequiredService<CachedDocumentContentStore>());
        // Whichever host files a document to Box writes the cache copy while
        // it holds the bytes, so the first read of it is a hit.
        services.AddScoped<IDocumentContentCachePublisher>(provider =>
            provider.GetRequiredService<CachedDocumentContentStore>());
        // The derived-thumbnail variant of the same cache: the same container
        // and the same cleanup, one entry kind along from the content itself.
        services.AddScoped(provider => new DocumentThumbnailCache(
            provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            intakeContainerFactory(provider),
            provider.GetRequiredService<TimeProvider>()));
        // The versions whose plain thumbnails the Worker makes ahead of the
        // first view. One per process, because it remembers what it offered.
        services.AddSingleton<IListDocumentThumbnailCandidates>(provider =>
            new EfDocumentThumbnailCandidates(
                provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
                provider.GetRequiredService<TimeProvider>()));
        return services.AddProductionBoxCustody(boxOptions);
    }

    /// <summary>
    /// Registers the approved Box custody root as both the case custody adapter and
    /// the managed-document content store. Both composition roots call this so Web
    /// and Worker resolve the same fenced Box client rather than diverging.
    /// The options factory runs at first Box resolution, not at host build: an
    /// invalid or still-unresolved Box secret fails the Box work item, never the
    /// whole process (the worker exit-134 crash loop).
    /// </summary>
    public static IServiceCollection AddProductionBoxCustody(
        this IServiceCollection services,
        Func<IServiceProvider, BoxCustodyOptions> boxOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(boxOptions);

        services.AddSingleton(provider => boxOptions(provider));
        services.AddHttpClient(nameof(BoxContentClient), client =>
                client.Timeout = BoxJwtAuthorizationHeaderProvider.RequestTimeout)
            .WithRotatingConnectionPool();
        // The header provider needs a clock. Every caller reaches this through
        // AddPegasusInfrastructure, which registers one, but the storage
        // profile should stand up on its own rather than depend on the order
        // two extension methods happen to be called in.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IBoxAuthorizationHeaderProvider>(provider =>
            new BoxJwtAuthorizationHeaderProvider(
                provider.GetRequiredService<BoxCustodyOptions>(),
                provider.GetRequiredService<TimeProvider>()));
        // Replaces that token in the background before a request would need it.
        // It belongs here, with the provider, so both hosts run it in
        // production and no other profile has a Box token to renew.
        services.AddHostedService<BoxTokenRenewalService>();
        services.AddSingleton(provider => new BoxContentClient(
            provider.GetRequiredService<BoxCustodyOptions>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(BoxContentClient)),
            provider.GetRequiredService<IBoxAuthorizationHeaderProvider>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IMemoryCache>(),
            provider.GetService<ILogger<BoxContentClient>>()));
        services.AddSingleton<ICaseCustody>(provider => new BoxCaseCustody(
            provider.GetRequiredService<IIntakeArtifactStore>(),
            provider.GetRequiredService<BoxContentClient>(),
            provider.GetService<ILogger<BoxCaseCustody>>()));
        services.AddSingleton<IDocumentContentStore>(provider => new BoxDocumentContentStore(
            provider.GetRequiredService<BoxContentClient>()));
        // The old-system folder search behind pegasus_old_system_folder_search:
        // Unavailable until Box:OldSystemRootFolderId names the folder.
        services.Replace(ServiceDescriptor.Singleton<IOldSystemCaseFolderSearch>(provider =>
            new BoxOldSystemCaseFolderSearch(
                provider.GetRequiredService<BoxContentClient>(),
                provider.GetRequiredService<BoxCustodyOptions>())));
        services.AddScoped(provider => new EfCaseArtifactCustody(
            provider.GetRequiredService<IDbContextFactory<PegasusDbContext>>(),
            provider.GetRequiredService<IDocumentContentStore>(),
            provider.GetRequiredService<IIntakeQuarantineArtifactStore>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<BoxContentClient>(),
            provider.GetRequiredService<BoxCustodyOptions>().HoldingFolderId,
            provider.GetService<IDocumentContentCachePublisher>()));
        services.AddScoped<ICaseArtifactCustody>(provider =>
            provider.GetRequiredService<EfCaseArtifactCustody>());
        services.AddScoped<ICaseArtifactCustodyStatus>(provider =>
            provider.GetRequiredService<EfCaseArtifactCustody>());
        services.AddScoped<ReconcilePendingArtifactCustody>();
        services.AddScoped<ISettleFiledCaseReportArtifacts, EfSettleFiledCaseReportArtifacts>();
        return services;
    }

    /// <summary>
    /// The Worker's one-off pass renaming the Box folders of the Cases the
    /// temporary <c>-p</c> suffix rewrote. Only a host composing Box
    /// custody calls this, and only the Worker does.
    /// </summary>
    public static IServiceCollection AddCaseReferenceSuffixBoxRename(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHostedService<CaseReferenceSuffixBoxRename>();
        return services;
    }

    /// <summary>
    /// The Worker's pass giving every non-Triage Case its case-match index
    /// row at each start. Only the Worker calls this.
    /// </summary>
    public static IServiceCollection AddCaseMatchIndexBackfill(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddHostedService<CaseMatchIndexBackfill>();
        return services;
    }

    /// <summary>
    /// Connects Experian as the vehicle history check with the
    /// Experian login that holds condition records. A host that does
    /// not call this has no provider, so the Vehicle history area says
    /// Experian is not connected and offers no Run Experian check. The login
    /// is read from the database on each check, so one not set leaves
    /// the check unavailable rather than failing the host; the two addresses
    /// come from <paramref name="readSetting"/>.
    /// </summary>
    public static IServiceCollection AddExperianVehicleHistoryCheck(
        this IServiceCollection services,
        Func<string, string?> readSetting)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(readSetting);

        AddExperianClient(services, nameof(ExperianVehicleHistoryProvider), IntegrationLogin.ExperianHistory, readSetting);
        services.AddSingleton<IVehicleHistoryCheckProvider>(provider => new ExperianVehicleHistoryProvider(
            provider.GetRequiredKeyedService<ExperianClient>(nameof(ExperianVehicleHistoryProvider)),
            provider.GetRequiredService<ILogger<ExperianVehicleHistoryProvider>>()));
        return services;
    }

    /// <summary>
    /// Connects CAP as a guide valuation source, valued through Experian
    /// with the Experian login that holds CAP valuations.
    /// A host that does not call this has no CAP provider, so the
    /// Case's CAP card says it is unavailable and offers no Get valuation. The
    /// login is read on each valuation, for the history check's reason.
    /// </summary>
    public static IServiceCollection AddExperianCapValuation(
        this IServiceCollection services,
        Func<string, string?> readSetting)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(readSetting);

        AddExperianClient(services, nameof(ExperianCapValuationProvider), IntegrationLogin.ExperianCap, readSetting);
        services.AddSingleton<IGuideValuationProvider>(provider => new ExperianCapValuationProvider(
            provider.GetRequiredKeyedService<ExperianClient>(nameof(ExperianCapValuationProvider)),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<ExperianCapValuationProvider>>()));
        return services;
    }

    /// <summary>
    /// One Experian act's own client, keyed by the act. Experian issues its
    /// permissions per account, so each act signs in with its own
    /// login and keeps its own token; neither reads the other's.
    /// </summary>
    private static void AddExperianClient(
        IServiceCollection services,
        string act,
        IntegrationLogin login,
        Func<string, string?> readSetting)
    {
        AddIntegrationLoginStore(services);
        // Each call is bounded once by ExperianClient.CallTimeout.
        services.AddHttpClient(
            ExperianClient.HttpClientName,
            client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddKeyedSingleton<ExperianClient>(act, (provider, _) =>
        {
            var logins = provider.GetRequiredService<EfIntegrationLoginStore>();
            return new ExperianClient(
                provider.GetRequiredService<IHttpClientFactory>(),
                async cancellationToken => ExperianAccount.Create(
                    await logins.ReadAsync(login, cancellationToken),
                    readSetting),
                provider.GetRequiredService<TimeProvider>());
        });
    }

    /// <summary>
    /// Connects Cazana as a guide valuation source. A host that
    /// does not call this has no Cazana provider, so the Case's Cazana card
    /// says it is unavailable and offers no Get valuation. The login is read
    /// from the database on each valuation, so one not set leaves the
    /// card unavailable rather than failing the host.
    /// </summary>
    public static IServiceCollection AddCazanaGuideValuation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        AddIntegrationLoginStore(services);

        // Each call is bounded once, headers and body together, by
        // CazanaCompanionClient.CallTimeout; a second timer here would only
        // end at the headers.
        services.AddHttpClient(
            CazanaGuideValuationProvider.HttpClientName,
            client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<IGuideValuationProvider>(provider => new CazanaGuideValuationProvider(
            provider.GetRequiredService<IHttpClientFactory>(),
            ReadLogin<CazanaCompanionAccount>(provider, IntegrationLogin.Cazana, CazanaCompanionAccount.Create),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<CazanaGuideValuationProvider>>()));
        return services;
    }

    /// <summary>
    /// Connects Brego as a guide valuation source. A host that
    /// does not call this has no Brego provider, so the Case's Brego card
    /// says it is unavailable and offers no Get valuation. The account and
    /// its stored sign-in are read from the database on each valuation, and a
    /// renewed sign-in is written back there. The same host composes
    /// <see cref="IBregoAccountLink"/>, through which an Administrator signs
    /// the account in on the Integrations page; a host without Brego
    /// has none.
    /// </summary>
    public static IServiceCollection AddBregoGuideValuation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        AddIntegrationLoginStore(services);
        services.TryAddSingleton<IBregoSessionStore>(provider =>
            provider.GetRequiredService<EfIntegrationLoginStore>());

        // Each call is bounded once, headers and body together, by
        // BregoClient.CallTimeout or BregoClient.PdfCallTimeout; cookies are
        // carried explicitly per BregoSession rather than on a shared handler.
        services.AddHttpClient(
                BregoGuideValuationProvider.HttpClientName,
                client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
            });
        services.AddSingleton<IGuideValuationProvider>(provider => new BregoGuideValuationProvider(
            provider.GetRequiredService<IHttpClientFactory>(),
            ReadLogin<BregoValuationAccount>(provider, IntegrationLogin.Brego, BregoValuationAccount.Create),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<BregoGuideValuationProvider>>(),
            provider.GetRequiredService<IBregoSessionStore>())
        {
            MailSignIn = ComposeBregoMailSignIn(provider)
        });

        // The Integrations page signs the account in over the same client
        // and the same login row.
        services.TryAddSingleton<IBregoAccountLink>(provider => new BregoAccountLink(
            provider.GetRequiredService<IHttpClientFactory>(),
            provider.GetRequiredService<EfIntegrationLoginStore>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<BregoAccountLink>>(),
            ComposeBregoMailSignIn(provider)));
        return services;
    }

    /// <summary>
    /// Connects Glass's as a guide valuation source. A host that
    /// does not call this has no Glass's provider, so the Case's Glass's card
    /// says it is unavailable and offers no Get valuation. The login is read
    /// from the database on each valuation, so one not set leaves the
    /// card unavailable rather than failing the host; the Glass's origin and
    /// request timeout are the estimate adapter's own.
    /// </summary>
    public static IServiceCollection AddGlassGuideValuation(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        AddIntegrationLoginStore(services);

        services.AddSingleton<IGuideValuationProvider>(provider => new GlassGuideValuationProvider(
            provider.GetRequiredService<IHttpClientFactory>(),
            () => provider.GetRequiredService<GlassRepairEstimateOptions>(),
            ReadLogin<GlassValuationAccount>(provider, IntegrationLogin.GlassValuation, GlassValuationAccount.Create),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<GlassGuideValuationProvider>>()));
        return services;
    }

    /// <summary>
    /// Brego's sign-in mail where the host composes the Web's Graph reads:
    /// Production and the live-Graph test instance. None elsewhere,
    /// so nothing there reads a mailbox or asks Brego to send one.
    /// </summary>
    private static BregoMailSignIn? ComposeBregoMailSignIn(IServiceProvider provider) =>
        provider.GetService<IBregoSignInMailReader>() is { } reader
            ? new BregoMailSignIn(reader, provider.GetRequiredService<TimeProvider>())
            : null;

    /// <summary>
    /// A provider's account, read from the database on each call: a
    /// login not set or unreadable reaches the account class as none, which
    /// refuses it as configuration, so the provider's card is unavailable.
    /// </summary>
    private static Func<CancellationToken, Task<TAccount>> ReadLogin<TAccount>(
        IServiceProvider provider,
        IntegrationLogin login,
        Func<IntegrationLoginMaterial?, TAccount> create)
    {
        var logins = provider.GetRequiredService<EfIntegrationLoginStore>();
        return async cancellationToken => create(await logins.ReadAsync(login, cancellationToken));
    }

    /// <summary>
    /// The mailbox and vehicle-lookup adapters. Box custody is not registered here —
    /// it belongs to the storage profile (<see cref="AddProductionBoxCustody"/>) so a
    /// host can compose custody without also composing mailbox polling.
    /// </summary>
    public static IServiceCollection AddProductionExternalAdapters(
        this IServiceCollection services,
        GraphApprovedMailboxOptions graphOptions,
        DvlaDvsaProductionOptions vehicleOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(graphOptions);
        ArgumentNullException.ThrowIfNull(vehicleOptions);

        services.AddGraphApprovedMail(graphOptions);
        services.AddSingleton<GraphMailboxChangeSubscriptions>();
        return services.AddLiveVehicleLookup(vehicleOptions);
    }

    /// <summary>
    /// The Worker's Graph mail side: the reads, the answered-instruction move and
    /// the staff-send store. Production reaches it through
    /// <see cref="AddProductionExternalAdapters"/>, which adds change
    /// subscriptions; a DevelopmentOffline Worker that opts into
    /// <c>Features:LiveGraphMail</c> composes exactly this and adds the
    /// subscriptions only when its webhook is configured, so the hosted test
    /// instance has Graph parity with production on the mailboxes the operator
    /// enables on it.
    /// </summary>
    public static IServiceCollection AddGraphApprovedMail(
        this IServiceCollection services,
        GraphApprovedMailboxOptions graphOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(graphOptions);

        services.AddGraphApprovedMailReads(graphOptions);
        // The Worker alone may move a retained message: it tidies the instruction a
        // confirmed report send answered and the Case's received e-mails
        // after a ticked send. Web composes no mover.
        services.Replace(ServiceDescriptor.Singleton<IRetainedMessageMover, GraphRetainedMessageMover>());
        // The Sent-evidence poll settles the Web's Submitted sends against the
        // Sent folder; the send itself is the Web's (AddProductionApprovedMailboxResolver).
        AddStaffMailSendStore(services);
        return services;
    }

    /// <summary>
    /// The Graph read side alone: the mail client, the approved Inbox and Sent
    /// sources and their pollers. Only <see cref="AddGraphApprovedMail"/> calls
    /// it; the writes come with it.
    /// </summary>
    public static IServiceCollection AddGraphApprovedMailReads(
        this IServiceCollection services,
        GraphApprovedMailboxOptions graphOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(graphOptions);

        services.AddSingleton(graphOptions);
        services.AddHttpClient(nameof(GraphMailClient), client =>
                client.Timeout = TimeSpan.FromSeconds(100))
            .WithRotatingConnectionPool();
        services.AddSingleton(provider => new GraphMailClient(
            provider.GetRequiredService<TokenCredential>(),
            provider.GetRequiredService<GraphApprovedMailboxOptions>().BaseUri,
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(GraphMailClient))));
        services.AddSingleton<IApprovedInboxSource, GraphApprovedInboxSource>();
        services.AddSingleton<IApprovedSentSource, GraphApprovedSentSource>();
        services.AddScoped<IApprovedInboxPollStore, EfApprovedInboxPollStore>();
        services.AddScoped<ISentEvidencePollStore, EfSentEvidencePollStore>();
        services.AddSingleton<IOwnReplyDropLog>(provider => new OwnReplyDropLog(
            provider.GetService<ILogger<OwnReplyDropLog>>() ?? NullLogger<OwnReplyDropLog>.Instance));
        services.AddScoped<PollApprovedInbox>();
        services.AddScoped<PollSentEvidence>();
        return services;
    }

    /// <summary>
    /// The live DVLA/DVSA vehicle-lookup adapter on its own. Production reaches
    /// it through <see cref="AddProductionExternalAdapters"/>; a DevelopmentOffline
    /// Worker that opts into live lookups composes exactly this and nothing of
    /// Graph, so the two hosts share one registration rather than a copy.
    /// </summary>
    public static IServiceCollection AddLiveVehicleLookup(
        this IServiceCollection services,
        DvlaDvsaProductionOptions vehicleOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(vehicleOptions);

        services.AddSingleton(vehicleOptions);
        services.AddHttpClient(nameof(DvlaDvsaProductionAdapter), client =>
            client.Timeout = TimeSpan.FromSeconds(100));
        services.AddSingleton(VehicleLookupAvailability.ProductionLive);
        services.AddSingleton<IVehicleLookupAdapter>(provider => new DvlaDvsaProductionAdapter(
            provider.GetRequiredService<DvlaDvsaProductionOptions>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(DvlaDvsaProductionAdapter)),
            provider.GetRequiredService<TimeProvider>()));
        return services;
    }

    /// <summary>
    /// The Worker's tidy of a sent report's answered instruction. It runs
    /// in both Worker profiles; the offline profile without
    /// <c>Features:LiveGraphMail</c> has the unavailable mover, so the use case
    /// does nothing there.
    /// </summary>
    public static IServiceCollection AddSentReportInstructionTidy(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IRetainedMessageMover, UnavailableRetainedMessageMover>();
        services.AddScoped<ISentReportInstructionTidyStore, EfSentReportInstructionTidyStore>();
        services.AddScoped<TidySentReportInstructions>();
        return services;
    }

    /// <summary>
    /// The Worker's tidy of a Case's received e-mails after a send that carried the
    /// Delete case correspondence tick. It shares the instruction tidy's
    /// mover, so it too does nothing where that mover is unavailable.
    /// </summary>
    public static IServiceCollection AddSentCaseCorrespondenceTidy(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IRetainedMessageMover, UnavailableRetainedMessageMover>();
        services.AddScoped<ISentCaseCorrespondenceTidyStore, EfSentCaseCorrespondenceTidyStore>();
        services.AddScoped<TidySentCaseCorrespondence>();
        return services;
    }

    /// <summary>
    /// The Web's Graph mail side: the reads (<see cref="AddGraphApprovedMailboxReads"/>)
    /// and staff send, independent of <see cref="AddProductionExternalAdapters"/>,
    /// which composes the Worker-only pollers over database-backed approved mailbox
    /// leases. The Production Web and a DevelopmentOffline Web that opts into
    /// <c>Features:LiveGraphMail</c> both compose this.
    /// </summary>
    public static IServiceCollection AddProductionApprovedMailboxResolver(
        this IServiceCollection services,
        string? graphBaseUri)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddGraphApprovedMailboxReads(graphBaseUri);
        // Web sends and reads; the Sent-evidence poll that settles Submitted
        // into Sent is the Worker's alone (AddProductionExternalAdapters).
        AddStaffMailSending(services);
        return services;
    }

    /// <summary>
    /// The Web's Graph reads alone: resolving and access-checking an address the
    /// operator typed, and the approved-mailbox search behind
    /// <c>pegasus_mail_mailbox_search</c>. Only
    /// <see cref="AddProductionApprovedMailboxResolver"/> calls it; staff send
    /// comes with it.
    /// </summary>
    public static IServiceCollection AddGraphApprovedMailboxReads(
        this IServiceCollection services,
        string? graphBaseUri)
    {
        ArgumentNullException.ThrowIfNull(services);
        var baseUri = GraphApprovedMailboxOptions.ParseBaseUri(graphBaseUri);
        services.AddHttpClient(nameof(GraphMailClient), client =>
                client.Timeout = TimeSpan.FromSeconds(100))
            .WithRotatingConnectionPool();
        services.AddSingleton(provider => new GraphApprovedMailboxResolver(
            provider.GetRequiredService<TokenCredential>(),
            baseUri,
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(GraphMailClient)),
            provider.GetRequiredService<ILogger<GraphApprovedMailboxResolver>>()));
        services.AddSingleton<IResolveApprovedMailboxIdentity>(provider =>
            provider.GetRequiredService<GraphApprovedMailboxResolver>());
        services.AddSingleton<ICheckApprovedMailboxAccess>(provider =>
            provider.GetRequiredService<GraphApprovedMailboxResolver>());
        services.AddSingleton(provider => new GraphMailClient(
            provider.GetRequiredService<TokenCredential>(),
            baseUri,
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(GraphMailClient))));
        // The approved-mailbox search behind pegasus_mail_mailbox_search.
        services.Replace(ServiceDescriptor.Scoped<IApprovedMailboxSearchSource, GraphApprovedMailboxSearchSource>());
        // Brego's sign-in mail, read from the Brego account's own mailbox:
        // read only, and never an approved mailbox.
        services.AddSingleton<IBregoSignInMailReader>(provider => new GraphBregoSignInMailReader(
            provider.GetRequiredService<GraphApprovedMailboxResolver>(),
            provider.GetRequiredService<GraphMailClient>()));
        return services;
    }

    /// <summary>
    /// Gives a client's connection pool a bounded life. The Box and Graph clients are
    /// created once inside singletons, so the factory's own handler rotation never
    /// reaches them, and without this their connections, and the DNS answers behind
    /// them, would live as long as the process. Nothing else about the handler changes:
    /// redirects, cookies, proxy and decompression keep the defaults the factory's
    /// handler already had.
    /// </summary>
    private static IHttpClientBuilder WithRotatingConnectionPool(this IHttpClientBuilder builder) =>
        builder.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        });

    /// <summary>
    /// The process's one <see cref="IMemoryCache"/> (AddMemoryCache adds it
    /// only once), its entries expiring on the host's <see cref="TimeProvider"/>.
    /// The TimeProvider is taken when the cache is first resolved, so a host or test
    /// that registers its own TimeProvider after this moves the cache's too.
    /// </summary>
    private static void AddPegasusMemoryCache(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();
        services.AddOptions<MemoryCacheOptions>()
            .Configure<TimeProvider>((options, timeProvider) =>
                options.Clock = new TimeProviderCacheClock(timeProvider));
    }

    /// <summary>
    /// The staff-send store alone: what the Worker's Sent-evidence poll reads to
    /// settle a Submitted send into Sent. No sender, lock, transport or upload
    /// progress: those need the Web's data protection, which no Worker has.
    /// </summary>
    private static void AddStaffMailSendStore(IServiceCollection services)
    {
        services.AddScoped<EfStaffMailSendStore>();
        services.AddScoped<IStaffMailSendStore>(provider => provider.GetRequiredService<EfStaffMailSendStore>());
        services.AddScoped<IApprovedStaffSendMailboxQueries>(provider => provider.GetRequiredService<EfStaffMailSendStore>());
    }

    private static void AddStaffMailSending(IServiceCollection services)
    {
        AddStaffMailSendStore(services);
        services.AddScoped<IStaffMailUploadProgress, EfStaffMailUploadProgress>();
        services.AddScoped<IStaffMailExecutionLock, SqlStaffMailExecutionLock>();
        services.AddScoped<StaffMailSend>();
        services.AddScoped<IStaffMailSend>(provider => provider.GetRequiredService<StaffMailSend>());
        services.AddScoped<IStaffReportSend>(provider => new StaffReportSend(
            provider.GetRequiredService<IReportSendReadiness>(),
            provider.GetRequiredService<StaffMailSend>()));
        services.AddHttpClient(nameof(GraphStaffMailSender), client => client.Timeout = TimeSpan.FromSeconds(100));
        services.AddScoped<IStaffMailTransport>(provider => new GraphStaffMailSender(
            provider.GetRequiredService<GraphMailClient>(),
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(GraphStaffMailSender)),
            provider.GetRequiredService<IStaffMailUploadProgress>()));
    }

    /// <summary>
    /// The Glass's repair-estimate gateway, for a host that reaches the
    /// provider. The options arrive as a value, not a factory: none of them is
    /// a secret, so a malformed or missing <c>Glass:*</c> setting fails at host
    /// build naming its key, as <see cref="GlassRepairEstimateOptions"/> promises,
    /// rather than at an Engineer's Launch on a Case record. The Automation's
    /// own login (<see cref="GlassAutomationAccount"/>) is a secret, so it
    /// comes through a factory read on each Automation act; a host that names
    /// none refuses those acts naming the missing key.
    /// </summary>
    public static IServiceCollection AddGlassRepairEstimates(
        this IServiceCollection services,
        GlassRepairEstimateOptions options,
        Func<IServiceProvider, GlassAutomationAccount>? automationAccount = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddSingleton(options);
        services.AddSingleton(provider => new GlassAutomationAccountSource(
            () => automationAccount is null
                ? GlassAutomationAccount.Create(static _ => null)
                : automationAccount(provider)));
        services.AddSingleton(GlassRepairEstimateAvailability.Configured);
        // The handler must not follow redirects and must not manage cookies: a
        // Glass's session's cookie jar is per session and durable, so the adapter
        // carries it in protected state rather than in a pooled handler.
        // No default logging: its lines carry the request address, whose query
        // holds a live editor key or a return address.
        services.AddLogging(logging => logging.AddFilter(
            "System.Net.Http.HttpClient." + GlassRepairEstimateOptions.HttpClientName,
            LogLevel.None));
        services.AddHttpClient(GlassRepairEstimateOptions.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = options.RequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            });
        services.AddScoped<IGlassRepairEstimateGateway, GlassRepairEstimateGateway>();
        // The editor keys the Pegasus helper hands over live in this host's
        // memory alone: one holder for the process.
        services.AddSingleton<GlassHelpKeys>();
        // The Automation's help in a member of staff's open session: the keys,
        // an editor client and the help store's history rows, nothing more.
        services.AddScoped<GlassSessionHelp>();
        return services;
    }

    /// <summary>
    /// A host that does not reach Glass's. The Case record still reads the
    /// sessions it holds, offers no Glass's control, and refuses a Glass's
    /// command outright; the gateway registered here is the fence behind that
    /// refusal, never a stand-in for the provider.
    /// </summary>
    public static IServiceCollection AddUnavailableGlassRepairEstimates(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(GlassRepairEstimateAvailability.Unavailable);
        services.AddScoped<IGlassRepairEstimateGateway, UnavailableGlassRepairEstimateGateway>();
        return services;
    }
}
