using System.Globalization;
using System.Reflection;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Assessment;

public sealed class AssessmentPolicyTests
{
    [Fact]
    public void OriginalReportFieldsRequireAnAuditCase()
    {
        var paths = new[] { AssessmentVocabulary.OriginalReportAssessor };
        Assert.Throws<InvalidOperationException>(() =>
            AssessmentPolicy.RequireOriginalReportScope(
                paths, CaseType.Inspection, AuditWorkflowKind.OriginalEngineerReport));
        AssessmentPolicy.RequireOriginalReportScope(paths, CaseType.Audit, AuditWorkflowKind.OriginalEngineerReport);
        var outcomeOnly = new[] { AssessmentVocabulary.Outcome };
        AssessmentPolicy.RequireOriginalReportScope(
            outcomeOnly, CaseType.Inspection, AuditWorkflowKind.OriginalEngineerReport);
        // A Garage authorisation and invoice Audit has no original report.
        var refused = Assert.Throws<InvalidOperationException>(() =>
            AssessmentPolicy.RequireOriginalReportScope(
                paths, CaseType.Audit, AuditWorkflowKind.GarageAuthorisationAndInvoice));
        Assert.Equal(PrincipalAuditWorkflowPolicy.NoOriginalReport, refused.Message);
        AssessmentPolicy.RequireOriginalReportScope(
            outcomeOnly, CaseType.Audit, AuditWorkflowKind.GarageAuthorisationAndInvoice);
    }

