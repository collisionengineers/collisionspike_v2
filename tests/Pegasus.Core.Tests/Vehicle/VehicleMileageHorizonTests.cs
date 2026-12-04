using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Vehicle;

/// <summary>
/// 4 December 2026 (#2429): the estimator still answers for a history whose last
/// reading is years old, and the lookup fills nothing from it. A reading exactly
/// 18 calendar months before the lookup still fills; one day more does not.
/// </summary>
public sealed class VehicleMileageHorizonTests
{
    private const string Registration = "AB12CDE";

    /// <summary>
    /// FG67OGN's shape: one reading, first registered in 2017, looked up in
    /// December 2026. The estimator still projects it forward; nothing fills.
    /// </summary>
    [Fact]
    public void AReadingYearsPastTheLookupKeepsTheEstimatorFigureAndFillsNothing()
    {
        var lookupOn = new DateOnly(2026, 12, 4);
        MotTestObservation[] history =
            [new(new(2021, 3, 29), "PASSED", null, 40_393, VehicleMileageUnit.Miles)];

        var estimate = MotMileageEstimationPolicy.Estimate(
            history, lookupOn, new DateOnly(2017, 11, 17));

        Assert.Equal(MotMileageEstimateKind.Estimate, estimate.Kind);
        // The figure production recorded for this history on that day (#2429).
        Assert.Equal(108_680L, estimate.Miles);
        Assert.Null(VehicleMileagePolicy.FillMiles(estimate));
        Assert.Equal(new DateOnly(2021, 3, 29), VehicleMileagePolicy.OutdatedReadingDate(estimate));
    }

    /// <summary>
    /// MD68HCA's shape: a failed test and its same-day pass are one episode, so
    /// the limit is measured from that day's last reading.
    /// </summary>
    [Fact]
    public void ARetestDayIsTheLastReadingTheLimitIsMeasuredFrom()
    {
        var lookupOn = new DateOnly(2026, 12, 4);
        MotTestObservation[] history =
        [
            new(new(2021, 12, 22), "PASSED", new(2022, 12, 21), 22_254, VehicleMileageUnit.Miles),
            new(new(2022, 10, 18), "FAILED", null, 29_863, VehicleMileageUnit.Miles),
            new(new(2022, 10, 18), "PASSED", new(2023, 10, 17), 29_863, VehicleMileageUnit.Miles)
        ];

        var estimate = MotMileageEstimationPolicy.Estimate(history, lookupOn);

        Assert.Equal(MotMileageEstimateKind.Estimate, estimate.Kind);
        // The figure production recorded for this history on that day (#2429).
        Assert.Equal(68_111L, estimate.Miles);
        Assert.Null(VehicleMileagePolicy.FillMiles(estimate));
        Assert.Equal(new DateOnly(2022, 10, 18), VehicleMileagePolicy.OutdatedReadingDate(estimate));
    }

