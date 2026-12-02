using System.Text.Json;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Vehicle;

/// <summary>
/// docs/product/vehicle-checks-and-valuations.md's conservative MOT mileage estimation over invented chronological
/// histories built here, counted in days from one invented date.
/// </summary>
public sealed class MotMileageEstimationPolicyTests
{
    private static readonly DateOnly Origin = new(2030, 1, 15);

    // Four 365-day intervals at 25, 30, 27 and 29 miles a day.
    private static readonly MotTestObservation[] Steady =
    [
        Passed(0, 20_000),
        Passed(365, 29_125),
        Passed(730, 40_075),
        Passed(1_095, 49_930),
        Passed(1_460, 60_515)
    ];

    // The same odometer, then a replacement the next reading confirms.
    private static readonly MotTestObservation[] Replaced =
    [
        Passed(0, 50_000),
        Passed(365, 60_000),
        Passed(730, 5_000),
        Passed(1_095, 15_000)
    ];

    [Fact]
    public void ResultIsIndependentOfInputOrder()
    {
        MotTestObservation[] history =
        [
            .. Steady,
            Test(365, "FAILED", 29_125),
            Test(1_100, "PASSED", null),
            Test(1_460, "passed", 60_515),
            new(On(1_460), "PASSED", null, 97_389, VehicleMileageUnit.Kilometres)
        ];
        MotTestObservation[][] orders =
        [
            [.. Enumerable.Reverse(history)],
            [.. history.Skip(4), .. history.Take(4)],
            [.. history.Where((_, index) => index % 2 == 1), .. history.Where((_, index) => index % 2 == 0)]
        ];
        int[] days = [-10, 1_095, 1_195, 1_825, 1_826, 2_000];

        foreach (var day in days)
        {
            var expected = Json(MotMileageEstimationPolicy.Estimate(history, On(day)));

            Assert.All(orders, order =>
                Assert.Equal(expected, Json(MotMileageEstimationPolicy.Estimate(order, On(day)))));
            // Integers and decimals only, so a stored copy reads back unchanged.
            Assert.Equal(expected, Json(JsonSerializer.Deserialize<MotMileageEstimate>(expected)!));
        }
    }

    [Fact]
    public void UnrecognisedUnitsAreSetAsideNotDeleted()
    {
        MotTestObservation[] history =
        [
            Passed(0, 20_000),
            new(On(100), "PASSED", null, null, VehicleMileageUnit.Miles),
            new(On(200), "PASSED", null, 25_000, null),
            new(On(300), "PASSED", null, 27_000, (VehicleMileageUnit)99),
            new(On(400), "PASSED", null, -5, VehicleMileageUnit.Miles),
            new(On(500), "PASSED", null, 48_280, VehicleMileageUnit.Kilometres)
        ];

        var evidence = MotMileageEstimationPolicy.Estimate(history, On(600)).Evidence;

        Assert.Equal(history, evidence.Observations);
        MotMileageSetAsideObservation[] setAside =
        [
            new(history[1], MotReadingUnusableReason.NoMileage),
            new(history[2], MotReadingUnusableReason.NoUnit),
            new(history[3], MotReadingUnusableReason.UndefinedUnit),
            new(history[4], MotReadingUnusableReason.NegativeMileage)
        ];
        Assert.Equal(setAside, evidence.SetAsideObservations);
        MotMileageReading[] readings =
        [
            new(On(0), On(0), 20_000, null),
            new(On(500), On(500), VehicleMileagePolicy.ToMiles(48_280, VehicleMileageUnit.Kilometres), null)
        ];
        Assert.Equal(readings, evidence.Readings);
        Assert.Equal(30_000L, evidence.Readings[1].Miles);
    }

