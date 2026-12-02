using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Assessment;

/// <summary>
/// The Engineer's acts on a repair specification (v28, ruled 20 September
/// 2026): target-% scaling with its floors, the line-by-line comparison
/// Compare and Supplementary read, and the words the record and the report
/// carry.
/// </summary>
public sealed class RepairSpecificationActTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 21, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid CaseId = Guid.NewGuid();
    private static readonly ActionActor Engineer = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);

    [Fact]
    public void ScalingLowersPricesMaterialsAndTheRateButNeverTheHours()
    {
        var specification = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 400m, quantity: 2),
            Line("repair", workUnits: 4m),
            Line("paint_repair", paintWorkUnits: 3m, materials: 200m));
        var before = EstimateTotals.Compute(specification).Printed.Gross;

        var result = RepairSpecificationScaling.Scale(specification, before * 0.6m, ScalingFloors.Default);

        Assert.True(result.GrossAfter < before);
        Assert.Equal(before, result.GrossBefore);
        // Every hour the Engineer recorded survives the scaling.
        Assert.Equal([4m, 3m], [result.Lines[1].WorkUnits, result.Lines[2].PaintWorkUnits]);
        Assert.True(result.Lines[0].Price < 400m);
        Assert.True(result.Lines[2].Materials < 200m);
        Assert.True(result.Details.BaseHourlyRate < 80m);
    }

    [Fact]
    public void APreviewReadsTheScaledSpecsOwnTotalsAndTheWordsApplyRecords()
    {
        // Issue 897: the slider previews what Apply records, so the target,
        // the totals and the readout are Core's, one owner for each.
        var specification = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 400m, quantity: 2),
            Line("repair", workUnits: 4m));
        var target = RepairSpecificationScaling.TargetGross(2_000m, 60m);
        Assert.Equal(1_200m, target);

        var result = RepairSpecificationScaling.Scale(specification, target, ScalingFloors.Default);

        Assert.Equal(result.Totals.Printed.Gross, result.GrossAfter);
        Assert.Equal(result.Totals.Printed.Net + result.Totals.Printed.Vat, result.Totals.Printed.Gross);
        Assert.True(result.GrossAfter <= target);
        var readout = RepairSpecificationWording.ScaleReadout(result, 60m);
        Assert.StartsWith(RepairSpecificationWording.Money(result.GrossBefore), readout, StringComparison.Ordinal);
        Assert.Contains("(60.0 % of value)", readout, StringComparison.Ordinal);
        Assert.Equal("Repair spec scaled: " + readout, RepairSpecificationWording.Scaled(result, 60m));
        Assert.Throws<InvalidOperationException>(() => RepairSpecificationScaling.TargetGross(null, 30m));
        Assert.Throws<ArgumentException>(() => RepairSpecificationScaling.TargetGross(2_000m, 0.5m));
        // The spec's own total is the only ceiling (operator, 8 October 2026):
        // a spec above the Engineer's Value scales down from its own share.
        Assert.Equal(2_600m, RepairSpecificationScaling.TargetGross(2_000m, 130m));
    }

    [Fact]
    public void TheSliderStartsAtTheSpecsOwnShareAndATargetThereLeavesItAsEstimated()
    {
        // Operator, 8 October 2026: the slider starts at the spec's share of
        // value, rounded up, so the starting target never scales it.
        Assert.Equal(74.5m, RepairSpecificationScaling.PercentOfValue(1_000m, 744.24m));
        Assert.Equal(60m, RepairSpecificationScaling.PercentOfValue(1_000m, 600m));
        Assert.Throws<InvalidOperationException>(() => RepairSpecificationScaling.PercentOfValue(0m, 600m));
        var specification = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 400m, quantity: 2),
            Line("repair", workUnits: 4m));
        var asEstimated = EstimateTotals.Compute(specification).Printed.Gross;
        var share = RepairSpecificationScaling.PercentOfValue(2_000m, asEstimated);

        var result = RepairSpecificationScaling.Scale(
            specification, RepairSpecificationScaling.TargetGross(2_000m, share), ScalingFloors.Default);

        Assert.Equal(asEstimated, result.GrossAfter);
        Assert.Equal(1m, result.PriceFactor);
    }

    [Fact]
    public void APreviewScalesTheSpecASaveRecordsWithItsSpecialistWorkUnitsCarried()
    {
        // The editor posts a Specialist line as fixed-price; the save keeps
        // the saved line's work-unit sub-type, whose hours are priced labour.
        // The preview scales the spec the save records, so it matches Apply
        // on the saved spec to the penny.
        var saved = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 400m),
            Line("specialist_wu", workUnits: 3m));
        var posted = saved.Lines
            .Select(RepairSpecificationScaling.ToInput)
            .Select(line => line with
            {
                Type = EstimateOperations.ToLineType(EstimateOperations.FromLineType(line.Type)),
            })
            .ToArray();
        Assert.Equal("specialist_fixed", posted[1].Type);
        Guid?[] ids = [.. saved.Lines.Select(line => (Guid?)line.Id)];
        var target = RepairSpecificationScaling.TargetGross(1_000m, 60m);

        var preview = RepairSpecificationScaling.Scale(
            EstimatePolicy.Edited(CaseId, Engineer, saved, saved.Details, posted, ids, Now),
            target, ScalingFloors.Default);
        var applied = RepairSpecificationScaling.Scale(saved, target, ScalingFloors.Default);

        Assert.Equal("specialist_wu", preview.Lines[1].Type);
        Assert.Equal(applied.GrossBefore, preview.GrossBefore);
        Assert.Equal(applied.Totals.Printed, preview.Totals.Printed);
        Assert.Equal(
            RepairSpecificationWording.ScaleReadout(applied, 60m),
            RepairSpecificationWording.ScaleReadout(preview, 60m));

        // A line the save refuses is refused by the preview too.
        Assert.Throws<ArgumentException>(() => EstimatePolicy.Edited(
            CaseId, Engineer, saved, saved.Details, [posted[0] with { Quantity = 0 }, posted[1]], ids, Now));
    }

    [Fact]
    public void APreviewPricesTheStoredHoursOfALineTheEditorLeftAlone()
    {
        // 20/60 h at 55 an hour: the editor shows 0.33, but the line is
        // still the stored third of an hour, as the save and the report have it.
        var third = decimal.Round(20m / 60m, EstimatePolicy.WorkUnitDecimals);
        var saved = Estimate(Header(rate: 55m), Line("repair", workUnits: third));
        Guid?[] ids = [saved.Lines[0].Id];
        var posted = saved.Lines.Select(RepairSpecificationScaling.ToInput).ToArray();

        var untouched = EstimatePolicy.Edited(
            CaseId, Engineer, saved, saved.Details, [posted[0] with { WorkUnits = 0.33m }], ids, Now);

        Assert.Equal(third, untouched.Lines[0].WorkUnits);
        Assert.Equal(EstimateTotals.Compute(saved).Printed, EstimateTotals.Compute(untouched).Printed);
        Assert.NotEqual(
            EstimateTotals.Compute(saved).Printed.Gross,
            EstimateTotals.Compute(Estimate(Header(rate: 55m), Line("repair", workUnits: 0.33m))).Printed.Gross);
        Assert.Empty(RepairSpecificationComparison.Compare(saved, untouched).Changed);

        var moved = EstimatePolicy.Edited(
            CaseId, Engineer, saved, saved.Details, [posted[0] with { WorkUnits = 0.35m }], ids, Now);

        Assert.Equal(0.35m, moved.Lines[0].WorkUnits);
        Assert.Equal(
            "hours",
            Assert.Single(Assert.Single(RepairSpecificationComparison.Compare(saved, moved).Changed).ChangedFields));
    }

    [Fact]
    public void AHoursRevisionWithinATenthReadsToTwoDecimalsInTheStatement()
    {
        var from = Estimate(Header(rate: 48m), Line("paint_repair", paintWorkUnits: 0.91m));
        var to = Estimate(Header(rate: 48m), Line("paint_repair", paintWorkUnits: 0.94m));

        var statement = RepairSpecificationComparison.SupplementaryStatement(
            RepairSpecificationComparison.Compare(from, to), "inspect");

        Assert.Contains(
            $"({AssessmentReportWording.Hours(0.91m)} h → {AssessmentReportWording.Hours(0.94m)} h)",
            statement,
            StringComparison.Ordinal);
        Assert.Contains("(0.91 h → 0.94 h) has been revised.", statement, StringComparison.Ordinal);
    }

    [Fact]
    public void TheReadoutSaysWhenTheLabourRateStopsAtItsFloor()
    {
        // v28 P34: the readout marks a target the labour floor keeps the
        // rate from following; a target the rate can follow is unmarked.
        var specification = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 400m),
            Line("repair", workUnits: 4m));
        var before = EstimateTotals.Compute(specification).Printed.Gross;

        var deep = RepairSpecificationScaling.Scale(specification, before * 0.5m, ScalingFloors.Default);
        var light = RepairSpecificationScaling.Scale(specification, before * 0.95m, ScalingFloors.Default);

        Assert.True(deep.LabourAtFloor);
        Assert.Equal(ScalingFloors.Default.LabourRatePerHour, deep.Details.BaseHourlyRate);
        Assert.EndsWith(" · labour at floor", RepairSpecificationWording.ScaleReadout(deep, 50m), StringComparison.Ordinal);
        Assert.False(light.LabourAtFloor);
        Assert.DoesNotContain("labour at floor", RepairSpecificationWording.ScaleReadout(light, 95m), StringComparison.Ordinal);
    }

    [Fact]
    public void ScalingUsesTheLastNonExceedingRoundedEndpoint()
    {
        var specification = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 1m),
            Line("repair", workUnits: 1m));

        var result = RepairSpecificationScaling.Scale(specification, 60.79m, ScalingFloors.Default);

        // The scaled rate lands on a 50p step (v38 P6), so the gross lands on
        // the last step not above the target: within one step's worth of the
        // line's hour, VAT included, and never over.
        Assert.True(result.GrossAfter <= 60.79m);
        Assert.True(result.GrossAfter > 60.79m - 0.6m, result.GrossAfter.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(0m, result.Details.HourlyRate * 2m % 1m);
    }

    [Fact]
    public void AScaledRateOffTheHalfPoundStepNeverRisesAboveTheRateItStartedFrom()
    {
        // docs/product/estimates.md: £42 with the 15 % uplift prices at £48.30, off the 50p
        // step; a light scaling the step would round up to £48.50 keeps £48.30.
        var specification = Estimate(
            Header(rate: 42m) with { RegionalUplift = true },
            Line("new_part", price: 1_000m),
            Line("repair", workUnits: 1m));
        var before = EstimateTotals.Compute(specification).Printed.Gross;

        var result = RepairSpecificationScaling.Scale(specification, before - 0.5m, ScalingFloors.Default);

        Assert.Equal(48.30m, specification.Details.HourlyRate);
        Assert.True(
            result.Details.HourlyRate <= specification.Details.HourlyRate,
            result.Details.HourlyRate.ToString(CultureInfo.InvariantCulture));
        Assert.True(result.GrossAfter <= before - 0.5m);
    }

    [Fact]
    public void ScalingLandsTheRateOnAHalfPoundAndLetsTheCardAndTheUpliftGo()
    {
        // v38 P5, P6 (operator, 12 October 2026): the rate scaled is the one
        // the spec prices at, uplift included; the scaled spec is a typed
        // figure on a 50p step with no card and no uplift; at factor one the
        // rate is the estimate's own.
        var specification = Estimate(
            Header(rate: 80m) with { Rate = new EstimateRateSnapshot(Guid.NewGuid(), 1, 80m), RegionalUplift = true },
            Line("new_part", price: 400m, quantity: 2),
            Line("repair", workUnits: 4m));
        var before = EstimateTotals.Compute(specification).Printed.Gross;

        var result = RepairSpecificationScaling.Scale(specification, before * 0.8m, ScalingFloors.Default);

        Assert.Null(result.Details.Rate);
        Assert.False(result.Details.RegionalUplift);
        Assert.Equal(0m, result.Details.HourlyRate * 2m % 1m);
        Assert.True(result.Details.HourlyRate < specification.Details.HourlyRate);
        Assert.True(result.Details.HourlyRate >= ScalingFloors.Default.LabourRatePerHour);

        var untouched = RepairSpecificationScaling.Scale(specification, before, ScalingFloors.Default);
        Assert.Equal(specification.Details.HourlyRate, untouched.Details.HourlyRate);
        Assert.Equal(before, untouched.GrossAfter);
    }

    [Fact]
    public void TheSliderBeginsAtTheFloorScaledShareOfValue()
    {
        var specification = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 1_000m),
            Line("repair", workUnits: 10m));
        var floors = ScalingFloors.Default;
        var (floor, _) = RepairSpecificationScaling.Range(specification, floors);

        Assert.Equal(Math.Ceiling(floor / 4_000m * 100m), RepairSpecificationScaling.FloorPercentOfValue(4_000m, specification, floors));
        Assert.Equal(1m, RepairSpecificationScaling.FloorPercentOfValue(1_000_000m, specification, floors));
        Assert.Throws<InvalidOperationException>(() => RepairSpecificationScaling.FloorPercentOfValue(0m, specification, floors));
    }

    [Fact]
    public void ALineTypePricesItsOwnColumns()
    {
        // v38 P1: the reference's map carried to the seven types.
        Assert.Equal(
            EstimateLineColumns.PartNumber | EstimateLineColumns.Quantity | EstimateLineColumns.UnitAmount | EstimateLineColumns.Hours | EstimateLineColumns.Materials,
            EstimateOperations.PricedColumns(EstimateOperation.Replace));
        Assert.Equal(EstimateLineColumns.Hours | EstimateLineColumns.Materials, EstimateOperations.PricedColumns(EstimateOperation.Repair));
        Assert.Equal(EstimateLineColumns.Hours, EstimateOperations.PricedColumns(EstimateOperation.RemoveAndRefit));
        Assert.Equal(EstimateLineColumns.Hours | EstimateLineColumns.PaintHours | EstimateLineColumns.Materials, EstimateOperations.PricedColumns(EstimateOperation.Paint));
        Assert.Equal(EstimateOperations.PricedColumns(EstimateOperation.Paint), EstimateOperations.PricedColumns(EstimateOperation.Blend));
        Assert.Equal(
            EstimateLineColumns.Quantity | EstimateLineColumns.UnitAmount | EstimateLineColumns.Hours | EstimateLineColumns.Materials,
            EstimateOperations.PricedColumns(EstimateOperation.Specialist));
        Assert.Equal(EstimateLineColumns.Hours, EstimateOperations.PricedColumns(EstimateOperation.Other));
        Assert.Equal(EstimateLineColumns.Hours, EstimateOperations.PricedColumnsOf("not-a-type"));
        Assert.Equal(EstimateOperations.PricedColumns(EstimateOperation.Specialist), EstimateOperations.PricedColumnsOf("specialist_wu"));
    }

    [Fact]
    public void ComparisonListsTheUnchangedLinesAndValuesALineAsTheTotalsDo()
    {
        // v38 P2: the side-by-side table lists every line; a line's value is
        // what the totals price on it at that side's rate.
        var from = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 100m, quantity: 2) with { Description = "Bumper", Materials = 10m },
            Line("repair", workUnits: 2m) with { Description = "Wing" });
        var to = Estimate(
            Header(rate: 90m),
            Line("new_part", price: 100m, quantity: 2) with { Description = "Bumper", Materials = 10m },
            Line("repair", workUnits: 3m) with { Description = "Wing" });

        var diff = RepairSpecificationComparison.Compare(from, to);

        Assert.Equal("Bumper", Assert.Single(diff.Unchanged).To.Description);
        Assert.Equal("Wing", Assert.Single(diff.Changed).To.Description);
        Assert.Equal((80m, 90m), (diff.RateFrom, diff.RateTo));
        Assert.Equal(210m, RepairSpecificationComparison.LineValue(from.Lines[0], 80m));
        Assert.Equal(160m, RepairSpecificationComparison.LineValue(from.Lines[1], 80m));
        Assert.Equal(270m, RepairSpecificationComparison.LineValue(to.Lines[1], 90m));
        var specialist = Line("specialist_fixed", price: 65m, workUnits: 2m);
        Assert.Equal(65m, RepairSpecificationComparison.LineValue(specialist, 80m));
        Assert.Equal(160m, RepairSpecificationComparison.LineValue(specialist with { Type = "specialist_wu", Price = null }, 80m));
    }

    [Fact]
    public void AFrozenVersionComparesAsASpecification()
    {
        // v38 P2, P3: Compare and the Supplementary statement read a frozen
        // version through AsSpecification; the lines it froze keep their ids,
        // which the live spec's replaced lines do not share, so lines match by
        // part number or description.
        var saved = Estimate(Header(rate: 80m), Line("new_part", price: 100m) with { Description = "Bumper" });
        var version = Snapshot(2, RepairSpecificationSnapshotKind.Sent, saved.SpecificationId, saved);
        var later = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 100m) with { Description = "Bumper", Id = Guid.NewGuid() },
            Line("repair", workUnits: 1m) with { Description = "Wing" });

        var asSpecification = version.AsSpecification();
        Assert.Equal(saved.SpecificationId, asSpecification.SpecificationId);
        Assert.Equal(2, asSpecification.Version);
        var diff = RepairSpecificationComparison.Compare(version, later);
        Assert.Single(diff.Unchanged);
        Assert.Equal("Wing", Assert.Single(diff.Added).Description);
        Assert.Empty(diff.Removed);
    }

    [Fact]
    public void ScalingStopsAtTheFloorsAndNeverBelowThem()
    {
        var specification = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 1_000m),
            Line("repair", workUnits: 10m));
        var floors = new ScalingFloors(50m, 65m);

        var (floor, asEstimated) = RepairSpecificationScaling.Range(specification, floors);
        Assert.True(floor > 0m);
        Assert.True(asEstimated > floor);

        // A target below what the floors allow lands on the floor, not under it.
        var result = RepairSpecificationScaling.Scale(specification, 1m, floors);
        Assert.Equal(floor, result.GrossAfter);
        Assert.Equal(650m, result.Lines[0].Price);
        Assert.Equal(50m, result.Details.BaseHourlyRate);
        Assert.Equal(0.65m, decimal.Round(result.PriceFactor, 2));

        // A rate already under its floor is left alone rather than lifted.
        var cheap = Estimate(Header(rate: 40m), Line("repair", workUnits: 1m));
        Assert.Equal(40m, RepairSpecificationScaling.Scale(cheap, 1m, floors).Details.BaseHourlyRate);
    }

    [Fact]
    public void ScalingRefusesASpecificationWithNoLinesAndValidatesItsFloors()
    {
        Assert.Throws<InvalidOperationException>(() =>
            RepairSpecificationScaling.Scale(Estimate(Header(rate: 50m)), 100m, ScalingFloors.Default));
        Assert.Throws<ArgumentException>(() => ScalingFloors.Validate(new(-1m, 50m)));
        Assert.Throws<ArgumentException>(() => ScalingFloors.Validate(new(50m, 120m)));
        Assert.Equal((50m, 65m), (ScalingFloors.Default.LabourRatePerHour, ScalingFloors.Default.PricePercent));
    }

    [Fact]
    public void ComparisonMatchesLinesByPartNumberOrDescriptionAndNamesTheChangedCells()
    {
        var from = Estimate(
            Header(rate: 48m),
            Line("new_part", price: 412.50m, quantity: 1) with { Description = "Rear bumper cover", PartNumber = "EX-1001" },
            Line("repair", workUnits: 2m) with { Description = "Repair boot floor" });
        var to = Estimate(
            Header(rate: 48m),
            Line("new_part", price: 538m, quantity: 1) with { Description = "Rear bumper cover and reinforcement", PartNumber = "EX-1001" },
            Line("paint_repair", paintWorkUnits: 3m) with { Description = "Paint bumper" });

        var diff = RepairSpecificationComparison.Compare(from, to);

        var changed = Assert.Single(diff.Changed);
        Assert.Equal("Rear bumper cover and reinforcement", changed.To.Description);
        Assert.Contains("unit amount", changed.ChangedFields);
        Assert.Contains("description", changed.ChangedFields);
        Assert.Equal("Paint bumper", Assert.Single(diff.Added).Description);
        Assert.Equal("Repair boot floor", Assert.Single(diff.Removed).Description);
        Assert.Equal(diff.GrossTo - diff.GrossFrom, diff.GrossDelta);
    }

    [Fact]
    public void ALineWhoseTypeChangedIsOneChangedLineThatSaysWhatItWas()
    {
        // v38 P2: line ids never survive a save, so a Repair turned Replace
        // pairs by its description and names its type among the changed
        // cells, while the panel's Paint line still pairs with its own.
        var from = Estimate(
            Header(rate: 48m),
            Line("paint_repair", paintWorkUnits: 2m) with { Description = "Front wing" },
            Line("repair", workUnits: 3m) with { Description = "Front wing" });
        var to = Estimate(
            Header(rate: 48m),
            Line("new_part", price: 300m, quantity: 1) with { Description = "Front wing" },
            Line("paint_repair", paintWorkUnits: 2m) with { Description = "Front wing" });

        var diff = RepairSpecificationComparison.Compare(from, to);

        Assert.Empty(diff.Added);
        Assert.Empty(diff.Removed);
        var change = Assert.Single(diff.Changed);
        Assert.Equal(("repair", "new_part"), (change.From.Type, change.To.Type));
        Assert.Equal("type", change.ChangedFields[0]);
        Assert.Equal("paint_repair", Assert.Single(diff.Unchanged).To.Type);
        Assert.DoesNotContain(
            "no longer required",
            RepairSpecificationComparison.SupplementaryStatement(diff, "estimate"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheSupplementaryStatementNamesWhatChangedAndHowTheCostMoved()
    {
        var from = Estimate(Header(rate: 48m), Line("new_part", price: 100m) with { Description = "Bumper" });
        var to = Estimate(
            Header(rate: 48m),
            Line("new_part", price: 100m) with { Description = "Bumper" },
            Line("new_part", price: 250m) with { Description = "Reinforcement bar" });

        var statement = RepairSpecificationComparison.SupplementaryStatement(
            RepairSpecificationComparison.Compare(from, to), "dismantle");

        Assert.StartsWith(
            "Following dismantling of the vehicle, further damage was identified and the following additional items are now required: Reinforcement bar.",
            statement,
            StringComparison.Ordinal);
        Assert.Contains("increased from", statement, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() =>
            RepairSpecificationComparison.SupplementaryStatement(
                RepairSpecificationComparison.Compare(from, to), "not-a-reason"));
        Assert.Equal(4, RepairSpecificationComparison.SupplementaryReasons.Count);
    }

    [Fact]
    public void ARemovedLineAndARevisedRepairTimeReadInTheStatement()
    {
        var from = Estimate(
            Header(rate: 48m),
            Line("repair", workUnits: 2m) with { Description = "Repair wing" },
            Line("new_part", price: 600m) with { Description = "Front wing" });
        var to = Estimate(Header(rate: 48m), Line("repair", workUnits: 5m) with { Description = "Repair wing" });

        var statement = RepairSpecificationComparison.SupplementaryStatement(
            RepairSpecificationComparison.Compare(from, to), "inspect");

        Assert.Contains("The repair time for Repair wing (2.00 h → 5.00 h) has been revised.", statement, StringComparison.Ordinal);
        Assert.Contains("Front wing is no longer required.", statement, StringComparison.Ordinal);
        Assert.Contains("reduced from", statement, StringComparison.Ordinal);
    }

    [Fact]
    public void AnImportOntoAnEmptySpecSupplementsNothingAndALongStatementFitsTheRecord()
    {
        // v38 P3: an import onto a spec with no lines adds to nothing; a
        // statement naming more lines than the record holds is cut short with
        // "…" and still says how the cost moved.
        var imported = Estimate(
            Header(rate: 48m),
            Enumerable.Range(1, 60)
                .Select(index => Line("new_part", price: 10m) with { Description = $"Part {index} " + new string('x', 280) })
                .ToArray());

        Assert.Null(RepairSpecificationComparison.ForImport(Guid.NewGuid(), Estimate(Header(rate: 48m)), imported));

        var from = Estimate(Header(rate: 48m), Line("new_part", price: 100m) with { Description = "Bumper" });
        var supplementary = RepairSpecificationComparison.ForImport(Guid.NewGuid(), from, imported);

        Assert.NotNull(supplementary);
        var statement = supplementary.Statement;
        Assert.InRange(statement.Length, 1, RepairSpecificationComparison.MaximumStatementLength);
        Assert.Contains("now required: Part 1 ", statement, StringComparison.Ordinal);
        Assert.Contains("; …. Bumper is no longer required.", statement, StringComparison.Ordinal);
        Assert.Contains("The estimated repair cost has increased from", statement, StringComparison.Ordinal);
    }

    /// <summary>
    /// The sentence that names the sum is the report's own
    /// (<c>ReportWordingTests</c>); the sum itself is money on the Case.
    /// </summary>
    [Fact]
    public void TheAgreedContractSumIsRecordedAsMoney()
    {
        Assert.Equal(AssessmentFieldType.Money,
            AssessmentVocabulary.Definitions[AssessmentVocabulary.SettlementContractSum].Type);
    }

    [Fact]
    public async Task ApplyScalesTheSavedSpecWithTheConfirmedEngineersValue()
    {
        var specification = Estimate(
            Header(rate: 80m),
            Line("new_part", price: 500m),
            Line("repair", workUnits: 4m));
        var store = new RecordingStore(specification);
        var assessment = new RecordingAssessment(10_000m);

        // The page saves the Case, the spec with it, before it asks (one
        // Save, 23 September 2026): the request carries intent only.
        await new ScaleRepairSpecification(assessment, store).ExecuteAsync(
            new(
                CaseId, 3, Engineer, "op-scale", new string('l', 32), specification.SpecificationId,
                40m,
                ScalingFloors.Default),
            CancellationToken.None);

        var saved = Assert.Single(store.ScaleSaves);
        Assert.Equal(specification.SpecificationId, saved.SpecificationId);
        Assert.Equal(40m, saved.TargetPercentOfValue);
        Assert.Equal(10_000m, saved.EngineerValue);
        Assert.Equal(ScalingFloors.Default, saved.Floors);
        Assert.Empty(store.Saves);
    }

    [Fact]
    public async Task PostedPercentageIsUsedEvenWhenAContractSumExists()
    {
        var specification = Estimate(Header(rate: 80m), Line("new_part", price: 500m));
        var store = new RecordingStore(specification);

        await new ScaleRepairSpecification(new RecordingAssessment(10_000m, 4_500m), store).ExecuteAsync(
            new(
                CaseId, 3, Engineer, "op-contract-scale", new string('l', 32), specification.SpecificationId,
                37m,
                ScalingFloors.Default),
            CancellationToken.None);

        Assert.Equal(37m, Assert.Single(store.ScaleSaves).TargetPercentOfValue);
    }

    [Fact]
    public void ScalingASelectedRateCardProducesATypedRate()
    {
        var specification = Estimate(
            Header(rate: 80m) with { Rate = new EstimateRateSnapshot(Guid.NewGuid(), 3, 80m) },
            Line("repair", workUnits: 4m));

        var result = RepairSpecificationScaling.Scale(specification, 1m, ScalingFloors.Default);

        Assert.Null(result.Details.Rate);
        Assert.Equal(50m, result.Details.BaseHourlyRate);
    }

    [Fact]
    public async Task RemoveScalingReturnsTheDraftToTheVersionFrozenBeforeTheLastApply()
    {
        var specification = Estimate(Header(rate: 40m), Line("new_part", price: 100m));
        var store = new RecordingStore(specification);

        await new RemoveRepairSpecificationScaling(store).ExecuteAsync(
            new(CaseId, 3, Engineer, "op-remove", new string('l', 32), specification.SpecificationId),
            CancellationToken.None);

        Assert.Equal(specification.SpecificationId, Assert.Single(store.Removals).SpecificationId);

        // Nothing to return to is a refusal, not a silent no-op.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RemoveRepairSpecificationScaling(store).ExecuteAsync(
                new(CaseId, 3, Engineer, "op-remove-2", new string('l', 32), specification.SpecificationId),
                CancellationToken.None));
    }

    [Fact]
    public async Task RestoreDelegatesTheAtomicRestoreToTheStore()
    {
        var specification = Estimate(Header(rate: 40m), Line("new_part", price: 100m));
        var restored = Estimate(Header(rate: 62m), Line("new_part", price: 300m));
        var store = new RecordingStore(specification);
        var version = Snapshot(4, RepairSpecificationSnapshotKind.Imported, specification.SpecificationId, restored);
        store.RestoreResult = restored;

        var result = await new RestoreRepairSpecificationSnapshot(store).ExecuteAsync(
            new(CaseId, 3, Engineer, "op-restore", new string('l', 32), specification.SpecificationId, version.Id),
            CancellationToken.None);

        Assert.Equal(version.Id, Assert.Single(store.Restores).SnapshotId);
        Assert.Equal(62m, result.Details.BaseHourlyRate);
        Assert.Empty(store.Saves);
    }

    /// <summary>
    /// Scaling, removing scaling and restoring a snapshot are casework: the
    /// Automation actor does them as staff do (operator, 7 October 2026). An
    /// actor without the casework right is refused before the store is asked.
    /// </summary>
    [Fact]
    public async Task EveryCaseworkActorActsOnARepairSpecification()
    {
        var specification = Estimate(Header(rate: 40m), Line("new_part", price: 100m));
        var store = new RecordingStore(specification) { RestoreResult = specification };
        var automation = ActionActor.Automation("pegasus-automation");

        await new ScaleRepairSpecification(new RecordingAssessment(10_000m), store).ExecuteAsync(
            new(
                CaseId, 3, automation, "op-scale", new string('l', 32), specification.SpecificationId,
                40m,
                ScalingFloors.Default),
            CancellationToken.None);
        await new RemoveRepairSpecificationScaling(store).ExecuteAsync(
            new(CaseId, 3, automation, "op-remove", new string('l', 32), specification.SpecificationId),
            CancellationToken.None);
        await new RestoreRepairSpecificationSnapshot(store).ExecuteAsync(
            new(CaseId, 3, automation, "op-restore", new string('l', 32), specification.SpecificationId, Guid.NewGuid()),
            CancellationToken.None);
        Assert.Equal(automation.SubjectId, Assert.Single(store.ScaleSaves).Actor.SubjectId);
        Assert.Equal(automation.SubjectId, Assert.Single(store.Removals).Actor.SubjectId);
        Assert.Equal(automation.SubjectId, Assert.Single(store.Restores).Actor.SubjectId);

        var worker = ActionActor.SystemWorker("case-worker");
        var refused = new RecordingStore(specification) { RestoreResult = specification };
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new ScaleRepairSpecification(new RecordingAssessment(10_000m), refused).ExecuteAsync(
                new(
                    CaseId, 3, worker, "op", new string('l', 32), specification.SpecificationId,
                    40m,
                    ScalingFloors.Default),
                CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new RemoveRepairSpecificationScaling(refused).ExecuteAsync(
                new(CaseId, 3, worker, "op", new string('l', 32), specification.SpecificationId),
                CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            new RestoreRepairSpecificationSnapshot(refused).ExecuteAsync(
                new(CaseId, 3, worker, "op", new string('l', 32), specification.SpecificationId, Guid.NewGuid()),
                CancellationToken.None));
        Assert.Empty(refused.ScaleSaves);
        Assert.Empty(refused.Removals);
        Assert.Empty(refused.Restores);
    }

    private static EstimateDetails Header(decimal rate) => new("Repair spec", rate, null, 20m,
        Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered));

    private static RepairSpecificationVersion Estimate(
        EstimateDetails details, params CaseEstimateLineRecord[] lines) => new(
        Guid.NewGuid(), CaseId, 1, RepairSpecificationState.Draft,
        new(RepairSpecificationSourceRoute.Manual, null, null, null),
        lines, Engineer.SubjectId, Now, details);

    private static CaseEstimateLineRecord Line(
        string type, decimal? workUnits = null, decimal? paintWorkUnits = null,
        decimal? price = null, int? quantity = null, decimal? materials = null) => new(
        Guid.NewGuid(), 1, type, null, "Line", workUnits, price, false, null, null, null, null,
        ActorKind.Staff, Engineer.SubjectId, Now,
        paintWorkUnits, quantity, materials);

    private static RepairSpecificationSnapshot Snapshot(
        int number, RepairSpecificationSnapshotKind kind, Guid specificationId, RepairSpecificationVersion of) => new(
        Guid.NewGuid(), CaseId, specificationId, number, kind, "Origin", Engineer.SubjectId, Now,
        of.Details, of.Lines, EstimateTotals.Compute(of).Printed.Gross, false);

    private sealed class RecordingStore(RepairSpecificationVersion specification) : IRepairSpecificationStore
    {
        public List<SaveEstimateRequest> Saves { get; } = [];
        public List<ScaleRepairSpecificationRequest> ScaleSaves { get; } = [];
        public List<RemoveRepairSpecificationScalingRequest> Removals { get; } = [];
        public List<RestoreRepairSpecificationSnapshotRequest> Restores { get; } = [];
        public RepairSpecificationVersion RestoreResult { get; set; } = null!;

        public Task<RepairSpecificationVersion> SaveEstimateAsync(SaveEstimateRequest request, CancellationToken cancellationToken)
        {
            Saves.Add(request);
            return Task.FromResult(specification with
            {
                Details = request.Details,
                Lines = [.. request.Lines.Select((line, index) => new CaseEstimateLineRecord(
                    Guid.NewGuid(), index + 1, line.Type, line.GuideCode, line.Description, line.WorkUnits,
                    line.Price, line.Unpriced, line.PartNumber, line.Betterment, line.EvidenceLabel,
                    line.Justification, ActorKind.Staff, Engineer.SubjectId, Now,
                    line.PaintWorkUnits, line.Quantity, line.Materials))],
            });
        }

        public Task<RepairSpecificationVersion> ScaleAsync(
            ScaleRepairSpecificationRequest request, CancellationToken cancellationToken)
        {
            ScaleSaves.Add(request);
            return Task.FromResult(specification);
        }

        public Task<RepairSpecificationVersion> RemoveScalingAsync(
            RemoveRepairSpecificationScalingRequest request, CancellationToken cancellationToken)
        {
            if (Removals.Count > 0)
            {
                throw new InvalidOperationException("The repair specification has no removable scaling.");
            }
            Removals.Add(request);
            return Task.FromResult(specification);
        }

        public Task<RepairSpecificationVersion> RestoreSnapshotAsync(
            RestoreRepairSpecificationSnapshotRequest request, CancellationToken cancellationToken)
        {
            Restores.Add(request);
            return Task.FromResult(RestoreResult);
        }

        public Task<RepairSpecificationVersion?> GetVersionAsync(Guid caseId, Guid specificationId, CancellationToken cancellationToken) =>
            Task.FromResult<RepairSpecificationVersion?>(
                specificationId == specification.SpecificationId ? specification : null);

        public Task RequireImportAuthorityAsync(ImportRawEstimateRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<RepairSpecificationVersion> SaveImportedEstimateAsync(SaveEstimateRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<RepairSpecificationVersion?> GetCurrentAsync(Guid caseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<RepairSpecificationVersion> DuplicateEstimateAsync(DuplicateEstimateRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task DiscardEstimateAsync(DiscardEstimateRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<RepairSpecificationVersion> SetCurrentEstimateAsync(SetCurrentEstimateRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<RepairSpecificationVersion>> ListEstimatesAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<CaseEstimatePageItem>> ListByCursorAsync(
            Guid caseId, int? afterVersion, Guid? afterId, int fetchCount, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        // Replay belongs to the import route (PR 793); these acts never take it.
        public Task<EstimateImportResult?> ProbeSourceHashReplayAsync(
            Guid caseId,
            string operationKey,
            string sourceSha256,
            CancellationToken cancellationToken) =>
            Task.FromResult<EstimateImportResult?>(null);

        public Task<EstimateImportResult> BindSourceHashReplayAsync(
            Guid caseId,
            string operationKey,
            string sourceSha256,
            Guid estimateId,
            ActionActor actor,
            CancellationToken cancellationToken) =>
            Task.FromResult(new EstimateImportResult(estimateId));
    }

    private sealed class RecordingAssessment(decimal engineerValue, decimal? contractSum = null) : ICaseAssessmentStore
    {
        public Task<CaseAssessmentProjection?> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<CaseAssessmentProjection?>(Projection(caseId));

        private CaseAssessmentProjection Projection(Guid caseId)
        {
            var fields = new List<AssessmentFieldValue>
            {
                new(
                    AssessmentVocabulary.ValueEngineer,
                    engineerValue.ToString(CultureInfo.InvariantCulture),
                    ActorKind.Staff,
                    Engineer.SubjectId,
                    Now),
            };
            if (contractSum is { } sum)
            {
                fields.Add(new(
                    AssessmentVocabulary.Outcome,
                    "contract_repair",
                    ActorKind.Staff,
                    Engineer.SubjectId,
                    Now));
                fields.Add(new(
                    AssessmentVocabulary.SettlementContractSum,
                    sum.ToString(CultureInfo.InvariantCulture),
                    ActorKind.Staff,
                    Engineer.SubjectId,
                    Now));
            }

            return new(
                caseId,
                "CASE-1",
                3,
                CaseLifecycleState.Review,
                null,
                fields,
                [],
                new(null, null, null, null, null, null, "tbc", null, new DateOnly(2026, 9, 21), null, null, null, null));
        }

        public Task<CaseAssessmentProjection> SaveAsync(
            SaveAssessmentRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

    }

}
