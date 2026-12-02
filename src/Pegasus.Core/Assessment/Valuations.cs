using System.Globalization;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Assessment;

public enum ValuationSource
{
    Glasses,
    Cazana,
    EngineersValue,
    AiMarketResearch,
    Brego,
    SuperCap,
    Cap,
}

/// <summary>
/// The one question asked of the valuation-source vocabulary. The enum above
/// is that vocabulary: persistence stores its member name and generates the
/// table's check constraint from it, so there is no second list. The
/// operator-facing name of a source belongs to the presentation layer, beside
/// every other source label.
/// </summary>
public static class ValuationSources
{
    public static bool IsSupported(ValuationSource source) => Enum.IsDefined(source);

    /// <summary>The published guides, one card each on the Case.</summary>
    public static bool IsGuide(ValuationSource source) =>
        source is ValuationSource.Glasses
            or ValuationSource.Brego
            or ValuationSource.SuperCap
            or ValuationSource.Cap
            or ValuationSource.Cazana;

    /// <summary>
    /// The guides valued only as they stand today: the provider takes no
    /// valuation date, so the card's guide month is never staff's to choose
    /// and is always the current month. CAP, valued through Experian,
    /// is the one.
    /// </summary>
    public static bool IsValuedTodayOnly(ValuationSource source) => source == ValuationSource.Cap;
}

/// <summary>
/// One recorded valuation. The operator-entered local date and time are
/// retained as entered, and are the order the Valuations table is read in.
/// <see cref="GuideMonth"/> is the month the guide figure was published,
/// which is a different fact from the day it was recorded here; it is held
/// as the first day of that month so two cards for the same month sort and
/// compare as one value.
/// An <see cref="ValuationSource.EngineersValue"/> row records an Engineer's
/// Value calculated from a guide card, with the Case's mileage when it has
/// one; the <c>assessment.values.engineer</c> field is the value the product
/// consumes, typed or filled from the card (operator, 26 September 2026).
/// A guide source's card holds whatever staff entered or Get valuation brought
/// back, so any of its mileage, retail, trade and guide month may be absent
/// (operator, 23 September 2026); an Engineer's Value row always carries its
/// retail and trade, and an AI market research row its retail alone
/// (operator, 21 October 2026).
/// </summary>
public sealed record ValuationDetails(
    ValuationSource Source,
    DateOnly Date,
    TimeOnly Time,
    long? Mileage,
    decimal? RetailValue,
    decimal? TradeValue,
    DateOnly? GuideMonth = null);

public sealed record CaseValuation(
    Guid ValuationId,
    Guid CaseId,
    ValuationDetails Details,
    string RecordedBy,
    DateTimeOffset RecordedAtUtc,
    string? LastEditedBy = null,
    DateTimeOffset? LastEditedAtUtc = null);

public static class ValuationPolicy
{
    public const string PolicyKey = "case-valuation";
    public const int PolicyVersion = 1;

    /// <summary>A valuation source as the operator reads it, on the page and in the Case history alike.</summary>
    public static string SourceName(ValuationSource source) => source switch
    {
        ValuationSource.Glasses => "Glass's",
        ValuationSource.Cazana => "Cazana",
        ValuationSource.EngineersValue => "Engineer's Value",
        ValuationSource.AiMarketResearch => "AI market research",
        ValuationSource.Brego => "Brego",
        ValuationSource.SuperCap => "Super CAP",
        ValuationSource.Cap => "CAP",
        _ => source.ToString(),
    };