    /// <summary>Eighteen calendar months fills; the day after does not.</summary>
    [Fact]
    public void AReadingExactlyEighteenMonthsOldFillsAndOneDayMoreDoesNot()
    {
        MotTestObservation[] history =
        [
            new(new(2023, 12, 4), "PASSED", null, 10_000, VehicleMileageUnit.Miles),
            new(new(2024, 12, 4), "PASSED", null, 20_000, VehicleMileageUnit.Miles)
        ];

        var inside = MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 6, 4));
        var past = MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 6, 5));

        Assert.Equal(MotMileageEstimateKind.Estimate, inside.Kind);
        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(inside));
        Assert.NotNull(VehicleMileagePolicy.FillMiles(inside));
        Assert.Equal(new DateOnly(2024, 12, 4), VehicleMileagePolicy.OutdatedReadingDate(past));
        Assert.Null(VehicleMileagePolicy.FillMiles(past));
    }

    /// <summary>
    /// An MOT on the lookup day is exact and always fills. Bounds and an
    /// abstention carry no figure to fill and name no reading.
    /// </summary>
    [Fact]
    public void AnExactReadingFillsAndARangeAndAnAbstentionNeitherFillNorNameAReading()
    {
        var lookupOn = new DateOnly(2026, 8, 22);
        MotTestObservation[] onTheDay =
            [new(lookupOn, "PASSED", null, 40_000, VehicleMileageUnit.Miles)];
        MotTestObservation[] droppedOdometer =
        [
            new(new(2024, 9, 25), "PASSED", null, 121_823, VehicleMileageUnit.Miles),
            new(new(2025, 9, 25), "PASSED", null, 21_823, VehicleMileageUnit.Miles)
        ];

        var exact = MotMileageEstimationPolicy.Estimate(onTheDay, lookupOn);
        var range = MotMileageEstimationPolicy.Estimate(droppedOdometer, lookupOn);
        MotTestObservation[] noTests = [];
        var abstention = MotMileageEstimationPolicy.Estimate(noTests, lookupOn);

        Assert.Equal(MotMileageEstimateKind.Exact, exact.Kind);
        Assert.Equal(40_000L, VehicleMileagePolicy.FillMiles(exact));
        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(exact));
        Assert.Equal(MotMileageEstimateKind.QualifiedRange, range.Kind);
        Assert.Null(VehicleMileagePolicy.FillMiles(range));
        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(range));
        Assert.Equal(MotMileageEstimateKind.Abstention, abstention.Kind);
        Assert.Null(VehicleMileagePolicy.FillMiles(abstention));
        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(abstention));
    }

    /// <summary>
    /// An estimate between two readings is read from both, so the earlier one is
    /// never past the limit however long before the lookup it was taken.
    /// </summary>
    [Fact]
    public void AnEstimateBetweenTwoReadingsIsNeverPastTheLimit()
    {
        MotTestObservation[] history =
        [
            new(new(2005, 1, 1), "PASSED", null, 10_000, VehicleMileageUnit.Miles),
            new(new(2023, 1, 1), "PASSED", null, 20_000, VehicleMileageUnit.Miles)
        ];

        var between = MotMileageEstimationPolicy.Estimate(history, new DateOnly(2020, 1, 1));

        Assert.Equal(MotMileageEstimateKind.Estimate, between.Kind);
        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(between));
        Assert.NotNull(VehicleMileagePolicy.FillMiles(between));
    }

    /// <summary>The newest reading is the one the limit is measured from.</summary>
    [Fact]
    public void ANewestReadingInsideTheLimitFillsThoughEveryEarlierReadingIsOld()
    {
        MotTestObservation[] history =
        [
            new(new(2015, 6, 1), "PASSED", null, 5_000, VehicleMileageUnit.Miles),
            new(new(2025, 6, 1), "PASSED", null, 100_000, VehicleMileageUnit.Miles)
        ];

        var estimate = MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 8, 22));

        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(estimate));
        Assert.NotNull(VehicleMileagePolicy.FillMiles(estimate));
    }

    /// <summary>
    /// The page asks about the Case's own registration, compared as the "No MOT
    /// history" test compares it, so another registration names no reading.
    /// </summary>
    [Fact]
    public void TheLimitAnswersOnlyForTheCasesRegistration()
    {
        var readOn = new DateOnly(2021, 3, 29);
        MotTestObservation[] history =
            [new(readOn, "PASSED", null, 40_393, VehicleMileageUnit.Miles)];
        var observation = Observation(
            Registration,
            history,
            MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 12, 4)));

        Assert.Equal(readOn, VehicleMileagePolicy.OutdatedReadingDate(observation, Registration));
        Assert.Equal(readOn, VehicleMileagePolicy.OutdatedReadingDate(observation, "ab12 cde"));
        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(observation, "AB12CDF"));
        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(observation, null));
        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(null, Registration));
    }

    /// <summary>
    /// An estimate read back from a stored observation with no evidence to read
    /// keeps its figure rather than being called past a limit it cannot measure.
    /// </summary>
    [Fact]
    public void AnEstimateWithNoSegmentsIsNotPastTheLimit()
    {
        var estimate = new MotMileageEstimate(
            MotMileageEstimateKind.Estimate,
            new DateOnly(2026, 12, 4),
            108_680,
            100_000,
            120_000,
            null,
            MotMileageEstimationPolicy.MethodKey,
            MotMileageEstimationPolicy.MethodVersion,
            new(
                MotMileageEstimationPolicy.MethodKey,
                MotMileageEstimationPolicy.MethodVersion,
                [],
                [],
                [],
                [],
                []));

        Assert.Null(VehicleMileagePolicy.OutdatedReadingDate(estimate));
        Assert.Equal(108_680L, VehicleMileagePolicy.FillMiles(estimate));
    }

    /// <summary>
    /// The box's hover title names the reading the answer was taken from:
    /// FG67OGN's single March 2021 reading, which the limit also measures from.
    /// </summary>
    [Fact]
    public void TheLastMotReadingIsTheOutdatedReadingTheAnswerRestsOn()
    {
        var readOn = new DateOnly(2021, 3, 29);
        MotTestObservation[] history =
            [new(readOn, "PASSED", null, 40_393, VehicleMileageUnit.Miles)];
        var observation = Observation(
            Registration, history, MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 12, 4)));

        var reading = Assert.IsType<MotMileagePoint>(
            VehicleMileagePolicy.LastMotReading(observation, Registration));

        Assert.Equal(readOn, reading.ObservedOn);
        Assert.Equal(40_393L, reading.Miles);
    }

    /// <summary>It answers inside the limit too: it is not a rule about outdated readings.</summary>
    [Fact]
    public void TheLastMotReadingIsTheNewestReadingInsideTheLimit()
    {
        MotTestObservation[] history =
        [
            new(new(2024, 9, 25), "PASSED", null, 109_500, VehicleMileageUnit.Miles),
            new(new(2025, 9, 25), "PASSED", null, 121_823, VehicleMileageUnit.Miles)
        ];
        var observation = Observation(
            Registration, history, MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 8, 22)));

        var reading = Assert.IsType<MotMileagePoint>(
            VehicleMileagePolicy.LastMotReading(observation, Registration));

        Assert.Equal(new DateOnly(2025, 9, 25), reading.ObservedOn);
        Assert.Equal(121_823L, reading.Miles);
    }

    /// <summary>A failed test and its same-day pass are one reading: the pass's.</summary>
    [Fact]
    public void TheLastMotReadingIsTheSameDayPassOfARetestedDay()
    {
        MotTestObservation[] history =
        [
            new(new(2021, 12, 22), "PASSED", new(2022, 12, 21), 22_254, VehicleMileageUnit.Miles),
            new(new(2022, 10, 18), "FAILED", null, 29_863, VehicleMileageUnit.Miles),
            new(new(2022, 10, 18), "PASSED", new(2023, 10, 17), 29_863, VehicleMileageUnit.Miles)
        ];
        var observation = Observation(
            Registration, history, MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 12, 4)));

        var reading = Assert.IsType<MotMileagePoint>(
            VehicleMileagePolicy.LastMotReading(observation, Registration));

        Assert.Equal(new DateOnly(2022, 10, 18), reading.ObservedOn);
        Assert.Equal(29_863L, reading.Miles);
    }

    /// <summary>
    /// Another registration, no observation, no estimate and an abstention all
    /// name no reading, so the box carries no title.
    /// </summary>
    [Fact]
    public void TheLastMotReadingAnswersOnlyForTheCasesRegistrationWithAnEstimate()
    {
        var readOn = new DateOnly(2021, 3, 29);
        MotTestObservation[] history =
            [new(readOn, "PASSED", null, 40_393, VehicleMileageUnit.Miles)];
        var answered = Observation(
            Registration, history, MotMileageEstimationPolicy.Estimate(history, new DateOnly(2026, 12, 4)));
        MotTestObservation[] noTests = [];
        var abstained = Observation(
            Registration, noTests, MotMileageEstimationPolicy.Estimate(noTests, new DateOnly(2026, 12, 4)));
        var noEstimate = Observation(Registration, history, null);

        Assert.Equal(readOn, VehicleMileagePolicy.LastMotReading(answered, "ab12 cde")?.ObservedOn);
        Assert.Null(VehicleMileagePolicy.LastMotReading(answered, "AB12CDF"));
        Assert.Null(VehicleMileagePolicy.LastMotReading(answered, null));
        Assert.Null(VehicleMileagePolicy.LastMotReading(null, Registration));
        Assert.Null(VehicleMileagePolicy.LastMotReading(noEstimate, Registration));
        Assert.Null(VehicleMileagePolicy.LastMotReading(abstained, Registration));
    }

    private static VehicleLookupObservation Observation(
        string registration,
        IReadOnlyList<MotTestObservation> tests,
        MotMileageEstimate? estimate)
    {
        var at = new DateTimeOffset(2026, 12, 4, 7, 17, 1, TimeSpan.Zero);
        return new(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            1,
            VehicleLookupOutcome.Current,
            registration,
            new("dvla-ves+dvsa-mot-history", "ves-1.2+mot-history-v1", "identity", at, at, at),
            null,
            tests,
            null,
            estimate,
            null,
            at);
    }
}
