using System.Reflection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Web.Mcp;
using Pegasus.Web.Presentation;

namespace Pegasus.ArchitectureTests;

/// <summary>
/// Issue #834: readiness required facts nothing could write. Every fact the
/// report needs has exactly one writer staff can reach, and every blocker
/// links to the Case section that clears it.
/// </summary>
public sealed class ReportRequirementOwnershipTests
{
    private static readonly DateTimeOffset RecordedAtUtc = new(2026, 9, 3, 9, 0, 0, TimeSpan.Zero);

    private static readonly AssessmentCaseOwnedData CompleteCaseOwned = new(
        Registration: "AB12CDE",
        Make: "Ford",
        Model: "Focus",
        Year: "2012",
        Mileage: 80_000,
        MileageUnit: "miles",
        MileageSource: "owner",
        IncidentDate: new DateOnly(2026, 8, 1),
        ReceivedDate: new DateOnly(2026, 8, 2),
        InspectionAddress: "Image Based Assessment",
        InspectionDate: new DateOnly(2026, 8, 3),
        ClaimantName: "Alex Example",
        ClaimNumber: "P-100");

    // Only what every Case has: its received date, and a mileage source that
    // reads tbc until a mileage is recorded.
    private static readonly AssessmentCaseOwnedData NothingRecordedCaseOwned = new(
        Registration: null,
        Make: null,
        Model: null,
        Year: null,
        Mileage: null,
        MileageUnit: null,
        MileageSource: "tbc",
        IncidentDate: null,
        ReceivedDate: new DateOnly(2026, 8, 2),
        InspectionAddress: null,
        InspectionDate: null,
        ClaimantName: null,
        ClaimNumber: null);

