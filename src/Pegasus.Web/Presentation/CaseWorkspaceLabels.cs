using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Web.Presentation;

/// <summary>
/// The Case workspace labels Stream B owns outright. The shared
/// <c>OperatorLabels</c> file is Stream C's; every label only the report
/// generation and delivery journey needs lives here so no B change touches
/// C's file.
/// </summary>
public static class CaseWorkspaceLabels
{
    public const string AssignEngineer = "Assign Engineer";

    /// <summary>
    /// The v26 frame's own words: the ribbon controls, the Actions menu, the
    /// section-head Edit and the availability sentences a section states once.
    /// </summary>
    public static class Frame
    {
        public const string EditCase = "Edit Case";
        public const string Edit = "Edit";
        /// <summary>
        /// Save as you go (operator, 29 September 2026): Done ends the session,
        /// Save now is the Case form's default submit, and the status words
        /// say what the last commit did.
        /// </summary>
        public const string Done = "Done";
        public const string SaveNow = "Save now";
        public const string Saving = "Saving…";
        public const string Saved = "Saved";
        public const string Actions = "Actions";
        public const string More = "More";
        public const string CollapseSection = "Collapse section";
        public const string ExpandSection = "Expand section";
        public const string TakeOver = "Take over";
        /// <summary>
        /// Requests to edit: the second editor on a Case a member
        /// of staff holds asks; the holder answers Accept or Deny in a popup; an unanswered
        /// request offers Take over anyway.
        /// </summary>
        public const string AskToEdit = "Ask to edit";
        public const string TakeOverAnyway = "Take over anyway";
        public const string RequestToEdit = "Request to edit";
        public const string Accept = "Accept";
        public const string Deny = "Deny";
        public static string WaitingFor(string name) => $"Waiting for {name} to answer…";
        public static string Declined(string name) => $"{name} declined.";
        /// <summary>The popup's sentence to the holder.</summary>
        public static string AsksToEdit(string name) => $"{name} has asked to edit this Case.";
        /// <summary>The popup's sentence to the holder of a record other than a Case.</summary>
        public static string AsksToEditRecord(string name, string recordName) => $"{name} has asked to edit this {recordName}.";
        /// <summary>The words the hidden tab's title alternates with.</summary>
        public static string TitleFlash(string name) => $"{name} asks to edit";
        public const string Editing = "Editing";
        public const string Archived = "Archived";
        /// <summary>The aside's Views card and its two rows, present once the Case has its Audit (v29 option 4).</summary>
        public const string Views = "Views";
        public const string InspectionView = "Inspection";
        public const string AuditView = "Audit";
        /// <summary>The aside card listing the Triage Cases linked to this Case (operator, 7 October 2026).</summary>
        public const string LinkedCases = "Linked cases";
        /// <summary>The Create audit dialog's facts (v29 P5).</summary>
        public const string AuditDialogCase = "Case";
        public const string AuditReference = "Audit reference";
        public const string Figures = "Figures";
        public const string MatterLine = "Matter line";
        public const string Claim = "Claim";
        public const string OriginalReport = "Original report";
        /// <summary>The nature of the incident the matter line opens with; every Case Pegasus handles is one.</summary>
        public const string NatureOfIncident = "Road Traffic Accident";

        /// <summary>"Repairs 62% of value", the ribbon's repair-cost share (v28 P25).</summary>
        public static string RepairsOfValue(int percent) =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Repairs {percent}% of value");
        public const string NextAction = "Next action";
        public const string RepairCostIncVat = "Repair cost inc VAT";
        public const string EngineersValue = "Engineer's Value";
        public const string RepairCostOfValue = "Repair cost of value";
        public const string PlaceOnHold = "Place on Hold";
        public const string ReleaseHold = "Release Hold";
        public const string ReviewOn = "Review on";
        public const string CorrectPrincipal = "Correct principal";
        public const string CreateAudit = "Create audit";
        public const string MarkReportSent = "Mark report sent";
        public const string ExportCase = "Export case";
        public const string LogQuery = "Log query";
        public const string AnswerQuery = "Answer query";
        public const string OpenQuery = "Open query";
        public const string Channel = "Channel";
        public const string Details = "Details";
        public const string ReturnToReview = "Return to Review";
        public const string ReturnToEngineer = "Return to Engineer";
        // The garage authorisation milestone of a Garage authorisation and
        // invoice Audit: the Next action's
        // one-click button and the Actions menu's item with its reason dialog.
        public const string MarkGarageAuthorised = "Mark done";
        public const string UndoGarageAuthorisation = "Undo garage authorisation";

        /// <summary>
        /// Return to work on a closed Case (v41 K10, signed off 19 October
        /// 2026): the Actions item and its dialog's title.
        /// </summary>
        public const string ReturnToWork = "Return to work";

        /// <summary>
        /// The Return to work dialog's stage field (v41 K10, signed off 19
        /// October 2026): the word W2 gives the Search stage filter.
        /// </summary>
        public const string ReturnToWorkStage = OperatorLabels.Search.CaseStage;

        /// <summary>A Return to work stage option: the stage's own name.</summary>
        public static string ReturnToWorkDestination(CaseReopenDestination destination) =>
            OperatorLabels.CaseStage(destination switch
            {
                CaseReopenDestination.NotReady => CaseLifecycleState.NotReady,
                CaseReopenDestination.Review => CaseLifecycleState.Review,
                CaseReopenDestination.ReportPreparation => CaseLifecycleState.ReportPreparation,
                CaseReopenDestination.ReportSent => CaseLifecycleState.ReportSent,
                _ => throw new ArgumentOutOfRangeException(nameof(destination), destination, null)
            });

        public const string ArchiveCase = "Archive case";
        public const string OriginalCase = "Original case";
        public const string ReplacementCase = "Replacement case";
        public const string OutstandingRequirements = "Outstanding requirements";
        public const string UnlinkReportEvidence = "Unlink report evidence";
        public const string SendChaser = "Send chaser";
        // The AI Proposal by its reserved term (v36 item C, 9 October 2026).
        public const string ReviewEstimate = "Review AI Proposal";
        /// <summary>The Next action row an open Case shows while a linked message is a cancellation.</summary>
        public const string CancellationReceived = "Cancellation received";
        /// <summary>The Damage markers step's control to the Case's images window.</summary>
        public const string ViewImages = "View images";
        public const string Review = "Review";
        public const string CaseType = "Case type";
        public const string ClaimReference = "Claim reference";
        public const string IncidentDate = "Incident date";
        public const string Received = "Received";
        public const string Due = "Due";
        public const string ClaimSource = "Claim source";
        public const string ClaimSourceContactName = "Claim source contact name";
        public const string ClaimSourceContactPhone = "Claim source contact phone";
        public const string ClaimSourceContactEmail = "Claim source contact e-mail";
        public const string Contact = "Contact";
        public const string ContactName = "Contact name";
        public const string ContactEmail = "Contact e-mail";
        public const string ContactPhone = "Contact phone";
        public const string Address = "Address";
        public const string VatStatus = "Claimant VAT status";
        public const string InHire = "In hire";
        public const string InHireYes = "Yes";
        public const string InHireNo = "No";
        public const string InHireNotTold = "Not told";
        public const string ThirdPartyInsurer = "Third party insurer";

        /// <summary>What the In hire fact reads as, and its choice in a sending rule: unset is Not told.</summary>
        public static string InHireValue(string value) => value switch
        {
            Pegasus.Core.Cases.CaseInHire.Yes => InHireYes,
            Pegasus.Core.Cases.CaseInHire.No => InHireNo,
            _ => InHireNotTold
        };
        public const string PrincipalNotes = "Principal notes";
        public const string PrincipalNotesThisCase = "Principal notes · this Case";
        public const string ClaimSourceNotes = "Claim source notes";
        public const string ClaimSourceNotesThisCase = "Claim source notes · this Case";
        public const string AccidentCircumstances = "Accident circumstances";
        public const string NoClaimSource = "None";
        // The heading over the Claim sources not linked to the Case's Principal.
        public const string OtherClaimSources = "Other claim sources";
        public const string ReportSent = "Report sent";
    }

    // The Case editor's assessment-field membership and labels. Types, allowed
    // codes and finding authority remain owned by AssessmentVocabulary and the
    // workspace command. The Automation MCP write reuses this membership,
    // (HasStaffEditor), so adding an editor here widens what
    // automation may write.
    public static class Editors
    {
        public static IReadOnlyDictionary<string, string> Settlement { get; } = new Dictionary<string, string>
        {
            [AssessmentVocabulary.Outcome] = "Outcome",
            [AssessmentVocabulary.SalvageCategory] = "Salvage category",
            [AssessmentVocabulary.SalvageValue] = "Salvage value",
            [AssessmentVocabulary.LegalStatus] = "Roadworthiness",
            [AssessmentVocabulary.UnroadworthyReason] = "Unroadworthy reason",
            [AssessmentVocabulary.SettlementClaimantVatRegistered] = "Claimant VAT registered",
            [AssessmentVocabulary.SettlementContractSum] = "Agreed contract sum",
        };

        /// <summary>
        /// The one value Valuation's editor records: the Engineer's Value,
        /// typed or filled by the calculation. The report's Retail and Trade
        /// are the chosen guide card's (operator, 8 October 2026), so no box
        /// records them.
        /// </summary>
        public static IReadOnlyDictionary<string, string> Valuation { get; } = new Dictionary<string, string>
        {
            [AssessmentVocabulary.ValueEngineer] = CaseWorkspaceLabels.Valuation.EngineersValueHead
        };

        /// <summary>An Audit's original report (v28 P51), Case data beside the claim.</summary>
        public static IReadOnlyDictionary<string, string> OriginalReport { get; } = new Dictionary<string, string>
        {
            [AssessmentVocabulary.OriginalReportAssessor] = "Assessor",
            [AssessmentVocabulary.OriginalReportDate] = "Report date",
            [AssessmentVocabulary.OriginalReportRoadworthiness] = "Roadworthiness",
            [AssessmentVocabulary.OriginalReportOutcome] = "Repairable status"
        };