    private static readonly ActionActor Automation = ActionActor.Automation("pegasus-automation");
    private static readonly ActionActor Engineer =
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
    private static readonly ActionActor PlainStaff =
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, true)]
    [InlineData(CaseLifecycleState.Review, true)]
    [InlineData(CaseLifecycleState.Held, false)]
    [InlineData(CaseLifecycleState.CreatedInError, false)]
    [InlineData(CaseLifecycleState.ReportPreparation, true)]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    public void NativeAssessmentActionsRequireAWritableState(
        CaseLifecycleState state,
        bool expected)
    {
        var access = new AssessmentAccessState(state);

        Assert.Equal(expected, access.CanOpen);
    }

    [Theory]
    [InlineData(CaseLifecycleState.ReportPreparation, false)]
    [InlineData(CaseLifecycleState.ReportSent, false)]
    [InlineData(CaseLifecycleState.NotReady, false)]
    [InlineData(CaseLifecycleState.Review, false)]
    [InlineData(CaseLifecycleState.Held, true)]
    [InlineData(CaseLifecycleState.CreatedInError, true)]
    public void AssessmentAccessIsReadOnlyOutsideWritableStates(
        CaseLifecycleState state,
        bool expected)
    {
        var access = new AssessmentAccessState(state);

        Assert.Equal(expected, access.IsReadOnly);
    }

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, true, false)]
    [InlineData(CaseLifecycleState.Held, false, true)]
    [InlineData(CaseLifecycleState.Review, true, false)]
    [InlineData(CaseLifecycleState.ReportPreparation, true, false)]
    [InlineData(CaseLifecycleState.ReportSent, true, false)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false, true)]
    [InlineData(CaseLifecycleState.CollisionEngineersRejected, false, true)]
    [InlineData(CaseLifecycleState.CreatedInError, false, true)]
    [InlineData(CaseLifecycleState.SourceEmailUnlinked, false, true)]
    public void AssessmentAccessPinsOpenAndReadOnlyPerLifecycleState(
        CaseLifecycleState state,
        bool expectedCanOpen,
        bool expectedIsReadOnly)
    {
        var access = new AssessmentAccessState(state);

        Assert.Equal(expectedCanOpen, access.CanOpen);
        Assert.Equal(expectedIsReadOnly, access.IsReadOnly);
    }

    /// <summary>
    /// A page that has read the Case's workflow takes its access answer from
    /// that workflow's state rather than reading the state again, under the
    /// casework right the access query requires.
    /// </summary>
    [Theory]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.Held)]
    [InlineData(CaseLifecycleState.ReportSent)]
    public void AReadWorkflowGivesTheAccessOfItsOwnState(CaseLifecycleState state)
    {
        Assert.Equal(
            new AssessmentAccessState(state),
            AssessmentAccessPolicy.For(Engineer, AccessWorkflow(state)));
        Assert.Equal(
            new AssessmentAccessState(state),
            AssessmentAccessPolicy.For(Automation, AccessWorkflow(state)));
    }

    [Fact]
    public void AReadWorkflowGivesNoAccessAnswerWithoutTheCaseworkRight()
    {
        Assert.Throws<StaffAuthorizationException>(() =>
            AssessmentAccessPolicy.For(
                ActionActor.SystemWorker("worker"),
                AccessWorkflow(CaseLifecycleState.Review)));
    }

    private static CaseWorkflowRecord AccessWorkflow(CaseLifecycleState state)
    {
        var caseId = Guid.NewGuid();
        return new(
            caseId,
            new CaseIdentity(caseId, "QDOS", 2031, 1, "QDOS/2031/001"),
            state,
            null, null, null, null, null, null, null, 1);
    }

    [Theory]
    [InlineData(CaseLifecycleState.NotReady, true)]
    [InlineData(CaseLifecycleState.Review, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, true)]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    [InlineData(CaseLifecycleState.Held, false)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false)]
    [InlineData(CaseLifecycleState.CollisionEngineersRejected, false)]
    [InlineData(CaseLifecycleState.CreatedInError, false)]
    [InlineData(CaseLifecycleState.SourceEmailUnlinked, false)]
    public void WorkspaceAssessmentWritesUseOnlyTheSupportedLifecycleStates(
        CaseLifecycleState state, bool expected)
    {
        Assert.Equal(expected, AssessmentPolicy.IsWritableState(state));
    }

    /// <summary>
    /// The table above is the owner of writability per lifecycle state, and web
    /// tests read it rather than re-rendering a page per state. That only holds
    /// if it names every state: Query was absent until this guard was written,
    /// so a state added to the enum now fails here instead of going unasserted.
    /// </summary>
    [Fact]
    public void TheWritableStateTableNamesEveryLifecycleState()
    {
        var method = typeof(AssessmentPolicyTests).GetMethod(
            nameof(WorkspaceAssessmentWritesUseOnlyTheSupportedLifecycleStates))!;
        var named = method.GetCustomAttributes<InlineDataAttribute>(inherit: false)
            .SelectMany(data => data.GetData(method))
            .Select(row => (CaseLifecycleState)row[0]!)
            .ToHashSet();

        var missing = Enum.GetValues<CaseLifecycleState>()
            .Where(state => !named.Contains(state))
            .ToArray();

        Assert.True(
            missing.Length == 0,
            $"No writable-state row for: {string.Join(", ", missing)}.");
    }

    [Fact]
    public void SettlementCannotWriteASecondEstimateRepairDuration()
    {
        const string obsoletePath = "settlement.repair_duration";

        Assert.False(AssessmentVocabulary.Definitions.ContainsKey(obsoletePath));
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.NormalizeWritableField(obsoletePath, "3", Automation));
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.ValidateAndNormalize(Request(new() { [obsoletePath] = "3" })));
    }

    [Fact]
    public void UnknownFieldPathFailsClosed()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.ValidateAndNormalize(
                Request(new() { ["vehicle.not_a_field"] = "red" })));
        Assert.Contains("vehicle.not_a_field", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("vehicle.registration", "AB12CDE")]
    [InlineData("incident.assessed", "2026-08-03")]
    public void CaseOwnedPathFailsClosedNamingTheCaseDetailEditPath(string path, string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            AssessmentPolicy.ValidateAndNormalize(
                Request(new() { [path] = value })));
        Assert.Contains("case-detail edit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryEnumeratedCodeFromTheScreenRoundTrips()
    {
        foreach (var definition in AssessmentVocabulary.Definitions.Values
            .Where(value => value.Type == AssessmentFieldType.Enumerated))
        {
            foreach (var code in definition.Codes!)
            {
                var normalized = AssessmentPolicy.ValidateAndNormalize(
                    Request(new() { [definition.Path] = code }, Engineer));
                Assert.Equal(code, normalized.Fields[definition.Path]);
            }

            Assert.ThrowsAny<ArgumentException>(() =>
                AssessmentPolicy.ValidateAndNormalize(
                    Request(new() { [definition.Path] = "unrecognized_code" }, Engineer)));
        }
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("12.345")]
    [InlineData("not-a-number")]
    public void MoneyValidationRefusesBadAmounts(string value)
    {
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.ValidateAndNormalize(
                Request(new() { ["costs.recovery_charge"] = value })));
    }

    [Fact]
    public void PositiveMoneyFieldsRefuseZero()
    {
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.ValidateAndNormalize(
                Request(new() { [AssessmentVocabulary.AgreedFee] = "0" }, Engineer)));
    }

    [Fact]
    public void MoneyIsCanonicalizedToTwoDecimalPlaces()
    {
        var normalized = AssessmentPolicy.ValidateAndNormalize(
            Request(new() { [AssessmentVocabulary.AgreedFee] = "12500.5" }, Engineer));
        Assert.Equal("12500.50", normalized.Fields[AssessmentVocabulary.AgreedFee]);
    }

    [Fact]
    public void FlagsAcceptOnlyTrueOrFalse()
    {
        var normalized = AssessmentPolicy.ValidateAndNormalize(
            Request(new() { [AssessmentVocabulary.SettlementClaimantVatRegistered] = "TRUE" }));
        Assert.Equal("true", normalized.Fields[AssessmentVocabulary.SettlementClaimantVatRegistered]);
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.ValidateAndNormalize(
                Request(new() { [AssessmentVocabulary.SettlementClaimantVatRegistered] = "yes" })));
    }

    [Fact]
    public void DatesAreExactIsoDates()
    {
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.ValidateAndNormalize(
                Request(new() { [AssessmentVocabulary.OriginalReportDate] = "03/08/2026" })));
    }

    /// <summary>
    /// Only the DVLA/DVSA vehicle lookup records these facts (operator, 24
    /// September 2026), so every field save refuses one before its value is
    /// read, whoever saves it.
    /// </summary>
    [Theory]
    [InlineData(AssessmentVocabulary.VehicleEngineCc, "1461")]
    [InlineData(AssessmentVocabulary.VehicleFuel, "DIESEL")]
    [InlineData(AssessmentVocabulary.VehicleColour, "BLUE")]
    [InlineData(AssessmentVocabulary.VehicleTaxExpiry, "2027-03-01")]
    [InlineData(AssessmentVocabulary.VehicleMotExpiry, "2026-09-24")]
    public void LookupDerivedFactsAreRefusedOnEveryFieldSave(string path, string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            AssessmentPolicy.ValidateAndNormalize(Request(new() { [path] = value })));
        Assert.Contains("filled by the DVLA/DVSA vehicle lookup", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("th-TH")]
    [InlineData("ar-SA")]
    [InlineData("en-GB")]
    public void DateValuesUseTheGregorianCalendarRegardlessOfCurrentCulture(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
        try
        {
            var dateFields = AssessmentVocabulary.Definitions.Values
                .Where(definition => definition.Type == AssessmentFieldType.Date
                    && !AssessmentVocabulary.LookupDerivedPaths.Contains(definition.Path))
                .ToArray();
            Assert.NotEmpty(dateFields);
            foreach (var definition in dateFields)
            {
                // Calendar probes, not new case evidence.
                foreach (var value in new[] { "2027-01-02", "2028-02-29" })
                {
                    var normalized = AssessmentPolicy.ValidateAndNormalize(
                        Request(new() { [definition.Path] = value }, Engineer));
                    Assert.Equal(value, normalized.Fields[definition.Path]);
                }

                foreach (var value in new[] { "2027-02-29", "02/01/2027", "0001-01-01" })
                {
                    Assert.Throws<ArgumentException>(() =>
                        AssessmentPolicy.ValidateAndNormalize(
                            Request(new() { [definition.Path] = value }, Engineer)));
                }
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void EveryWritableVocabularyPathRoundTripsThroughItsCoreNormalizer()
    {
        foreach (var definition in AssessmentVocabulary.Definitions.Values
            .Where(definition => !AssessmentVocabulary.LookupDerivedPaths.Contains(definition.Path)
                && !AssessmentVocabulary.GuideCardDerivedPaths.Contains(definition.Path)))
        {
            var value = definition.Type switch
            {
                // A VIN is validated as ISO 3779 (Phase 5b), so it round-trips a real one.
                AssessmentFieldType.Text when definition.Path == AssessmentVocabulary.VehicleVin => "WVWZZZ1JZXW000001",
                AssessmentFieldType.Text => "value",
                AssessmentFieldType.Enumerated => definition.Codes![0],
                AssessmentFieldType.WholeNumber => "1",
                AssessmentFieldType.Money => "1.00",
                AssessmentFieldType.Flag => "true",
                AssessmentFieldType.Date => "2026-09-03",
                AssessmentFieldType.Json when definition.Path == AssessmentVocabulary.DamageMarkers => "[{\"x\":0.5,\"y\":0.5,\"r\":0.1}]",
                AssessmentFieldType.Json => "[{\"severity\":\"light\",\"location\":\"front\",\"note\":\"value\"}]",
                _ => throw new ArgumentOutOfRangeException()
            };

            var normalized = AssessmentPolicy.ValidateAndNormalize(
                Request(new() { [definition.Path] = value }, Engineer));

            Assert.NotNull(normalized.Fields[definition.Path]);
        }
    }

    /// <summary>
    /// Skip impacts stands only while no impact row exists (v47 items B and D): a save leaving it ticked beside any row, complete or not, is
    /// refused, and an unticked skip or a skip with no row stands.
    /// </summary>
    [Fact]
    public void SkipImpactsIsRefusedBesideAnyImpactRow()
    {
        const string partial = "[{\"severity\":\"moderate\",\"location\":\"\",\"note\":\"\"}]";
        const string complete = "[{\"severity\":\"moderate\",\"location\":\"rear\",\"note\":\"\"}]";
        static Dictionary<string, string> Merged(string? impacts, string? skipped)
        {
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            if (impacts is not null) merged[AssessmentVocabulary.Impacts] = impacts;
            if (skipped is not null) merged[AssessmentVocabulary.ImpactsSkipped] = skipped;
            return merged;
        }

        foreach (var impacts in new[] { partial, complete })
        {
            var refused = Assert.Throws<InvalidOperationException>(
                () => AssessmentPolicy.RequireSkipOnlyWithoutImpacts(Merged(impacts, "true")));
            Assert.Equal("Skip impacts can be ticked only while no impact is entered.", refused.Message);
            AssessmentPolicy.RequireSkipOnlyWithoutImpacts(Merged(impacts, "false"));
            AssessmentPolicy.RequireSkipOnlyWithoutImpacts(Merged(impacts, null));
        }
        AssessmentPolicy.RequireSkipOnlyWithoutImpacts(Merged(null, "true"));
        AssessmentPolicy.RequireSkipOnlyWithoutImpacts(Merged("[]", "true"));
        Assert.Equal(
            AssessmentFieldType.Flag, AssessmentVocabulary.Definitions[AssessmentVocabulary.ImpactsSkipped].Type);
    }

    [Fact]
    public void ImpactsAreCanonicalAndKeepTheirOrder()
    {
        // Members are written in one order and trimmed; the rows keep the
        // order staff entered them in (v46).
        const string json = "[ { \"note\": \" Bonnet \" , \"location\": \"front\", \"severity\": \"light\" }, { \"severity\": \"heavy\", \"location\": \"underside\", \"note\": \"\" } ]";

        var normalized = AssessmentPolicy.ValidateAndNormalize(
            Request(new() { [AssessmentVocabulary.Impacts] = json }));

        Assert.Equal(
            "[{\"severity\":\"light\",\"location\":\"front\",\"note\":\"Bonnet\"},{\"severity\":\"heavy\",\"location\":\"underside\",\"note\":\"\"}]",
            normalized.Fields[AssessmentVocabulary.Impacts]);
        Assert.Equal(
            [new AssessmentImpact("light", "front", "Bonnet"), new AssessmentImpact("heavy", "underside", string.Empty)],
            AssessmentPolicy.ParseImpacts(normalized.Fields[AssessmentVocabulary.Impacts]));
    }

    [Fact]
    public void AnIncompleteImpactIsKeptAndABlankOneIsDropped()
    {
        // A row naming only some of its members is kept as entered; the
        // report leaves it out (v46 G2). A row with nothing chosen or
        // written is no impact.
        var normalized = AssessmentPolicy.ValidateAndNormalize(Request(new()
        {
            [AssessmentVocabulary.Impacts] =
                "[{\"severity\":\"moderate\",\"location\":\"\",\"note\":\"\"},{\"severity\":\"\",\"location\":\"\",\"note\":\" \"},{\"severity\":\"\",\"location\":\"rear\",\"note\":\"\"}]"
        }));

        var impacts = AssessmentPolicy.ParseImpacts(normalized.Fields[AssessmentVocabulary.Impacts]);
        Assert.Equal([new AssessmentImpact("moderate", "", ""), new AssessmentImpact("", "rear", "")], impacts);
        Assert.All(impacts, impact => Assert.False(impact.IsComplete));
        Assert.True(new AssessmentImpact("moderate", "rear", "").IsComplete);
    }

    [Fact]
    public void TheImpactsFormatNamesEveryCodeAndItsExampleIsAccepted()
    {
        var format = AssessmentVocabulary.Definitions[AssessmentVocabulary.Impacts].Format;
        Assert.NotNull(format);
        foreach (var code in AssessmentVocabulary.DamageAreaCodes.Concat(AssessmentVocabulary.DamageSeverities.Keys))
        {
            Assert.Contains(code, format, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("multiple", format, StringComparison.Ordinal);
        const string marker = "Example: ";
        var example = format[(format.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];

        var normalized = AssessmentPolicy.ValidateAndNormalize(
            Request(new() { [AssessmentVocabulary.Impacts] = example }));

        Assert.Equal(example, normalized.Fields[AssessmentVocabulary.Impacts]);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("[{\"severity\":\"light\",\"location\":\"front\"}]")]
    [InlineData("[{\"severity\":\"light\",\"location\":\"front\",\"note\":\"x\",\"type\":\"collision\"}]")]
    [InlineData("[{\"severity\":\"unknown\",\"location\":\"front\",\"note\":\"x\"}]")]
    [InlineData("[{\"severity\":\"light\",\"location\":\"multiple\",\"note\":\"x\"}]")]
    [InlineData("[{\"severity\":\"light\",\"location\":\"roof\",\"note\":\"x\"}]")]
    [InlineData("[{\"severity\":1,\"location\":\"front\",\"note\":\"x\"}]")]
    [InlineData("[{\"areas\":[\"front\"],\"severity\":\"light\",\"note\":\"x\"}]")]
    public void ImpactsFailClosed(string json)
    {
        Assert.ThrowsAny<ArgumentException>(() => AssessmentPolicy.ValidateAndNormalize(
            Request(new() { [AssessmentVocabulary.Impacts] = json })));
    }

    [Fact]
    public void ImpactNoteAndSerializedValueBoundsFailClosed()
    {
        var longNote = new string('x', 201);
        Assert.Throws<ArgumentException>(() => AssessmentPolicy.ValidateAndNormalize(Request(new()
        {
            [AssessmentVocabulary.Impacts] = $"[{{\"severity\":\"light\",\"location\":\"front\",\"note\":\"{longNote}\"}}]"
        })));
        Assert.Throws<ArgumentException>(() => AssessmentPolicy.ValidateAndNormalize(Request(new()
        {
            [AssessmentVocabulary.Impacts] = "[{\"severity\":\"light\",\"location\":\"front\",\"note\":\"a\\u0007b\"}]"
        })));
        var many = "[" + string.Join(",", Enumerable.Repeat("{\"severity\":\"light\",\"location\":\"front\",\"note\":\"" + new string('x', 150) + "\"}", 30)) + "]";
        Assert.Throws<ArgumentOutOfRangeException>(() => AssessmentPolicy.ValidateAndNormalize(Request(new()
        {
            [AssessmentVocabulary.Impacts] = many
        })));
    }

    [Fact]
    public void AMarkerIsAPositionKeptAsDrawn()
    {
        // A marker is a disc and nothing else (v46): it names no area, no
        // severity and no note, and is kept at the precision it is stored at.
        var normalized = AssessmentPolicy.ValidateAndNormalize(Request(new()
        {
            [AssessmentVocabulary.DamageMarkers] = "[{\"r\":0.123456,\"x\":0.500004,\"y\":0.92}]"
        }));

        Assert.Equal("[{\"x\":0.5,\"y\":0.92,\"r\":0.1235}]", normalized.Fields[AssessmentVocabulary.DamageMarkers]);
        Assert.Equal([new DamageDisc(0.5, 0.92, 0.1235)], AssessmentPolicy.ParseMarkers(normalized.Fields[AssessmentVocabulary.DamageMarkers]));
        Assert.Equal("[]", AssessmentPolicy.SerializeMarkers([]));
    }

    [Theory]
    [InlineData(-0.07, 0.5)]
    [InlineData(1.07, 0.5)]
    [InlineData(0.5, -0.03)]
    [InlineData(0.5, 1.03)]
    public void AMarkerMaySitJustPastTheVehiclesEdge(double x, double y)
    {
        // The plan's margin around the body box: damage at the
        // vehicle's edge is marked around it.
        var json = FormattableString.Invariant($"[{{\"x\":{x},\"y\":{y},\"r\":0.1}}]");

        var normalized = AssessmentPolicy.ValidateAndNormalize(
            Request(new() { [AssessmentVocabulary.DamageMarkers] = json }));

        Assert.Equal([new DamageDisc(x, y, 0.1)], AssessmentPolicy.ParseMarkers(normalized.Fields[AssessmentVocabulary.DamageMarkers]));
    }

    [Fact]
    public void TheMarkersFormatsExampleIsAccepted()
    {
        var format = AssessmentVocabulary.Definitions[AssessmentVocabulary.DamageMarkers].Format;
        Assert.NotNull(format);
        const string marker = "Example: ";
        var example = format[(format.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];

        var normalized = AssessmentPolicy.ValidateAndNormalize(
            Request(new() { [AssessmentVocabulary.DamageMarkers] = example }));

        Assert.Equal(example, normalized.Fields[AssessmentVocabulary.DamageMarkers]);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("[{\"areas\":[\"front\"],\"severity\":\"light\",\"note\":\"x\"}]")]
    [InlineData("[{\"areas\":[\"front\"],\"disc\":{\"x\":0.5,\"y\":0.1,\"r\":0.1},\"severity\":\"light\",\"note\":\"x\"}]")]
    [InlineData("[{\"x\":0.5,\"y\":0.1,\"r\":0.6}]")]
    [InlineData("[{\"x\":0.5,\"y\":0.1,\"r\":0.01}]")]
    [InlineData("[{\"x\":1.2,\"y\":0.1,\"r\":0.1}]")]
    [InlineData("[{\"x\":-0.08,\"y\":0.1,\"r\":0.1}]")]
    [InlineData("[{\"x\":0.5,\"y\":-0.1,\"r\":0.1}]")]
    [InlineData("[{\"x\":0.5,\"y\":1.04,\"r\":0.1}]")]
    [InlineData("[{\"x\":0.5,\"y\":0.1,\"r\":0.1,\"z\":1}]")]
    [InlineData("[{\"x\":\"0.5\",\"y\":0.1,\"r\":0.1}]")]
    [InlineData("[[0.5,0.1,0.1]]")]
    public void MarkersFailClosed(string json)
    {
        Assert.ThrowsAny<ArgumentException>(() => AssessmentPolicy.ValidateAndNormalize(
            Request(new() { [AssessmentVocabulary.DamageMarkers] = json })));
    }

    [Fact]
    public void TheEngineersValueIsAFieldAnyCaseworkActorRecordsOrClears()
    {
        // The Engineer's Value is an ordinary field of Valuation (operator,
        // 26 September 2026): staff and the Automation actor type or clear it
        // like any other (operator, 7 October 2026).
        var path = AssessmentVocabulary.ValueEngineer;
        foreach (var actor in new[] { Engineer, PlainStaff, Automation })
        {
            Assert.Equal(
                "4500.00",
                AssessmentPolicy.ValidateAndNormalize(Request(new() { [path] = "4500.00" }, actor)).Fields[path]);
            Assert.Null(
                AssessmentPolicy.ValidateAndNormalize(Request(new() { [path] = null }, actor)).Fields[path]);
        }
    }

    [Theory]
    [InlineData(AssessmentVocabulary.ValueRetail)]
    [InlineData(AssessmentVocabulary.ValueTrade)]
    [InlineData(AssessmentVocabulary.ValueFromMarketResearch)]
    public void RetailAndTradeAreTheChosenCardsAndNoFieldSaveWritesThem(string path)
    {
        // The report's Retail and Trade are the chosen guide card's figures
        // (operator, 8 October 2026): no actor types or clears one.
        foreach (var actor in new[] { Engineer, PlainStaff, Automation })
        {
            foreach (var value in new string?[] { "4500.00", null })
            {
                var refusal = Assert.Throws<InvalidOperationException>(() =>
                    AssessmentPolicy.ValidateAndNormalize(Request(new() { [path] = value }, actor)));
                Assert.Contains("chosen guide card", refusal.Message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void TheReportValuesAreTheCardsFiguresCanonicalized()
    {
        var both = ValuationPolicy.ReportValues(ValuationSource.Glasses, 4500m, 3200.5m);
        Assert.Equal("4500.00", both[AssessmentVocabulary.ValueRetail]);
        Assert.Equal("3200.50", both[AssessmentVocabulary.ValueTrade]);
        Assert.Null(both[AssessmentVocabulary.ValueFromMarketResearch]);

        // A figure the card leaves blank is blank on the report.
        var retailOnly = ValuationPolicy.ReportValues(ValuationSource.Glasses, 4500m, null);
        Assert.Equal("4500.00", retailOnly[AssessmentVocabulary.ValueRetail]);
        Assert.Null(retailOnly[AssessmentVocabulary.ValueTrade]);
    }

    [Fact]
    public void AnAiMarketResearchCardWritesNoTradeAndMarksTheBasis()
    {
        var research = ValuationPolicy.ReportValues(ValuationSource.AiMarketResearch, 4500m, 3200.5m);

        Assert.Equal("4500.00", research[AssessmentVocabulary.ValueRetail]);
        Assert.Null(research[AssessmentVocabulary.ValueTrade]);
        Assert.Equal("true", research[AssessmentVocabulary.ValueFromMarketResearch]);
    }

    [Fact]
    public void AnImpactsLocationIsOneOfTheElevenAreasAndNeverMultiple()
    {
        // v46 item B: the eight areas of the plan and the three it cannot
        // show; each impact is its own row, so nothing reads Multiple.
        Assert.Equal(
            ["front", "left_front", "right_front", "left_side", "right_side", "rear",
             "left_rear", "right_rear", "underside", "interior", "mechanical"],
            AssessmentVocabulary.DamageAreaCodes);
        Assert.Equal(
            AssessmentVocabulary.DamageAreaCodes.Order(StringComparer.Ordinal),
            AssessmentVocabulary.DamageAreas.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("LH Rear", AssessmentVocabulary.DamageAreas["left_rear"]);
        Assert.False(AssessmentVocabulary.Definitions.ContainsKey("assessment.impact_location"));
        Assert.False(AssessmentVocabulary.Definitions.ContainsKey("assessment.impact_severity"));
    }

    [Fact]
    public void SaveBoundCoversTheWholeVocabulary()
    {
        Assert.True(AssessmentPolicy.MaximumFieldsPerSave >= AssessmentVocabulary.Definitions.Count);
    }

    /// <summary>
    /// A fill lands where nobody recorded a value or another fill did; a
    /// value staff or the Automation actor recorded on purpose is never
    /// overwritten (operator, 7 October 2026).
    /// </summary>
    [Theory]
    [InlineData(null, null, true)]
    [InlineData(ActorKind.Automation, OriginalReportPrefillPolicy.RecorderId, true)]
    [InlineData(ActorKind.Automation, VehicleLookupFillPolicy.RecorderId, true)]
    [InlineData(ActorKind.Automation, GlassVinFillPolicy.RecorderId, true)]
    [InlineData(ActorKind.Automation, PrincipalDefaultFeePolicy.RecorderId, true)]
    [InlineData(ActorKind.Automation, ValuationCommentaryFillPolicy.RecorderId, true)]
    [InlineData(ActorKind.Automation, "mcp-grant-7f3a", false)]
    [InlineData(ActorKind.Automation, null, false)]
    [InlineData(ActorKind.Staff, "staff", false)]
    [InlineData(ActorKind.Staff, VehicleLookupFillPolicy.RecorderId, false)]
    [InlineData(ActorKind.Staff, ValuationCommentaryFillPolicy.RecorderId, false)]
    public void AFillLandsOnlyWhereNobodyRecordedAValueOnPurpose(
        ActorKind? recordedByKind, string? recordedBy, bool lands) =>
        Assert.Equal(lands, AssessmentPolicy.FillLands(recordedByKind, recordedBy));

    [Fact]
    public void AutomationRecordsAFindingField()
    {
        // The Automation actor does anything a staff member can (operator,
        // 7 October 2026), professional findings included.
        var normalized = AssessmentPolicy.ValidateAndNormalize(
            Request(new()
            {
                [AssessmentVocabulary.LegalStatus] = "roadworthy",
                [AssessmentVocabulary.Outcome] = "repairable",
                ["vehicle.condition"] = "good"
            }));
        Assert.Equal("roadworthy", normalized.Fields[AssessmentVocabulary.LegalStatus]);
        Assert.Equal("repairable", normalized.Fields[AssessmentVocabulary.Outcome]);
        Assert.Equal("good", normalized.Fields["vehicle.condition"]);
    }

    /// <summary>
    /// The paths that were professional findings until 7 October 2026: every
    /// staff role and the Automation actor record each of them.
    /// </summary>
    [Theory]
    [InlineData(StaffRole.Administrator)]
    [InlineData(StaffRole.Engineer)]
    [InlineData(StaffRole.User)]
    [InlineData(null)]
    public void EveryCaseworkActorMayRecordEveryFormerFindingField(StaffRole? role)
    {
        var actor = role is { } staffRole ? ActionActor.Staff(Guid.NewGuid(), [staffRole]) : Automation;
        // Retail and Trade left this list on 8 October 2026: they are the
        // chosen guide card's figures, which no field save writes.
        string[] formerFindings =
        [
            AssessmentVocabulary.ValueEngineer,
            AssessmentVocabulary.Outcome,
            AssessmentVocabulary.LegalStatus,
            AssessmentVocabulary.UnroadworthyReason,
            AssessmentVocabulary.SalvageCategory,
            AssessmentVocabulary.SalvageValue,
        ];
        foreach (var definition in formerFindings.Select(path => AssessmentVocabulary.Definitions[path]))
        {
            var value = FindingValue(definition);
            var normalized = AssessmentPolicy.ValidateAndNormalize(
                Request(new() { [definition.Path] = value }, actor));

            Assert.Equal(value, normalized.Fields[definition.Path]);
        }
    }

    [Fact]
    public void NonEngineerStaffMayRecordOrdinaryFields()
    {
        var normalized = AssessmentPolicy.ValidateAndNormalize(
            Request(new() { ["vehicle.condition"] = "good" }, PlainStaff));
        Assert.Equal("good", normalized.Fields["vehicle.condition"]);
    }

    [Fact]
    public void SystemWorkerActorsAreRefused()
    {
        // The typed refusal Core actually gives a non Staff/Automation actor.
        // ThrowsAny would also have accepted a null reference or any unrelated
        // fault. (The audit expected InvalidOperationException here; the real
        // type is the domain authorization one, which is a stronger contract.)
        Assert.Throws<StaffAuthorizationException>(() =>
            AssessmentPolicy.ValidateAndNormalize(
                Request(
                    new() { ["vehicle.condition"] = "good" },
                    ActionActor.SystemWorker("worker"))));
    }

    /// <summary>
    /// Save as you go records each field as it is left, so a decision's
    /// partner field is a readiness item, never a save refusal (operator,
    /// 6 October 2026): a total loss names its salvage category and value, an
    /// unroadworthy vehicle its reason, a contract repair its agreed sum.
    /// </summary>
    [Fact]
    public void ADecisionWithoutItsPartnerFieldIsNamedByReadiness()
    {
        Assert.Contains(
            AssessmentPolicy.EvaluatePostReviewReadiness(Projection([Field(AssessmentVocabulary.Outcome, "total_loss")])),
            item => item.Field == AssessmentVocabulary.SalvageValue);
        Assert.Contains(
            AssessmentPolicy.EvaluatePostReviewReadiness(Projection([Field(AssessmentVocabulary.LegalStatus, "unroadworthy")])),
            item => item.Field == AssessmentVocabulary.UnroadworthyReason);
        Assert.Contains(
            AssessmentPolicy.EvaluatePostReviewReadiness(Projection([Field(AssessmentVocabulary.Outcome, "contract_repair")])),
            item => item.Field == AssessmentVocabulary.SettlementContractSum);
    }

    [Fact]
    public void ConfirmedPositiveSumEstablishesContractRepair()
    {
        var writes = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [AssessmentVocabulary.Outcome] = "repairable",
            [AssessmentVocabulary.SettlementContractSum] = "4500.00"
        };
        AssessmentPolicy.CompleteCoupledWrites(writes,
            new Dictionary<string, string>(StringComparer.Ordinal));

        Assert.Equal("contract_repair", writes[AssessmentVocabulary.Outcome]);
    }

    [Fact]
    public void LeavingContractRepairClearsTheSumAndInapplicableSalvage()
    {
        var current = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AssessmentVocabulary.Outcome] = "contract_repair",
            [AssessmentVocabulary.SettlementContractSum] = "4500.00",
            [AssessmentVocabulary.SalvageCategory] = "S",
            [AssessmentVocabulary.SalvageValue] = "500.00"
        };
        var writes = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [AssessmentVocabulary.Outcome] = "repairable",
            [AssessmentVocabulary.SettlementContractSum] = "4500.00"
        };
        AssessmentPolicy.CompleteCoupledWrites(writes, current);

        Assert.Null(writes[AssessmentVocabulary.SettlementContractSum]);
        Assert.Null(writes[AssessmentVocabulary.SalvageValue]);
        Assert.Null(writes[AssessmentVocabulary.SalvageCategory]);
    }

    [Fact]
    public void AnAgreedSumEstablishesContractRepairWhoeverRecordsIt()
    {
        // The coupling is the field's own rule, not the actor's: an agreed sum
        // the Automation actor records makes the outcome contract repair as a
        // staff save does (operator, 7 October 2026).
        var writes = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [AssessmentVocabulary.SettlementContractSum] = "4500.00"
        };
        AssessmentPolicy.CompleteCoupledWrites(writes,
            new Dictionary<string, string>(StringComparer.Ordinal));
        Assert.Equal("contract_repair", writes[AssessmentVocabulary.Outcome]);
    }

    [Fact]
    public void EstimateLinesValidateTypePrecisionAndUnpricedRules()
    {
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.NormalizeRepairSpecificationLines([Line("unknown_type")]));
        // Hours are kept at the provider's own precision (B04): a quarter of
        // an hour is a real time, a seventh decimal place is not.
        AssessmentPolicy.NormalizeRepairSpecificationLines([Line("repair") with { WorkUnits = 1.25m }]);
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.NormalizeRepairSpecificationLines([Line("repair") with { WorkUnits = 1.2345678m }]));

        var normalized = AssessmentPolicy.NormalizeRepairSpecificationLines(
            [
                Line("repair") with { WorkUnits = 2.5m },
                Line("new_part") with { Price = 120.50m, EvidenceLabel = "official" }
            ]);
        Assert.Equal(2, normalized.Count);
    }

    [Fact]
    public void ASpecAtTheLineCeilingIsKeptAndOneLineMoreIsRefused()
    {
        // The ceiling is the most the Case form and the printout carry.
        var atCeiling = Enumerable.Range(0, AssessmentPolicy.MaximumEstimateLines)
            .Select(_ => Line("repair") with { WorkUnits = 0.5m })
            .ToList();
        Assert.Equal(
            AssessmentPolicy.MaximumEstimateLines,
            AssessmentPolicy.NormalizeRepairSpecificationLines(atCeiling).Count);

        atCeiling.Add(Line("repair") with { WorkUnits = 0.5m });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AssessmentPolicy.NormalizeRepairSpecificationLines(atCeiling));
    }

    [Fact]
    public void APricedToBeConfirmedLineIsPriced()
    {
        // The price wins, as pricing a To be confirmed line on the Case does.
        var priced = Assert.Single(AssessmentPolicy.NormalizeRepairSpecificationLines(
            [Line("new_part") with { Unpriced = true, Price = 10m }]));
        Assert.False(priced.Unpriced);
        Assert.Equal(10m, priced.Price);

        var unpriced = Assert.Single(AssessmentPolicy.NormalizeRepairSpecificationLines(
            [Line("new_part") with { Unpriced = true }]));
        Assert.True(unpriced.Unpriced);
    }

    [Fact]
    public void AnUnrecognizedEvidenceLabelIsRefusedNamingTheLabels()
    {
        var refused = Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.NormalizeRepairSpecificationLines(
                [Line("new_part") with { Price = 10m, EvidenceLabel = "Glass's guide" }]));

        Assert.Contains("unrecognized evidence label 'Glass's guide'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("use one of: official, reference, case, judgement.", refused.Message, StringComparison.Ordinal);
        Assert.Contains("justification", refused.Message, StringComparison.Ordinal);
        Assert.Equal(
            EstimateLineCodes.EvidenceLabels.Order(StringComparer.Ordinal),
            EstimateLineCodes.EvidenceLabelMeanings.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnUnrecognizedCodeIsRefusedNamingTheAcceptedCodes()
    {
        var definition = AssessmentVocabulary.Definitions[AssessmentVocabulary.LegalStatus];
        var refused = Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.ValidateAndNormalize(
                Request(new() { [AssessmentVocabulary.LegalStatus] = "unrecognized_code" })));

        Assert.Contains(
            "is not one of its accepted codes: " + string.Join(", ", definition.Codes!) + ".",
            refused.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptySaveIsRefused()
    {
        // An assessment save carries fields only; estimate lines change
        // through the repair spec commands.
        Assert.Throws<ArgumentException>(() =>
            AssessmentPolicy.ValidateAndNormalize(Request(new())));
    }

    [Fact]
    public void ReadinessNamesMissingRequirementsAndHonoursTheTbcMileageRule()
    {
        var empty = Projection([]);
        var readiness = AssessmentPolicy.EvaluateReadiness(empty);
        Assert.Contains(readiness, item => item.Requirement == "Vehicle type");
        // The repairer's VAT position is the Current repair spec's, and the
        // assessed date is the Case's Inspection date (#834).
        Assert.DoesNotContain(readiness, item => item.Requirement == "Repairer VAT answer");
        Assert.DoesNotContain(readiness, item => item.Requirement == "Assessed date");
        Assert.Contains(
            readiness,
            item => item.Requirement == "Inspection date"
                && item.Source == "Case record"
                && item.Field == CaseDataFieldNames.InspectionDate);

        // The year is the case record's own fact now, named beside the make
        // and the model rather than asked for again on the Vehicle section.
        Assert.Contains(
            readiness,
            item => item.Requirement == "Vehicle year" && item.Source == "Case record");
        Assert.DoesNotContain(readiness, item => item.Requirement == "Mileage source");

        // The report's mileage source is derived from the mileage's own
        // provenance, so a case with no mileage reads To be confirmed and the
        // odometer requirement is waived exactly as it was when staff typed it.
        Assert.DoesNotContain(readiness, item => item.Requirement == "Odometer reading");

        var recorded = Projection(
            [],
            new(null, null, null, "2012", 80_000, "miles", "owner", null, ReceivedOn, null, null, null, null));
        Assert.DoesNotContain(
            AssessmentPolicy.EvaluateReadiness(recorded),
            item => item.Requirement is "Odometer reading" or "Vehicle year");
    }

    [Fact]
    public void ContractRepairRequiresAnAgreedSum()
    {
        var missing = Projection([Field(AssessmentVocabulary.Outcome, "contract_repair")]);
        Assert.Contains(
            AssessmentPolicy.EvaluatePostReviewReadiness(missing),
            item => item.Requirement == "Agreed contract sum");

        var recorded = Projection(
            [
                Field(AssessmentVocabulary.Outcome, "contract_repair"),
                Field(AssessmentVocabulary.SettlementContractSum, "4500.00"),
            ]);
        Assert.DoesNotContain(
            AssessmentPolicy.EvaluatePostReviewReadiness(recorded),
            item => item.Requirement == "Agreed contract sum");
    }

    /// <summary>
    /// A recorded value is the Case's value whoever recorded it (operator, 25
    /// September 2026): there is no per-field review, so a value the
    /// Automation actor, the vehicle lookup or the original-report extraction
    /// recorded is never named as a blocker because of who recorded it.
    /// </summary>
    [Fact]
    public void ARecordedValueBlocksNothingWhoeverRecordedIt()
    {
        AssessmentFieldValue Recorded(string path, string value, string recorder) =>
            Field(path, value) with { RecordedByKind = ActorKind.Automation, RecordedBy = recorder };
        var projection = Projection(
        [
            Recorded(AssessmentVocabulary.VehicleCondition, "good", "pegasus-automation"),
            Recorded(AssessmentVocabulary.VehicleType, "car", "vehicle-lookup"),
            Recorded(AssessmentVocabulary.OriginalReportDate, "2026-09-01", "original-report-extraction"),
            Recorded(AssessmentVocabulary.OriginalReportAssessor, "A N Other", "original-report-extraction")
        ]);

        var readiness = AssessmentPolicy.EvaluateReadiness(projection);

        Assert.DoesNotContain(readiness, item => item.Requirement.Contains("review", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(readiness, item => item.Source.StartsWith("Recorded by", StringComparison.Ordinal));
        foreach (var field in projection.Fields)
        {
            Assert.DoesNotContain(readiness, item => item.Field == field.Path);
        }
    }

    /// <summary>
    /// Entry to Review proves only instruction and image completeness, so each
    /// Case fact the report prints is a post-Review blocker naming its Case
    /// field and the section that records it.
    /// The date instructions were received is the Case's received date, which
    /// every Case has, so it is never one of them.
    /// </summary>
    /// <summary>
    /// A one-off Case for a private customer has no claim number to print, so
    /// none is asked for; every other printed Case fact still is.
    /// </summary>
    [Fact]
    public void AOneOffForAPrivateCustomerIsReadyWithoutAClaimReference()
    {
        var oneOff = CompleteCaseOwned with { ClaimNumber = null, PrivateCustomer = true };

        Assert.DoesNotContain(
            AssessmentPolicy.EvaluatePostReviewReadiness(Projection([], oneOff)),
            item => item.Source == "Case record");

        var named = Assert.Single(
            AssessmentPolicy.EvaluatePostReviewReadiness(Projection([], oneOff with { ClaimantName = null })),
            item => item.Source == "Case record");
        Assert.Equal("Claimant name", named.Requirement);
    }

    [Theory]
    [InlineData(AssessmentVocabulary.DamageMarkers, "[]", true)]
    [InlineData(AssessmentVocabulary.Impacts, "[]", true)]
    [InlineData(AssessmentVocabulary.ImpactsSkipped, "false", true)]
    [InlineData(AssessmentVocabulary.ImpactsSkipped, "true", false)]
    [InlineData(AssessmentVocabulary.DamageMarkers, "[{\"x\":0.5,\"y\":0.1,\"r\":0.12}]", false)]
    [InlineData(AssessmentVocabulary.LegalStatus, "false", false)]
    [InlineData(AssessmentVocabulary.ReportDiscloseGuideSource, "false", true)]
    [InlineData(AssessmentVocabulary.ReportDiscloseGuideSource, "true", false)]
    [InlineData(AssessmentVocabulary.ReportValuationCommentary, "false", true)]
    [InlineData(AssessmentVocabulary.ReportIncludeUnrelatedDamage, "false", true)]
    [InlineData(AssessmentVocabulary.ReportIncludeUnrelatedDamage, "true", false)]
    [InlineData(AssessmentVocabulary.ReportFaoTheCourt, "true", true)]
    [InlineData(AssessmentVocabulary.ReportFaoTheCourt, "false", false)]
    [InlineData(AssessmentVocabulary.ReportIncludeStatementOfTruth, "true", true)]
    [InlineData(AssessmentVocabulary.ReportIncludeStatementOfTruth, "false", false)]
    [InlineData(AssessmentVocabulary.SettlementClaimantVatRegistered, "false", false)]
    public void OnlyWhatAnUntouchedControlPostsIsUnchosen(string path, string value, bool unchosen)
    {
        Assert.Equal(unchosen, AssessmentPolicy.IsUnchosen(path, value));
    }

    [Theory]
    [InlineData(CaseDataFieldNames.ClaimantName, "Claimant name", "the Claim section")]
    [InlineData(CaseDataFieldNames.ClaimNumber, "Claim reference", "the Case details section")]
    [InlineData(CaseDataFieldNames.IncidentDate, "Incident date", "the Case details section")]
    [InlineData(CaseDataFieldNames.VehicleRegistration, "Vehicle registration", "the Vehicle section")]
    [InlineData(CaseDataFieldNames.InspectionDate, "Inspection date", "the Inspection details section")]
    [InlineData(CaseDataFieldNames.InspectionAddress, "Inspection address", "the Inspection details section")]
    public void PostReviewReadinessNamesEachCaseFactTheReportPrints(
        string field, string requirement, string section)
    {
        Assert.DoesNotContain(
            AssessmentPolicy.EvaluatePostReviewReadiness(Projection([], CompleteCaseOwned)),
            item => item.Source == "Case record");

        var readiness = AssessmentPolicy.EvaluatePostReviewReadiness(
            Projection([], WithoutCaseFact(CompleteCaseOwned, field)));

        var named = Assert.Single(readiness, item => item.Source == "Case record");
        Assert.Equal(requirement, named.Requirement);
        Assert.Equal(field, named.Field);
        Assert.Contains(section, named.HowToResolve, StringComparison.Ordinal);

        // The vehicle make, model and year are Review-entry facts only.
        var noVehicleIdentity = Projection(
            [],
            CompleteCaseOwned with { Make = null, Model = null, Year = null });
        string?[] reviewEntryFacts =
        [
            CaseDataFieldNames.VehicleMake,
            CaseDataFieldNames.VehicleModel,
            CaseDataFieldNames.VehicleYear
        ];
        Assert.DoesNotContain(
            AssessmentPolicy.EvaluatePostReviewReadiness(noVehicleIdentity),
            item => item.Source == "Case record");
        Assert.Equal(
            reviewEntryFacts,
            AssessmentPolicy.EvaluateReadiness(noVehicleIdentity)
                .Where(item => item.Source == "Case record")
                .Select(item => item.Field));
    }

    /// <summary>
    /// The report prints the recorded category's accepted wording (operator,
    /// 26 September 2026), so readiness names the salvage category only when
    /// a total loss has none recorded.
    /// </summary>
    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("S")]
    [InlineData("N")]
    [InlineData("N/A")]
    public void ARecordedSalvageCategoryIsNotNamed(string category)
    {
        Assert.DoesNotContain(
            AssessmentPolicy.EvaluatePostReviewReadiness(Projection(TotalLoss(category))),
            item => item.Requirement == "Salvage category");

        var unrecorded = AssessmentPolicy.EvaluatePostReviewReadiness(
            Projection([Field(AssessmentVocabulary.Outcome, "total_loss")]));
        var salvage = Assert.Single(unrecorded, item => item.Requirement == "Salvage category");
        Assert.Equal(AssessmentVocabulary.SalvageCategory, salvage.Field);
    }

    [Fact]
    public void AnEmptyReportDateIsNeverARequirement()
    {
        // An empty Report date means the day the report is generated
        // (operator, 7 October 2026), so nothing asks for one.
        var undated = AssessmentPolicy.EvaluatePostReviewReadiness(Projection([]));

        Assert.DoesNotContain(undated, item => item.Field == AssessmentVocabulary.ReportDate);
    }

    /// <summary>
    /// The report prints the retail, trade and Engineer's values side by side,
    /// so each is named until entered, each on the Valuation section, and an
    /// entered one clears only its own (operator, 26 September 2026).
    /// </summary>
    [Fact]
    public void EachOfTheThreeValuesIsNamedUntilEnteredOnValuation()
    {
        var none = AssessmentPolicy.EvaluatePostReviewReadiness(Projection([]));
        foreach (var (path, requirement) in new[]
        {
            (AssessmentVocabulary.ValueRetail, "Retail value"),
            (AssessmentVocabulary.ValueTrade, "Trade value"),
            (AssessmentVocabulary.ValueEngineer, "Engineer's Value"),
        })
        {
            var blocker = Assert.Single(none, item => item.Field == path);
            Assert.Equal(requirement, blocker.Requirement);
            Assert.Equal("Enter it on the Valuation section.", blocker.HowToResolve);
        }

        var tradeOnly = AssessmentPolicy.EvaluatePostReviewReadiness(Projection(
            [Field(AssessmentVocabulary.ValueTrade, "4000.00")]));
        Assert.DoesNotContain(tradeOnly, item => item.Field == AssessmentVocabulary.ValueTrade);
        Assert.Contains(tradeOnly, item => item.Field == AssessmentVocabulary.ValueRetail);
        Assert.Contains(tradeOnly, item => item.Field == AssessmentVocabulary.ValueEngineer);
    }

    /// <summary>
    /// An AI market research card has no Trade, so the report does not
    /// need one when that card is the basis; its Retail is still needed, and a
    /// guide basis with no Trade still names it.
    /// </summary>
    [Fact]
    public void TradeIsNotNamedWhenTheBasisIsAiMarketResearch()
    {
        var research = AssessmentPolicy.EvaluatePostReviewReadiness(Projection(
            [Field(AssessmentVocabulary.ValueFromMarketResearch, "true")]));
        Assert.DoesNotContain(research, item => item.Field == AssessmentVocabulary.ValueTrade);
        Assert.Contains(research, item => item.Field == AssessmentVocabulary.ValueRetail);

        var guide = AssessmentPolicy.EvaluatePostReviewReadiness(Projection(
            [Field(AssessmentVocabulary.ValueFromMarketResearch, "false")]));
        Assert.Contains(guide, item => item.Field == AssessmentVocabulary.ValueTrade);
    }

    /// <summary>
    /// A blocker identifies exactly which field or material it names,
    /// so the Case page can send the operator to the section that clears it
    /// without reading requirement text.
    /// </summary>
    [Fact]
    public void EveryReadinessItemNamesItsField()
    {
        var projection = Projection(
            [Field(AssessmentVocabulary.LegalStatus, "unroadworthy")],
            NoCaseFacts);

        var readiness = AssessmentPolicy.EvaluateReadiness(projection);

        Assert.All(readiness, item => Assert.True(
            item.Field is not null,
            $"'{item.Requirement}' names no field."));
        Assert.Equal(
            CaseDataFieldNames.VehicleRegistration,
            Assert.Single(readiness, item => item.Requirement == "Vehicle registration").Field);
        Assert.Equal(
            AssessmentVocabulary.UnroadworthyReason,
            Assert.Single(readiness, item => item.Requirement == "Unroadworthy reason").Field);
    }

    /// <summary>
    /// Each resolution names a section the Case page has.
    /// </summary>
    [Fact]
    public void ReadinessResolutionsNameTheLiveCaseSections()
    {
        CaseAssessmentProjection[] projections =
        [
            Projection([], NoCaseFacts),
            Projection([Field(AssessmentVocabulary.LegalStatus, "unroadworthy")]),
            Projection([Field(AssessmentVocabulary.Outcome, "total_loss")]),
            Projection([Field(AssessmentVocabulary.Outcome, "contract_repair")]),
        ];
        var items = projections.SelectMany(AssessmentPolicy.EvaluateReadiness).ToArray();

        string HowToResolve(string requirement) =>
            items.First(item => item.Requirement == requirement).HowToResolve;

        Assert.Equal("Record it on the Vehicle section.", HowToResolve("Vehicle type"));
        Assert.Equal("Record it on the Fee tab of the Report section.", HowToResolve("Agreed fee"));
        Assert.Equal("Record it on the Inspection details section.", HowToResolve("Inspection date"));

        // Every conditional blocker was reached.
        Assert.Contains(items, item => item.Requirement == "Inspection address");
        Assert.Contains(items, item => item.Requirement == "Unroadworthy reason");
        Assert.Contains(items, item => item.Requirement == "Salvage category");
        Assert.Contains(items, item => item.Requirement == "Agreed contract sum");
    }

    private static SaveAssessmentRequest Request(
        Dictionary<string, string?>? fields = null,
        ActionActor? actor = null) => new(
        Guid.NewGuid(),
        0,
        actor ?? Automation,
        "mcp:test-operation",
        "Test save",
        "lease-token",
        fields ?? new Dictionary<string, string?>(StringComparer.Ordinal));

    private static EstimateLineInput Line(string type) =>
        new(type, null, "Test line", null, null, false, null, null, null, null);

    private static string FindingValue(AssessmentFieldDefinition definition) => definition.Type switch
    {
        AssessmentFieldType.Text => "value",
        AssessmentFieldType.Enumerated => definition.Codes![0],
        AssessmentFieldType.WholeNumber => "1",
        AssessmentFieldType.Money => "1.00",
        AssessmentFieldType.Flag => "true",
        AssessmentFieldType.Date => "2026-09-03",
        AssessmentFieldType.Json => "[]",
        _ => throw new ArgumentOutOfRangeException(nameof(definition))
    };

    private static AssessmentFieldValue Field(string path, string value) => new(
        path,
        value,
        ActorKind.Staff,
        "staff",
        DateTimeOffset.UtcNow);

    private static AssessmentFieldValue[] TotalLoss(string category) =>
    [
        Field(AssessmentVocabulary.Outcome, "total_loss"),
        Field(AssessmentVocabulary.SalvageCategory, category),
        Field(AssessmentVocabulary.SalvageValue, "500.00")
    ];

    /// <summary>The Case's received date, which every Case has.</summary>
    private static readonly DateOnly ReceivedOn = new(2026, 8, 2);

    /// <summary>A Case record with nothing recorded beyond its received date.</summary>
    private static readonly AssessmentCaseOwnedData NoCaseFacts =
        new(null, null, null, null, null, null, "tbc", null, ReceivedOn, null, null, null, null);

    /// <summary>A Case record holding every fact the report prints.</summary>
    private static readonly AssessmentCaseOwnedData CompleteCaseOwned = new(
        "AB12CDE", "Ford", "Focus", "2012", 80_000, "miles", "owner",
        new DateOnly(2026, 8, 1), ReceivedOn, "Image Based Assessment",
        new DateOnly(2026, 8, 3), "Alex Example", "P-100");

    /// <summary>
    /// <paramref name="owned"/> without the one printed Case fact named by its
    /// Case field.
    /// </summary>
    private static AssessmentCaseOwnedData WithoutCaseFact(AssessmentCaseOwnedData owned, string field) => field switch
    {
        CaseDataFieldNames.ClaimantName => owned with { ClaimantName = null },
        CaseDataFieldNames.ClaimNumber => owned with { ClaimNumber = null },
        CaseDataFieldNames.IncidentDate => owned with { IncidentDate = null },
        CaseDataFieldNames.VehicleRegistration => owned with { Registration = null },
        CaseDataFieldNames.InspectionDate => owned with { InspectionDate = null },
        CaseDataFieldNames.InspectionAddress => owned with { InspectionAddress = null },
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "Not a Case fact the report prints.")
    };

    private static CaseAssessmentProjection Projection(
        IReadOnlyList<AssessmentFieldValue> fields,
        AssessmentCaseOwnedData? caseOwned = null,
        IReadOnlyList<CaseEstimateLineRecord>? lines = null) => new(
        Guid.NewGuid(),
        "CE-QDOS-31-00001",
        0,
        CaseLifecycleState.Review,
        null,
        fields,
        lines ?? [],
        caseOwned ?? NoCaseFacts);
}
