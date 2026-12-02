using Pegasus.Core.Address;
using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.IntegrationTests.Support;

/// <summary>
/// The reads a Case page makes beside its recording store, answered on a
/// database-less test host as the migrated, initialised database answers them
/// for a Case it does not hold.
/// </summary>
/// <remarks>
/// A recording-store test serves its Case from the store, so these are the
/// reads it used to send to a restored database: no kind, preparation,
/// previous address, reviewed inspection location, AI job, estimate, saved unroadworthy reason,
/// report, valuation, market research submission, repairer, image intake or
/// lease to resume; Send
/// to AI switched on, because no row says otherwise; and the reference rows the
/// migrations seed (the labour-rate cards, the valuation presets, the built-in
/// image tags and the claim sources). <c>DatabaseLessWebHostTests</c> compares
/// every answer with the migrated database's, so a seed copied here that
/// drifts from its migration fails there. A read the Case page does not make
/// is refused rather than guessed.
/// </remarks>
internal sealed class DatabaseLessCaseReads :
    ICaseKindQueries,
    ICaseAssetPreparationQueries,
    IInspectionAddressChoicesQueries,
    IAiJobQueries,
    IListCaseEstimates,
    ILabourRateCardStore,
    IUnroadworthyReasonBankStore,
    ICaseReportSnapshotSource,
    ICaseReportGenerationStore,
    ISendToAiControl,
    IListCaseValuations,
    IListAppliedValuations,
    IMarketResearchSubmissionQueries,
    IValuationPresetStore,
    IContactDirectoryQueries,
    ILeaseCaseForEdit,
    IReadImageTagVocabulary,
    IImageIntakeQueries
{
    public Task<CaseEditRequestRaised> RaiseRequestAsync(RaiseCaseEditRequestRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task AnswerRequestAsync(AnswerCaseEditRequestRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<CaseEditRequestView> ReadRequestAsync(Guid caseId, ActionActor actor, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>The built-in cards the schema seeds.</summary>
    private static readonly IReadOnlyList<LabourRateCard> LabourRateCards =
    [
        new(new Guid("5b0f3c1e-8f4a-4d2b-9a57-1c3e2f6a7b01"), LabourRateCardAdministration.Standard, 83.28m, 1),
        new(new Guid("5b0f3c1e-8f4a-4d2b-9a57-1c3e2f6a7b02"), LabourRateCardAdministration.PrestigeAluminium, 103.06m, 1),
    ];

    /// <summary>The standard wordings the schema seeds, as the bank lists them.</summary>
    private static readonly IReadOnlyList<UnroadworthyReason> UnroadworthyReasons =
    [
        .. new[]
        {
            "as the steering and suspension geometry has been compromised",
            "as the rear lamp assemblies are inoperative",
            "as the headlamp assemblies are inoperative",
            "as the vehicle presents sharp edges likely to cause injury",
            "as the supplementary restraint systems have deployed",
            "as structural distortion is evident to the body shell",
            "as there is a loss of essential fluids",
        }.Select((text, index) => new UnroadworthyReason(
            new Guid($"00000000-0000-4000-8000-0000000b000{index + 1}"),
            text,
            "system:standard-wordings",
            DateTimeOffset.UnixEpoch.AddSeconds(index + 1))),
    ];

    /// <summary>The presets the schema seeds, in the store's label order.</summary>
    private static readonly IReadOnlyList<ValuationPreset> ValuationPresets =
    [
        SeededPreset("00000000-0000-4000-8000-00000000f004", "Camper conversion", 0.00m),
        SeededPreset("00000000-0000-4000-8000-00000000f003", "Decals", 500.00m),
        SeededPreset("00000000-0000-4000-8000-00000000f005", "Driving tuition", 500.00m),
        SeededPreset("00000000-0000-4000-8000-00000000f002", "PCO plated", 1500.00m),
        SeededPreset("00000000-0000-4000-8000-00000000f001", "Tow bar", 300.00m),
    ];

    /// <summary>
    /// The built-in tags the schema seeds, in the reader's name order (a
    /// fifth was removed on 7 October 2026).
    /// </summary>
    private static readonly IReadOnlyList<ImageTag> ImageTags =
    [
        new(ImageTagVocabulary.CloseUpId, "Close-up", ImageTagColour.Green, true, 1),
        new(ImageTagVocabulary.OverviewId, "Overview", ImageTagColour.Blue, true, 1),
        new(ImageTagVocabulary.ReflectionId, "Reflection", ImageTagColour.Navy, true, 1),
        new(ImageTagVocabulary.ThirdPartyId, "Third party", ImageTagColour.Amber, true, 1),
    ];

    /// <summary>
    /// The claim sources the schema seeds, in the store's name order: slots
    /// 01 to 0b from the SOP seeds of 12, 13 and 17 October 2026, and slots
    /// 0e to 19, the introducers Oakwood's instructions name, each linked to
    /// OAK (migration ContactsFollowQuickReference), and slot 1b, Easy
    /// Claim, linked to RJS (migration EasyClaimIsAnRjsClaimSource).
    /// </summary>
    private static readonly IReadOnlyList<ContactChoice> ClaimSources =
    [
        OakIntroducer("00000000-0000-4000-8000-00000000f00e", "A To Z Scotland Limited"),
        OakIntroducer("00000000-0000-4000-8000-00000000f00f", "A76 Recovery Ltd"),
        OakIntroducer("00000000-0000-4000-8000-00000000f010", "Assured Accident Repairs Centre Ltd"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f001", "Car 2 Go"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f003", "CarClaims"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f006", "Easdons"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f01b", "Easy Claim") with { LinkedPrincipalCodes = ["RJS"] },
        OakIntroducer("00000000-0000-4000-8000-00000000f011", "Ecs Accident Repair Ltd"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f004", "Expert Claims"),
        OakIntroducer("00000000-0000-4000-8000-00000000f012", "Glasgow Smart Repair"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f007", "Guardian Accident Claims"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f008", "Hackney Solutions"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f00b", "iRevolution Repair Network"),
        OakIntroducer("00000000-0000-4000-8000-00000000f013", "J P Auto Repairs Clydebank Ltd"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f009", "James Claims"),
        OakIntroducer("00000000-0000-4000-8000-00000000f014", "Mr Claim"),
        OakIntroducer("00000000-0000-4000-8000-00000000f015", "O'malley Recovery"),
        OakIntroducer("00000000-0000-4000-8000-00000000f016", "Premier 1 Accident Repair Centre"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f005", "Rapid Rental Solutions"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f002", "SMC"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f00a", "Swinton"),
        OakIntroducer("00000000-0000-4000-8000-00000000f017", "The Coachworks"),
        OakIntroducer("00000000-0000-4000-8000-00000000f018", "Thomas Ash & Sons Ltd"),
        OakIntroducer("00000000-0000-4000-8000-00000000f019", "Tradeston Performance"),
    ];

    /// <summary>
    /// The repairers the schema seeds, in the store's name order: the Easdons
    /// Bodyshop AX's report sending rule names (migration
    /// SendingRulesReadCaseFacts) and the iRevolution Repair Network
    /// PCH's names, linked to PCH (migration ContactsFollowQuickReference), and the Parkhouse Bodyshop Parkhouse Assist's letter names,
    /// linked to PHOUSE with the address the letter prints (migration
    /// ParkhousePrincipalAndRepairer). A seeded contact has the same
    /// shape whatever its type.
    /// </summary>
    private static readonly IReadOnlyList<ContactChoice> Repairers =
    [
        SeededClaimSource("00000000-0000-4000-8000-00000000f00c", "Easdons Bodyshop") with { Role = ContactRole.Repairer },
        SeededClaimSource("00000000-0000-4000-8000-00000000f00d", "iRevolution Repair Network") with
        {
            Role = ContactRole.Repairer,
            LinkedPrincipalCodes = ["PCH"]
        },
        SeededClaimSource("00000000-0000-4000-8000-00000000f01a", "Parkhouse Bodyshop") with
        {
            Role = ContactRole.Repairer,
            Address = "Unit 7, Park House Bridge Estate, 7 Langley Rd, Manchester, Pendlebury, Salford",
            Postcode = "M6 6JQ",
            LinkedPrincipalCodes = ["PHOUSE"]
        }
    ];

    Task<CaseType?> ICaseKindQueries.GetAsync(Guid caseId, CancellationToken cancellationToken) =>
        Task.FromResult<CaseType?>(null);

    Task<CaseAssetPreparation?> ICaseAssetPreparationQueries.GetForOccurrenceAsync(
        Guid caseId, Guid occurrenceId, CancellationToken cancellationToken) =>
        Task.FromResult<CaseAssetPreparation?>(null);

    Task<IReadOnlyList<CaseAssetPreparation>> ICaseAssetPreparationQueries.ListForCaseAsync(
        Guid caseId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CaseAssetPreparation>>([]);

    Task<IReadOnlyList<string>> IInspectionAddressChoicesQueries.GetPreviousAddressesAsync(
        Guid caseId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    Task<IReadOnlyList<DirectoryInspectionLocation>> IInspectionAddressChoicesQueries.GetDirectoryLocationsAsync(
        Guid caseId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<DirectoryInspectionLocation>>([]);

    Task<IReadOnlyList<AiJobRecord>> IAiJobQueries.ListOpenForSubjectAsync(
        Guid subjectId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AiJobRecord>>([]);

    Task<AiJobRecord?> IAiJobQueries.GetPendingMarketResearchAsync(
        Guid subjectId, CancellationToken cancellationToken) =>
        Task.FromResult<AiJobRecord?>(null);

    Task<IReadOnlyList<AiJobRecord>> IAiJobQueries.ListOpenAsync(CancellationToken cancellationToken) =>
        Refused<IReadOnlyList<AiJobRecord>>(nameof(IAiJobQueries));

    Task<AiJobQueryPage> IAiJobQueries.ListOpenPageAsync(
        AiJobKind? kind,
        string grantId,
        DateTimeOffset? afterCreatedAtUtc,
        Guid? afterJobId,
        int limit,
        CancellationToken cancellationToken) =>
        Refused<AiJobQueryPage>(nameof(IAiJobQueries));

    Task<IReadOnlyList<AiJobRecord>> IAiJobQueries.ListRecentAsync(int max, CancellationToken cancellationToken) =>
        Refused<IReadOnlyList<AiJobRecord>>(nameof(IAiJobQueries));

    Task<AiJobCounts> IAiJobQueries.GetCountsAsync(CancellationToken cancellationToken) =>
        Refused<AiJobCounts>(nameof(IAiJobQueries));

    Task<IReadOnlyList<RepairSpecificationVersion>> IListCaseEstimates.ExecuteAsync(
        Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RepairSpecificationVersion>>([]);

    Task<IReadOnlyList<LabourRateCard>> ILabourRateCardStore.ListAsync(CancellationToken cancellationToken) =>
        Task.FromResult(LabourRateCards);

    Task<LabourRateCard> ILabourRateCardStore.SaveAsync(
        SaveLabourRateCardRequest request, CancellationToken cancellationToken) =>
        Refused<LabourRateCard>(nameof(ILabourRateCardStore));

    Task<IReadOnlyList<UnroadworthyReason>> IUnroadworthyReasonBankStore.ListAsync(
        CancellationToken cancellationToken) =>
        Task.FromResult(UnroadworthyReasons);

    Task<UnroadworthyReason?> IUnroadworthyReasonBankStore.AddAsync(
        SaveUnroadworthyReasonRequest request, string normalized, CancellationToken cancellationToken) =>
        Refused<UnroadworthyReason?>(nameof(IUnroadworthyReasonBankStore));

    Task<UnroadworthyReasonChange> IUnroadworthyReasonBankStore.RewordAsync(
        Guid id, string renderedText, string normalized, CancellationToken cancellationToken) =>
        Refused<UnroadworthyReasonChange>(nameof(IUnroadworthyReasonBankStore));

    Task<UnroadworthyReasonChange> IUnroadworthyReasonBankStore.RemoveAsync(
        Guid id, string renderedText, CancellationToken cancellationToken) =>
        Refused<UnroadworthyReasonChange>(nameof(IUnroadworthyReasonBankStore));

    Task<CaseReportFreezeInputs?> ICaseReportSnapshotSource.GetAsync(
        Guid caseId,
        ActionActor actor,
        CaseWorkSelector work,
        ReportProjectionReuse? reuse,
        CancellationToken cancellationToken) =>
        Task.FromResult<CaseReportFreezeInputs?>(null);

    Task<CaseReportGenerationRecord?> ICaseReportGenerationStore.GetCurrentAsync(
        ActionActor actor, Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
        Task.FromResult<CaseReportGenerationRecord?>(null);

    Task<CaseReportFreezeResult> ICaseReportGenerationStore.FreezeAsync(
        FreezeCaseReportGenerationRequest request, CancellationToken cancellationToken) =>
        Refused<CaseReportFreezeResult>(nameof(ICaseReportGenerationStore));

    Task<CaseReportGenerationRecord> ICaseReportGenerationStore.ConfirmArtifactAsync(
        ConfirmCaseReportArtifactRequest request, CancellationToken cancellationToken) =>
        Refused<CaseReportGenerationRecord>(nameof(ICaseReportGenerationStore));

    Task<CaseReportGenerationRecord> ICaseReportGenerationStore.RecordArtifactOutcomeAsync(
        RecordCaseReportArtifactOutcomeRequest request, CancellationToken cancellationToken) =>
        Refused<CaseReportGenerationRecord>(nameof(ICaseReportGenerationStore));

    Task<CaseReportGenerationRecord?> ICaseReportGenerationStore.GetAsync(
        ActionActor actor, Guid caseId, Guid generationId, CancellationToken cancellationToken) =>
        Refused<CaseReportGenerationRecord?>(nameof(ICaseReportGenerationStore));

    Task<CaseReportGenerationRecord> ICaseReportGenerationStore.GetForDeliveryAsync(
        SendCaseReportRequest request, CancellationToken cancellationToken) =>
        Refused<CaseReportGenerationRecord>(nameof(ICaseReportGenerationStore));

    Task<IReadOnlyList<CaseReportGenerationRecord>> ICaseReportGenerationStore.ListAsync(
        ActionActor actor, Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
        Refused<IReadOnlyList<CaseReportGenerationRecord>>(nameof(ICaseReportGenerationStore));

    Task<int> ICaseReportGenerationStore.MarkStaleAsync(
        Guid caseId, string reasonCode, CancellationToken cancellationToken) =>
        Refused<int>(nameof(ICaseReportGenerationStore));

    Task ICaseReportGenerationStore.RecordDraftPreviewedAsync(
        RecordCaseReportDraftPreviewedRequest request, CancellationToken cancellationToken) =>
        Refused<bool>(nameof(ICaseReportGenerationStore));

    Task<bool> ISendToAiControl.IsEnabledAsync(CancellationToken cancellationToken) =>
        Task.FromResult(true);

    Task<bool> ISendToAiControl.SetEnabledAsync(
        bool enabled, ActionActor actor, string? reason, string operationKey, CancellationToken cancellationToken) =>
        Refused<bool>(nameof(ISendToAiControl));

    Task<IReadOnlyList<CaseValuation>> IListCaseValuations.ExecuteAsync(
        Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<CaseValuation>>([]);

    Task<IReadOnlyList<AppliedValuation>> IListAppliedValuations.ExecuteAsync(
        Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AppliedValuation>>([]);

    Task<IReadOnlyList<StoredMarketResearchSubmission>> IMarketResearchSubmissionQueries.ListForCaseAsync(
        Guid caseId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StoredMarketResearchSubmission>>([]);

    Task<IReadOnlyList<ValuationPreset>> IValuationPresetStore.ListAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ValuationPresets);

    Task<ValuationPreset> IValuationPresetStore.SaveAsync(
        SaveValuationPresetRequest request, CancellationToken cancellationToken) =>
        Refused<ValuationPreset>(nameof(IValuationPresetStore));

    Task<ValuationPreset> IValuationPresetStore.RemoveAsync(
        RemoveValuationPresetRequest request, CancellationToken cancellationToken) =>
        Refused<ValuationPreset>(nameof(IValuationPresetStore));

    /// <summary>The page offers the claim sources and the repairers.</summary>
    Task<IReadOnlyList<ContactChoice>> IContactDirectoryQueries.ListByRoleAsync(
        ActionActor actor, ContactRole role, CancellationToken cancellationToken) => role switch
        {
            ContactRole.ClaimSource => Task.FromResult(ClaimSources),
            ContactRole.Repairer => Task.FromResult(Repairers),
            _ => Refused<IReadOnlyList<ContactChoice>>(nameof(IContactDirectoryQueries)),
        };

    Task<ContactDirectoryRecord?> IContactDirectoryQueries.GetAsync(
        ActionActor actor, Guid organizationId, CancellationToken cancellationToken) =>
        Refused<ContactDirectoryRecord?>(nameof(IContactDirectoryQueries));

    Task<ContactDirectoryPage> IContactDirectoryQueries.ListAsync(
        ContactDirectoryQuery query, CancellationToken cancellationToken) =>
        Refused<ContactDirectoryPage>(nameof(IContactDirectoryQueries));

    Task<IReadOnlyList<ContactChoice>> IContactDirectoryQueries.FindPossibleMatchesAsync(
        ActionActor actor, string name, CancellationToken cancellationToken) =>
        Refused<IReadOnlyList<ContactChoice>>(nameof(IContactDirectoryQueries));

    Task<IReadOnlyList<PrincipalAdministrationDetails>> IContactDirectoryQueries.ListPrincipalChoicesAsync(
        ActionActor actor, Guid? contactId, CancellationToken cancellationToken) =>
        Refused<IReadOnlyList<PrincipalAdministrationDetails>>(nameof(IContactDirectoryQueries));

    Task<CaseEditLease?> ILeaseCaseForEdit.ResumeAsync(
        ResumeCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<CaseEditLease?>(null);

    Task<CaseEditLease> ILeaseCaseForEdit.ClaimAsync(
        ClaimCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
        Refused<CaseEditLease>(nameof(ILeaseCaseForEdit));

    Task<CaseEditLease> ILeaseCaseForEdit.HeartbeatAsync(
        HeartbeatCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
        Refused<CaseEditLease>(nameof(ILeaseCaseForEdit));

    Task ILeaseCaseForEdit.ReleaseAsync(
        ReleaseCaseEditLeaseRequest request, CancellationToken cancellationToken) =>
        Refused<bool>(nameof(ILeaseCaseForEdit));

    Task<IReadOnlyList<ImageTag>> IReadImageTagVocabulary.ListAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ImageTags);

    Task<IReadOnlyList<ImageIntakeSummary>> IImageIntakeQueries.ListForCaseAsync(
        Guid caseId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ImageIntakeSummary>>([]);

    /// <summary>The page asks for the images of the intakes it listed, and it listed none.</summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>> IImageIntakeQueries.ListImagesAsync(
        IReadOnlyCollection<Guid> imageIntakeIds, CancellationToken cancellationToken) =>
        imageIntakeIds.Count == 0
            ? Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>>(
                new Dictionary<Guid, IReadOnlyList<ImageIntakeImage>>())
            : Refused<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>>(nameof(IImageIntakeQueries));

    Task<IReadOnlyList<ImageIntakeSummary>> IImageIntakeQueries.ListAsync(
        bool? associated, ImageInitiatedCaseState? state, CancellationToken cancellationToken) =>
        Refused<IReadOnlyList<ImageIntakeSummary>>(nameof(IImageIntakeQueries));

    Task<ImageIntakeDetail?> IImageIntakeQueries.GetAsync(Guid id, CancellationToken cancellationToken) =>
        Refused<ImageIntakeDetail?>(nameof(IImageIntakeQueries));

    Task<bool> IImageIntakeQueries.ExistsAsync(Guid id, CancellationToken cancellationToken) =>
        Refused<bool>(nameof(IImageIntakeQueries));

    Task<ImageIntakeDetail?> IImageIntakeQueries.GetByReferenceAsync(
        string imageIntakeReference, CancellationToken cancellationToken) =>
        Refused<ImageIntakeDetail?>(nameof(IImageIntakeQueries));

    Task<ImageIntakeDetail?> IImageIntakeQueries.GetByOriginReceiptAsync(
        Guid intakeReceiptId, CancellationToken cancellationToken) =>
        Refused<ImageIntakeDetail?>(nameof(IImageIntakeQueries));

    Task<ImageIntakeRecord?> IImageIntakeQueries.GetRecordByOriginReceiptAsync(
        Guid intakeReceiptId, CancellationToken cancellationToken) =>
        Refused<ImageIntakeRecord?>(nameof(IImageIntakeQueries));

    Task<IReadOnlyList<ImageIntakeSummary>> IImageIntakeQueries.SearchByRegistrationAsync(
        string normalizedVehicleRegistration, CancellationToken cancellationToken) =>
        Refused<IReadOnlyList<ImageIntakeSummary>>(nameof(IImageIntakeQueries));

    private static ValuationPreset SeededPreset(string id, string label, decimal suggestedAmount) =>
        new(new Guid(id), label, suggestedAmount, true, 1, "system:v1-foundation", DateTimeOffset.UnixEpoch);

    /// <summary>An active claim source as the seed writes it: a name and nothing else, linked to no
    /// Principal, at version 0.</summary>
    private static ContactChoice SeededClaimSource(string id, string name) =>
        new(new Guid(id), name, ContactRole.ClaimSource, 0, null, null, null, null, null, []);

    private static ContactChoice OakIntroducer(string id, string name) =>
        SeededClaimSource(id, name) with { LinkedPrincipalCodes = ["OAK"] };

    private static Task<T> Refused<T>(string port) =>
        Task.FromException<T>(new NotSupportedException(
            $"A database-less test host answers only the Case page's reads of {port}; keep this test on the database."));
}