        public static IReadOnlyDictionary<string, string> Report { get; } = new Dictionary<string, string>
        {
            [AssessmentVocabulary.AgreedFee] = "Agreed fee",
            [AssessmentVocabulary.FeeDescriptionLines] = "Fee description",
            [AssessmentVocabulary.ReportDiscloseGuideSource] = "Disclose guide source",
            [AssessmentVocabulary.ReportValuationCommentary] = "PAV commentary",
            [AssessmentVocabulary.ReportValuationCommentaryText] = "PAV commentary text",
            [AssessmentVocabulary.ReportIncludeUnrelatedDamage] = "Include unrelated damage",
            [AssessmentVocabulary.ReportFaoTheCourt] = "FAO The Court",
            [AssessmentVocabulary.ReportIncludeStatementOfTruth] = "Include statement of truth"
        };

        /// <summary>
        /// The Damage section's fields: the impacts staff enter, posted as one
        /// JSON value by the section's impact rows (v46), Skip impacts (v47)
        /// and the unrelated damage.
        /// </summary>
        public static IReadOnlyDictionary<string, string> Damage { get; } = new Dictionary<string, string>
        {
            [AssessmentVocabulary.Impacts] = "Impact",
            [AssessmentVocabulary.ImpactsSkipped] = CaseWorkspaceLabels.Damage.SkipImpacts,
            [AssessmentVocabulary.DamageUnrelated] = "Unrelated damage",
        };

        /// <summary>
        /// The vehicle facts the Vehicle section edits in place: its identity
        /// beside the registration, and the transmission no approved lookup
        /// returns.
        /// </summary>
        public static IReadOnlyDictionary<string, string> Vehicle { get; } = new Dictionary<string, string>
        {
            [AssessmentVocabulary.VehicleVin] = "VIN",
            [AssessmentVocabulary.VehicleType] = "Vehicle type",
            [AssessmentVocabulary.VehicleBody] = "Body type",
            [AssessmentVocabulary.VehicleTransmission] = "Transmission"
        };

        public static string FormName(string path) => $"assessmentFields[{path}]";

        // Built once from the six dictionaries above, first dictionary wins, so
        // a lookup is one probe instead of a scan that formats every FormName.
        private static readonly Dictionary<string, string> LabelsByFormName = BuildLabelsByFormName();