    [Fact]
    public void FailAndRetestIsOneEpisode()
    {
        MotTestObservation[] history =
        [
            Passed(0, 20_000),
            Test(365, "FAILED", 30_000),
            Test(375, "passed", 30_010),
            Test(730, "failed", 40_000),
            Test(745, "FAILED", 40_005),
            // 30 days after the second failure: still its retest.
            Test(775, "PASSED", 40_020),
            Test(1_095, "FAILED", 50_000),
            // 31 days after: a test of its own.
            Test(1_126, "PASSED", 50_100)
        ];

        var evidence = MotMileageEstimationPolicy.Estimate(history, On(1_200)).Evidence;

        MotMileageReading[] readings =
        [
            new(On(0), On(0), 20_000, null),
            new(On(365), On(375), 30_010, null),
            new(On(730), On(775), 40_020, null),
            new(On(1_095), On(1_095), 50_000, null),
            new(On(1_126), On(1_126), 50_100, null)
        ];
        Assert.Equal(readings, evidence.Readings);
        int[] spans = [375, 400, 320, 31];
        Assert.Equal(spans, evidence.Intervals.Select(interval => interval.Days));

        // Disagreeing readings on the retest's day leave the episode unread,
        // though the failed test before them read the odometer.
        var conflicting = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 20_000), Test(365, "FAILED", 30_000), Test(370, "PASSED", 30_050), Test(370, "PASSED", 30_500)],
            On(400)).Evidence;
        Assert.Equal(
            new MotMileageReading(On(365), On(370), null, MotMileageSetAsideReason.ConflictingReadings),
            conflicting.Readings[1]);
    }

    [Fact]
    public void ImplausibleAndShortIntervalsAreSetAsideAndKept()
    {
        MotTestObservation[] history =
        [
            Passed(0, 10_000),
            Passed(365, 20_000),
            Passed(425, 21_000),
            Passed(790, 31_000),
            Passed(1_155, 177_000)
        ];

        var evidence = MotMileageEstimationPolicy.Estimate(history, On(1_200)).Evidence;

        MotMileageSetAsideReason?[] reasons =
        [
            null,
            MotMileageSetAsideReason.ShortSpan,
            null,
            MotMileageSetAsideReason.ImplausibleRate
        ];
        Assert.Equal(reasons, evidence.Intervals.Select(interval => interval.SetAsideReason));
        Assert.Equal(60, evidence.Intervals[1].Days);
        Assert.Equal(400m, evidence.Intervals[3].MilesPerDay);
        // Kept with no weight in the rate; every reading stays in the segment.
        Assert.Null(evidence.Intervals[1].Weight);
        Assert.Null(evidence.Intervals[3].Weight);
        Assert.NotNull(evidence.Intervals[0].Weight);
        Assert.NotNull(evidence.Intervals[2].Weight);
        Assert.Equal(
            history.Select(test => new MotMileagePoint(test.TestDate, test.Mileage!.Value)),
            Assert.Single(evidence.Segments).Readings);
    }

    [Fact]
    public void ACorroboratedDropStartsASegmentALoneDropDoesNot()
    {
        var replaced = MotMileageEstimationPolicy.Estimate(Replaced, On(1_200)).Evidence;

        Assert.Equal(2, replaced.Segments.Count);
        MotMileagePoint[] newOdometer = [new(On(730), 5_000), new(On(1_095), 15_000)];
        Assert.Equal(newOdometer, replaced.Segments[1].Readings);
        Assert.Equal(MotMileageSetAsideReason.NegativeDelta, replaced.Intervals[1].SetAsideReason);
        Assert.All(replaced.Readings, reading => Assert.Null(reading.SetAsideReason));

        // 6,000 then 70,000: the next reading is at or above the post-drop
        // reading, so the drop is corroborated however far the next one climbs.
        var climbing = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 50_000), Passed(365, 60_000), Passed(730, 6_000), Passed(1_095, 70_000)],
            On(1_200)).Evidence;

        Assert.Equal(2, climbing.Segments.Count);
        MotMileagePoint[] fromTheDrop = [new(On(730), 6_000), new(On(1_095), 70_000)];
        Assert.Equal(fromTheDrop, climbing.Segments[1].Readings);
        Assert.All(climbing.Readings, reading => Assert.Null(reading.SetAsideReason));

        // 6,000 then 5,000, which nothing follows: neither drop is
        // corroborated, so both are set aside and the segment continues from
        // 60,000.
        var lone = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 50_000), Passed(365, 60_000), Passed(730, 6_000), Passed(1_095, 5_000)],
            On(1_200)).Evidence;

        MotMileagePoint[] kept = [new(On(0), 50_000), new(On(365), 60_000)];
        Assert.Equal(kept, Assert.Single(lone.Segments).Readings);
        MotMileageSetAsideReason?[] readingReasons =
        [
            null,
            null,
            MotMileageSetAsideReason.UncorroboratedDrop,
            MotMileageSetAsideReason.UncorroboratedDrop
        ];
        Assert.Equal(readingReasons, lone.Readings.Select(reading => reading.SetAsideReason));
        MotMileageSetAsideReason?[] intervalReasons =
        [
            null,
            MotMileageSetAsideReason.NegativeDelta,
            MotMileageSetAsideReason.NegativeDelta
        ];
        Assert.Equal(intervalReasons, lone.Intervals.Select(interval => interval.SetAsideReason));
        Assert.Equal(60_000L, lone.Intervals[2].StartMiles);
        Assert.Equal(730, lone.Intervals[2].Days);
    }

    [Fact]
    public void RateIsAWeightedMedianNotAMean()
    {
        // Rates 25, 30, 27 and 29 a day: the mean is 27.75, and the newest
        // intervals weigh most.
        var steady = MotMileageEstimationPolicy.Estimate(Steady, On(1_500)).Evidence;

        Assert.Equal(29m, Assert.Single(steady.Segments).MilesPerDay);
        decimal?[] weights = [146m, 182.5m, 266_450m / 1_095, 365m];
        Assert.Equal(weights, steady.Intervals.Select(interval => interval.Weight));

        // Rates 20, 22, 290 and 21 a day: one plausible outlier moves the mean
        // to 88.25 and leaves the median where the others are.
        var outlier = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 10_000), Passed(365, 17_300), Passed(730, 25_330), Passed(1_095, 131_180), Passed(1_460, 138_845)],
            On(1_500)).Evidence;

        Assert.Equal(21m, Assert.Single(outlier.Segments).MilesPerDay);

        // Spans of 500 and 400 days both count as QualitySpanCapDays.
        var capped = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 10_000), Passed(500, 20_000), Passed(900, 30_000)],
            On(1_000)).Evidence;

        decimal?[] cappedWeights = [365m * 730 / 1_130, 365m];
        Assert.Equal(cappedWeights, capped.Intervals.Select(interval => interval.Weight));
    }

    [Fact]
    public void ExactDateDelegatesToTheLatestObservationPolicy()
    {
        var exact = MotMileageEstimationPolicy.Estimate(Steady, On(1_095));

        Assert.Equal(MotMileageEstimateKind.Exact, exact.Kind);
        Assert.Equal(VehicleMileagePolicy.Calculate([Steady[3]])!.Value, exact.Miles);
        Assert.Equal("latest-mot-observation", exact.MethodKey);
        Assert.Equal(2, exact.MethodVersion);
        Assert.Null(exact.Low);
        Assert.Null(exact.High);

        // A failed test's own date reads its own odometer, in miles, though
        // its episode reads as the retest.
        var failed = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 20_000), new(On(365), "FAILED", null, 48_280, VehicleMileageUnit.Kilometres), Passed(380, 30_020)],
            On(365));

        Assert.Equal(MotMileageEstimateKind.Exact, failed.Kind);
        Assert.Equal(VehicleMileagePolicy.ToMiles(48_280, VehicleMileageUnit.Kilometres), failed.Miles);

        // Off an MOT date the figure is this method's own.
        var between = MotMileageEstimationPolicy.Estimate(Steady, On(1_195));
        Assert.Equal(MotMileageEstimationPolicy.MethodKey, between.MethodKey);
        Assert.Equal(MotMileageEstimationPolicy.MethodVersion, between.MethodVersion);
    }

    [Fact]
    public void InterpolatesOnlyInsideASegment()
    {
        // 100 of the 365 days from 49,930 to 60,515, within the widest
        // holdout miss of 5 a day.
        var inside = MotMileageEstimationPolicy.Estimate(Steady, On(1_195));

        Assert.Equal(MotMileageEstimateKind.Estimate, inside.Kind);
        Assert.Equal(52_830L, inside.Miles);
        Assert.Equal(52_330L, inside.Low);
        Assert.Equal(53_330L, inside.High);

        // Between the old odometer's 60,000 and the new one's 5,000 either
        // could be fitted: a range from zero, not a blend of the two.
        var across = MotMileageEstimationPolicy.Estimate(Replaced, On(500));

        Assert.Equal(MotMileageEstimateKind.QualifiedRange, across.Kind);
        Assert.Null(across.Miles);
        Assert.Equal(0L, across.Low);
        Assert.Equal(60_000L + (135 * MotMileageEstimationPolicy.MaxPlausibleMilesPerDay), across.High);

        // Inside the new odometer's segment, with no holdout yet: linear,
        // bounded by the two readings.
        var second = MotMileageEstimationPolicy.Estimate(Replaced, On(900));

        Assert.Equal(MotMileageEstimateKind.Estimate, second.Kind);
        Assert.Equal(9_658L, second.Miles);
        Assert.Equal(5_000L, second.Low);
        Assert.Equal(15_000L, second.High);
    }

    [Fact]
    public void ForecastAfterTheLatestReadingIsAlwaysAnEstimate()
    {
        var oneYear = MotMileageEstimationPolicy.Estimate(Steady, On(1_825));

        Assert.Equal(MotMileageEstimateKind.Estimate, oneYear.Kind);
        Assert.False(oneYear.NonProbabilistic);
        // 60,515 + 29 a day for 365 days, give or take 5 a day.
        Assert.Equal(71_100L, oneYear.Miles);
        Assert.Equal(69_275L, oneYear.Low);
        Assert.Equal(72_925L, oneYear.High);

        // No horizon: a day further on is still a figure (operator, 5 November 2026).
        var further = MotMileageEstimationPolicy.Estimate(Steady, On(1_826));

        Assert.Equal(MotMileageEstimateKind.Estimate, further.Kind);
        Assert.Equal(71_129L, further.Miles);
        Assert.Equal(69_299L, further.Low);
        Assert.Equal(72_959L, further.High);
    }

    [Fact]
    public void IntervalsComeOnlyFromChronologicalHoldouts()
    {
        var segment = Assert.Single(MotMileageEstimationPolicy.Estimate(Steady, On(1_825)).Evidence.Segments);

        // The first two readings have no clean interval before them; 40,075
        // is predicted at 25 a day from the first two readings, 49,930 at 30
        // a day from the first three and 60,515 at 27 a day from the first four.
        MotMileageHoldout[] holdouts =
        [
            new(On(730), 40_075, 365, 38_250, 1_825),
            new(On(1_095), 49_930, 365, 51_025, -1_095),
            new(On(1_460), 60_515, 365, 59_785, 730)
        ];
        Assert.Equal(holdouts, segment.Holdouts);

        // A later reading never changes an earlier prediction.
        var revised = MotMileageEstimationPolicy.Estimate([.. Steady[..4], Passed(1_460, 70_000)], On(1_825));

        Assert.Equal(holdouts[0], Assert.Single(revised.Evidence.Segments).Holdouts[0]);
    }

    [Fact]
    public void SparseHistoryStillGivesAFigureNeverAPrior()
    {
        // One reading and no rate: the reading stands, up to the plausibility ceiling.
        var single = MotMileageEstimationPolicy.Estimate([Passed(0, 30_000)], On(200));

        Assert.Equal(MotMileageEstimateKind.Estimate, single.Kind);
        Assert.Equal(30_000L, single.Miles);
        Assert.Equal(30_000L, single.Low);
        Assert.Equal(30_000L + (200 * MotMileageEstimationPolicy.MaxPlausibleMilesPerDay), single.High);

        // Two clean intervals: 30 a day, and the one holdout (40,075 from 25
        // a day) misses by 5 a day.
        var three = MotMileageEstimationPolicy.Estimate(Steady[..3], On(830));
        var segment = Assert.Single(three.Evidence.Segments);

        Assert.Equal(30m, segment.MilesPerDay);
        Assert.Single(segment.Holdouts);
        Assert.Equal(MotMileageEstimateKind.Estimate, three.Kind);
        Assert.Equal(43_075L, three.Miles);
        Assert.Equal(42_575L, three.Low);
        Assert.Equal(43_575L, three.High);

        // Before the first reading the floor is zero.
        var before = MotMileageEstimationPolicy.Estimate(Steady, On(-100));

        Assert.Equal(MotMileageEstimateKind.QualifiedRange, before.Kind);
        Assert.True(before.NonProbabilistic);
        Assert.Null(before.Miles);
        Assert.Equal(0L, before.Low);
        Assert.Equal(20_000L, before.High);
    }

    [Fact]
    public void AnUnconfirmedLatestDropGivesNoFigure()
    {
        // 6,000 after 60,000 with nothing after it: either odometer may be
        // right, so the answer is bounds from zero (operator, 5 November 2026).
        var dropped = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 50_000), Passed(365, 60_000), Passed(730, 6_000)],
            On(800));

        Assert.Equal(MotMileageEstimateKind.QualifiedRange, dropped.Kind);
        Assert.Null(dropped.Miles);
        Assert.Equal(0L, dropped.Low);
        Assert.Equal(60_000L + (435 * MotMileageEstimationPolicy.MaxPlausibleMilesPerDay), dropped.High);
    }

    // QCL26005-p (ME17EBA, 5 November 2026): one clean interval of 107 a day
    // (Jan to Apr is under MinIntervalDays) used to leave only a range and
    // fill nothing. One interval now gives the rate.
    [Fact]
    public void OneCleanIntervalProjectsTheLatestReading()
    {
        MotTestObservation[] history =
        [
            new(new(2026, 1, 26), "PASSED", new(2027, 1, 25), 43_007, VehicleMileageUnit.Miles),
            new(new(2026, 4, 8), "FAILED", null, 43_742, VehicleMileageUnit.Miles),
            new(new(2026, 4, 10), "PASSED", new(2027, 4, 9), 43_749, VehicleMileageUnit.Miles),
            new(new(2026, 10, 5), "FAILED", null, 62_801, VehicleMileageUnit.Miles),
            new(new(2026, 10, 5), "PASSED", new(2027, 10, 4), 62_801, VehicleMileageUnit.Miles)
        ];

        var estimate = MotMileageEstimationPolicy.Estimate(history, new(2026, 11, 5));

        Assert.Equal(MotMileageEstimateKind.Estimate, estimate.Kind);
        // 62,801 + 19,052 / 178 a day for 31 days.
        Assert.Equal(66_119L, estimate.Miles);
        Assert.Equal(62_801L, estimate.Low);
        Assert.Equal(62_801L + (31 * MotMileageEstimationPolicy.MaxPlausibleMilesPerDay), estimate.High);
        Assert.Equal(MotMileageEstimationPolicy.MethodKey, estimate.MethodKey);
    }

    // Operator, 11 November 2026: a first odometer with a reading and
    // no rate of its own is carried forward at the vehicle's lifetime rate.
    [Fact]
    public void NoRateProjectsAtTheLifetimeRateFromFirstRegistration()
    {
        // One reading of 30,000 at 1,000 days old is 30 a day.
        var single = MotMileageEstimationPolicy.Estimate([Passed(0, 30_000)], On(200), On(-1_000));

        Assert.Equal(MotMileageEstimateKind.Estimate, single.Kind);
        Assert.Equal(36_000L, single.Miles);
        Assert.Equal(30_000L, single.Low);
        Assert.Equal(30_000L + (200 * MotMileageEstimationPolicy.MaxPlausibleMilesPerDay), single.High);
        Assert.Equal(MotMileageEstimationPolicy.MethodKey, single.MethodKey);
        Assert.Equal(
            new MotMileageInterval(On(-1_000), 0, On(0), 30_000, 1_000, 30m, null, null),
            single.Evidence.Lifetime);
        Assert.Null(Assert.Single(single.Evidence.Segments).MilesPerDay);

        // Two readings 60 days apart give no rate of their own; the lifetime
        // runs to the later one: 31,800 over 1,060 days is 30 a day.
        var shortPair = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 30_000), Passed(60, 31_800)],
            On(260),
            On(-1_000));

        Assert.Equal(MotMileageSetAsideReason.ShortSpan, Assert.Single(shortPair.Evidence.Intervals).SetAsideReason);
        Assert.Equal(37_800L, shortPair.Miles);
        Assert.Equal(On(60), shortPair.Evidence.Lifetime?.EndedOn);
    }

    [Fact]
    public void TheLatestReadingStandsWhereTheLifetimeGivesNoRate()
    {
        // No first-registration date, or one that is not before the reading.
        var undated = MotMileageEstimationPolicy.Estimate([Passed(0, 30_000)], On(200));
        var registeredLater = MotMileageEstimationPolicy.Estimate([Passed(0, 30_000)], On(200), On(0));

        Assert.Equal(30_000L, undated.Miles);
        Assert.Null(undated.Evidence.Lifetime);
        Assert.Equal(30_000L, registeredLater.Miles);
        Assert.Null(registeredLater.Evidence.Lifetime);

        // A lifetime answers to the limits every interval does: 89 days is
        // too short and 301 a day too steep. Each is kept, set aside.
        var young = MotMileageEstimationPolicy.Estimate([Passed(0, 3_000)], On(200), On(-89));
        var steep = MotMileageEstimationPolicy.Estimate([Passed(0, 30_100)], On(200), On(-100));

        Assert.Equal(3_000L, young.Miles);
        Assert.Equal(MotMileageSetAsideReason.ShortSpan, young.Evidence.Lifetime?.SetAsideReason);
        Assert.Equal(30_100L, steep.Miles);
        Assert.Equal(MotMileageSetAsideReason.ImplausibleRate, steep.Evidence.Lifetime?.SetAsideReason);
    }

    [Fact]
    public void TheLifetimeRateIsOnlyForAFirstOdometerWithNoRate()
    {
        // A clean interval's rate answers and the date takes no part.
        Assert.Equal(
            Json(MotMileageEstimationPolicy.Estimate(Steady, On(1_825))),
            Json(MotMileageEstimationPolicy.Estimate(Steady, On(1_825), On(-1_000))));

        // A replaced odometer no longer counts from first registration: its
        // two readings 30 days apart give no rate, and the latest stands.
        var replaced = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 50_000), Passed(365, 60_000), Passed(730, 5_000), Passed(760, 6_000)],
            On(960),
            On(-1_000));

        Assert.Equal(2, replaced.Evidence.Segments.Count);
        Assert.Equal(MotMileageEstimateKind.Estimate, replaced.Kind);
        Assert.Equal(6_000L, replaced.Miles);
        Assert.Null(replaced.Evidence.Lifetime);

        // A latest drop nothing confirms still gives bounds, not a figure.
        var dropped = MotMileageEstimationPolicy.Estimate(
            [Passed(0, 50_000), Passed(60, 6_000)],
            On(200),
            On(-1_000));

        Assert.Equal(MotMileageEstimateKind.QualifiedRange, dropped.Kind);
        Assert.Null(dropped.Miles);
        Assert.Null(dropped.Evidence.Lifetime);
    }

    [Fact]
    public void NoHistoryAndConflictsAbstain()
    {
        var none = MotMileageEstimationPolicy.Estimate([], On(0));

        Assert.Equal(MotMileageEstimateKind.Abstention, none.Kind);
        Assert.Equal(MotMileageAbstentionReason.NoMotHistory, none.AbstentionReason);
        Assert.Null(none.Miles);
        Assert.Null(none.Low);
        Assert.Null(none.High);

        var unusable = MotMileageEstimationPolicy.Estimate(
            [new(On(0), "PASSED", null, null, null), new(On(365), "PASSED", null, -1, VehicleMileageUnit.Miles)],
            On(400));

        Assert.Equal(MotMileageAbstentionReason.NoUsableReadings, unusable.AbstentionReason);

        MotTestObservation[] disagreeing =
        [
            Passed(0, 30_000),
            new(On(0), "PASSED", null, 48_280, VehicleMileageUnit.Kilometres),
            Passed(365, 40_000),
            Passed(365, 40_500)
        ];

        // The same reading in two units agrees; two different readings do not.
        Assert.Equal(MotMileageEstimateKind.Exact, MotMileageEstimationPolicy.Estimate(disagreeing, On(0)).Kind);
        var onConflict = MotMileageEstimationPolicy.Estimate(disagreeing, On(365));
        Assert.Equal(MotMileageEstimateKind.Abstention, onConflict.Kind);
        Assert.Equal(MotMileageAbstentionReason.ConflictingReadings, onConflict.AbstentionReason);

        var everyDayConflicts = MotMileageEstimationPolicy.Estimate([Passed(0, 30_000), Passed(0, 30_500)], On(100));
        Assert.Equal(MotMileageAbstentionReason.ConflictingReadings, everyDayConflicts.AbstentionReason);
    }

    [Theory]
    [InlineData("exact-agrees", true, 1_095, 49_930L, false)]
    [InlineData("exact-differs", true, 1_095, 49_931L, true)]
    [InlineData("estimate-low-edge", true, 1_825, 69_275L, false)]
    [InlineData("estimate-high-edge", true, 1_825, 72_925L, false)]
    [InlineData("estimate-below", true, 1_825, 69_274L, true)]
    [InlineData("estimate-above", true, 1_825, 72_926L, true)]
    [InlineData("range-inside", true, -100, 10_000L, false)]
    [InlineData("range-above", true, -100, 20_001L, true)]
    [InlineData("abstention", false, 0, 123_456L, false)]
    public void ContradictsFollowsTheKind(string row, bool withHistory, int day, long caseMiles, bool contradicts)
    {
        _ = row;
        var estimate = MotMileageEstimationPolicy.Estimate(withHistory ? Steady : [], On(day));

        Assert.Equal(contradicts, estimate.Contradicts(caseMiles));
    }

    private static DateOnly On(int day) => Origin.AddDays(day);

    private static MotTestObservation Passed(int day, long miles) => Test(day, "PASSED", miles);

    private static MotTestObservation Test(int day, string status, long? miles) =>
        new(On(day), status, null, miles, VehicleMileageUnit.Miles);

    private static string Json(MotMileageEstimate estimate) => JsonSerializer.Serialize(estimate);
}
