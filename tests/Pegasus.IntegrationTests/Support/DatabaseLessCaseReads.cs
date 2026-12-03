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
    /// The claim sources the schema seeds, in the store's name order, as the
    /// migrations leave them on a database that holds only the seeded
    /// Principals: the SOP seeds' sources, the introducers Oakwood's
    /// instructions name (migration ContactsFollowQuickReference), Easy Claim
    /// (migration EasyClaimIsAnRjsClaimSource) and the firms the attribution
    /// audit adds, with the contact details and Principal links it gives them
    /// (migration AttributionAuditDirectory). A link to a Principal a fresh
    /// database does not hold is not here.
    /// </summary>
    private static readonly IReadOnlyList<ContactChoice> ClaimSources =
    [
        SeededClaimSource("00000000-0000-4000-8000-00000000f00e", "A To Z Scotland Limited") with { LinkedPrincipalCodes = ["ALS", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f00f", "A76 Recovery Ltd") with { Telephone = "07796634799", LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f010", "Assured Accident Repairs Centre Ltd") with { LinkedPrincipalCodes = ["AX", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f01c", "Atlas Bodyshop") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f01d", "Autowise Accident Managementspeciali") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f01e", "Blackhill Recovery") with { Telephone = "+44 7548664863", LinkedPrincipalCodes = ["ALS", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f01f", "Bothwell Accident Repair Ltd") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f020", "Box Couriers Ltd") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f021", "Call Accident Repair Centre Ltd") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f022", "Call Danny Claims Ltd") with { Telephone = "+44 7570919269", LinkedPrincipalCodes = ["ALS", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f001", "Car 2 Go"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f003", "CarClaims") with { Email = "info@carclaims.co.uk" },
        SeededClaimSource("00000000-0000-4000-8000-00000000f023", "Cb Cars Clydebank") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f024", "Cd Body Repair") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f025", "CS Accident Repair Garage Ltd") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f026", "Dial A Tow") with { Telephone = "+44 7713118055", LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f006", "Easdons") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f01b", "Easy Claim") with { Email = "sundeep@easyclaim.net", LinkedPrincipalCodes = ["RJS"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f011", "Ecs Accident Repair Ltd") with { Telephone = "07912937698", LinkedPrincipalCodes = ["ALS", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f027", "Excel Car Hire") with { Telephone = "+44 7977884109", LinkedPrincipalCodes = ["KBS"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f004", "Expert Claims") with { Telephone = "07595531859" },
        SeededClaimSource("00000000-0000-4000-8000-00000000f028", "First Accident Assistance") with { Telephone = "+44 7967045347", LinkedPrincipalCodes = ["ALS", "AX", "FW", "OAK", "QDOS"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f029", "FM Autos Limited") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f02a", "Genesis Coachworks") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f012", "Glasgow Smart Repair") with { LinkedPrincipalCodes = ["ALS", "AX", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f007", "Guardian Accident Claims"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f008", "Hackney Solutions"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f02b", "Hamilton Auto Services") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f02c", "Harry's Auto Replacements") with { Telephone = "+44 7779777886", LinkedPrincipalCodes = ["KBS"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f02d", "Hastings Insurance") with { LinkedPrincipalCodes = ["QDOS"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f02e", "Hollandhurst Body Repairs") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f02f", "HSI Solutions") with { Telephone = "+44 7873964863" },
        SeededClaimSource("00000000-0000-4000-8000-00000000f00b", "iRevolution Repair Network"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f013", "J P Auto Repairs Clydebank Ltd") with { Telephone = "07854691590", LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f009", "James Claims"),
        SeededClaimSource("00000000-0000-4000-8000-00000000f030", "Kelvin Smith Insurance Brokers") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f031", "Leven Coachworks") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f032", "LPB Car Repairs") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f033", "M.a Bodyshop Ltd") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f034", "M8 Recovery") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f035", "Madd Recovery") with { Telephone = "+44 7468040776", LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f014", "Mr Claim") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f036", "Mtcr Logistics") with { Telephone = "+44 7736672811", LinkedPrincipalCodes = ["ALS", "AX", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f037", "Navigate Motors") with { Telephone = "+44 3301222837", LinkedPrincipalCodes = ["TEN"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f015", "O'malley Recovery") with { Telephone = "07734080743", LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f038", "On Track") with { LinkedPrincipalCodes = ["AMS", "GG"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f016", "Premier 1 Accident Repair Centre") with { LinkedPrincipalCodes = ["KERR", "OAK", "QDOS"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f039", "Prestige And Performance") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f03a", "Propaint") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f03b", "R.t.a Recovery And Storage Ltd") with { Telephone = "+44 7724541096", LinkedPrincipalCodes = ["ALS", "AX", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f03c", "Rapid Claims Bureau") with { Telephone = "+44 7583115768", LinkedPrincipalCodes = ["KBS"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f005", "Rapid Rental Solutions") with { LinkedPrincipalCodes = ["BC"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f03d", "Sarah Dean") with { Telephone = "07480 756291", LinkedPrincipalCodes = ["BC", "PRIVATE"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f03e", "Scott Gibson Bodyshop Limited") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f03f", "Scottish Accident") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f002", "SMC") with { Telephone = "07970936929" },
        SeededClaimSource("00000000-0000-4000-8000-00000000f040", "Stirlingshire Recovery") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f00a", "Swinton") with { LinkedPrincipalCodes = ["SS"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f041", "The Claims Team Limited") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f017", "The Coachworks") with { Telephone = "07305676762", LinkedPrincipalCodes = ["AX", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f018", "Thomas Ash & Sons Ltd") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f042", "Touchups") with { LinkedPrincipalCodes = ["OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f019", "Tradeston Performance") with { LinkedPrincipalCodes = ["ALS", "AX", "OAK"] },
        SeededClaimSource("00000000-0000-4000-8000-00000000f043", "Undent It") with { LinkedPrincipalCodes = ["OAK"] },
    ];

    /// <summary>
    /// The repairers the schema seeds, in the store's name order: the Easdons
    /// Bodyshop AX's report sending rule names (migration
    /// SendingRulesReadCaseFacts), the iRevolution Repair Network PCH's names
    /// (migration ContactsFollowQuickReference), the Parkhouse Bodyshop
    /// Parkhouse Assist's letter names, with the address the letter prints
    /// (migration ParkhousePrincipalAndRepairer), and the garages the
    /// attribution audit adds, with the contact details and Principal links it
    /// gives them (migration AttributionAuditDirectory). A seeded contact has
    /// the same shape whatever its type.
    /// </summary>
    private static readonly IReadOnlyList<ContactChoice> Repairers =
    [
        SeededRepairer("00000000-0000-4000-8000-00000000f044", "Atlas Bodyshop") with { Telephone = "+44 7961222620", LinkedPrincipalCodes = ["ALS", "AX", "OAK"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f045", "Auto-Bodz") with { Telephone = "+44 7897041724", LinkedPrincipalCodes = ["ALS", "AX", "OAK"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f046", "Call Accident Repair Centre") with { Telephone = "+44 7873213675", LinkedPrincipalCodes = ["ALS", "AX", "OAK"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f047", "Chanlan") with { Telephone = "+44 7547192270", LinkedPrincipalCodes = ["DFD"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f00c", "Easdons Bodyshop"),
        SeededRepairer("00000000-0000-4000-8000-00000000f048", "EK Accident Repair Garage Ltd") with { Telephone = "07375648880", Address = "Unit 54, 52 Wilson Place, East Kilbride, Glasgow", Postcode = "G74 4QD", LinkedPrincipalCodes = ["OAK"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f049", "Fix It Fast") with { Telephone = "+44 7770522872", LinkedPrincipalCodes = ["ALS", "AX", "OAK"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f04a", "I Mac Body Repair") with { Telephone = "+44 7950174757", LinkedPrincipalCodes = ["AX", "OAK"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f00d", "iRevolution Repair Network") with { Email = "repairs@irevolutionrepairnetwork.co.uk", LinkedPrincipalCodes = ["PCH"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f04b", "Myles Coachworks") with { Telephone = "+44 7855583583", LinkedPrincipalCodes = ["KERR", "QDOS"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f04c", "Paint Tec") with { Telephone = "+44 7848880996", LinkedPrincipalCodes = ["ALS", "AX", "OAK", "QDOS"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f01a", "Parkhouse Bodyshop") with { Address = "Unit 7, Park House Bridge Estate, 7 Langley Rd, Manchester, Pendlebury, Salford", Postcode = "M6 6JQ", LinkedPrincipalCodes = ["PHOUSE", "SBL"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f04d", "Phoenix Bodyshop") with { Telephone = "+44 7811885555", LinkedPrincipalCodes = ["QDOS"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f04e", "Scuff&DingKing") with { Telephone = "+44 7598395652", LinkedPrincipalCodes = ["AX", "OAK"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f04f", "Smart Paint Crash Repair") with { Telephone = "+44 7799146020", LinkedPrincipalCodes = ["QDOS"] },
        SeededRepairer("00000000-0000-4000-8000-00000000f050", "Vale Accident Repair Centre") with { Telephone = "+44 7989055970" },
        SeededRepairer("00000000-0000-4000-8000-00000000f051", "West Malling Coachworks") with { Telephone = "+44 7947768065", LinkedPrincipalCodes = ["QDOS"] },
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

    Task<decimal?> IListAppliedValuations.SuggestedPriorTotalLossAsync(
        Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
        Task.FromResult<decimal?>(null);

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

    private static ContactChoice SeededRepairer(string id, string name) =>
        SeededClaimSource(id, name) with { Role = ContactRole.Repairer };

    private static Task<T> Refused<T>(string port) =>
        Task.FromException<T>(new NotSupportedException(
            $"A database-less test host answers only the Case page's reads of {port}; keep this test on the database."));
}