    /// <summary>
    /// The report's Retail and Trade values: the figures of the guide card a
    /// calculation is chosen against, as the save leaves that card (operator,
    /// 8 October 2026). Nobody types them; a figure a guide card leaves blank
    /// is blank on the report, which keeps it a report blocker. An AI market
    /// research card has no Trade, so it writes none and marks the basis, and
    /// the report does not need one.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> ReportValues(
        ValuationSource source, decimal? retail, decimal? trade)
    {
        var marketResearch = source == ValuationSource.AiMarketResearch;
        return new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [AssessmentVocabulary.ValueRetail] = AssessmentPolicy.NormalizeDerivedField(
                AssessmentVocabulary.ValueRetail, retail?.ToString("0.00", CultureInfo.InvariantCulture)),
            [AssessmentVocabulary.ValueTrade] = AssessmentPolicy.NormalizeDerivedField(
                AssessmentVocabulary.ValueTrade,
                marketResearch ? null : trade?.ToString("0.00", CultureInfo.InvariantCulture)),
            [AssessmentVocabulary.ValueFromMarketResearch] = marketResearch ? "true" : null,
        };
    }

    /// <summary>
    /// The guide month a card is recorded for: the month entered, except on
    /// a source valued only as it stands today, whose card is recorded for
    /// the current month whatever was entered.
    /// </summary>
    public static DateOnly? GuideMonthToRecord(ValuationSource source, DateOnly? entered, DateOnly today) =>
        ValuationSources.IsValuedTodayOnly(source) ? new DateOnly(today.Year, today.Month, 1) : entered;

    public static ValuationDetails ValidateDetails(ValuationDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (!ValuationSources.IsSupported(details.Source))
        {
            throw new ArgumentOutOfRangeException(
                nameof(details),
                "The valuation source is not supported.");
        }
        if (details.Mileage < 0)
        {
            throw new ArgumentException("Mileage cannot be negative.", nameof(details));
        }
        if (details.GuideMonth is { Day: not 1 })
        {
            throw new ArgumentException(
                "The valuation guide month must be represented by the first day of the month.",
                nameof(details));
        }
        // The mileage is recorded when the Case has one; a value filled from
        // a guide card needs none (operator, 26 September 2026).
        if (details.Source == ValuationSource.EngineersValue
            && (details.RetailValue is null || details.TradeValue is null))
        {
            throw new ArgumentException(
                "An Engineer's Value carries its retail and trade values.",
                nameof(details));
        }
        if (details.Source == ValuationSource.AiMarketResearch && details.RetailValue is null)
        {
            throw new ArgumentException(
                "A market research valuation carries its retail value.",
                nameof(details));
        }
        Money(details.RetailValue, "retail value");
        Money(details.TradeValue, "trade value");

        // An Engineer's Value row records a value the
        // assessment.values.engineer finding could hold, so one it could not
        // hold is refused here rather than persisted.
        EngineersValueField(details);
        return details;
    }

    /// <summary>
    /// The sources staff may type in. Collision Engineers may record the
    /// Glass's, Brego, Super CAP, CAP and Cazana guides by hand (v28 P8 and
    /// P13, 18 September 2026), including the two Get valuation can fetch:
    /// (Glass's; Cazana): a fetched figure and a typed
    /// one are the same record. AI market research
    /// is written only by a research result from the AI job list or a
    /// submission from Pegasus Desktop, so staff never type it.
    /// </summary>
    public static bool IsManuallyRecordable(ValuationSource source) =>
        source is ValuationSource.Glasses
            or ValuationSource.Brego
            or ValuationSource.SuperCap
            or ValuationSource.Cap
            or ValuationSource.Cazana
            or ValuationSource.EngineersValue;

    /// <summary>
    /// One guide source's card as the Case save records it (23 September
    /// 2026: the source cards have no Save of their own), with whatever of
    /// its boxes were entered. The Engineer's Value is a box of its own on
    /// Valuation and AI market research is the automation's, so neither is a
    /// guide card.
    /// </summary>
    public static ValuationDetails ValidateGuideEntry(ActionActor actor, ValuationDetails details)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(details);
        RequireManuallyRecordableSource(details.Source);
        if (details.Source == ValuationSource.EngineersValue)
        {
            throw new InvalidOperationException(
                "The Engineer's Value is entered on the Valuation section, not recorded as a guide card.");
        }
        RequireActor(actor, details);
        return ValidateDetails(details);
    }

    private static void RequireManuallyRecordableSource(ValuationSource source)
    {
        if (!IsManuallyRecordable(source))
        {
            throw new InvalidOperationException(
                "This valuation source cannot be recorded as a guide card.");
        }
    }

    /// <summary>
    /// A valuation fetched or typed for the same source and guide month replaces
    /// the earlier card rather than sitting beside it (planning, 13 September): the
    /// guide publishes one figure per month, so two cards for one month would be
    /// two answers to one question. A card without a guide month replaces the
    /// source's card without one (operator, 23 September 2026: the Case save
    /// carries every card, so a card left without a month is still one card), and
    /// a different month is a new card.
    /// </summary>
    public static bool Replaces(ValuationDetails incoming, ValuationDetails existing)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(existing);
        return incoming.Source == existing.Source
            && incoming.GuideMonth == existing.GuideMonth;
    }

    /// <summary>The card <paramref name="incoming"/> replaces among <paramref name="existing"/>, if any.</summary>
    public static CaseValuation? FindReplaced(ValuationDetails incoming, IEnumerable<CaseValuation> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        return existing.FirstOrDefault(valuation => Replaces(incoming, valuation.Details));
    }

    /// <summary>
    /// Whether a card the Case save carries says nothing new over the card it
    /// replaces: the same mileage, retail and trade. Such a card writes
    /// nothing, so an untouched card never re-stamps the Apply basis.
    /// </summary>
    public static bool IsUnchanged(ValuationDetails incoming, ValuationDetails replaced)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(replaced);
        return Replaces(incoming, replaced)
            && incoming.Mileage == replaced.Mileage
            && incoming.RetailValue == replaced.RetailValue
            && incoming.TradeValue == replaced.TradeValue;
    }

    /// <summary>
    /// A research card, from the AI job list or from a submission by Pegasus
    /// Desktop: AI market research carrying its retail value, and so retail
    /// only.
    /// </summary>
    public static ValuationDetails ValidateMarketResearch(ValuationDetails details)
    {
        details = ValidateDetails(details);
        if (details.Source != ValuationSource.AiMarketResearch)
        {
            throw new InvalidOperationException(
                "Automation may record only an AI market research valuation.");
        }

        return details;
    }

    /// <summary>
    /// Recording or correcting a valuation, the Engineer's Value included, is
    /// ordinary casework for staff and the Automation actor alike (operator,
    /// 7 October 2026).
    /// </summary>
    private static void RequireActor(ActionActor actor, ValuationDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
    }

    /// <summary>
    /// The <c>assessment.values.engineer</c> value an Engineer's
    /// Value row carries: its retail figure, which is the pre-accident value
    /// a settlement is measured from (the total-loss report). Null for
    /// every other source.
    /// </summary>
    public static string? EngineersValueField(ValuationDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        return details.Source == ValuationSource.EngineersValue
            ? AssessmentPolicy.NormalizeFieldValue(
                AssessmentVocabulary.ValueEngineer,
                details.RetailValue!.Value.ToString(CultureInfo.InvariantCulture))
            : null;
    }

    private static void Money(decimal? value, string description)
    {
        if (value is { } amount && (amount < 0 || decimal.Round(amount, 2) != amount))
        {
            throw new ArgumentException(
                $"The {description} must be a non-negative amount with at most two decimal places.",
                nameof(value));
        }
    }
}

public interface IValuationStore
{
    Task<IReadOnlyList<CaseValuation>> ListForCaseAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);
}

public interface IListCaseValuations
{
    Task<IReadOnlyList<CaseValuation>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken);
}

public sealed class ListCaseValuations(IValuationStore store) : IListCaseValuations
{
    public Task<IReadOnlyList<CaseValuation>> ExecuteAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        return store.ListForCaseAsync(caseId, work, cancellationToken);
    }
}
