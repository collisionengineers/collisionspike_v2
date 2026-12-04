
namespace Pegasus.Core.Vehicle;

public sealed record VehicleMileageCalculation(
    long Value,
    VehicleMileageUnit Unit,
    DateOnly ObservedOn,
    string MethodKey,
    int MethodVersion,
    int SupportingObservationCount);

/// <summary>Why an MOT test gives no usable odometer reading.</summary>
public enum MotReadingUnusableReason
{
    NoMileage,
    NoUnit,
    UndefinedUnit,
    NegativeMileage
}

/// <summary>
/// Produces only the latest exact MOT odometer observation. It performs no extrapolation,
/// unit conversion, cohort inference, or valuation. Conflicting readings on the latest date
/// remain unresolved rather than selecting one by input order.
/// </summary>
public static class VehicleMileagePolicy
{
    public const string MethodKey = "latest-mot-observation";

    /// <summary>
    /// Version 2 states the derived mileage in miles whatever unit the MOT
    /// recorded, per operator direction (2026-08-21). A kilometre reading
    /// used to travel through unconverted, and every consumer that asks for
    /// miles — the Assessment prefill among them — simply ignored it, so an
    /// imported vehicle showed no mileage at all despite a full MOT history.
    /// </summary>
    public const int MethodVersion = 2;

    /// <summary>Exact, by definition: one mile is 1.609344 kilometres.</summary>
    private const double KilometresPerMile = 1.609344;

    /// <summary>
    /// The MOT reading expressed in miles. Rounds to the nearest whole mile
    /// away from zero, so a converted value never reads as more precise than
    /// the odometer it came from. The raw observation keeps its own unit —
    /// only the derived Case value is normalised.
    /// </summary>
    public static long ToMiles(long value, VehicleMileageUnit unit) =>
        unit == VehicleMileageUnit.Kilometres
            ? (long)Math.Round(value / KilometresPerMile, MidpointRounding.AwayFromZero)
            : value;

    /// <summary>
    /// The lookup answered for the Case's current registration and DVSA holds no
    /// MOT test, so there is no odometer reading to give (operator, 9 October
    /// 2026: a vehicle before its first MOT). DVSA answers that either as an
    /// empty history or as its "no MOT" not-found beside the DVLA record.
    /// </summary>
    public static bool HasNoMotHistory(VehicleLookupObservation? observation, string? registration) =>
        observation is
        {
            Outcome: VehicleLookupOutcome.Current or VehicleLookupOutcome.Stale or VehicleLookupOutcome.Partial,
            MotTests.Count: 0,
            Mileage: null
        }
        && (observation.Failure is null || observation.Failure.Code == VehicleLookupFailure.DvsaNotFound)
        && IsForRegistration(observation, registration);

    /// <summary>
    /// An estimate carried forward from a reading more than this many calendar
    /// months before the lookup fills no mileage (operator, 4 December 2026).
    /// </summary>
    public const int EstimateReadingLimitMonths = 18;

    /// <summary>
    /// The date of the reading <paramref name="estimate"/> was carried forward
    /// from, when the lookup is more than
    /// <see cref="EstimateReadingLimitMonths"/> months after it (operator, 4
    /// December 2026). Null for a reading inside the limit, an exact reading,
    /// an estimate between two readings, a qualified range and an abstention.
    /// </summary>
    public static DateOnly? OutdatedReadingDate(MotMileageEstimate? estimate)
    {
        if (estimate is not { Kind: MotMileageEstimateKind.Estimate })
        {
            return null;
        }

        // An interpolated estimate's last reading is after the day asked for,
        // so it is never past the limit.
        return LastReading(estimate) is { ObservedOn: var readOn }
            && estimate.AsOf > readOn.AddMonths(EstimateReadingLimitMonths)
            ? readOn
            : null;
    }