        private static Dictionary<string, string> BuildLabelsByFormName()
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in Settlement.Concat(Valuation).Concat(OriginalReport).Concat(Report).Concat(Damage).Concat(Vehicle))
            {
                labels.TryAdd(FormName(entry.Key), entry.Value);
            }
            return labels;
        }

        public static string? Label(string field)
        {
            if (field == FormName(AssessmentVocabulary.HistoryCheck)) return "Vehicle history";
            if (field == FormName(AssessmentVocabulary.VehicleCondition)) return "Pre-incident condition";
            if (LabelsByFormName.TryGetValue(field, out var label)) return label;
            return field switch
            {
                "storagePerDay" => "Storage per day",
                "recoveryCharge" => "Recovery charge",
                "signOffEngineerId" => "Sign-off Engineer",
                "reportDate" => "Report date",
                _ => null
            };
        }

        public static bool IsAssessmentField(string path) =>
            Settlement.ContainsKey(path) || Valuation.ContainsKey(path) || OriginalReport.ContainsKey(path)
            || Report.ContainsKey(path) || Damage.ContainsKey(path)
            || Vehicle.ContainsKey(path) || path == AssessmentVocabulary.HistoryCheck
            || path == AssessmentVocabulary.VehicleCondition;

        /// <summary>
        /// Every assessment path a staff member records, and so can change or
        /// clear, through the Case editor: the editor fields above and the
        /// paths a section writes through its own typed member.
        /// pegasus_assessment_update accepts only these.
        /// </summary>
        public static bool HasStaffEditor(string path) =>
            IsAssessmentField(path) || CaseWorkspacePolicy.TypedPaths.Contains(path);

        /// <summary>
        /// The Case section whose controls record <paramref name="field"/> (an
        /// assessment path or a Case data field name), for a readiness
        /// blocker's link; null when no section records it.
        /// </summary>
        public static string? SectionOf(string field)
        {
            // Fields shown outside the section their editor list names: the
            // claimant's VAT answer is on Claim, and the report's Retail and
            // Trade come from Valuation's chosen guide card.
            var shownElsewhere = field switch
            {
                AssessmentVocabulary.SettlementClaimantVatRegistered => "claim",
                AssessmentVocabulary.ValueRetail
                    or AssessmentVocabulary.ValueTrade => "valuation",
                _ => null
            };
            if (shownElsewhere is not null) return shownElsewhere;
            if (Settlement.ContainsKey(field)) return "settlement";
            if (Valuation.ContainsKey(field)) return "valuation";
            if (OriginalReport.ContainsKey(field)) return "original-report";
            if (Report.ContainsKey(field)) return "report";
            if (Damage.ContainsKey(field)) return "damage";
            if (Vehicle.ContainsKey(field)) return "vehicle";
            if (AssessmentVocabulary.LookupDerivedPaths.Contains(field)) return "vehicle";
            return field switch
            {
                AssessmentVocabulary.HistoryCheck or AssessmentVocabulary.VehicleCondition
                    or CaseDataFieldNames.VehicleRegistration
                    or CaseDataFieldNames.VehicleMake or CaseDataFieldNames.VehicleModel
                    or CaseDataFieldNames.VehicleYear or CaseDataFieldNames.VehicleMileage => "vehicle",
                AssessmentVocabulary.DamageMarkers => "damage",
                AssessmentVocabulary.ReportDate => "report",
                // Storage per day and the recovery charge are recorded in Decisions (v36 item G).
                AssessmentVocabulary.SettlementStoragePerDay or AssessmentVocabulary.CostRecoveryCharge => "settlement",
                CaseDataFieldNames.InspectionDate or CaseDataFieldNames.InspectionAddress => "inspection",
                CaseDataFieldNames.ClaimantName => "claim",
                CaseDataFieldNames.ClaimNumber or CaseDataFieldNames.IncidentDate => "overview",
                _ => null
            };
        }
    }

    /// <summary>
    /// The Damage section's own words (v26 Plan clicker): the workbench
    /// captions and the impact rows (v46: "Impact" and "Clear" are the
    /// operator's example, "Location", "Add impact" and "Clear markers" were
    /// approved on 3 November 2026).
    /// </summary>
    public static class Damage
    {
        public const string DiagramLabel = "Vehicle damage diagram, plan view";
        public const string Front = "FRONT";
        public const string Rear = "REAR";
        public const string ClearMarkers = "Clear markers";
        public const string NoDamageRecorded = "No damage recorded.";
        public const string Impact = "Impact";
        public const string Severity = "Severity";
        public const string Location = "Location";
        public const string Note = "Note";
        public const string Clear = "Clear";
        public const string AddImpact = "Add impact";

        /// <summary>The deliberate choice to send the report with no impact (v47, operator, 3 November 2026).</summary>
        public const string SkipImpacts = "Skip impacts";

        /// <summary>A code word as the cell prints it: "not_fitted" reads "Not fitted".</summary>
        public static string CodeWord(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return code;
            }
            var words = code.Replace('_', ' ');
            return char.ToUpperInvariant(words[0]) + words[1..];
        }

        /// <summary>An impact's location as its cell prints it, from Core's names; blank when none is chosen.</summary>
        public static string LocationWord(string code) =>
            AssessmentVocabulary.DamageAreas.TryGetValue(code, out var name) ? name : CodeWord(code);

        /// <summary>An impact's severity as its cell prints it, from Core's names; blank when none is chosen.</summary>
        public static string SeverityWord(string code) =>
            AssessmentVocabulary.DamageSeverities.TryGetValue(code, out var severity) ? severity.Display : CodeWord(code);
    }

    /// <summary>
    /// The Settlement section's own words (v26 § Settlement): the figures
    /// strip and the Decisions strip.
    /// </summary>
    public static class Settlement
    {
        public const string Decisions = "Decisions";
        public const string SetInValuation = "Set in Valuation";
        public const string ValuationLink = "Valuation";
        public const string EngineersValue = "Engineer's Value";
        public const string SalvageValue = "Salvage value";

        /// <summary>The settlement a Total loss report prints under its own heading.</summary>
        public const string RecommendedSettlement = "Settlement";
        public const string Equity = "Equity";
        public const string RepairCostIncVat = "Repair cost inc VAT";
        public const string CashInLieu = "Cash in lieu";
        public const string LabourHours = "Labour hours";
        public const string RepairCostOfValue = "Repair cost of value";
        public const string Salvage = "Salvage";
        public const string NotApplicable = "Not applicable";
        public const string SalvageShare = "Salvage value as a percentage of the Engineer\u2019s Value";
        public const string ReasonBank = "Reason bank";
        public const string SaveWordingToTheBank = "Save this wording to the bank";

        /// <summary>The share a recorded salvage value is of the Engineer's Value.</summary>
        public static string ShareOfValue(decimal percent, string value) =>
            "= " + percent.ToString("0.#", CultureInfo.InvariantCulture) + "% of " + value;
    }

    /// <summary>The Report section's own words (v26 § Report).</summary>
    public static class Report
    {
        public const string More = "More";
        public const string PreviewDraft = "Preview draft";
        public const string NotReady = "Report not ready";

        /// <summary>The preview card's heading for an initial report's generation.</summary>
        public const string InitialReport = "Initial report";
        public const string NoGeneration = "No generation yet.";
        public const string Generated = "Generated";
        public const string DraftSuffix = " (draft).pdf";
        public const string SignOffEngineer = "Sign-off Engineer";
        public const string ReportDate = "Report date";
        public const string ReportTab = "Report";
        public const string FeeTab = "Fee";
        public const string FeeVat = "VAT";
        public const string FeeTotal = "Total";
        public const string DiscloseGuideSource = "Disclose guide source";
        public const string ValuationCommentary = "PAV commentary";
        public const string UnrelatedDamage = "Unrelated damage";

        /// <summary>The two switches that are on until turned off.</summary>
        public const string FaoTheCourt = "FAO The Court";
        public const string IncludeStatementOfTruth = "Include statement of truth";
        public const string ReviewedRecipients = "Reviewed recipients";
        public const string AddTo = "Add To recipient";
        public const string AddCc = "Add Cc recipient";

        /// <summary>
        /// The section that clears a report blocker: the one
        /// recording the fact it names, else the one owning the material it
        /// names; null when none does.
        /// </summary>
        public static string? BlockerSection(AssessmentReadinessItem item) => item switch
        {
            { Field: { } field } => Editors.SectionOf(field),
            // Staff choose the Sign-off Engineer on Case details. Its name and
            // signature are the account's, set in Accounts, so no Case section
            // clears those blockers (operator, 26 September 2026).
            _ when item == CaseReportReadiness.SignOffEngineerNotChosen => "overview",
            {
                Requirement: CaseReportReadiness.CurrentEstimateRequirement
                    or CaseReportReadiness.LabourRateRequirement
                    or CaseReportReadiness.RepairerVatRequirement
            } => "estimate",
            {
                Requirement: CaseReportReadiness.OverviewImageRequirement
                    or CaseReportReadiness.ImageSourceRequirement
                    // The repairer's invoice is filed on Files.
                    or CaseReportReadiness.RepairInvoiceRequirement
            } => "files",
            _ => null
        };

        /// <summary>
        /// The tab inside <see cref="BlockerSection"/> that clears the blocker
        /// (operator, 1 October 2026): Images for an image the report needs,
        /// Fee for the agreed fee and its description lines; null when the
        /// section's first tab does.
        /// </summary>
        public static string? BlockerTab(AssessmentReadinessItem item) => item switch
        {
            { Field: AssessmentVocabulary.AgreedFee or AssessmentVocabulary.FeeDescriptionLines } => "fee",
            {
                Requirement: CaseReportReadiness.OverviewImageRequirement
                    or CaseReportReadiness.ImageSourceRequirement
            } => "images",
            _ => null
        };

        /// <summary>
        /// The field cell inside <see cref="BlockerSection"/> a jump to the
        /// blocker outlines, as its data-field: the field the blocker names,
        /// else the Sign-off Engineer's cell for its blocker; null when the
        /// blocker names no one cell.
        /// </summary>
        public static string? BlockerField(AssessmentReadinessItem item) =>
            item.Field ?? (item == CaseReportReadiness.SignOffEngineerNotChosen ? "signOffEngineerId" : null);

        /// <summary>
        /// The control on the Repair Spec section that clears the repairer VAT
        /// blocker, as a selector: Reset to repairer status for a hand-picked
        /// set of costs. Null for every other blocker (issue 898).
        /// </summary>
        public static string? BlockerFocus(AssessmentReadinessItem item) =>
            item == CaseReportReadiness.RepairerVatHandPicked ? "[data-vat-reset]" : null;

        /// <summary>
        /// The report blockers in the order the Case page shows what clears
        /// them (operator, 2 October 2026), so working down the list moves
        /// down the page: by <see cref="BlockerSection"/> in section order,
        /// then by <see cref="PageFieldOrder"/> within it. A blocker naming no
        /// field follows its section's fields; one no section clears comes
        /// last. Ties keep Core's order.
        /// </summary>
        public static IReadOnlyList<AssessmentReadinessItem> InPageOrder(IReadOnlyList<AssessmentReadinessItem> items) =>
        [
            // A rank is the count of entries before a match, so no match
            // (no section, no field) ranks after every entry.
            .. items
                .OrderBy(item => OperatorLabels.CaseWorkspace.Sections
                    .TakeWhile(section => section.Key != BlockerSection(item)).Count())
                .ThenBy(item => PageFieldOrder.TakeWhile(field => field != item.Field).Count())
        ];

        /// <summary>
        /// Every field a report blocker names, in the order the Case
        /// sections draw the control that records it. Only the order within
        /// one section is read.
        /// </summary>
        internal static readonly IReadOnlyList<string> PageFieldOrder =
        [
            CaseDataFieldNames.ClaimNumber,
            CaseDataFieldNames.IncidentDate,
            CaseDataFieldNames.ClaimantName,
            CaseDataFieldNames.InspectionDate,
            CaseDataFieldNames.InspectionAddress,
            CaseDataFieldNames.VehicleRegistration,
            AssessmentVocabulary.VehicleType,
            AssessmentVocabulary.VehicleCondition,
            AssessmentVocabulary.HistoryCheck,
            AssessmentVocabulary.DamageMarkers,
            AssessmentVocabulary.Impacts,
            AssessmentVocabulary.DamageUnrelated,
            AssessmentVocabulary.ValueRetail,
            AssessmentVocabulary.ValueTrade,
            AssessmentVocabulary.ValueEngineer,
            AssessmentVocabulary.Outcome,
            AssessmentVocabulary.SalvageCategory,
            AssessmentVocabulary.SalvageValue,
            AssessmentVocabulary.LegalStatus,
            AssessmentVocabulary.UnroadworthyReason,
            AssessmentVocabulary.SettlementContractSum,
            AssessmentVocabulary.ReportDate,
            AssessmentVocabulary.ReportValuationCommentaryText,
            AssessmentVocabulary.AgreedFee
        ];
    }

    /// <summary>
    /// The Estimate section's own words (v26 § Estimate): the head controls,
    /// the tab source tags, the grid's source column, the Glass's session
    /// line and the work-lists. "Send to AI" is the one name the AI has here.
    /// </summary>
    public static class Estimate
    {
        public const string SendToAi = "Send to AI";
        public const string Import = "Import";
        public const string Expand = "Expand";
        public const string ExpandEstimate = "Expand estimate";
        public const string CloseFullScreen = "Close full screen";
        public const string Discard = "Discard";
        public const string DiscardEstimate = "Discard repair spec";
        public const string PrintRepairSpec = "Print Repair Spec";
        public const string Undo = "Undo";
        public const string LineRemoved = "Line removed";
        public const string OffPattern = "Off-pattern";
        public const string Suggested = "Suggested";
        public const string LondonAndHomeCounties = "London & Home Counties";
        public const string TargetPercentOfValue = "Target % of value";
        public const string Scaled = "Scaled";
        public const string Apply = "Apply";
        public const string RemoveScaling = "Remove scaling";
        public const string ScalePreview = "Preview";
        public const string Floors = "Floors";
        public const string FloorLabour = "labour \u00a3/h";
        public const string FloorPrices = "prices %";
        public const string ContractRepair = "Contract repair";
        public const string ContractRepairAgreed = "Contract repair agreed";
        public const string AgreedTotalSum = "agreed total sum \u00a3";
        public const string Versions = "Versions";
        public const string VersionsTitle = "Repair Spec versions";
        public const string Version = "Version";
        public const string When = "When";
        public const string HowItCameAbout = "How it came about";
        public const string Lines = "Lines";
        public const string Rate = "Rate";
        public const string TotalIncVat = "Total inc VAT";
        public const string SentOnReport = "Sent on report";
        public const string Working = "Working";
        public const string TheDraftBeingEdited = "The draft being edited";
        public const string Restore = "Restore";
        public const string Now = "now";
        public const string From = "From";
        public const string To = "To";
        public const string Change = "Change";
        public const string Added = "Added";
        public const string Changed = "Changed";
        public const string Removed = "Removed";
        public const string Net = "net";
        public const string Supplementary = "Supplementary";
        public const string ChangesVs = "Changes vs";
        public const string ExplainOnReport = "Explain the change on the report";
        public const string SupplementaryDamage = "Supplementary damage";
        public const string Choose = "Choose\u2026";
        // v38 (the reference's words, operator, 12 October 2026).
        public const string CompareWithCurrent = "Compare with current";
        public const string PrintComparisonSheet = "Print comparison sheet";
        public const string FullComparison = "full comparison";
        public const string Dismiss = "Dismiss";
        public const string LineValue = "Line \u00a3";
        public const string Custom = "Custom";
        public const string Typed = "typed";
        public const string Manual = "Manual";
        public const string RegionalUpliftTick = "+ 15 % regional uplift";
        public const string AsEstimated = "as estimated";
        public const string ScaledFromEstimate = "scaled from estimate";
        public const string Rescale = "rescale";
        public const string PerHour = "/h";

        /// <summary>The Supplementary panel's head: the version the spec changes against (v38 P3).</summary>
        public static string ChangesVsVersion(int number) => $"{ChangesVs.ToLowerInvariant()} v{number}";

        /// <summary>A Compare side's name: the spec's working draft, or one of its frozen versions.</summary>
        public static string VersionWord(int number) => $"v{number}";

        public static string VersionsCount(int count) => $"{Versions} ({count})";
        public static string SpecAboveAgreed(string gross) => $"Spec {gross} above agreed";
        public static string SpecBelowAgreed(string gross) => $"Spec {gross} below agreed";
        public static string LinesCount(int count) => count == 1 ? "1 line" : $"{count} lines";

        public static string LinesRemoved(int count) => count == 1 ? LineRemoved : $"{count} lines removed";

        /// <summary>The import a line came in on, as its Source chip reads it (v28 P18).</summary>
        public static string ImportedFrom(RepairSpecificationSourceRoute route) => route switch
        {
            // "Auda", not "AX": AX is a Principal's code.
            RepairSpecificationSourceRoute.AudatexPdf => SourceImported + " \u00b7 Auda",
            RepairSpecificationSourceRoute.Glasses => SourceImported + " \u00b7 GL",
            RepairSpecificationSourceRoute.Json => SourceImported + " \u00b7 JSON",
            RepairSpecificationSourceRoute.AiDraft => SourceImported + " \u00b7 AI",
            RepairSpecificationSourceRoute.Manual => SourceImported,
            _ => throw new ArgumentOutOfRangeException(nameof(route), route, null)
        };

        /// <summary>The short route tag a version row and the Compare table show.</summary>
        public static string RouteTag(RepairSpecificationSourceRoute route) => route switch
        {
            RepairSpecificationSourceRoute.Manual => RouteManual,
            RepairSpecificationSourceRoute.Glasses => RouteGlasses,
            RepairSpecificationSourceRoute.AudatexPdf => RouteAudatex,
            RepairSpecificationSourceRoute.Json => RouteJson,
            RepairSpecificationSourceRoute.AiDraft => RouteAi,
            _ => throw new ArgumentOutOfRangeException(nameof(route), route, null)
        };
        public const string Blend = "Blend";
        public const string LabourRateCard = "Labour-rate card";
        public const string PartNumberShort = "Part no.";
        public const string UnitPounds = "Unit (£)";
        public const string Hours = "Hours";
        public const string DiscountsPercent = "Discounts %";
        public const string Overall = "Overall";
        public const string Overridden = "Overridden";
        public const string ResetToRepairerStatus = "Reset to repairer status";
        public const string Repairer = "Repairer";
        public const string MainNewParts = "Main new parts required";
        public const string RepairsRequired = "Repairs required";
        public const string AdditionalOperations = "Additional operations";
        public const string None = "none";
        public const string On = "on";
        public const string RepairCostIncVat = "Repair cost inc VAT";
        public const string DraftSuffix = "draft";
        public const string SourceImported = "imported";
        public const string SourceAmended = "amended";
        public const string SourceManual = "manual";
        public const string RouteManual = "Manual";
        public const string RouteGlasses = "Glass's";
        public const string RouteAudatex = "Audatex PDF";
        public const string RouteJson = "JSON";
        public const string RouteAi = "AI";
        public const string HeldFromAnotherCase = "Your account is held from another Case";
        public const string Started = "started";
        public const string AvailableWhileEditing = "Available while editing";
        public const string AddALine = "Add a line";
        public const string RemoveThisLine = "Remove this line";

        public static string DiscardPrompt(string name) =>
            $"Discard {name} and its lines from this case?";
    }

    public static class EstimateImport
    {
        public const string FileLabel = "Estimate file";
        public const string DropEstimate = "Drop estimate to import";
        public const string DropHint = "One PDF, XML or JSON file, up to 32 MiB.";
        public const string Importing = "Importing estimate…";
        public const string ExactlyOneFile = "Choose exactly one estimate file.";
        public const string NonEmptyFile = "Choose a non-empty estimate file.";
        public const string FileTooLarge = "Choose an estimate file of 32 MiB or less.";
        public const string UnsupportedFile = "Choose a PDF, XML or JSON estimate file.";
        public const string ActionInProgress = "Wait for the current Case action to finish before importing an estimate.";
        public const string StorageFailed = "The estimate source could not be retained.";
        public const string Imported = "Estimate imported. It is the repair spec in use.";
        public const string NotAnEstimateFile = "That file cannot be imported as a repair spec.";

        /// <summary>
        /// A file already imported replays the spec it made and leaves the
        /// spec in use as it was; Use repair spec switches to it.
        /// </summary>
        public const string AlreadyImported = "This file was already imported. Its repair spec is shown; the repair spec in use is unchanged.";
    }

    /// <summary>
    /// The Vehicle section's own surface. These live here, not in the shared
    /// OperatorLabels, because they are Case-only: the shared file is Stream
    /// C's and B never edits it.
    /// </summary>
    public static class Vehicle
    {
        public const string LookupDvlaMot = "Look up DVLA & MOT";
        public const string Registration = "Registration";
        public const string Make = "Make";
        public const string Model = "Model";
        public const string Year = "Year";
        public const string Vin = "VIN";
        public const string VehicleType = "Vehicle type";
        public const string BodyType = "Body type";
        public const string EngineCc = "Engine";
        public const string Fuel = "Fuel";
        public const string Colour = "Colour";
        public const string Transmission = "Transmission";
        public const string Body = "Body";
        public const string TaxExpiry = "Tax expiry";
        public const string MotExpiry = "MOT expiry";
        public const string MileageAndCondition = "Mileage & condition";
        public const string Mileage = "Mileage";
        /// <summary>9 October 2026: the mileage box when the lookup found no MOT test to read a mileage from.</summary>
        public const string NoMotHistory = "No MOT history";
        /// <summary>4 December 2026: the mileage box when the last MOT reading is too old to estimate from.</summary>
        public static string LastMotReading(DateOnly readOn) =>
            "Last MOT reading " + readOn.ToString("MMM yyyy", CultureInfo.InvariantCulture);
        /// <summary>4 December 2026: the mileage box's hover title, the last MOT reading and the day of its test.</summary>
        public static string LastMotTitle(long miles, DateOnly testedOn) =>
            "Last MOT: " + miles.ToString("N0", CultureInfo.InvariantCulture) + " mi on "
            + testedOn.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        public const string MileageSourceLabel = "Mileage source";
        /// <summary>12 October 2026: the source of a mileage staff typed; nothing is picked.</summary>
        public const string MileageSourceCustom = "Custom";
        /// <summary>16 October 2026: the source of a mileage the lookup estimated from the MOT history.</summary>
        public const string MileageSourceEstimated = "Estimated";
        public const string PreIncidentCondition = "Pre-incident condition";
        public const string OdometerUnit = "Odometer unit";
        public const string Miles = "Miles";
        public const string Kilometres = "Kilometres";
        public const string History = "Vehicle history";

        /// <summary>The Experian seam's control, in the design README's own words.</summary>
        public const string RunExperianCheck = "Run Experian check";

        /// <summary>Run Experian check when Experian could not answer.</summary>
        public const string ExperianCheckUnavailable =
            "The Experian check is unavailable. Contact an administrator or report a problem.";

        /// <summary>
        /// Run Experian check when Experian holds no vehicle for the registration,
        /// shown as information: the Vehicle
        /// history text is unchanged.
        /// </summary>
        public const string ExperianNoVehicleData =
            "Experian cannot check this vehicle: it holds no data for its registration.";

        /// <summary>13 September (Work Centre D1): a blocking external failure reads in operator words at the point of use.</summary>
        public const string LookupFailedPrefix = "Lookup failed · ";

        /// <summary>
        /// The head's one lookup line: the shared outcome wording, with a
        /// failure read as "Lookup failed · {reason} (at)" rather than "Failed:".
        /// </summary>
        public static string LookupLine(Pegasus.Core.Vehicle.VehicleLookupObservation? observation)
        {
            var line = OperatorLabels.VehicleLookup.Outcome(observation);
            return line.StartsWith("Failed: ", StringComparison.Ordinal)
                ? LookupFailedPrefix + line["Failed: ".Length..]
                : line;
        }

        /// <summary>The pre-incident condition code as the operator reads it.</summary>
        public static string ConditionLabel(string code) => code switch
        {
            "poor" => "Poor",
            "below_average" => "Below average",
            "average" => "Average",
            "good" => "Good",
            "excellent" => "Excellent",
            _ => OperatorLabels.Humanise(code)
        };

        /// <summary>
        /// A Vehicle-section assessment value as a read value: a date in the
        /// office's short form, an enumerated code as words, everything else
        /// as recorded.
        /// </summary>
        public static string AssessmentValue(string path, string value)
        {
            var definition = AssessmentVocabulary.Definitions[path];
            if (definition.Type == AssessmentFieldType.Date
                && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
            }
            if (definition.Type == AssessmentFieldType.Enumerated)
            {
                return AssessmentReportPresentation.AssessmentCode(value);
            }
            return path == AssessmentVocabulary.VehicleEngineCc ? value + " cc" : value;
        }
    }

    /// <summary>
    /// The Inspection details section's own words (v26), same ownership rule
    /// as Vehicle; the shared Inspect-at, Repairer and Storage location labels
    /// stay in OperatorLabels.CaseWorkspace.
    /// </summary>
    public static class Inspection
    {
        public const string SectionTitle = "Inspection details";
        public const string InspectionType = "Inspection type";
        public const string InspectionDate = "Inspection date";
        public const string Address = "Address";
        public const string Storage = "Storage";
        public const string StoragePerDay = "Storage per day";
    }

    /// <summary>
    /// The Valuation section's source-card surface, same ownership rule as
    /// Vehicle.
    /// </summary>
    public static class Valuation
    {
        public const string SectionTitle = "Valuation";

        /// <summary>
        /// Get valuation on a source with no working provider (operator-approved
        /// wording, 23 September 2026): "{Source} valuation is unavailable.
        /// Contact an administrator or report a problem." In the card the last
        /// words are the Report a problem button, so the sentence is held in
        /// its two parts.
        /// </summary>
        public static string UnavailableLead(ValuationSource source) =>
            SourceLabel(source) + " valuation is unavailable. Contact an administrator or ";
        public const string ReportAProblem = "report a problem";
        public static string Unavailable(ValuationSource source) => UnavailableLead(source) + ReportAProblem + ".";

        /// <summary>
        /// Get valuation when Glass's answers that it does not value a vehicle
        /// of this age (operator-approved wording, 2 October 2026), shown as
        /// information with no Report a problem: nothing is broken.
        /// </summary>
        public const string VehicleAgeNotValued =
            "Glass's cannot value this vehicle because of its age: Glass's values cars and motorcycles up to 20 years old and light commercial vehicles up to 15.";

        /// <summary>
        /// Get valuation when the source answers that it holds no data for the
        /// registration (operator-approved wording: Cazana 9 October 2026,
        /// Glass's 10 October 2026), shown as information like
        /// <see cref="VehicleAgeNotValued"/>.
        /// </summary>
        public static string NoVehicleDataNotValued(ValuationSource source) =>
            SourceLabel(source) + " cannot value this vehicle: it holds no data for its registration.";

        /// <summary>
        /// Get valuation when the source answers that the vehicle's mileage is
        /// too high to value, CAP's message 108 (operator-approved wording, 24
        /// November 2026). It names no mileage: the limit differs between
        /// vehicles.
        /// </summary>
        public static string MileageTooHighNotValued(ValuationSource source) =>
            SourceLabel(source) + " cannot value this vehicle because its mileage is too high.";

        /// <summary>
        /// Get valuation when the source answers that the vehicle's mileage is
        /// too low to value, CAP's message 109 (operator-approved wording, 24
        /// November 2026).
        /// </summary>
        public static string MileageTooLowNotValued(ValuationSource source) =>
            SourceLabel(source) + " cannot value this vehicle because its mileage is too low.";

        /// <summary>
        /// Get valuation when the source answers without a valuation and
        /// without a more specific reason, CAP's message 107 among them.
        /// (operator-approved wording).
        /// </summary>
        public static string DeclinedNotValued(ValuationSource source) =>
            SourceLabel(source) + " cannot value this vehicle.";

        /// <summary>The card's information sentence for a provider that cannot value the vehicle.</summary>
        public static string NotValued(ValuationSource source, GuideValuationNotValuedReason reason) => reason switch
        {
            GuideValuationNotValuedReason.VehicleAge => VehicleAgeNotValued,
            GuideValuationNotValuedReason.NoVehicleData => NoVehicleDataNotValued(source),
            GuideValuationNotValuedReason.MileageTooHigh => MileageTooHighNotValued(source),
            GuideValuationNotValuedReason.MileageTooLow => MileageTooLowNotValued(source),
            GuideValuationNotValuedReason.Declined => DeclinedNotValued(source),
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason is not recognised."),
        };

        /// <summary>
        /// A Get valuation refused because the source has already answered for
        /// this Case, month, registration and mileage.
        /// </summary>
        public static string AlreadyFetched(ValuationSource source) =>
            SourceLabel(source) + " has already been asked for this Case.";

        /// <summary>
        /// The tooltip on the greyed guide month of a source valued only as
        /// it stands today: "CAP can only
        /// do valuations for the current day."
        /// </summary>
        public static string TodayOnlyMonth(ValuationSource source) =>
            SourceLabel(source) + " can only do valuations for the current day.";
        public const string AbsentGuideMonth = "Not recorded";

        // v26: the calculator (v25 decision 8) and the per-source Get valuation row.
        public const string EngineersValueHead = "Engineer's Value";
        public const string ValuationMonth = "Valuation month";
        public const string GetValuation = "Get valuation";
        public const string Basis = "Basis";
        public const string Retail = "Retail";
        public const string Trade = "Trade";
        public const string Calculation = "Calculation";
        public const string FromRetail = "from {0} retail";
        public const string Researching = "Researching";
        public const string PreviousTotalLoss = "Previous total loss";
        public const string ConditionDeduction = "Condition deduction";
        public const string CommercialVat = "Commercial VAT";
        public const string AddVat = "Add 20 % VAT";
        public const string ClaimantVatRegistered = "Claimant is VAT registered";
        public const string ValueIncreases = "Value increases";
        public const string OtherAddition = "Other…";

        /// <summary>
        /// What an Other row's three controls are called aloud: the row shows
        /// only its "Other…" placeholder, so each is named by the row's number.
        /// </summary>
        public static string OtherIncrease(int number) =>
            "Other increase " + number.ToString(CultureInfo.InvariantCulture);

        public static string OtherIncreaseName(int number) => OtherIncrease(number) + " name";

        public static string OtherIncreaseAmount(int number) => OtherIncrease(number) + " amount";
        public const string NoneYet = "None yet";
        public const string Applied = "Applied";
        public const string GuideMonth = "Guide month";

        /// <summary>
        /// What an adjustment comes to, shown in its own cell's label line
        /// (operator, 6 October 2026): the commercial VAT added and the
        /// previous total loss taken off, each empty where it does not apply.
        /// </summary>
        public static string VatAmount(ValuationCalculation calculation) =>
            calculation.CommercialVatApplied
                ? "+ " + ValuationCalculationPolicy.FormatMoney(calculation.CommercialVatAmount)
                : string.Empty;

        public static string PriorTotalLossAmount(ValuationCalculation calculation) =>
            calculation.PriorTotalLossPercentage is null
                ? string.Empty
                : "− " + ValuationCalculationPolicy.FormatMoney(calculation.PriorTotalLossAmount);

        // A click on a guide card is the decision to use its figure (operator,
        // 8 October 2026); the chosen card says so in one word, and a card with
        // no retail answers the click with the sentence below.
        public const string Selected = "Selected";
        public const string UseNeedsRetail = "Enter the retail value on this card to use it.";

        // The calculation says why it cannot be worked out, never "None yet".
        public const string PreviewFailed = "The calculation could not be updated. Change a figure to try again.";
        public const string PresetChanged = "A value increase changed since the page opened. Refresh the page.";
        public const string BasisGone = "The chosen card is no longer on the Case. Refresh the page.";
        public const string CannotCalculate = "The calculation could not be worked out. Check the figures.";

        // Research is filed without ending the edit.
        public const string ResearchFiledNote = "The result is filed here without ending your edit. Save or refresh to see it.";

        // The market research space under the calculation (issue 2166). Its
        // words are the operator's: each is already
        // on the Case page or in the Advert Evidence Pack. A submission says
        // who submitted it and when, and nothing of acceptance or review.
        public const string MarketResearch = "Market research";

        /// <summary>One submission's line: "Submitted by {name}, {date}", the date in the office's zone.</summary>
        public static string SubmittedBy(string name, DateTimeOffset submittedAtUtc) =>
            "Submitted by " + name + ", " + OperatorLabels.OfficeDate(submittedAtUtc);

        public const string ProposedValue = "Proposed value";
        public const string AdvertNumber = "No.";
        public const string AdvertSite = "Site";
        public const string AdvertVehicle = "Vehicle";
        public const string AdvertYear = "Year";
        public const string AdvertMileage = "Mileage";
        public const string AdvertPrice = "Price";
        public const string AdvertSeller = "Seller";
        public const string AdvertComment = "Comment";
        public const string MarketValuationEvidence = "Market Valuation Evidence";
        public const string AdvertEvidencePack = "Advert Evidence Pack";
        public const string Screenshot = "Screenshot";

        public static string SourceLabel(ValuationSource source) => ValuationPolicy.SourceName(source);

        /// <summary>The hook slug for a source, one list beside its label.</summary>
        public static string SourceSlug(ValuationSource source) => source switch
        {
            ValuationSource.Glasses => "glasses",
            ValuationSource.Cazana => "cazana",
            ValuationSource.EngineersValue => "engineers-value",
            ValuationSource.AiMarketResearch => "ai-market-research",
            ValuationSource.Brego => "brego",
            ValuationSource.Cap => "cap",
            ValuationSource.SuperCap => "super-cap",
            _ => source.ToString().ToLowerInvariant(),
        };
    }

    /// <summary>
    /// The Notes section's two tabs (v53):
    /// what was written about the Case, and everything else that happened to
    /// it. Each shows <see cref="Pegasus.Core.Cases.CaseTimelinePage.Size"/>
    /// entries at a time.
    /// </summary>
    public static class Notes
    {
        public const string NotesKey = "notes";
        public const string HistoryKey = "history";
        /// <summary>The tab panels' id prefix, which the address's # part names a tab by.</summary>
        public const string HashPrefix = "case-notes-";
        public const string NotesTab = "Notes";
        public const string HistoryTab = "History";
        public const string NoNotes = "No notes";
        public const string NoHistory = "No history";
        public const string Newer = "Newer";
        public const string Older = "Older";

        public static string Pages(string tab) => tab + " pages";

        /// <summary>Which entries of a tab the page shows: "51 to 100 of 120".</summary>
        public static string Range(Pegasus.Core.Cases.CaseTimelinePage page)
        {
            var first = ((page.Page - 1) * Pegasus.Core.Cases.CaseTimelinePage.Size) + 1;
            return string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{first} to {first + page.Items.Count - 1} of {page.Total}");
        }

        /// <summary>
        /// An entry's words after its actor: its label, then its reason unless
        /// the reason only repeats the label.
        /// </summary>
        public static string Words(string label, string? reason) =>
            string.IsNullOrWhiteSpace(reason)
            || string.Equals(reason.Trim(), label, StringComparison.OrdinalIgnoreCase)
                ? label
                : label + " — " + reason;
    }

    /// <summary>
    /// The Notes section's manual-chase form (PR 670 port): a chase names
    /// who was chased and what was said; the time is the server's.
    /// </summary>
    public static class Chase
    {
        /// <summary>The Notes section tab a recorded chase is read back on.</summary>
        public const string ReadBackFragment = Notes.HashPrefix + Notes.HistoryKey;

        public const string Recipient = "Recipient";
        public const string Content = "Content";
        public const string RecordChase = "Record chase";
    }

    /// <summary>Case alerts: the pop-up, the Actions menu's Case alerts dialog and their notices.</summary>
    public static class Alerts
    {
        public const string PopupTitle = "Case alert";
        public const string Title = "Case alerts";
        public const string New = "New Case alert";
        public const string Raise = "Raise alert";
        public const string Acknowledge = "Acknowledge";
        public const string Cancel = "Cancel alert";
        public const string Acknowledged = "Acknowledged";
        public const string Past = "Past alerts";
        public const string NoneActive = "No active Case alerts.";
        public const string RaisedNotice = "Case alert raised.";
        public const string AcknowledgedNotice = "Case alert acknowledged.";
        public const string CancelledNotice = "Case alert cancelled for all staff.";

        // v61 (operator, 4 December 2026): the check before Generate report and
        // Send report, whose go-on button reads as the pressed button does.
        public const string CheckTitle = "Check the Case alerts";
        public const string GoBack = "Go back";

        public static string MenuItem(int active) =>
            active > 0 ? string.Create(CultureInfo.InvariantCulture, $"{Title} ({active})") : Title;

        public static string RaisedBy(string name, string date) => $"Raised by {name} · {date}";

        public static string FirstOf(int unacknowledged) =>
            string.Create(CultureInfo.InvariantCulture, $"1 of {unacknowledged} unacknowledged alerts");

        public static string AcknowledgedCount(int acknowledged, int staff) =>
            string.Create(CultureInfo.InvariantCulture, $"{acknowledged} of {staff} staff");
    }

    /// <summary>Case notes pinned to the top of the aside.</summary>
    public static class PinnedNotes
    {
        public const string Title = "Pinned notes";
        public const string PinToSidebar = "Pin to sidebar";
        public const string Pin = "Pin";
        public const string Unpin = "Unpin";
        public const string Pinned = "Pinned";
        /// <summary>The control under a pinned note the card cuts short (v60 E).</summary>
        public const string ShowMore = "Show more";
        public const string ShowLess = "Show less";
        public const string PinnedNotice = "Note pinned to sidebar.";
        public const string UnpinnedNotice = "Note unpinned.";
        public const string AddedNotice = "Case note added.";
        public const string AddedAndPinnedNotice = "Case note added and pinned.";
    }

    /// <summary>
    /// The Tasks section: what is still to do on the Case. Complete, Cancel,
    /// Assign and Add task are edit-session actions with one fixed recorded reason each, so the
    /// section carries no reason box.
    /// </summary>
    public static class Tasks
    {
        public const string Title = "Tasks";
        public const string Description = "Task";
        public const string Assignee = "Assignee";
        public const string State = "State";
        public const string Actions = "Actions";
        public const string Unassigned = "Unassigned";
        public const string None = "No tasks";
        public const string Open = "Open";
        public const string Completed = "Completed";
        public const string Cancelled = "Cancelled";
        public const string Scheduled = "Scheduled";
        public const string Complete = "Complete";
        public const string Cancel = "Cancel task";
        public const string Assign = "Assign";
        public const string NewTask = "New task";
        public const string AddTask = "Add task";
        public const string CompletedNotice = "The task was completed.";
        public const string CancelledNotice = "The task was cancelled.";
        public const string AssignedNotice = "The task was assigned.";
        public const string AddedNotice = "The task was added.";
        public const string ScheduledNotice = "Task scheduled.";
        public const string CompleteReason = "Completed from the Tasks section";
        public const string CancelReason = "Cancelled from the Tasks section";
        public const string AssignReason = "Assigned from the Tasks section";
        public const string AddReason = "Added from the Tasks section";

        /// <summary>The New task dialog's When choice and the words of its three kinds of task.</summary>
        public const string When = "When";
        public const string OrdinaryTask = "Ordinary task";
        public const string CurrentStageTakesOver = "Current stage (takes over Next action)";
        public const string TakeOverNextAction = "Take over Next action when stage is reached";

        public static string WhenStageReached(string stage) => $"When {stage} is reached";

        /// <summary>A Scheduled row's line: what it waits for.</summary>
        public static string ScheduledTask(string when) => $"Scheduled task · {when}";

        public static string StateText(Pegasus.Core.Tasks.CaseTaskState state) => state switch
        {
            Pegasus.Core.Tasks.CaseTaskState.Open => Open,
            Pegasus.Core.Tasks.CaseTaskState.Scheduled => Scheduled,
            Pegasus.Core.Tasks.CaseTaskState.Completed => Completed,
            _ => Cancelled
        };

        public static string StateTone(Pegasus.Core.Tasks.CaseTaskState state) => state switch
        {
            Pegasus.Core.Tasks.CaseTaskState.Open => "status--amber",
            Pegasus.Core.Tasks.CaseTaskState.Scheduled => "status--navy",
            Pegasus.Core.Tasks.CaseTaskState.Completed => "status--green",
            _ => "status--neutral"
        };
    }

    /// <summary>
    /// The estimate totals block's row labels (B04). The five printed
    /// components, the net and the gross are what the canonical breakdown
    /// carries, so the block names them rather than the flat pre-B04 rows;
    /// Parts and VAT keep the shared labels they already have.
    /// </summary>
    public static class EstimateTotals
    {
        public const string PanelLabour = "Panel labour";
        public const string PaintLabour = "Paint labour";
        public const string Materials = "Materials";
        public const string Specialist = "Specialist";
        public const string Net = "Net";
        public const string Gross = "Gross";
        public const string OffPatternItems = "Off-pattern items (treated as specialist)";
    }

    /// <summary>
    /// The estimate header's VAT surface (B08): the repairer's status, the
    /// categories the estimate's percentage is charged on. The category
    /// names are the totals block's own, so the screen never labels the same
    /// money two ways.
    /// </summary>
    public static class EstimateVat
    {
        public const string RepairerStatus = "Repairer VAT status";
        public const string ChargedOn = "VAT charged on";
        public const string NoCategories = "Nothing";

        /// <summary>
        /// The four categories of <see cref="EstimateVatCategories.All"/>, in
        /// the order the screen states them. A fifth category added to Core
        /// must be added here to appear at all.
        /// </summary>
        public static IReadOnlyList<EstimateVatCategories> Categories { get; } =
        [
            EstimateVatCategories.Labour,
            EstimateVatCategories.Parts,
            EstimateVatCategories.Materials,
            EstimateVatCategories.Specialist,
        ];

        public static string StatusLabel(RepairerVatStatus status) => status switch
        {
            RepairerVatStatus.Registered => "Registered",
            RepairerVatStatus.NotRegistered => "Not registered",
            _ => status.ToString(),
        };

        public static string CategoryLabel(EstimateVatCategories category) => category switch
        {
            EstimateVatCategories.Labour => "Labour",
            EstimateVatCategories.Parts => OperatorLabels.CaseWorkspace.EngineerSections.Parts,
            EstimateVatCategories.Materials => EstimateTotals.Materials,
            EstimateVatCategories.Specialist => EstimateTotals.Specialist,
            _ => category.ToString(),
        };
    }

    /// <summary>
    /// The estimate header's four discounts (B08). Core holds them as
    /// fractions; the screen states and reads them as percentages, so the
    /// one conversion lives beside the one set of names.
    /// </summary>
    public static class EstimateDiscount
    {
        public const string Parts = "Parts discount";
        public const string Materials = "Materials discount";
        public const string Specialist = "Specialist discount";
        public const string Overall = "Overall discount";

        /// <summary>
        /// The one conversion between Core's fraction and the percentage the
        /// screen states, so the editor's box and the read-only value can
        /// never disagree about the same discount.
        /// </summary>
        public static string PercentValue(decimal fraction) =>
            (fraction * 100m).ToString("0.##", CultureInfo.InvariantCulture);

        /// <summary>The read-only value: the percentage with its unit.</summary>
        public static string Value(decimal fraction) => PercentValue(fraction) + "%";
    }

    /// <summary>
    /// The report-image preparation surface (B06): where each image sits in
    /// the generated report. Named "Report position" rather than "Report
    /// images" because an image's own classification is now its tags; this
    /// vocabulary is composition — one Overview, one Close-up, ordered
    /// Supporting.
    /// </summary>
    /// <summary>
    /// The Report wording panel's words (v28 P30): the blocks the report
    /// prints, in print order, each tracking its fields until the Engineer
    /// writes their own.
    /// </summary>
    public static class ReportWording
    {
        public const string PanelTitle = "Report wording";
        public const string InPrintOrder = "in print order";
        public const string Heading = "Heading";
        public const string Wording = "Wording";
        public const string OnReport = "On report";
        public const string TracksFields = "tracks fields";
        public const string Edited = "edited";
        public const string ManualBlock = "manual";
        public const string FromEstimate = "from Estimate";
        public const string PassThrough = "pass-through";
        public const string Recompose = "Recompose from fields";
        public const string MoveUp = "Move up";
        public const string MoveDown = "Move down";
        public const string NewParagraph = "New paragraph";
    }

    public static class ReportImages
    {
        public const string FullPage = "Full page";
        public const string PrintOnItsOwnPage = "Print on its own page";
        public const string Rotate = "Rotate";
        public const string DragToReorder = "Drag to reorder";
        public const string InReport = "In report";
        public const string NotInReport = "Not in report";
        public const string PutInReport = "The image is in the report.";
        public const string TakenOutOfReport = "The image is out of the report.";

        /// <summary>The count line under the image grid: how many of the Case's images the report uses.</summary>
        public static string InReportCount(int included, int total) => $"{included} of {total} in report";

        public const string Order = "Order";
        public const string Rotation = "Rotation";
        public const string Crop = "Crop";
        public const string Reset = "Reset";
        public const string RotateLeft = "Rotate left";
        public const string RotateRight = "Rotate right";
        public const string FullFrame = "Full frame";
    }

    /// <summary>
    /// The Report section's generation and delivery surface. Labels only —
    /// values come from the persisted generation and preparation records,
    /// and a Sent claim never appears here because transport observation is
    /// Stream A's.
    /// </summary>
    public static class ReportDelivery
    {
        public const string GenerateReport = "Generate report";

        /// <summary>
        /// Generate report and Send report on a Garage authorisation and
        /// invoice Audit while the report is its initial report.
        /// </summary>
        public const string GenerateInitialReport = "Generate initial report";
        public const string SendInitialReport = "Send initial report";

        /// <summary>Generate report's words for the report the Case would generate next.</summary>
        public static string Generate(bool initial) => initial ? GenerateInitialReport : GenerateReport;

        /// <summary>Send report's words for the report it sends.</summary>
        public static string Send(bool initial) => initial ? SendInitialReport : SendReport;
        public const string ReportGenerated = "The report was generated.";
        public const string ReportNotGenerated = "The report could not be generated.";
        public const string FeeNoteNotGenerated = "The fee note could not be generated.";
        public const string PrincipalInvoiceNotGenerated = "The ULA Invoice could not be generated.";
        public const string GenerationPending =
            "The report is still being filed to Box.";
        public const string GenerationNotReady = "Report not ready";
        public const string OpenReport = "Open report";
        public const string OpenFeeNote = "Open fee note";
        public const string DownloadFeeNote = "Fee note";
        public const string GenerationStaleNotice =
            "A newer fact changed after this generation. Generate again before delivery.";

        /// <summary>
        /// Where a generated document's file stands, in the words Files uses
        /// for a file's storage, so the two sections cannot name one state two
        /// ways.
        /// </summary>
        public static string Filing(CaseReportArtifactFiling filing) => filing switch
        {
            CaseReportArtifactFiling.Stored => OperatorLabels.CustodyState(DocumentCustodyStatus.Confirmed),
            CaseReportArtifactFiling.BeingStored => OperatorLabels.CustodyState(DocumentCustodyStatus.Pending),
            CaseReportArtifactFiling.StorageFailed => OperatorLabels.CustodyState(DocumentCustodyStatus.Failed),
            CaseReportArtifactFiling.Unconfirmed => "Not confirmed",
            _ => "Not generated",
        };

        /// <summary>The Next action while the report's file is on its way to Box.</summary>
        public const string WaitingForStorage = "Waiting for the report to be stored";

        /// <summary>The generation ran out of time.</summary>
        public static string TookTooLong(CaseReportArtifactKind kind) =>
            $"{Document(kind)} took too long to generate.";

        /// <summary>The document was not stored because Box could not be reached or written to.</summary>
        public static string NotStoredInBox(CaseReportArtifactKind kind) =>
            $"{Document(kind)} could not be stored in Box just now.";

        /// <summary>The document a generation makes, as a sentence about it begins.</summary>
        private static string Document(CaseReportArtifactKind kind) => kind switch
        {
            CaseReportArtifactKind.AssessmentReport => "The report",
            CaseReportArtifactKind.FeeNote => "The fee note",
            CaseReportArtifactKind.RepairSpecification => "The Repair Spec",
            CaseReportArtifactKind.PrincipalInvoice => "The ULA Invoice",
            _ => "The images",
        };

        public static string MessageRefused =>
            $"Enter the message, at most {Pegasus.Core.Operations.EmailTemplates.MaximumBodyLength} characters.";

        // The Principal's report sending rules, as the delivery form reads
        // them (docs/product/reports-and-sending.md).
        public static string AlreadySent(string when, string recipients) =>
            string.IsNullOrWhiteSpace(recipients)
                ? $"Already sent on {when}."
                : $"Already sent on {when} to {recipients}.";

        public const string From = "From";
        public const string Stopped = "Stopped";
        public const string OverrideReason = "Override reason";
        public const string RequiredForPrincipal = "(required for this Principal)";
        public const string FiledEstimate = "Filed estimate";
        public const string HoldDone = "Done";

        public static string CcHint(IEnumerable<string> setBy, IEnumerable<string> removed)
        {
            var parts = new List<string>();
            var by = setBy.Distinct(StringComparer.Ordinal).ToArray();
            if (by.Length > 0)
            {
                parts.Add("Cc set by: " + string.Join("; ", by));
            }
            var gone = removed.ToArray();
            if (gone.Length > 0)
            {
                parts.Add("removed: " + string.Join("; ", gone));
            }
            return string.Join("; ", parts);
        }

        public static string Removal(string address, string reason) =>
            $"{address} ({reason})";

        public static string MissingCompanion(string document) =>
            $"The {document} this Principal requires has not been generated. Generate it, then send the report.";

        public const string SendReport = "Send report";
        public const string SendObservedSent = "The report send was observed as sent.";
        public const string SendAccepted = "The report send was accepted.";
        public const string SendInProgress = "The report send is in progress.";
        public const string SendCancelled = "The send was cancelled.";
        /// <summary>
        /// One consequence sentence, no retry advice: an Unknown outcome must
        /// never be blindly repeated, so the copy cannot invite a
        /// retry.
        /// </summary>
        public const string SendUnknown = "The send result is not yet known.";
        public const string SendFailed = "The report send failed.";

        // v28 P22, P23 and P42: the companion documents a delivery attaches,
        // the naming it carries and the previews that show them.
        public const string GenerateRepairSpec = "Generate Repair Spec";
        public const string GenerateImages = "Generate images";
        public const string RepairSpecGenerated = "The Repair Spec was generated.";
        public const string ImagesGenerated = "The images were generated.";
        public const string RepairSpecNotGenerated = "The Repair Spec could not be generated.";
        public const string ImagesNotGenerated = "The images could not be generated.";
        public const string PreviewRepairSpec = "Preview Repair Spec";
        public const string PreviewImages = "Preview images";
        public const string Attach = "Attach";
        public const string AttachReport = "Report";
        public const string AttachFeeNote = "Fee note";
        public const string AttachPrincipalInvoice = "ULA Invoice";
        public const string AttachRepairSpec = "Repair Spec";
        public const string AttachImages = "Images";
        public const string FileName = "File name";
        public const string Message = "Message";

        // v48 (operator, 4 November 2026): the Send report composer dialog.
        public const string Subject = "Subject";
        public const string Files = "Files";
        public const string Rename = "Rename";
        public const string Reset = "Reset";
        public const string Cancel = "Cancel";
        public const string RemoveRecipient = "Remove recipient";
        public const string To = "To";
        public const string Cc = "Cc";
        public const string CloseDialog = "Close dialog";

        /// <summary>The dialog's eyebrow: the report's reference.</summary>
        public static string Eyebrow(string reference) => $"Report · {reference}";

        /// <summary>A Files row's kind and size: "Report · 1.2 MB".</summary>
        public static string KindAndSize(string kind, long? bytes) =>
            bytes is { } length ? $"{kind} · {OperatorLabels.FileSize(length)}" : kind;

        /// <summary>The other work's document kind: "Inspection · Report".</summary>
        public static string OtherWorkKind(string work, string kind) => $"{work} · {kind}";
    }

    /// <summary>
    /// The Estimate section's Glass's surface: the control that opens the
    /// provider's estimator, the staff member's own session for this Case, and the
    /// outcomes the provider's return can land on. The state words are the one
    /// operator-facing vocabulary for
    /// <see cref="GlassRepairEstimateSessionState"/>, so the Case section and
    /// the return page cannot name the same session two ways.
    /// </summary>
    public static class GlassSession
    {
        public const string Launch = "Glass's";
        public const string Close = "Close session";
        public const string CloseReason = "Reason";
        public const string CloseTitle = "Close Glass's session";

        /// <summary>
        /// The Close dialog's one prompt:
        /// it states the condition, and pressing Close session confirms it.
        /// </summary>
        public const string ClosePrompt = "Only close this once Glass's is closed and no estimate is open. The Glass's account is then free for another estimate.";
        public const string Closed = "The Glass's session was closed.";
        public const string CloseRefused = "The Glass's session was not closed.";
        public const string CloseWhileWorking = "The Glass's session was not closed. Glass's is still being prepared or brought back; close it when that has finished.";
        public const string CloseChanged = "The Glass's session changed. Its controls have been refreshed. Confirm external closure again before closing it.";
        public const string State = "State";
        public const string OpenOn = "Open on";

        /// <summary>
        /// A session a connector runs, as staff see it: on its Case the line reads "Glass's session ·
        /// Open · alex (connector), started 10:42"; its Close dialog's one
        /// sentence; and, on every other Case for the person it acts as,
        /// the line naming the Case it is open on.
        /// </summary>
        public static string ConnectorStarted(string userName) => $"{userName} (connector), started";

        public const string ConnectorClosePrompt = "The connector is building this Glass's estimate. Closing ends its session without saving, and the Glass's account is free again.";

        public const string HeldByConnector = "The Glass's account is in use by your connector session";

        /// <summary>
        /// The outcomes a launch, a return or a resume reports. A recorded
        /// estimate is named as recorded, not as the spec in use: the outcome
        /// stays on the section for as long as the session is the newest one,
        /// and a same-file replay or a later Use repair spec may leave another
        /// spec in use.
        /// </summary>
        public const string Imported = "The Glass's estimate was recorded as a repair spec.";

        public const string AwaitingImport = "The Glass's estimate is held. Not yet recorded.";

        public const string NotImported = "The Glass's estimate was not recorded.";

        /// <summary>
        /// An uncertain provider outcome states what is known and invites no
        /// retry, the same rule the report send follows.
        /// </summary>
        public const string OutcomeUnknown = "The Glass's session result is not yet known.";

        public const string LaunchRefused =
            "The Glass's estimate was not started. Retry the operation.";

        public const string ResumeRefused =
            "The Glass's session was not resumed. Retry the operation.";

        /// <summary>
        /// This Pegasus does not reach Glass's: a command that still arrives is
        /// refused with this, and the Estimate section offers no control.
        /// </summary>
        public const string Unavailable = "Glass's is not available.";

        /// <summary>
        /// A launch or a resume found the Case changed since the page
        /// rendered, or its edit lease ended.
        /// </summary>
        public const string CaseChanged =
            "The Case changed. Reload it and retry.";

        /// <summary>
        /// The Glass's slot's action for a session that failed because the
        /// export could not be read: it fetches the same estimate again.
        /// </summary>
        public const string FetchAgain = "Fetch again";

        /// <summary>
        /// What the Case page says of the estimator window once Glass's has it
        /// (operator, 10 October 2026): closed without a return,
        /// or an estimator whose frames never loaded after the page's one
        /// automatic second press.
        /// </summary>
        public const string ClosedWithoutReturn =
            "Glass's was closed without Save & Exit. Press Glass's to continue this session.";

        public const string EditorDidNotOpen =
            "The Glass's estimator did not open. Press Glass's again; it continues this session.";

        /// <summary>The Glass's window while its provider work runs in the background.</summary>
        public const string Preparing = "Preparing Glass's…";

        public const string BringingBack = "Bringing the estimate back…";

        /// <summary>The Glass's window as it hands its outcome to the Case and closes (v52 H).</summary>
        public const string Returning = "Returning to the Case…";

        /// <summary>The one line under the window's status (v52 C).</summary>
        public const string KeepOpen = "Keep this window open.";

        /// <summary>
        /// The Case a Glass's window belongs to, as the ribbon names it: its
        /// reference, then its registration when it has one (v52 F).
        /// </summary>
        public static string CaseLine(string reference, string? registration) =>
            string.IsNullOrWhiteSpace(registration) ? reference : $"{reference} · {registration}";

        /// <summary>
        /// The question Glass's asks on a repair spec made outside Pegasus,
        /// and the window while the build runs, in the operator's words.
        /// </summary>
        public const string BuildTitle = "Import into Glass's?";

        public const string BuildPrompt =
            "This estimate was made outside Pegasus. Import it into Glass's and open it there?";

        public const string BuildImport = "Import and open";

        public const string BuildEmpty = "Open an empty estimate";

        public const string Building = "Building the estimate in Glass's…";

        /// <summary>How many of the build's acts are done, of how many: "12 of 34".</summary>
        public static string BuildProgress(int done, int total) =>
            string.Create(CultureInfo.InvariantCulture, $"{done} of {total}");

        /// <summary>
        /// The session line of the member of staff who ran a build that saved
        /// nothing, because Glass's editor could not be opened or nothing
        /// could be placed, while the empty estimate they were given instead
        /// is the session the page shows them.
        /// </summary>
        public const string BuildOpenedEmpty = "The estimate could not be imported into Glass's, so an empty estimate was opened.";

        /// <summary>
        /// The built-or-not list on the rebuilt repair spec, for the member of
        /// staff who ran the build: one row per line of the outside
        /// estimate, what was sent or why not, and Glass's figures where they
        /// differ from the outside estimate's.
        /// </summary>
        public const string BuildList = "Built in Glass's";

        public const string BuildLine = "Outside estimate line";

        public const string BuildResult = "In Glass's";

        public const string BuildPrice = "Glass's price";

        public const string BuildHours = "Glass's hours";

        /// <summary>What became of one line, with the reason it was left off.</summary>
        public static string BuildOutcome(GlassEstimateBuildAct act)
        {
            ArgumentNullException.ThrowIfNull(act);
            return act.Outcome switch
            {
                GlassEstimateBuildOutcome.Added => "Added",
                GlassEstimateBuildOutcome.NotConfirmed => "Sent, not confirmed",
                GlassEstimateBuildOutcome.AddedByGlass => "Not sent: Glass's adds it itself",
                // A build that landed tried every act; one never tried is not on the estimate.
                _ => act.ReasonCode is { } reason ? "Left off: " + BuildReason(reason) : "Left off",
            };
        }

        /// <summary>
        /// Why a line was left off. A code with no sentence of its own, such
        /// as a request Glass's did not answer, is shown as the code, as the
        /// session line shows a failure.
        /// </summary>
        public static string BuildReason(string code) => code switch
        {
            GlassEstimateBuildPolicy.NotBuiltCode => "not built in this version",
            GlassEstimateBuildPolicy.NoRowCode => "Glass's has no row for it",
            GlassEstimateBuildPolicy.AmbiguousRowCode => "Glass's has more than one row for it",
            GlassEstimateBuildPolicy.EquipmentCode => "it waits on an equipment answer",
            GlassEstimateBuildPolicy.NoKeyCode => "it has no Glass's part code or part number",
            GlassEstimateBuildPolicy.StoppedCode => "not sent after a line that was not confirmed",
            "glass.editor.dialog" => "Glass's dialog could not be read",
            "glass.editor.refused" => "Glass's dialog did not match the line",
            _ => code,
        };

        /// <summary>
        /// What a settled session reports, wherever it settled: the Estimate
        /// section's own commands and the provider's return read the same one
        /// sentence per outcome.
        /// </summary>
        public static string OutcomeMessage(GlassRepairEstimateSessionState state) => state switch
        {
            GlassRepairEstimateSessionState.Completed => Imported,
            GlassRepairEstimateSessionState.AwaitingImport => AwaitingImport,
            GlassRepairEstimateSessionState.Unknown => OutcomeUnknown,
            _ => NotImported,
        };

        public static string StateLabel(GlassRepairEstimateSessionState state) => state switch
        {
            GlassRepairEstimateSessionState.Prepared => "Prepared",
            GlassRepairEstimateSessionState.Launching => "Starting",
            GlassRepairEstimateSessionState.Active => "Open",
            GlassRepairEstimateSessionState.Importing => "Recording",
            GlassRepairEstimateSessionState.AwaitingImport => "Waiting",
            GlassRepairEstimateSessionState.Completed => "Recorded",
            GlassRepairEstimateSessionState.Failed => "Failed",
            GlassRepairEstimateSessionState.Unknown => "Unknown",
            GlassRepairEstimateSessionState.Expired => "Expired",
            GlassRepairEstimateSessionState.Cancelled => "Cancelled",
            _ => state.ToString(),
        };
    }

    /// <summary>
    /// The Files section (v26 § Files): the tabs, the row actions and the
    /// empty states. Values only; the custody words are the shared labels'.
    /// </summary>
    public static class Files
    {
        public const string CorrespondenceTab = "Correspondence";
        public const string BoxConfirmed = "Box · confirmed";
        public const string BoxAuditConfirmed = "Box audit · confirmed";
        public const string OpenInBox = "Open in Box";
        public const string PopOut = "Pop out";
        public const string View = "View";
        public const string ImportEstimate = "Import as repair spec";
        public const string Remove = "Remove";
        public const string RemoveFile = "Remove file";
        // Change type on a Documents row (operator, 21 and 30 October 2026):
        // the button, its dialog's title, the type field and the landed notice.
        public const string ChangeType = "Change type";
        public const string ChangeTypeTitle = "Change document type";
        public const string Type = "Type";
        public const string TypeWasChanged = "The document type was changed.";
        public const string StorageNotReady = "Storage not ready";
        public const string NoDocuments = "No documents on this Case.";
        public const string NoImages = "No images on this Case.";
        public const string NoCorrespondence = "No retained correspondence is associated with this Case.";
        public const string VehicleImages = "Vehicle images";
        public const string Photographs = "photographs";
    }

    /// <summary>
    /// The Queries section (operator, 11 October 2026): its one empty
    /// sentence, as the operator gave it, and its column words.
    /// </summary>
    public static class Queries
    {
        public const string Empty = "No active queries on this case";
        public const string State = "State";
        public const string Raised = "Raised";
        public const string RaisedBy = "Raised by";
        public const string Done = "Done";
        public const string AssignedTo = "Assigned to";
        public const string Unassigned = "Unassigned";
        public const string Take = "Take";
        public const string Assign = "Assign";
        public const string AssignQuery = "Assign query";
        public const string MarkDone = "Mark done";
        public const string Reopen = "Reopen";
        public const string Open = "Query";
        public const string Message = "Message";
        public const string Opened = "The query was opened.";
        public const string Logged = "The query was logged.";
        public const string MarkedDone = "The query was marked done.";
        public const string Reopened = "The query was reopened.";
        public const string Assigned = "The query was assigned.";
        public const string AssigneeRequired = "Choose who the query is assigned to.";

        public static string Channel(CaseQueryChannel channel) => channel switch
        {
            CaseQueryChannel.Email => "E-mail",
            CaseQueryChannel.Phone => "Phone",
            CaseQueryChannel.WhatsApp => "WhatsApp",
            CaseQueryChannel.Other => "Other",
            _ => channel.ToString()
        };
    }

    /// <summary>
    /// The Case record's full-screen viewer (v26 § Image viewer): its
    /// controls and the crop editor on its stage.
    /// </summary>
    public static class Viewer
    {
        public const string Title = "Image viewer";
        public const string Rotate = "Rotate";
        public const string Zoom = "Zoom";
        public const string Download = "Download";
        public const string InReport = "In report";
        public const string PopOut = "Pop out";
        public const string Close = "Close";
        public const string Previous = "Previous";
        public const string Next = "Next";
        public const string Aspect = "Aspect";
        public const string AspectFree = "Free";
        public const string AspectSquare = "Square";
        public const string SaveCrop = "Save crop";
        public const string Cancel = "Cancel";
        public const string TakeSnapshot = "Take snapshot";
        public const string SnapshotAdded = "Snapshot added to Images.";
        public const string SnapshotFailed = "The video snapshot could not be saved.";
    }

    /// <summary>
    /// Image tags: the shared vocabulary an operator puts on a Case image, in
    /// the Files section's Images tab. Names and button text only.
    /// </summary>
    public static class ImageTags
    {
        public const string DocumentsTab = "Documents";
        public const string ImagesTab = "Images";
        public const string Tag = "Tag";
        public const string NewTag = "New tag";
        public const string Name = "Name";
        public const string Colour = "Colour";
        public const string Create = "Create";
        public const string Crop = "Crop";
        public const string WasApplied = "The tag was applied.";
        public const string WasRemoved = "The tag was removed.";
        public const string WasCreated = "The tag was created.";
        public const string NameRequired = "Enter a tag name.";
        public const string NameInUse = "That tag name is already in use.";
        public const string NotCreated = "The tag was not created.";

        /// <summary>How many chips a tile draws before it counts the rest.</summary>
        public const int VisibleChips = 3;

        /// <summary>The count of tags a tile has beyond the ones it drew.</summary>
        public static string MoreChips(int count) =>
            "+" + count.ToString(CultureInfo.InvariantCulture);

        /// <summary>The palette entry as the picker names it.</summary>
        public static string ColourLabel(ImageTagColour colour) => colour switch
        {
            ImageTagColour.Blue => "Blue",
            ImageTagColour.Green => "Green",
            ImageTagColour.Amber => "Amber",
            ImageTagColour.Navy => "Navy",
            ImageTagColour.Red => "Red",
            ImageTagColour.Grey => "Grey",
            _ => throw new ArgumentOutOfRangeException(nameof(colour))
        };

        /// <summary>The CSS token the chip and swatch are painted with.</summary>
        public static string ColourToken(ImageTagColour colour) =>
            colour.ToString().ToLowerInvariant();
    }

    /// <summary>
    /// The per-Engineer Glass repair-estimate credential page's words, same
    /// ownership rule as the sections above: Case- and Glass-only labels live
    /// here so no Stream B change touches the shared OperatorLabels file.
    /// Nothing here names, echoes or describes a secret.
    /// </summary>
    public static class GlassCredential
    {
        public const string Title = "Glass's repair estimate credential";
        public const string Account = "Account";
        public const string Username = "Username";
        public const string Password = "Password";
        public const string Updated = "Updated";
        public const string Save = "Save credential";
        public const string Clear = "Clear credential";
        public const string Enabled = "Enabled";
        public const string DisabledState = "Disabled";
        public const string NotSet = "Not set";
        public const string Saved = "The credential was saved.";
        public const string Cleared = "The credential was cleared.";
        public const string UsernameRequired = "Enter a username.";
        public const string PasswordRequired = "Enter a password.";
        public const string NotAccepted = "The change was not accepted.";
    }
}
