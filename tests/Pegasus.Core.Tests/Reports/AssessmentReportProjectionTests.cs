using System.Globalization;
using System.Security.Cryptography;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Reports;

public sealed class AssessmentReportProjectionTests
{
    private static readonly DateTimeOffset RecordedAtUtc = new(2026, 8, 3, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CompleteInputProjectsToARenderableSnapshot()
    {
        var result = AssessmentReportProjection.Project(ReadyInput());

        Assert.True(result.IsReady);
        Assert.Empty(result.Reasons);
        var snapshot = result.Snapshot!;
        Assert.Equal("CE-100", snapshot.OurReference);
        // The claimant, the claim reference and the dates are the Case's own
        // facts: instructions were received on the Case's received date, and
        // the damage was assessed on its Inspection date.
        Assert.Equal("P-100", snapshot.YourReference);
        Assert.Equal("Alex Example", snapshot.ClaimantName);
        Assert.Equal(new DateOnly(2026, 8, 2), snapshot.InstructionsReceived);
        Assert.Equal(new DateOnly(2026, 8, 3), snapshot.Assessed);
        // The adoption's basis retail and trade.
        Assert.Equal(5000m, snapshot.RetailValue);
        Assert.Equal(4000m, snapshot.TradeValue);
        Assert.Equal(["Approved Principal"], snapshot.ReportFor);
        Assert.Equal("PK12TMZ", snapshot.Vehicle.Registration);
        Assert.Equal("image_based", snapshot.AssessmentMethod);
        Assert.Equal(["Door skin"], snapshot.NewParts);
        Assert.Equal(["Nearside door"], snapshot.Repairs);
        Assert.Equal(["Blend nearside wing"], snapshot.Operations);
        // The vehicle facts the template prints, as recorded. The Case also
        // records a transmission, colour, body, expiry dates, airbags, tyres,
        // belts and settlement facts, and the report carries none of them.
        Assert.Equal(
            new ReportVehicle(
                "PK12TMZ", "Ford", "Focus", "2012", "good", "80,000 miles", "online_data",
                "VIN12345", "1600", "Petrol"),
            snapshot.Vehicle);
        // The impacts staff entered, and the marker as drawn (v46).
        Assert.Equal(new ReportImpact("moderate", "right_rear"), Assert.Single(snapshot.Damage.Impacts));
        Assert.Equal(new DamageDisc(0.86, 0.86, 0.1), Assert.Single(snapshot.Damage.Markers));
        Assert.Equal("Door scratch", snapshot.Damage.Unrelated);
        Assert.Equal(DamagePlanGeometry.Car, snapshot.Damage.Profile);
        // Only a contract repair carries an agreed sum.
        Assert.Equal(new ReportSettlement(), snapshot.Settlement);
        Assert.Equal("Ed Mawdsley", snapshot.Signatory.PrintedName);
        Assert.Equal("ATA VDA AQP", snapshot.Signatory.Qualifications);
        Assert.Single(snapshot.Photos);
        Assert.Single(snapshot.Sources);

        // A ready snapshot must also satisfy the renderer's own gate.
        snapshot.Validate();
    }

    /// <summary>
    /// An unroadworthy vehicle's report carries the reason and says the
    /// vehicle is unroadworthy. Its temporary repairs are recorded on the Case
    /// and printed nowhere.
    /// </summary>
    /// <summary>
    /// The report marks the damage on the recorded vehicle's drawing (28
    /// September 2026): a van on the van, a motorcycle or scooter on the
    /// motorbike, anything else on the car.
    /// </summary>
    [Theory]
    [InlineData("van", DamagePlanGeometry.Van)]
    [InlineData("motorcycle", DamagePlanGeometry.Motorbike)]
    [InlineData("scooter", DamagePlanGeometry.Motorbike)]
    [InlineData("caravan", DamagePlanGeometry.Car)]
    public void TheDamageIsDrawnOnTheRecordedVehicle(string vehicleType, string profile)
    {
        var input = ReadyInput();
        var fields = ReplaceField(input.Assessment.Fields, AssessmentVocabulary.VehicleType, vehicleType);

        var snapshot = AssessmentReportProjection.Project(
            input with { Assessment = input.Assessment with { Fields = fields } }).Snapshot!;

        Assert.Equal(profile, snapshot.Damage.Profile);
    }

    [Fact]
    public void AnUnroadworthyVehicleCarriesItsReason()
    {
        var input = ReadyInput();
        AssessmentFieldValue[] fields =
        [
            .. ReplaceField(input.Assessment.Fields, AssessmentVocabulary.LegalStatus, "unroadworthy"),
            Field(AssessmentVocabulary.UnroadworthyReason, "Brake line severed"),
        ];

        var result = AssessmentReportProjection.Project(
            input with { Assessment = input.Assessment with { Fields = fields } });

        Assert.True(result.IsReady);
        var snapshot = result.Snapshot!;
        Assert.True(snapshot.IsUnroadworthy);
        Assert.Equal("Brake line severed", snapshot.UnroadworthyReason);
        Assert.Equal(AssessmentReportProjection.Project(input).Snapshot!.Vehicle, snapshot.Vehicle);
        snapshot.Validate();
    }

    /// <summary>
    /// An AI market research basis carries no Trade, so the report
    /// projects without one and prints no Trade Value row.
    /// </summary>
    [Fact]
    public void AMarketResearchBasisProjectsWithoutATradeValue()
    {
        var input = ReadyInput();
        AssessmentFieldValue[] fields =
        [
            .. input.Assessment.Fields.Where(field => field.Path != AssessmentVocabulary.ValueTrade),
            Field(AssessmentVocabulary.ValueFromMarketResearch, "true"),
        ];

        var result = AssessmentReportProjection.Project(
            input with { Assessment = input.Assessment with { Fields = fields } });

        Assert.True(result.IsReady);
        var snapshot = result.Snapshot!;
        Assert.Null(snapshot.TradeValue);
        snapshot.Validate();
        Assert.DoesNotContain(
            AssessmentReportWording.VehicleData(snapshot), row => row.Label == "Trade Value");
    }

    /// <summary>
    /// The Damage section's Incident narrative is the Nature of Incident block
    /// the report prints (operator, 24 September 2026): the sentences composed
    /// from the impacts staff entered, or the Engineer's own wording, whether
    /// or not the report can yet be projected.
    /// </summary>
    [Fact]
    public void TheIncidentNarrativeIsTheNatureOfIncidentBlockTheReportPrints()
    {
        // The template's sentence (Sample - Total Loss Report.pdf, page 2).
        const string composed = "The vehicle has suffered moderate collision/impact damage to the right rear.";
        const string worded = "The vehicle was struck from behind.";
        var input = ReadyInput();

        Assert.Equal(composed, ReportWordingComposition.NatureOfIncidentOf(input));
        Assert.Equal(composed, PrintedNatureOfIncident(input));

        var engineerWording = input with
        {
            Wording = [new(ReportWordingComposition.NatureOfIncident, null, worded, null)]
        };
        Assert.Equal(worded, ReportWordingComposition.NatureOfIncidentOf(engineerWording));
        Assert.Equal(worded, PrintedNatureOfIncident(engineerWording));
        Assert.False(ReportWordingComposition.NatureOfIncidentIsWorded(input));
        Assert.True(ReportWordingComposition.NatureOfIncidentIsWorded(engineerWording));

        // A Case the report cannot yet be projected for reads the same narrative.
        var unsigned = input with { Signatory = null };
        Assert.False(AssessmentReportProjection.Project(unsigned).IsReady);
        Assert.Equal(composed, ReportWordingComposition.NatureOfIncidentOf(unsigned));

        // No impact and no wording of the Engineer's: no narrative. The report
        // names Impacts until Skip impacts is ticked, and a skipped Case offers
        // no Nature of Incident (v46 G; v47).
        var noImpact = WithImpacts(input, null);
        Assert.Null(ReportWordingComposition.NatureOfIncidentOf(noImpact));
        AssertNotReady(AssessmentReportProjection.Project(noImpact), "Impacts");
        var projected = AssessmentReportProjection.Project(WithSkip(noImpact, "true"));
        Assert.True(projected.IsReady);
        Assert.DoesNotContain(projected.Snapshot!.PrintedWording, block => block.Key == ReportWordingComposition.NatureOfIncident);
    }

    /// <summary>
    /// Several impacts read the same on the Damage section and on the report:
    /// a separate sentence for each, one to a line, in the order staff entered
    /// them (v46 A and A2, operator, 3 November 2026). An impact missing its
    /// severity or its location is left out (v46 G2), and its note never
    /// prints. Impact Magnitude names the same impacts.
    /// </summary>
    [Fact]
    public void EachImpactIsItsOwnSentenceOnTheCaseAndOnTheReport()
    {
        const string composed =
            "The vehicle has suffered light collision/impact damage to the front.\n"
            + "The vehicle has suffered heavy collision/impact damage to the right rear.";
        var input = WithImpacts(
            ReadyInput(),
            "[{\"severity\":\"light\",\"location\":\"front\",\"note\":\"Bonnet\"},"
            + "{\"severity\":\"moderate\",\"location\":\"\",\"note\":\"Not yet placed\"},"
            + "{\"severity\":\"heavy\",\"location\":\"right_rear\",\"note\":\"Quarter\"}]");

        Assert.Equal(composed, ReportWordingComposition.NatureOfIncidentOf(input));
        Assert.Equal(composed, PrintedNatureOfIncident(input));
        Assert.Equal(composed, ReportWordingComposition.NatureOfIncidentOf(input with { Signatory = null }));
        var snapshot = AssessmentReportProjection.Project(input).Snapshot!;
        Assert.Equal([new ReportImpact("light", "front"), new ReportImpact("heavy", "right_rear")], snapshot.Damage.Impacts);
        Assert.Equal(
            "Light — front\nHeavy — right rear",
            AssessmentReportWording.VehicleDetails(snapshot).Single(row => row.Label == "Impact Magnitude").Value);
    }

    /// <summary>
    /// The Principal's own invoice's facts reach the snapshot as the source
    /// loaded them, and a Principal with none freezes none.
    /// </summary>
    [Fact]
    public void ThePrincipalsInvoiceFactsReachTheSnapshotAsLoaded()
    {
        var invoice = new UlaInvoiceSnapshot(
            ["United Legal Assistance", "Southport PR9 0AE"], ["Alex Example"], "FORD FOCUS", "GB 1", "30 days");

        Assert.Null(AssessmentReportProjection.Project(ReadyInput()).Snapshot!.PrincipalInvoice);
        Assert.Same(
            invoice,
            AssessmentReportProjection.Project(ReadyInput() with { PrincipalInvoice = invoice }).Snapshot!.PrincipalInvoice);
    }

    /// <summary>
    /// An initial report is marked on its snapshot and carries no invoice,
    /// whatever the Principal's setting loaded; the mark is stored only when
    /// set, so every other snapshot keeps the bytes it had.
    /// </summary>
    [Fact]
    public void AnInitialReportIsMarkedAndCarriesNoInvoice()
    {
        var invoice = new UlaInvoiceSnapshot(
            ["United Legal Assistance", "Southport PR9 0AE"], ["Alex Example"], "FORD FOCUS", "GB 1", "30 days");
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);

        var real = AssessmentReportProjection.Project(ReadyInput() with { PrincipalInvoice = invoice }).Snapshot!;
        var initial = AssessmentReportProjection.Project(
            ReadyInput() with { PrincipalInvoice = invoice, InitialReport = true }).Snapshot!;

        Assert.False(real.InitialReport);
        Assert.Same(invoice, real.PrincipalInvoice);
        Assert.True(initial.InitialReport);
        Assert.Null(initial.PrincipalInvoice);
        Assert.False(UlaInvoiceCalculation.IsDue(initial));
        var realJson = System.Text.Json.JsonSerializer.Serialize(real, options);
        Assert.DoesNotContain("initialReport", realJson, StringComparison.Ordinal);
        var initialJson = System.Text.Json.JsonSerializer.Serialize(initial, options);
        Assert.Contains("\"initialReport\":true", initialJson, StringComparison.Ordinal);
        // The mark is the only thing it adds to the stored bytes.
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(initial with { InitialReport = false }, options),
            initialJson.Replace(",\"initialReport\":true", string.Empty, StringComparison.Ordinal));
    }

    /// <summary>
    /// The markers are the report's picture only: they reach the snapshot as
    /// discs and name no impact (v46).
    /// </summary>
    [Fact]
    public void TheMarkersReachTheReportAsDiscs()
    {
        var snapshot = AssessmentReportProjection.Project(ReadyInput()).Snapshot!;

        Assert.Equal([new DamageDisc(0.86, 0.86, 0.1)], snapshot.Damage.Markers);
    }

    /// <summary>
    /// The report needs an impact or the deliberate Skip impacts (v47 item A). A row missing its severity or
    /// location is not an impact, and an unticked skip is no skip.
    /// </summary>
    [Fact]
    public void TheReportNeedsAnImpactOrADeliberateSkip()
    {
        Assert.True(AssessmentReportProjection.Project(ReadyInput()).IsReady);

        var noImpact = WithImpacts(ReadyInput(), null);
        var reason = AssertNotReady(AssessmentReportProjection.Project(noImpact), "Impacts");
        Assert.Equal("Assessment record", reason.Source);
        Assert.Equal("No impact is entered.", reason.WhyOutstanding);
        Assert.Equal("Enter an impact, or tick Skip impacts, on the Damage section.", reason.HowToResolve);
        Assert.Equal(AssessmentVocabulary.Impacts, reason.Field);

        AssertNotReady(
            AssessmentReportProjection.Project(WithImpacts(
                ReadyInput(), "[{\"severity\":\"moderate\",\"location\":\"\",\"note\":\"Not yet placed\"}]")),
            "Impacts");
        AssertNotReady(AssessmentReportProjection.Project(WithSkip(noImpact, "false")), "Impacts");
        Assert.True(AssessmentReportProjection.Project(WithSkip(noImpact, "true")).IsReady);
    }

    /// <summary>
    /// The damage markers are always required: a Case with none names Damage markers whether or not Skip
    /// impacts is ticked, and markers beside a skip are a ready Case.
    /// </summary>
    [Fact]
    public void TheReportAlwaysNeedsADamageMarker()
    {
        var noMarkers = WithMarkers(ReadyInput(), null);
        var reason = AssertNotReady(AssessmentReportProjection.Project(noMarkers), "Damage markers");
        Assert.Equal("Assessment record", reason.Source);
        Assert.Equal("No damage marker is drawn.", reason.WhyOutstanding);
        Assert.Equal("Draw a marker on the plan on the Damage section.", reason.HowToResolve);
        Assert.Equal(AssessmentVocabulary.DamageMarkers, reason.Field);
        AssertNotReady(AssessmentReportProjection.Project(WithMarkers(ReadyInput(), "[]")), "Damage markers");

        var skippedWithoutMarkers = WithSkip(WithImpacts(noMarkers, null), "true");
        var skippedReason = AssertNotReady(AssessmentReportProjection.Project(skippedWithoutMarkers), "Damage markers");
        Assert.Equal(AssessmentVocabulary.DamageMarkers, skippedReason.Field);

        var skippedWithMarkers = WithSkip(WithImpacts(ReadyInput(), null), "true");
        Assert.True(AssessmentReportProjection.Project(skippedWithMarkers).IsReady);
    }

    private static AssessmentReportProjectionInput WithMarkers(AssessmentReportProjectionInput input, string? markers) =>
        input with
        {
            Assessment = input.Assessment with
            {
                Fields =
                [
                    .. input.Assessment.Fields.Where(field => field.Path != AssessmentVocabulary.DamageMarkers),
                    .. markers is null ? Array.Empty<AssessmentFieldValue>() : [Field(AssessmentVocabulary.DamageMarkers, markers)],
                ]
            }
        };

    private static AssessmentReportProjectionInput WithSkip(AssessmentReportProjectionInput input, string skipped) =>
        input with
        {
            Assessment = input.Assessment with
            {
                Fields =
                [
                    .. input.Assessment.Fields.Where(field => field.Path != AssessmentVocabulary.ImpactsSkipped),
                    Field(AssessmentVocabulary.ImpactsSkipped, skipped),
                ]
            }
        };

    private static AssessmentReportProjectionInput WithImpacts(AssessmentReportProjectionInput input, string? impacts) =>
        input with
        {
            Assessment = input.Assessment with
            {
                Fields =
                [
                    .. input.Assessment.Fields.Where(field => field.Path != AssessmentVocabulary.Impacts),
                    .. impacts is null ? Array.Empty<AssessmentFieldValue>() : [Field(AssessmentVocabulary.Impacts, impacts)],
                ]
            }
        };

    /// <summary>
    /// A Case with no mileage prints the template's word for it
    /// (DESIGN_SPEC.md line 90: a missing value renders as "TBC").
    /// </summary>
    [Fact]
    public void AVehicleWithNoMileagePrintsTheTemplatesWordForIt()
    {
        var input = ReadyInput();

        var snapshot = AssessmentReportProjection.Project(input with
        {
            Assessment = input.Assessment with
            {
                CaseOwned = input.Assessment.CaseOwned with
                {
                    Mileage = null,
                    MileageUnit = null,
                    MileageSource = "tbc",
                }
            }
        }).Snapshot!;

        Assert.Equal("TBC", snapshot.Vehicle.MileageDescription);
        Assert.Equal("tbc", snapshot.Vehicle.MileageSource);
    }

    /// <summary>
    /// "Engineer's Value applied." is what the Case save records when a
    /// calculated value is applied. It is a message for the screen, in neither
    /// the template nor the manager's case page, so it is never the report's
    /// valuation commentary; the Engineer's own commentary is.
    /// </summary>
    [Fact]
    public void TheCaseSavesOwnReasonIsNeverTheValuationCommentary()
    {
        var assessment = ReadyInput().Assessment;

        Assert.Equal("Engineer's Value applied.", ValuationCalculationPolicy.AppliedReason);
        Assert.Null(AssessmentReportProjection.ValuationCommentaryOf(
            assessment, ValuationCalculationPolicy.AppliedReason));
        Assert.Null(AssessmentReportProjection.ValuationCommentaryOf(
            assessment, "  " + ValuationCalculationPolicy.AppliedReason + " "));

        var written = assessment with
        {
            Fields =
            [
                .. assessment.Fields,
                Field(AssessmentVocabulary.ReportValuationCommentaryText, "Low mileage for its age."),
            ]
        };
        Assert.Equal(
            "Low mileage for its age.",
            AssessmentReportProjection.ValuationCommentaryOf(written, ValuationCalculationPolicy.AppliedReason));
    }

    [Theory]
    [InlineData(true, ValuationSource.Glasses, true)]
    [InlineData(true, ValuationSource.Cazana, false)]
    [InlineData(false, ValuationSource.Glasses, false)]
    public void TheCaseReadsTheStatementOfTruthTheReportPrints(
        bool disclose, ValuationSource guide, bool namesGlasses)
    {
        var ready = ReadyInput();
        var input = ready with
        {
            Assessment = ready.Assessment with
            {
                Fields =
                [
                    .. ready.Assessment.Fields,
                    Field(AssessmentVocabulary.ReportDiscloseGuideSource, disclose ? "true" : "false"),
                ]
            },
            Guides = new ReportGuideSources([guide]),
        };

        var parts = AssessmentReportContract.StatementPartsOf(input);
        var printed = AssessmentReportProjection.Project(input).Snapshot!.StatementOfTruth;

        // The Case's read-only block (v45 D, I) shows the parts the report prints:
        // the court declarations, the guide sentence where a Glass's guide was
        // used, and the two closing paragraphs.
        Assert.Equal([AssessmentReportContract.StatementOfTruth1, AssessmentReportContract.StatementOfTruth2], parts.Court);
        Assert.Equal([AssessmentReportContract.StatementOfTruth3, AssessmentReportContract.StatementOfTruth4], parts.Closing);
        Assert.Equal(guide == ValuationSource.Glasses, parts.Guide == AssessmentReportContract.StatementOfTruthGuide);
        Assert.Equal(namesGlasses, printed.Contains(AssessmentReportContract.StatementOfTruthGuide));
        var expected = new List<string>(parts.Court);
        if (namesGlasses)
        {
            expected.Add(parts.Guide!);
        }
        expected.AddRange(parts.Closing);
        Assert.Equal(expected, printed);
        // The Case shows it before a report can be projected.
        var unprojected = AssessmentReportContract.StatementPartsOf(input with { Signatory = null });
        Assert.Equal(parts.Court, unprojected.Court);
        Assert.Equal(parts.Guide, unprojected.Guide);
        Assert.Equal(parts.Closing, unprojected.Closing);
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    public void MileageUsesEnGbFormattingRegardlessOfAmbientCulture(string cultureName)
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

            var snapshot = AssessmentReportProjection.Project(ReadyInput()).Snapshot!;

            Assert.Equal("80,000 miles", snapshot.Vehicle.MileageDescription);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    /// <summary>
    /// Entry to Review proves only instruction and image completeness, so each
    /// Case fact the report prints is named before anything is projected. The
    /// vehicle make, model and year are left to the Review-entry rail, and a
    /// missing mileage prints as TBC, so none of them is named.
    /// </summary>
    [Fact]
    public void EveryCaseFactTheReportPrintsIsANamedBlocker()
    {
        var input = ReadyInput();
        var assessment = input.Assessment with
        {
            CaseOwned = input.Assessment.CaseOwned with
            {
                Registration = null,
                Make = null,
                Model = null,
                Year = null,
                Mileage = null,
                MileageUnit = null,
                MileageSource = "tbc",
                IncidentDate = null,
                InspectionAddress = null,
                InspectionDate = null
            }
        };

        var result = AssessmentReportProjection.Prepare(
            assessment,
            input.CurrentEstimate,
            input.Signatory);

        string[] printed = ["Vehicle registration", "Incident date", "Inspection address", "Inspection date"];
        Assert.False(result.CanGenerate);
        Assert.Equal(
            printed.Order(StringComparer.Ordinal),
            result.Reasons.Select(reason => reason.Requirement).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// A Review Case can lack a fact the report prints, so the projection
    /// names it as ordinary casework rather than throwing for the error page.
    /// </summary>
    [Theory]
    [InlineData(CaseDataFieldNames.ClaimantName, "Claimant name")]
    [InlineData(CaseDataFieldNames.ClaimNumber, "Claim reference")]
    [InlineData(CaseDataFieldNames.IncidentDate, "Incident date")]
    [InlineData(CaseDataFieldNames.VehicleRegistration, "Vehicle registration")]
    [InlineData(CaseDataFieldNames.InspectionDate, "Inspection date")]
    [InlineData(CaseDataFieldNames.InspectionAddress, "Inspection address")]
    public void AMissingPrintedCaseFactIsNotReadyAndNeverThrows(string field, string requirement)
    {
        var input = ReadyInput();

        var result = AssessmentReportProjection.Project(input with
        {
            Assessment = input.Assessment with
            {
                CaseOwned = WithoutCaseFact(input.Assessment.CaseOwned, field)
            }
        });

        var reason = AssertNotReady(result, requirement);
        Assert.Equal(field, reason.Field);
    }

    /// <summary>
    /// A one-off Case for a private customer projects without a claim number:
    /// the snapshot carries no Your Ref and the renderer accepts it; a claim
    /// number that was recorded still prints.
    /// </summary>
    [Fact]
    public void AOneOffForAPrivateCustomerProjectsWithoutAYourRef()
    {
        var input = ReadyInput();
        var oneOff = input with
        {
            Assessment = input.Assessment with
            {
                CaseOwned = input.Assessment.CaseOwned with { ClaimNumber = null, PrivateCustomer = true }
            }
        };

        var result = AssessmentReportProjection.Project(oneOff);

        Assert.True(result.IsReady);
        Assert.Null(result.Snapshot!.YourReference);
        result.Snapshot.Validate();
        Assert.Equal(
            ["Date:", "Our Ref:"],
            AssessmentReportWording.References(result.Snapshot).Select(row => row.Label));

        var withClaimNumber = AssessmentReportProjection.Project(oneOff with
        {
            Assessment = oneOff.Assessment with
            {
                CaseOwned = oneOff.Assessment.CaseOwned with { ClaimNumber = "P-100" }
            }
        });
        Assert.Equal("P-100", withClaimNumber.Snapshot!.YourReference);
    }

    /// <summary>
    /// Every Case is an Image Based Assessment, so the report carries
    /// Desktop Assessment whatever Inspect at holds, and prints that: a place,
    /// or the words themselves.
    /// </summary>
    [Theory]
    [InlineData("Image Based Assessment")]
    [InlineData("1 Test Street, London")]
    public void EveryReportIsImageBasedAndPrintsWhatInspectAtHolds(string inspectAt)
    {
        var input = ReadyInput();

        var result = AssessmentReportProjection.Project(input with
        {
            Assessment = input.Assessment with
            {
                CaseOwned = input.Assessment.CaseOwned with { InspectionAddress = inspectAt }
            }
        });

        Assert.True(result.IsReady);
        var snapshot = result.Snapshot!;
        Assert.Equal("image_based", snapshot.AssessmentMethod);
        Assert.True(snapshot.IsImageBased);
        Assert.Equal(inspectAt, snapshot.LocationAddress);
        Assert.Contains($"Vehicle located at: {inspectAt}.", AssessmentReportWording.Introduction(snapshot), StringComparison.Ordinal);
    }

    [Fact]
    public void MissingSignOffEngineerIsNotReady()
    {
        var result = AssessmentReportProjection.Project(ReadyInput() with { Signatory = null });

        AssertNotReady(result, "Sign-off Engineer");
    }

    [Theory]
    [InlineData("", true, "image/png")]
    [InlineData("Ed Mawdsley", false, "image/png")]
    [InlineData("Ed Mawdsley", true, "image/gif")]
    public void IncompleteSignOffEngineerIsNotReady(
        string printedName,
        bool hasSignature,
        string contentType)
    {
        var result = AssessmentReportProjection.Project(ReadyInput() with
        {
            Signatory = new ReportSignatory(
                printedName,
                "ATA VDA AQP",
                hasSignature ? [1, 2, 3] : [],
                contentType),
        });

        AssertNotReady(result, "Sign-off Engineer");
    }

    [Fact]
    public void BlankQualificationsAreRetainedAsAbsent()
    {
        var result = AssessmentReportProjection.Project(ReadyInput() with
        {
            Signatory = new ReportSignatory("Neil O'Reilly", " ", [1, 2, 3], "image/png"),
        });

        Assert.True(result.IsReady);
        Assert.Equal("Neil O'Reilly", result.Snapshot!.Signatory.PrintedName);
        Assert.Null(result.Snapshot.Signatory.Qualifications);
    }

    /// <summary>
    /// The report's Repairs Required list reads repair lines only, as the
    /// Case page's list does; an R&amp;I line is on no report list.
    /// </summary>
    [Fact]
    public void AnRAndILineIsLeftOffTheReport()
    {
        var estimate = ReadyCurrentEstimate();
        var result = AssessmentReportProjection.Project(ReadyInput() with
        {
            CurrentEstimate = estimate with { Lines = [.. estimate.Lines, Line(4, "rnr", "Front bumper cover")] },
        });

        var snapshot = result.Snapshot!;
        Assert.Equal(["Nearside door"], snapshot.Repairs);
        Assert.DoesNotContain("Front bumper cover", snapshot.NewParts);
        Assert.DoesNotContain("Front bumper cover", snapshot.Repairs);
        Assert.DoesNotContain("Front bumper cover", snapshot.Operations);
    }

    [Fact]
    public void ACurrentRepairSpecWithNoLinesIsNotReady()
    {
        // Taking a spec into use no longer needs lines, so report readiness
        // names the empty Current spec instead.
        var result = AssessmentReportProjection.Project(
            ReadyInput() with { CurrentEstimate = ReadyCurrentEstimate() with { Lines = [] } });

        var reason = AssertNotReady(result, AssessmentReportProjection.RepairCostRequirement);
        Assert.Equal(CaseReportReadiness.CurrentEstimateEmpty, reason);
    }

    [Fact]
    public void MissingRepairCostsIsNotReadyNamingTheAcceptedFormulaGap()
    {
        // There is no hand-typed cost path: without a Current repair spec the
        // draft fails closed with generation's own item for it.
        var result = AssessmentReportProjection.Project(ReadyInput() with { CurrentEstimate = null });

        var reason = AssertNotReady(result, AssessmentReportProjection.RepairCostRequirement);
        Assert.Equal(CaseReportReadiness.CurrentEstimateMissing, reason);
    }

    [Fact]
    public void ContractRepairWithoutASumIsNotReady()
    {
        var input = ReadyInput();
        var contractFields = input.Assessment.Fields
            .Select(field => field.Path == AssessmentVocabulary.Outcome
                ? field with { Value = "contract_repair" }
                : field)
            .ToArray();

        var missing = AssessmentReportProjection.Project(
            input with { Assessment = input.Assessment with { Fields = contractFields } });
        AssertNotReady(missing, "Agreed contract sum");

        var recorded = AssessmentReportProjection.Project(
            input with
            {
                Assessment = input.Assessment with
                {
                    Fields = contractFields.Append(
                        Field(AssessmentVocabulary.SettlementContractSum, "4500.00")).ToArray(),
                },
            });
        Assert.True(recorded.IsReady);
        Assert.Equal(4500m, recorded.Snapshot!.Settlement.ContractSum);
    }

    [Fact]
    public void TheCurrentEstimateSuppliesTheCanonicalBreakdownAndTheLists()
    {
        var estimate = CurrentEstimate(new("Repairer", 45m, 15m, 5m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)), materials: 60m);
        var input = ReadyInput() with { CurrentEstimate = estimate };

        var result = AssessmentReportProjection.Project(input);

        Assert.Empty(result.Reasons);
        var totals = EstimateTotals.Compute(estimate);
        var costs = result.Snapshot!.Costs;
        Assert.Equal(45m, costs.HourlyRate);
        Assert.Equal(3m, costs.LabourHours);
        Assert.Equal(2.5m, costs.PaintHours);
        // The one owner of estimate money is carried, never re-derived.
        Assert.Equal(totals.Printed, costs.Printed);
        Assert.Equal(totals.Printed.Gross, costs.Total);
        // 5 % from the estimate, not a built-in 20 % rule, and charged on the
        // unrounded taxable base rather than on the printed net (B04).
        Assert.Equal(5m, costs.VatPercent);
        Assert.Equal("VAT (5%)", costs.VatLabel);
        Assert.Equal(
            decimal.Round(totals.Raw.Taxable * 0.05m, 2, MidpointRounding.AwayFromZero),
            costs.Printed.Vat);
        Assert.Equal(["Bonnet"], result.Snapshot.NewParts);
        Assert.Equal(["Repair wing"], result.Snapshot.Repairs);
        Assert.Equal(["Paint wing"], result.Snapshot.Operations);
        result.Snapshot.Validate();
    }

    /// <summary>
    /// The report's cost block is the printed breakdown itself, row
    /// for row, even when the estimate carries discounts and charges VAT on
    /// only some of its categories. The report never re-derives a figure and
    /// never reads a flattened projection of one.
    /// </summary>
    [Fact]
    public void TheReportsCostsAreThePrintedBreakdownRowForRow()
    {
        var estimate = CurrentEstimate(new EstimateDetails(
            "Repairer", 45m, 15m, 20m,
            new EstimateDiscounts(0.1m, 0.05m, 0.125m, 0.025m),
            new EstimateVatPolicy(
                RepairerVatStatus.NotRegistered,
                EstimateVatCategories.Parts | EstimateVatCategories.Materials,
                false),
            null), materials: 60m);

        var costs = AssessmentReportProjection
            .Project(ReadyInput() with { CurrentEstimate = estimate })
            .Snapshot!.Costs;

        var totals = EstimateTotals.Compute(estimate);
        var printed = totals.Printed;
        Assert.Equal(printed.Parts, costs.Printed.Parts);
        Assert.Equal(printed.PanelLabour, costs.Printed.PanelLabour);
        Assert.Equal(printed.PaintLabour, costs.Printed.PaintLabour);
        Assert.Equal(printed.Materials, costs.Printed.Materials);
        Assert.Equal(printed.Specialist, costs.Printed.Specialist);
        Assert.Equal(printed.Net, costs.Printed.Net);
        Assert.Equal(printed.Vat, costs.Printed.Vat);
        Assert.Equal(printed.Gross, costs.Total);
        // The categories the repairer's position charges are the ones taxed:
        // the panel and paint labour this estimate carries is not.
        Assert.True(printed.PanelLabour + printed.PaintLabour > 0m);
        Assert.Equal(
            decimal.Round(
                (totals.Raw.Parts + totals.Raw.Materials) * 20m / 100m,
                2,
                MidpointRounding.AwayFromZero),
            costs.Printed.Vat);
        // The template's own row for a repairer who is not VAT registered
        // (DESIGN_SPEC.md line 129).
        Assert.Equal("VAT (20% — parts & paint only)", costs.VatLabel);
        costs.Validate();
    }

    /// <summary>
    /// Recording the status does not by itself word a hand-picked set of
    /// costs: the template words VAT on everything and VAT on parts and paint
    /// only, so any other set blocks the report too.
    /// </summary>
    [Theory]
    [InlineData(RepairerVatStatus.Registered, EstimateVatCategories.Labour | EstimateVatCategories.Parts)]
    [InlineData(RepairerVatStatus.NotRegistered, EstimateVatCategories.Parts)]
    [InlineData(RepairerVatStatus.NotRegistered, EstimateVatCategories.None)]
    public void AHandPickedSetOfVatCostsTheTemplateCannotWordIsNotReady(
        RepairerVatStatus status, EstimateVatCategories categories)
    {
        var estimate = CurrentEstimate(
            new("Repairer", 45m, 15m, 20m, Vat: new EstimateVatPolicy(status, categories, CategoriesOverridden: true)),
            materials: 60m);

        var result = AssessmentReportProjection.Project(ReadyInput() with { CurrentEstimate = estimate });

        var reason = AssertNotReady(result, CaseReportReadiness.RepairerVatRequirement);
        Assert.Equal(CaseReportReadiness.RepairerVatHandPicked, reason);
        Assert.Contains("on the Repair Spec section", reason.HowToResolve, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(RepairerVatStatus.Registered, "VAT (20%)")]
    [InlineData(RepairerVatStatus.NotRegistered, "VAT (20% — parts & paint only)")]
    public void ARecordedRepairerVatStatusIsReadyAndWordsItsRow(RepairerVatStatus status, string row)
    {
        var estimate = CurrentEstimate(
            new("Repairer", 45m, 15m, 20m, Vat: EstimateVatPolicy.For(status)), materials: 60m);

        var result = AssessmentReportProjection.Project(ReadyInput() with { CurrentEstimate = estimate });

        Assert.True(result.IsReady, string.Join("; ", result.Reasons.Select(reason => reason.Requirement)));
        Assert.Equal(row, result.Snapshot!.Costs.VatLabel);
        result.Snapshot.Validate();
    }

    [Fact]
    public void ThePrintedComponentsReconcileToThePrintedTotal()
    {
        var costs = AssessmentReportProjection
            .Project(ReadyInput() with
            {
                CurrentEstimate = CurrentEstimate(
                    new("Repairer", 45m, 15m, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)), materials: 60m),
            })
            .Snapshot!.Costs;

        Assert.Equal(
            costs.Printed.Net,
            costs.Printed.Parts + costs.Printed.PanelLabour + costs.Printed.PaintLabour
                + costs.Printed.Materials + costs.Printed.Specialist);
        Assert.Equal(costs.Printed.Gross, costs.Printed.Net + costs.Printed.Vat);
        costs.Validate();
    }

    [Fact]
    public void TheRetiredD18EngineerFieldsAreNoLongerReadinessItems()
    {
        // B02 removed the D18 name/qualifications/signature items: the
        // selected sign-off account owns those facts now.
        var input = ReadyInput();
        var withoutD18 = input.Assessment.Fields
            .Where(field => field.Path is not (AssessmentVocabulary.EngineerName
                or AssessmentVocabulary.EngineerQualifications
                or AssessmentVocabulary.EngineerSignature))
            .ToArray();

        var result = AssessmentReportProjection.Project(
            input with { Assessment = input.Assessment with { Fields = withoutD18 } });

        Assert.True(result.IsReady);
        Assert.Empty(result.Reasons);
    }

    /// <summary>
    /// The report prints the recorded category's accepted wording (operator,
    /// 26 September 2026), so a total loss projects whichever category is
    /// recorded, N/A included.
    /// </summary>
    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("S")]
    [InlineData("N")]
    [InlineData("N/A")]
    public void ATotalLossProjectsItsRecordedCategory(string category)
    {
        var result = AssessmentReportProjection.Project(TotalLossInput(category));

        Assert.True(result.IsReady);
        Assert.Equal(category, result.Snapshot!.SalvageCategory);
    }

    [Fact]
    public void AnEmptyReportDatePrintsTheStatedGenerationDate()
    {
        var result = AssessmentReportProjection.Project(ReadyInput());

        Assert.True(result.IsReady);
        Assert.Equal(new DateOnly(2026, 8, 19), result.Snapshot!.ReportDate);
    }

    [Fact]
    public void AReportDateIsSetOnlyWhenOneIsStated()
    {
        Assert.Throws<InvalidDataException>(() =>
            AssessmentReportProjection.Project(ReadyInput() with { ReportDate = null }));
    }

    [Fact]
    public void ARecordedReportDateWinsOverTheGenerationDate()
    {
        var input = ReadyInput();
        var fields = input.Assessment.Fields
            .Append(Field(AssessmentVocabulary.ReportDate, "2026-07-04"))
            .ToArray();

        var result = AssessmentReportProjection.Project(
            input with { Assessment = input.Assessment with { Fields = fields } });

        Assert.Equal(new DateOnly(2026, 7, 4), result.Snapshot!.ReportDate);
    }

    [Fact]
    public void PersistedDatesParseUnderANonGregorianCulture()
    {
        // A th-TH workstation reads a Buddhist-calendar year unless
        // the invariant culture is stated at every persisted-date parse.
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
        try
        {
            var input = ReadyInput();
            var fields = input.Assessment.Fields
                    .Append(Field(AssessmentVocabulary.ReportDate, "2027-01-02"))
                .ToArray();

            var snapshot = AssessmentReportProjection.Project(
                input with { Assessment = input.Assessment with { Fields = fields } }).Snapshot!;

            Assert.Equal(new DateOnly(2027, 1, 2), snapshot.ReportDate);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void TheThreeReportContentChoicesAreIndependentAndDefaultOff(
        bool discloseGuideSource, bool includeUnrelatedDamage)
    {
        var input = ReadyInput();
        var fields = input.Assessment.Fields
            .Append(Field(
                AssessmentVocabulary.ReportDiscloseGuideSource,
                discloseGuideSource ? "true" : "false"))
            .Append(Field(
                AssessmentVocabulary.ReportIncludeUnrelatedDamage,
                includeUnrelatedDamage ? "true" : "false"))
            .ToArray();

        var snapshot = AssessmentReportProjection.Project(input with
        {
            Assessment = input.Assessment with { Fields = fields },
            Guides = new ReportGuideSources([ValuationSource.Glasses]),
        }).Snapshot!;

        Assert.Equal(discloseGuideSource, snapshot.Content.DiscloseGuideSource);
        Assert.Equal(includeUnrelatedDamage, snapshot.Content.IncludeUnrelatedDamage);
        Assert.False(snapshot.Content.IncludeValuationCommentary);
        Assert.Equal(discloseGuideSource, snapshot.PrintsGuideDisclosure);
        // The court line and the statement are on with nothing recorded.
        Assert.True(snapshot.Content.AddressToTheCourt);
        Assert.True(snapshot.Content.IncludeStatementOfTruth);
    }

    /// <summary>
    /// FAO The Court and Include statement of truth are on until the Case
    /// records "false".
    /// </summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void TheCourtAndStatementSwitchesAreOnUntilRecordedOff(string? recorded, bool on)
    {
        var input = ReadyInput();
        var fields = input.Assessment.Fields.ToList();
        if (recorded is not null)
        {
            fields.Add(Field(AssessmentVocabulary.ReportFaoTheCourt, recorded));
            fields.Add(Field(AssessmentVocabulary.ReportIncludeStatementOfTruth, recorded));
        }

        var snapshot = AssessmentReportProjection.Project(input with
        {
            Assessment = input.Assessment with { Fields = fields },
        }).Snapshot!;

        Assert.Equal(on, snapshot.Content.AddressToTheCourt);
        Assert.Equal(on, snapshot.Content.IncludeStatementOfTruth);
    }

    /// <summary>
    /// With the statement of truth off the two court declarations are left
    /// out; the guide sentence (when it prints), the parts-price caveat and
    /// the fee-note paragraph still follow in order.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutTheStatementTheCourtDeclarationsAreLeftOffTheSnapshot(bool discloseGuideSource)
    {
        var input = ReadyInput();
        var snapshot = AssessmentReportProjection.Project(input with
        {
            Assessment = input.Assessment with
            {
                Fields =
                [
                    .. input.Assessment.Fields,
                    Field(AssessmentVocabulary.ReportIncludeStatementOfTruth, "false"),
                    Field(AssessmentVocabulary.ReportDiscloseGuideSource, discloseGuideSource ? "true" : "false"),
                ]
            },
            Guides = new ReportGuideSources([ValuationSource.Glasses]),
        }).Snapshot!;

        var expected = new List<string>();
        if (discloseGuideSource)
        {
            expected.Add(AssessmentReportContract.StatementOfTruthGuide);
        }
        expected.Add(AssessmentReportContract.StatementOfTruth3);
        expected.Add(AssessmentReportContract.StatementOfTruth4);
        Assert.Equal(expected, snapshot.StatementOfTruth);
    }

    [Fact]
    public void TheGuideSentenceIsOmittedWhenNoGlassesGuideWasUsed()
    {
        var input = ReadyInput();
        var fields = input.Assessment.Fields
            .Append(Field(AssessmentVocabulary.ReportDiscloseGuideSource, "true"))
            .ToArray();

        var snapshot = AssessmentReportProjection.Project(input with
        {
            Assessment = input.Assessment with { Fields = fields },
            Guides = new ReportGuideSources([ValuationSource.Cazana]),
        }).Snapshot!;

        Assert.True(snapshot.Content.DiscloseGuideSource);
        Assert.False(snapshot.PrintsGuideDisclosure);
    }

    /// <summary>
    /// The settlement facts the Case records beyond the agreed contract sum
    /// (excess, betterment, reserve, hire, storage and the salvage
    /// arrangements) are no part of the report, and a sum left on a Case that
    /// is not a contract repair is not carried either.
    /// </summary>
    [Theory]
    [InlineData("repairable")]
    [InlineData("cash_in_lieu")]
    public void OnlyAContractRepairCarriesAnAgreedSum(string outcome)
    {
        var input = ReadyInput();
        AssessmentFieldValue[] fields =
        [
            .. ReplaceField(input.Assessment.Fields, AssessmentVocabulary.Outcome, outcome),
            Field(AssessmentVocabulary.SettlementContractSum, "4500.00"),
        ];

        var result = AssessmentReportProjection.Project(
            input with { Assessment = input.Assessment with { Fields = fields } });

        Assert.True(result.IsReady);
        Assert.Null(result.Snapshot!.Settlement.ContractSum);
        Assert.Null(AssessmentReportProjection.Project(TotalLossInput()).Snapshot!.Settlement.ContractSum);
    }

    [Fact]
    public void ACurrentEstimateWithoutALabourRateIsNotReady()
    {
        var estimate = CurrentEstimate(new("Repairer", null, null, 20m));

        var result = AssessmentReportProjection.Project(
            ReadyInput() with { CurrentEstimate = estimate });

        AssertNotReady(result, AssessmentReportProjection.LabourRateRequirement);
    }

    /// <summary>
    /// The Current estimate every ready input carries: 50 parts, five panel
    /// hours at 30, 20 materials and 5 specialist, giving a printed net of
    /// 225, 20 per cent VAT of 45 and a printed gross of 270.
    /// </summary>
    private static RepairSpecificationVersion DefaultCurrentEstimate() => new(
        Guid.NewGuid(), Guid.NewGuid(), 2, RepairSpecificationState.Draft,
        new(RepairSpecificationSourceRoute.Manual, null, null, null),
        [
            Line(1, "repair", "Nearside door") with { WorkUnits = 5m, Price = null },
            Line(2, "new_part", "Door skin") with { WorkUnits = null, Price = 50m, Quantity = 1 },
            Line(3, "paint_blend", "Blend nearside wing") with { WorkUnits = null, Price = null, Materials = 20m },
        ],
        "engineer-1", RecordedAtUtc,
        new EstimateDetails("Repairer", 30m, 5m, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
        IsCurrent: true);

    private static RepairSpecificationVersion CurrentEstimate(EstimateDetails details, decimal? materials = null) => new(
        Guid.NewGuid(), Guid.NewGuid(), 2, RepairSpecificationState.Draft,
        new(RepairSpecificationSourceRoute.Manual, null, null, null),
        [
            Line(1, "new_part", "Bonnet") with { WorkUnits = null, Price = 310m, Quantity = 1 },
            Line(2, "repair", "Repair wing") with { WorkUnits = 3m },
            Line(3, "paint_repair", "Paint wing") with { WorkUnits = null, PaintWorkUnits = 2.5m, Materials = materials },
        ],
        "engineer-1", RecordedAtUtc, details, IsCurrent: true);

    private static AssessmentReadinessItem AssertNotReady(
        AssessmentReportProjectionResult result, string requirement)
    {
        Assert.False(result.IsReady);
        Assert.Null(result.Snapshot);
        var reason = Assert.Single(result.Reasons, item => item.Requirement == requirement);
        return reason;
    }

    /// <summary>The complete Review assessment the report fixtures share.</summary>
    internal static CaseAssessmentProjection ReadyAssessment() => ReadyInput().Assessment;

    /// <summary>The Current estimate the report fixtures share.</summary>
    internal static RepairSpecificationVersion ReadyCurrentEstimate() => DefaultCurrentEstimate();

    private static AssessmentReportProjectionInput ReadyInput()
    {
        var image = new byte[] { 137, 80, 78, 71, 1, 2, 3, 4 };
        var photo = new ReportImageEvidence(
            "site.jpg", "image/jpeg", ReportImageContent.Opened(_ => Task.FromResult(image)), Convert.ToHexStringLower(SHA256.HashData(image)));
        var source = new AcceptedReportSource("instruction.pdf", "1", new string('a', 64));

        var fields = new[]
        {
            Field(AssessmentVocabulary.VehicleType, "car"),
            Field(AssessmentVocabulary.VehicleCondition, "good"),
            Field(AssessmentVocabulary.VehicleVin, "VIN12345"),
            Field(AssessmentVocabulary.VehicleEngineCc, "1600"),
            Field(AssessmentVocabulary.VehicleFuel, "Petrol"),
            Field(AssessmentVocabulary.VehicleTransmission, "manual"),
            Field(AssessmentVocabulary.VehicleColour, "Blue"),
            Field(AssessmentVocabulary.VehicleBody, "Hatchback"),
            Field(AssessmentVocabulary.VehicleTaxExpiry, "2027-01-02"),
            Field(AssessmentVocabulary.VehicleMotExpiry, "2027-03-04"),
            Field(AssessmentVocabulary.Impacts, "[{\"severity\":\"moderate\",\"location\":\"right_rear\",\"note\":\"Quarter panel\"}]"),
            Field(AssessmentVocabulary.DamageMarkers, "[{\"x\":0.86,\"y\":0.86,\"r\":0.1}]"),
            Field(AssessmentVocabulary.DamageUnrelated, "Door scratch"),
            Field(AssessmentVocabulary.ValueRetail, "5000.00"),
            Field(AssessmentVocabulary.ValueTrade, "4000.00"),
            Field(AssessmentVocabulary.ValueEngineer, "5000.00"),
            Field(AssessmentVocabulary.Outcome, "repairable"),
            Field(AssessmentVocabulary.LegalStatus, "roadworthy"),
            Field(AssessmentVocabulary.HistoryCheck, "History clear"),
            Field(AssessmentVocabulary.EngineerName, "A Patterson"),
            Field(AssessmentVocabulary.EngineerQualifications, "M.Inst.IAEA"),
            Field(AssessmentVocabulary.EngineerSignature, "andy_patterson"),
            Field(AssessmentVocabulary.AgreedFee, "120.00"),
            Field(AssessmentVocabulary.FeeDescriptionLines, "Engineering assessment"),
            Field(AssessmentVocabulary.SettlementClaimantVatRegistered, "true"),
            Field(AssessmentVocabulary.SettlementStoragePerDay, "20.00"),
            Field(AssessmentVocabulary.CostRecoveryCharge, "80.00"),
        };

        var estimateLines = new[]
        {
            Line(1, "repair", "Nearside door"),
            Line(2, "new_part", "Door skin"),
            Line(3, "paint_blend", "Blend nearside wing"),
        };

        var caseOwned = new AssessmentCaseOwnedData(
            Registration: "PK12TMZ",
            Make: "Ford",
            Model: "Focus",
            Year: "2012",
            Mileage: 80_000,
            MileageUnit: "miles",
            MileageSource: "online_data",
            IncidentDate: new DateOnly(2026, 8, 1),
            ReceivedDate: new DateOnly(2026, 8, 2),
            InspectionAddress: "Image Based Assessment",
            InspectionDate: new DateOnly(2026, 8, 3),
            ClaimantName: "Alex Example",
            ClaimNumber: "P-100");

        var assessment = new CaseAssessmentProjection(
            Guid.NewGuid(),
            "CE-100",
            0,
            CaseLifecycleState.Review,
            Guid.NewGuid(),
            fields,
            estimateLines,
            caseOwned);

        return new AssessmentReportProjectionInput(
            assessment,
            OurReference: "CE-100",
            ReportFor: ["Approved Principal"],
            ReportDate: new DateOnly(2026, 8, 19),
            Photos: [photo],
            Sources: [source],
            CurrentEstimate: DefaultCurrentEstimate(),
            Signatory: new ReportSignatory("Ed Mawdsley", "ATA VDA AQP", [1, 2, 3], "image/png"));
    }

    private static AssessmentReportProjectionInput TotalLossInput(string category = "S")
    {
        var input = ReadyInput();
        return input with
        {
            Assessment = input.Assessment with
            {
                Fields =
                [
                    .. ReplaceField(input.Assessment.Fields, AssessmentVocabulary.Outcome, "total_loss"),
                    Field(AssessmentVocabulary.SalvageCategory, category),
                    Field(AssessmentVocabulary.SalvageValue, "500.00"),
                ],
            },
        };
    }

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

    /// <summary>The text of the Nature of Incident block the projected report prints.</summary>
    private static string PrintedNatureOfIncident(AssessmentReportProjectionInput input) =>
        Assert.Single(
            AssessmentReportProjection.Project(input).Snapshot!.PrintedWording,
            block => block.Key == ReportWordingComposition.NatureOfIncident).Text;

    private static AssessmentFieldValue[] ReplaceField(
        IReadOnlyList<AssessmentFieldValue> fields, string path, string value) =>
        fields.Select(field => field.Path == path ? field with { Value = value } : field).ToArray();

    private static AssessmentFieldValue Field(string path, string value) => new(
        path, value, ActorKind.Staff, "engineer-1", RecordedAtUtc);

    private static CaseEstimateLineRecord Line(int position, string type, string description) => new(
        Guid.NewGuid(), position, type, null, description, 2.5m, null, false, null, null,
        "case", "Test evidence",
        ActorKind.Staff, "engineer-1", RecordedAtUtc);
}