    [Fact]
    public void EveryUnconditionalReportRequirementHasExactlyOneWriter()
    {
        var complete = Complete();
        Assert.Empty(AssessmentPolicy.EvaluatePostReviewReadiness(complete));

        var failures = new List<string>();
        var named = new List<AssessmentReadinessItem>();
        foreach (var path in AssessmentVocabulary.Definitions.Keys)
        {
            // Nothing named means the report does not require the path.
            var items = AssessmentPolicy.EvaluatePostReviewReadiness(With(complete, (path, null)));
            if (items.Count == 0)
            {
                continue;
            }

            // One missing fact, one blocker.
            var item = Assert.Single(items);
            var writers = new List<string>();
            if (CaseWorkspaceLabels.Editors.HasStaffEditor(path))
            {
                writers.Add("its Case section");
            }
            // The DVLA/DVSA lookup records these.
            if (AssessmentVocabulary.LookupDerivedPaths.Contains(path))
            {
                writers.Add("the vehicle lookup");
            }
            // The Case save writes these from the chosen guide card
            // (operator, 8 October 2026).
            if (AssessmentVocabulary.GuideCardDerivedPaths.Contains(path))
            {
                writers.Add("the chosen guide card");
            }
            // None is the #834 defect; two means a derived or lookup path
            // leaked into an editor.
            if (writers.Count != 1)
            {
                failures.Add($"{path} ('{item.Requirement}'): writers [{string.Join(", ", writers)}]");
            }
            named.Add(item);
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Assert.All(named, AssertLinks);
    }

    [Fact]
    public void EveryCaseFactTheReportPrintsIsANamedBlocker()
    {
        var complete = Complete();
        var constructor = Assert.Single(typeof(AssessmentCaseOwnedData).GetConstructors());
        var parameters = constructor.GetParameters();
        var recorded = parameters
            .Select(parameter =>
                typeof(AssessmentCaseOwnedData).GetProperty(parameter.Name!)!.GetValue(complete.CaseOwned))
            .ToArray();
        // Read from the record's own nullability, so a Case fact added to it
        // is covered without editing this test. The received date every Case
        // has is never absent.
        var nullability = new NullabilityInfoContext();
        var absentable = parameters
            .Where(parameter => nullability.Create(parameter).WriteState == NullabilityState.Nullable)
            .ToArray();
        Assert.Contains(absentable, parameter => parameter.Name == nameof(AssessmentCaseOwnedData.InspectionDate));
        Assert.DoesNotContain(absentable, parameter => parameter.Name == nameof(AssessmentCaseOwnedData.ReceivedDate));

        foreach (var parameter in absentable)
        {
            object?[] arguments = [.. recorded];
            arguments[parameter.Position] = null;
            var assessment = complete with { CaseOwned = (AssessmentCaseOwnedData)constructor.Invoke(arguments) };
            // The whole rail, so the make, model and year Review entry names
            // are held to the same rule as the report's own Case facts.
            Assert.All(AssessmentPolicy.EvaluateReadiness(assessment), item =>
            {
                Assert.Equal("Case record", item.Source);
                AssertLinks(item);
            });
        }
    }

    /// <summary>
    /// Every report blocker links the Case section that clears it. The
    /// Sign-off Engineer has two homes (operator, 26 September 2026): staff
    /// choose one on Case details, and its name and signature are the
    /// account's, which an Administrator sets in Accounts, so that blocker
    /// names Accounts and links no Case section. An Unassigned Case is cleared
    /// by Assign Engineer, an action rather than a section (operator, 15
    /// October 2026, #1213 ruling 3), so its blocker links none either.
    /// </summary>
    [Fact]
    public void EveryReportBlockerLinksASectionTheCaseRecordHas()
    {
        var reasons = ReportBlockerTriggers()
            .SelectMany(input => CaseReportReadiness.Evaluate(input).Reasons)
            .ToArray();
        // The repairer VAT blocker is among them: a hand-picked set of costs
        // the template has no words for.
        Assert.Equal(
            CaseReportReadiness.RepairerVatHandPicked,
            Assert.Single(reasons
                .Where(item => item.Requirement == CaseReportReadiness.RepairerVatRequirement)
                .Distinct()));
        Assert.All(
            reasons.Where(item => item.Requirement is not (CaseReportReadiness.SignatoryRequirement
                or CaseReportReadiness.EngineerRequirement)),
            AssertLinks);
        var engineer = Assert.Single(
            reasons.Where(item => item.Requirement == CaseReportReadiness.EngineerRequirement).Distinct());
        Assert.Equal(CaseReportReadiness.AssignedEngineerMissing, engineer);
        Assert.Null(CaseWorkspaceLabels.Report.BlockerSection(engineer));
        // Its words are the ones staff already read: the ribbon's Engineer and
        // the action that clears it.
        Assert.Equal(OperatorLabels.CaseWorkspace.RibbonEngineer, engineer.Requirement);
        Assert.Equal(CaseWorkspaceLabels.AssignEngineer, engineer.HowToResolve);
        var signOff = reasons.Where(item => item.Requirement == CaseReportReadiness.SignatoryRequirement).ToArray();
        Assert.Contains(CaseReportReadiness.SignOffEngineerNotChosen, signOff);
        Assert.All(
            signOff,
            item =>
            {
                if (item == CaseReportReadiness.SignOffEngineerNotChosen)
                {
                    Assert.Equal("overview", CaseWorkspaceLabels.Report.BlockerSection(item));
                    Assert.Equal("Choose the Sign-off Engineer on Case details.", item.HowToResolve);
                    Assert.Equal(
                        "Case details",
                        OperatorLabels.CaseWorkspace.Sections.Single(section => section.Key == "overview").Label);
                    return;
                }

                Assert.Null(CaseWorkspaceLabels.Report.BlockerSection(item));
                Assert.Contains("in Accounts", item.HowToResolve, StringComparison.Ordinal);
            });
    }

    [Fact]
    public void TheAutomationWriteSurfaceIsTheStaffEditorSurface()
    {
        var failures = new List<string>();
        foreach (var path in AssessmentVocabulary.Definitions.Keys)
        {
            if (AssessmentVocabulary.LookupDerivedPaths.Contains(path))
            {
                continue;
            }

            var automationWrites = AutomationRefusal(path) is null;
            var staffEdits = CaseWorkspaceLabels.Editors.HasStaffEditor(path);
            if (automationWrites != staffEdits)
            {
                failures.Add(automationWrites
                    ? $"{path}: automation writes it and staff cannot change or clear it on the Case"
                    : $"{path}: staff record it on the Case and automation cannot write it");
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        Assert.Contains(
            "no staff editor", McpRefusal(AssessmentVocabulary.RateCard)!.Message, StringComparison.Ordinal);
        Assert.Null(AutomationRefusal(AssessmentVocabulary.CostRecoveryCharge));
        Assert.Null(AutomationRefusal(AssessmentVocabulary.Outcome));
        Assert.Null(AutomationRefusal(AssessmentVocabulary.ValueEngineer));
    }

    [Theory]
    [InlineData(AssessmentVocabulary.ValueRetail, null, "valuation")]
    [InlineData(AssessmentVocabulary.ValueTrade, null, "valuation")]
    [InlineData(AssessmentVocabulary.ValueEngineer, null, "valuation")]
    [InlineData(AssessmentVocabulary.Outcome, null, "settlement")]
    [InlineData(AssessmentVocabulary.LegalStatus, null, "settlement")]
    [InlineData(AssessmentVocabulary.SalvageCategory, null, "settlement")]
    [InlineData(AssessmentVocabulary.SettlementContractSum, null, "settlement")]
    [InlineData(AssessmentVocabulary.SettlementClaimantVatRegistered, null, "claim")]
    [InlineData(AssessmentVocabulary.ReportDiscloseGuideSource, null, "report")]
    [InlineData(AssessmentVocabulary.VehicleType, null, "vehicle")]
    [InlineData(AssessmentVocabulary.VehicleCondition, null, "vehicle")]
    [InlineData(AssessmentVocabulary.HistoryCheck, null, "vehicle")]
    [InlineData(AssessmentVocabulary.DamageUnrelated, null, "damage")]
    [InlineData(AssessmentVocabulary.AgreedFee, null, "report")]
    [InlineData(AssessmentVocabulary.ReportDate, null, "report")]
    [InlineData(AssessmentVocabulary.ReportValuationCommentaryText, null, "report")]
    [InlineData(CaseDataFieldNames.InspectionDate, null, "inspection")]
    [InlineData(CaseDataFieldNames.InspectionAddress, null, "inspection")]
    [InlineData(CaseDataFieldNames.ClaimantName, null, "claim")]
    [InlineData(CaseDataFieldNames.ClaimNumber, null, "overview")]
    [InlineData(CaseDataFieldNames.IncidentDate, null, "overview")]
    [InlineData(AssessmentVocabulary.VehicleFuel, null, "vehicle")]
    [InlineData(AssessmentVocabulary.VehicleTransmission, null, "vehicle")]
    [InlineData(null, CaseReportReadiness.SignatoryRequirement, null)]
    [InlineData(null, CaseReportReadiness.CurrentEstimateRequirement, "estimate")]
    [InlineData(null, CaseReportReadiness.LabourRateRequirement, "estimate")]
    [InlineData(null, CaseReportReadiness.RepairerVatRequirement, "estimate")]
    [InlineData(null, CaseReportReadiness.OverviewImageRequirement, "files")]
    [InlineData(null, CaseReportReadiness.ImageSourceRequirement, "files")]
    public void BlockerSectionMapsEachBlockerToTheSectionThatClearsIt(
        string? field, string? requirement, string? section)
    {
        var item = new AssessmentReadinessItem(
            requirement ?? "Requirement", "Source", "Why outstanding", "How to resolve", field);

        Assert.Equal(section, CaseWorkspaceLabels.Report.BlockerSection(item));
    }

    [Fact]
    public void BlockerFieldNamesTheCellAJumpOutlines()
    {
        var history = new AssessmentReadinessItem(
            "Requirement", "Source", "Why outstanding", "How to resolve", AssessmentVocabulary.HistoryCheck);
        var image = new AssessmentReadinessItem(
            CaseReportReadiness.OverviewImageRequirement, "Source", "Why outstanding", "How to resolve");

        Assert.Equal(AssessmentVocabulary.HistoryCheck, CaseWorkspaceLabels.Report.BlockerField(history));
        Assert.Equal("signOffEngineerId", CaseWorkspaceLabels.Report.BlockerField(CaseReportReadiness.SignOffEngineerNotChosen));
        Assert.Null(CaseWorkspaceLabels.Report.BlockerField(image));
    }

    /// <summary>
    /// The aside lists the blockers in the order the Case page shows what
    /// clears them (operator, 2 October 2026): section by section down the
    /// page, those no section clears last, and every field a blocker names
    /// has its place within its section.
    /// </summary>
    [Fact]
    public void ReportBlockersReadDownThePage()
    {
        var sectionKeys = OperatorLabels.CaseWorkspace.Sections.Select(section => section.Key).ToList();
        foreach (var input in ReportBlockerTriggers())
        {
            var ranks = CaseWorkspaceLabels.Report.InPageOrder(CaseReportReadiness.Evaluate(input).Reasons)
                .Select(item => CaseWorkspaceLabels.Report.BlockerSection(item) is { } key
                    ? sectionKeys.IndexOf(key)
                    : int.MaxValue)
                .ToArray();
            Assert.Equal(ranks.Order().ToArray(), ranks);
        }

        var fields = ReportBlockerTriggers()
            .SelectMany(input => CaseReportReadiness.Evaluate(input).Reasons)
            .Select(item => item.Field)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal);
        Assert.All(fields, field => Assert.Contains(field, CaseWorkspaceLabels.Report.PageFieldOrder));
    }

    [Fact]
    public void ReportBlockersWithinASectionFollowItsFields()
    {
        static AssessmentReadinessItem Named(string field) =>
            new("Requirement " + field, "Source", "Why outstanding", "How to resolve", field);

        // Each list is in Core's order; the page draws them otherwise.
        AssertPageOrder(
            [Named(AssessmentVocabulary.AgreedFee), Named(AssessmentVocabulary.ReportDate), Named(AssessmentVocabulary.ReportValuationCommentaryText)],
            [Named(AssessmentVocabulary.ReportDate), Named(AssessmentVocabulary.ReportValuationCommentaryText), Named(AssessmentVocabulary.AgreedFee)]);
        AssertPageOrder(
            [Named(AssessmentVocabulary.Outcome), Named(AssessmentVocabulary.LegalStatus), Named(AssessmentVocabulary.UnroadworthyReason), Named(AssessmentVocabulary.SalvageCategory)],
            [Named(AssessmentVocabulary.Outcome), Named(AssessmentVocabulary.SalvageCategory), Named(AssessmentVocabulary.LegalStatus), Named(AssessmentVocabulary.UnroadworthyReason)]);
        AssertPageOrder(
            [Named(CaseDataFieldNames.InspectionAddress), Named(CaseDataFieldNames.InspectionDate)],
            [Named(CaseDataFieldNames.InspectionDate), Named(CaseDataFieldNames.InspectionAddress)]);
        // Sign-off Engineer names no field and sits below them on Case details.
        AssertPageOrder(
            [CaseReportReadiness.SignOffEngineerNotChosen, Named(CaseDataFieldNames.ClaimNumber), Named(CaseDataFieldNames.IncidentDate)],
            [Named(CaseDataFieldNames.ClaimNumber), Named(CaseDataFieldNames.IncidentDate), CaseReportReadiness.SignOffEngineerNotChosen]);

        static void AssertPageOrder(AssessmentReadinessItem[] given, AssessmentReadinessItem[] expected) =>
            Assert.Equal(expected, CaseWorkspaceLabels.Report.InPageOrder(given));
    }

    /// <summary>
    /// Engine capacity, fuel, colour, tax expiry and MOT expiry are the
    /// DVLA/DVSA lookup's alone (operator, 24 September 2026): no Case editor,
    /// automation write or field save records one, each answer sets all of
    /// them, and a blocker naming one links the Vehicle section that shows it.
    /// </summary>
    [Fact]
    public void TheVehicleLookupIsTheOnlyWriterOfTheFactsItDerives()
    {
        var notFound = new VehicleLookupResult(
            "AB12CDE", VehicleLookupOutcome.NotFound, "dvla-ves+dvsa-mot-history", "ves-1.2+mot-history-v1",
            "response", RecordedAtUtc, null, null, null, [], null);
        var writes = VehicleLookupFillPolicy.DerivedAssessmentWrites(notFound);

        Assert.Equal(
            AssessmentVocabulary.LookupDerivedPaths.Order(StringComparer.Ordinal).ToArray(),
            writes.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.All(writes.Values, value => Assert.Null(value));

        Assert.All(AssessmentVocabulary.LookupDerivedPaths, path =>
        {
            Assert.Contains(path, AssessmentVocabulary.Definitions);
            Assert.DoesNotContain(path, AssessmentVocabulary.CaseOwnedPaths);
            Assert.False(CaseWorkspaceLabels.Editors.HasStaffEditor(path));
            // MCP lets the path through, so Core's field save names the refusal.
            Assert.Null(McpRefusal(path));
            var refusal = Assert.Throws<InvalidOperationException>(() =>
                AssessmentPolicy.NormalizeWritableField(path, "1", Automation));
            Assert.Contains("filled by the DVLA/DVSA vehicle lookup", refusal.Message, StringComparison.Ordinal);
            Assert.Equal("vehicle", CaseWorkspaceLabels.Editors.SectionOf(path));
        });
    }

    /// <summary>
    /// The blocker links a section the Case record has, and its resolution
    /// names that section.
    /// </summary>
    private static void AssertLinks(AssessmentReadinessItem item)
    {
        var key = CaseWorkspaceLabels.Report.BlockerSection(item);
        var section = OperatorLabels.CaseWorkspace.Sections.FirstOrDefault(candidate => candidate.Key == key);
        Assert.True(
            section is not null,
            $"'{item.Requirement}' links {key ?? "no section"}, which is not a section of the Case record.");

        var label = section!.Label;
        Assert.True(
            item.HowToResolve.Contains($"the {label} section", StringComparison.Ordinal),
            $"'{item.Requirement}' links the {label} section, but its resolution reads: {item.HowToResolve}");
    }

    /// <summary>
    /// Inputs that trigger each kind of report blocker, the conditional ones
    /// included. They are triggers, not a copy of the requirement list: a
    /// new requirement is covered once any of them names it.
    /// </summary>
    private static IEnumerable<CaseReportReadinessInput> ReportBlockerTriggers()
    {
        var complete = Complete();
        yield return NothingElseRecorded(complete with { Fields = [], CaseOwned = NothingRecordedCaseOwned });

        yield return NothingElseRecorded(With(
            complete,
            (AssessmentVocabulary.Outcome, "total_loss"),
            (AssessmentVocabulary.SalvageCategory, null),
            (AssessmentVocabulary.SalvageValue, null)));

        yield return NothingElseRecorded(With(
            complete,
            (AssessmentVocabulary.LegalStatus, "unroadworthy"),
            (AssessmentVocabulary.UnroadworthyReason, null)));
        yield return NothingElseRecorded(With(
            complete,
            (AssessmentVocabulary.Outcome, "contract_repair"),
            (AssessmentVocabulary.SettlementContractSum, null)));
        yield return NothingElseRecorded(complete with
        {
            CaseOwned = complete.CaseOwned with { InspectionAddress = null }
        });
        yield return NothingElseRecorded(With(
            complete,
            (AssessmentVocabulary.ReportValuationCommentary, "true"),
            (AssessmentVocabulary.ReportValuationCommentaryText, null),
            (AssessmentVocabulary.ReportIncludeUnrelatedDamage, "true"),
            (AssessmentVocabulary.DamageUnrelated, null)));
        // An account is offered and the Case has none chosen.
        yield return NothingElseRecorded(complete) with
        {
            EligibleSignOffEngineers =
            [
                new SignOffEngineerProfile(Guid.NewGuid(), "Ed Mawdsley", null, IsDefault: false),
            ],
        };
        yield return NothingElseRecorded(complete) with
        {
            CurrentEstimate = new RepairSpecificationVersion(
                SpecificationId: Guid.NewGuid(),
                CaseId: complete.CaseId,
                Version: 1,
                State: RepairSpecificationState.Draft,
                Source: new RepairSpecificationSource(RepairSpecificationSourceRoute.Manual, null, null, null),
                Lines: [],
                CreatedBy: "engineer-1",
                CreatedAtUtc: RecordedAtUtc,
                Details: new EstimateDetails(
                    "Repair spec", LabourRate: null, OtherCosts: null, VatPercent: 20m),
                IsCurrent: true)
        };
        // VAT charged by hand on labour alone: the template has no row for it.
        yield return NothingElseRecorded(complete) with
        {
            CurrentEstimate = new RepairSpecificationVersion(
                SpecificationId: Guid.NewGuid(),
                CaseId: complete.CaseId,
                Version: 1,
                State: RepairSpecificationState.Draft,
                Source: new RepairSpecificationSource(RepairSpecificationSourceRoute.Manual, null, null, null),
                Lines: [],
                CreatedBy: "engineer-1",
                CreatedAtUtc: RecordedAtUtc,
                Details: new EstimateDetails(
                    "Repair spec", LabourRate: 40m, OtherCosts: null, VatPercent: 20m,
                    Vat: new EstimateVatPolicy(
                        RepairerVatStatus.Registered, EstimateVatCategories.Labour, CategoriesOverridden: true)),
                IsCurrent: true)
        };
    }

    /// <summary>
    /// Report readiness over <paramref name="assessment"/> with nothing else
    /// recorded: no assigned Engineer, sign-off account, Current repair spec,
    /// applied valuation or report image.
    /// </summary>
    private static CaseReportReadinessInput NothingElseRecorded(CaseAssessmentProjection assessment) => new(
        assessment,
        PersistedSignOffEngineerId: null,
        AssignedEngineerId: null,
        EligibleSignOffEngineers: [],
        CurrentEstimate: null,
        AppliedValuation: null,
        Preparations: [],
        ConfirmedImageSources: new Dictionary<Guid, DocumentVersion>());

    /// <summary>
    /// A Case in Report preparation with every assessment path recorded by
    /// staff and every Case fact the report prints: the report names nothing.
    /// </summary>
    private static CaseAssessmentProjection Complete() => new(
        Guid.NewGuid(),
        "CE-100",
        1,
        CaseLifecycleState.ReportPreparation,
        null,
        [
            .. AssessmentVocabulary.Definitions.Values.Select(
                definition => Recorded(definition.Path, CompleteValue(definition)))
        ],
        [],
        CompleteCaseOwned);

    private static string CompleteValue(AssessmentFieldDefinition definition) => definition.Path switch
    {
        AssessmentVocabulary.Outcome => "repairable",
        AssessmentVocabulary.LegalStatus => "roadworthy",
        // A complete impact: the report needs one or Skip impacts (v47).
        AssessmentVocabulary.Impacts => "[{\"severity\":\"moderate\",\"location\":\"rear\",\"note\":\"\"}]",
        AssessmentVocabulary.DamageMarkers => "[{\"x\":0.5,\"y\":0.92,\"r\":0.12}]",
        _ => definition.Type switch
        {
            AssessmentFieldType.Text => "value",
            AssessmentFieldType.Enumerated => definition.Codes![0],
            AssessmentFieldType.WholeNumber => "1",
            AssessmentFieldType.Money => "1.00",
            AssessmentFieldType.Flag => "false",
            AssessmentFieldType.Date => "2026-09-03",
            AssessmentFieldType.Json => "[]",
            _ => throw new ArgumentOutOfRangeException(
                nameof(definition), definition.Type, "A new field type needs a recorded value here.")
        }
    };

    /// <summary>The projection with each path recorded by staff, or removed where the value is null.</summary>
    private static CaseAssessmentProjection With(
        CaseAssessmentProjection projection, params (string Path, string? Value)[] changes) => projection with
        {
            Fields =
            [
                .. projection.Fields.Where(field => !changes.Any(change => change.Path == field.Path)),
                .. changes
                    .Where(change => change.Value is not null)
                    .Select(change => Recorded(change.Path, change.Value!))
            ]
        };

    private static AssessmentFieldValue Recorded(string path, string value) => new(
        path, value, ActorKind.Staff, "engineer-1", RecordedAtUtc);

    private static readonly ActionActor Automation = ActionActor.Automation("pegasus-automation");

    /// <summary>The Web's own refusal: the one rule only the editor list can answer.</summary>
    private static Exception? McpRefusal(string path) =>
        Record.Exception(() => AssessmentMcpTools.RequireGenericWrite(path));

    /// <summary>What an automation write of <paramref name="path"/> meets: the Web's refusal, else Core's gate.</summary>
    private static Exception? AutomationRefusal(string path) =>
        McpRefusal(path) ?? Record.Exception(() => AssessmentPolicy.NormalizeWritableField(path, null, Automation));
}