    /// <summary>
    /// The last MOT reading the lookup could use, with the day of its test, where
    /// the lookup answered for the Case's current registration (operator, 4
    /// December 2026: the Mileage box shows it on hover). It is the last reading
    /// of the odometer the answer was taken from, so it is the reading
    /// <see cref="OutdatedReadingDate(MotMileageEstimate)"/> measures from.
    /// </summary>
    public static MotMileagePoint? LastMotReading(VehicleLookupObservation? observation, string? registration) =>
        observation is not null && IsForRegistration(observation, registration)
            ? LastReading(observation.Estimate)
            : null;

    // The segment the estimator answered from, and its last reading.
    private static MotMileagePoint? LastReading(MotMileageEstimate? estimate)
    {
        if (estimate?.Evidence?.Segments is not { } segments)
        {
            return null;
        }

        var asOf = estimate.AsOf;
        return segments
            .LastOrDefault(item => item.Readings is [var first, ..] && first.ObservedOn <= asOf)
            ?.Readings[^1];
    }

    /// <summary>
    /// The miles a lookup may fill the Case mileage with: the estimate's figure,
    /// unless it rests on a reading past the limit
    /// (<see cref="OutdatedReadingDate(MotMileageEstimate)"/>; operator, 4
    /// December 2026).
    /// </summary>
    public static long? FillMiles(MotMileageEstimate? estimate) =>
        OutdatedReadingDate(estimate) is null ? estimate?.Miles : null;

    /// <summary>
    /// The outdated reading's date where the lookup answered for the Case's
    /// current registration, so the Case can say why the mileage is empty
    /// (operator, 4 December 2026).
    /// </summary>
    public static DateOnly? OutdatedReadingDate(VehicleLookupObservation? observation, string? registration) =>
        observation is not null && IsForRegistration(observation, registration)
            ? OutdatedReadingDate(observation.Estimate)
            : null;

    private static bool IsForRegistration(VehicleLookupObservation observation, string? registration) =>
        registration is not null
        && string.Equals(
            observation.Registration,
            new string(registration.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray()),
            StringComparison.Ordinal);

    /// <summary>
    /// Why <paramref name="observation"/> gives no usable odometer reading, or
    /// null when it gives one. The one usable-reading test: <see cref="Calculate"/>
    /// skips such a test and <see cref="MotMileageEstimationPolicy"/> sets it aside.
    /// </summary>
    public static MotReadingUnusableReason? UnusableReason(MotTestObservation observation) =>
        observation.Mileage is not { } value ? MotReadingUnusableReason.NoMileage
        : observation.MileageUnit is not { } unit ? MotReadingUnusableReason.NoUnit
        : !Enum.IsDefined(unit) ? MotReadingUnusableReason.UndefinedUnit
        : value < 0 ? MotReadingUnusableReason.NegativeMileage
        : null;

    public static VehicleMileageCalculation? Calculate(
        IReadOnlyList<MotTestObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);

        DateOnly? latestDate = null;
        long latestMiles = 0;
        var supportingCount = 0;
        var conflicting = false;

        foreach (var observation in observations)
        {
            if (UnusableReason(observation) is not null)
            {
                continue;
            }

            // Compared in miles, so the same reading recorded once in miles
            // and once in kilometres agrees with itself instead of reading
            // as a conflict and abstaining.
            var miles = ToMiles(observation.Mileage!.Value, observation.MileageUnit!.Value);

            if (latestDate is null || observation.TestDate > latestDate.Value)
            {
                latestDate = observation.TestDate;
                latestMiles = miles;
                supportingCount = 1;
                conflicting = false;
                continue;
            }

            if (observation.TestDate != latestDate.Value)
            {
                continue;
            }

            if (miles != latestMiles)
            {
                conflicting = true;
            }
            else
            {
                supportingCount++;
            }
        }

        return latestDate is null || conflicting
            ? null
            : new(
                latestMiles,
                VehicleMileageUnit.Miles,
                latestDate.Value,
                MethodKey,
                MethodVersion,
                supportingCount);
    }
}
