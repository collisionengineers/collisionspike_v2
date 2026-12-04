using System.Text.Json;
using System.Text.Json.Serialization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;

namespace Pegasus.Core.Workflow;

/// <summary>
/// What a Case of one Principal needs before it leaves Not ready, beyond or
/// instead of the office's standard (Workflow configuration). Instructions and
/// Images are the office's two switches; the instruction items are the
/// ordinary items of the instruction; Inspection date and In hire told are
/// extras a Principal may require. Registration, mileage, the garage Audit's
/// External estimate and everything Generate or Send needs are not here: they
/// can never be relaxed. Stored by name.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PrincipalRequirement>))]
public enum PrincipalRequirement
{
    Instructions,
    Images,
    ClaimantName,
    ClaimNumber,
    VehicleMake,
    VehicleModel,
    AccidentCircumstances,
    IncidentDate,
    InspectionAddress,
    InspectionDate,
    InHireTold
}

/// <summary>
/// A Principal's choice for one requirement. Following the standard is the
/// absence of a choice and is never stored. Stored by name.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PrincipalRequirementSetting>))]
public enum PrincipalRequirementSetting
{
    Required,
    NotRequired
}

/// <summary>One requirement a Principal sets apart from the standard.</summary>
public sealed record PrincipalRequirementChoice(
    PrincipalRequirement Requirement,
    PrincipalRequirementSetting Setting);

/// <summary>
/// What happens on a Case that a rule may begin with ("When …"). Stored by name.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PrincipalRuleEvent>))]
public enum PrincipalRuleEvent
{
    CaseCreated,
    NotReadyReached,
    ReviewReached,
    WithEngineerReached,
    ReportSentReached,
    RepairSpecificationComplete,
    ReportGenerated
}

/// <summary>
/// A fact of a Case a rule may begin with ("If … is …") or name in its Only if.
/// The first five carry values; the last three are true or false and carry
/// none. Stored by name.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PrincipalRuleFact>))]
public enum PrincipalRuleFact
{
    ClaimSource,
    Repairer,
    CaseType,
    Outcome,
    InHire,
    PreviousTotalLoss,
    ImagesComplete,
    GarageAuthorised
}

/// <summary>
/// What a rule may do. The list is closed: closing a Case, marking a report
/// sent, sending an e-mail, a photo link or a chaser, and setting the agreed
/// fee or the salvage value are not among them (operator, 4 December 2026)
/// and nothing else can be stored. Stored by name.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<PrincipalRuleActionKind>))]
public enum PrincipalRuleActionKind
{
    SetInspectionDateToday,
    SetReceivedDateToday,
    SetInHire,
    SetDueBy,
    SetClaimSource,
    SetRepairer,
    SetRoadworthiness,
    SetOutcome,
    AddCaseTask,
    AddCaseNote,
    RaiseAlert,
    PlaceOnHold,
    ReleaseHold,
    AssignEngineer,
    ReturnToReview
}

/// <summary>
/// One condition: the Case's <paramref name="Fact"/> is one of
/// <paramref name="Values"/>, or with <paramref name="Not"/> none of them. A
/// true-or-false fact carries no values and holds when it is true (or, with
/// <paramref name="Not"/>, false).
/// </summary>
public sealed record PrincipalRuleCondition(
    PrincipalRuleFact Fact,
    IReadOnlyList<string> Values,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Not = false);

/// <summary>
/// One action. What each kind carries: <paramref name="Value"/> for In hire,
/// Roadworthiness and Outcome; <paramref name="TargetId"/> for a Claim
/// Source, a Repairer or an Engineer; <paramref name="Text"/> for a task, a
/// note, an alert or a hold's reason; <paramref name="Pin"/> for a note;
/// <paramref name="Date"/> or <paramref name="Days"/> for Due by. What a kind
/// does not carry is not written.
/// </summary>
public sealed record PrincipalRuleAction(
    PrincipalRuleActionKind Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? TargetId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Pin = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? Date = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Days = null);

/// <summary>
/// One rule: it begins with exactly one of <paramref name="When"/> (an event)
/// or <paramref name="If"/> (a fact becoming true), may be limited by
/// <paramref name="OnlyIf"/> (groups joined by "or", conditions in a group by
/// "and"; none means every Case), and does <paramref name="Then"/> in order.
/// <paramref name="Id"/> stays with the rule through edits, reordering and
/// turning off; a rule switched between When and If is a new rule.
/// </summary>
public sealed record PrincipalRule(
    Guid Id,
    bool On,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PrincipalRuleEvent? When,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PrincipalRuleCondition? If,
    IReadOnlyList<IReadOnlyList<PrincipalRuleCondition>> OnlyIf,
    IReadOnlyList<PrincipalRuleAction> Then)
{
    public bool BeginsWithIf => If is not null;
}

/// <summary>Why a workflow was refused.</summary>
public enum PrincipalWorkflowRule
{
    UnknownVersion,
    RepeatedRequirement,
    RequirementCannotBeRelaxed,
    RepeatedRuleId,
    MissingRuleId,
    NoBeginning,
    TwoBeginnings,
    IfMustBePositive,
    FactNotForOnlyIf,
    EmptyCondition,
    UnknownValue,
    NoActions,
    ActionNotForEvent,
    ValueRequired,
    TargetRequired,
    TextRequired,
    TextTooLong,
    DueByNeedsOneOfDateOrDays,
    DaysOutOfRange,
    UnknownKind,
    ActionNotAvailable,
    ItemAlreadyRequired,
    RepeatedSet
}

/// <summary>
/// Why a workflow was refused: <see cref="RuleIndex"/> is null for the
/// requirements and the rule's position otherwise; <see cref="Field"/> names
/// the requirement, fact or action.
/// </summary>
public sealed class PrincipalWorkflowException(PrincipalWorkflowRule rule, string field, int? ruleIndex = null)
    : ArgumentException("The Principal's workflow is not valid.")
{
    public PrincipalWorkflowRule Rule { get; } = rule;
    public string Field { get; } = field;
    public int? RuleIndex { get; } = ruleIndex;
}

/// <summary>
/// A Principal's workflow (operator, 4 December 2026: "being able to
/// tick/untick requirements per principal would be ideal anyway", and "an
/// entire rules based system I can create, saying on X, do Y"): its
/// requirements apart from the standard and its rules. <see cref="Standard"/>
/// is a Principal that changes nothing, and is what an empty stored value
/// means. The sending rules are a separate setting and are not here.
/// </summary>
public sealed record PrincipalWorkflow(
    int Version,
    IReadOnlyList<PrincipalRequirementChoice> Requirements,
    IReadOnlyList<PrincipalRule> Rules)
{
    /// <summary>The shape this release reads and writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>A note's and an alert's own limits; a task has none (operator, 6 October 2026).</summary>
    public const int MaximumNoteLength = AddCaseNote.MaximumLength;
    public const int MaximumAlertLength = RaiseCaseAlert.MaximumLength;
    public const int MaximumHoldReasonLength = 500;

    /// <summary>The furthest ahead a Due by may be set, in days, as the office's due targets allow.</summary>
    public const int MaximumDueByDays = CaseWorkflowConfiguration.MaximumTargetDays;

    public static PrincipalWorkflow Standard { get; } = new(CurrentVersion, [], []);

    public bool IsStandard => Requirements.Count == 0 && Rules.Count == 0;

    /// <summary>The extras: a Principal may require them; there is nothing standard to relax.</summary>
    public static IReadOnlySet<PrincipalRequirement> Extras { get; } =
        new HashSet<PrincipalRequirement> { PrincipalRequirement.InspectionDate, PrincipalRequirement.InHireTold };

    /// <summary>The facts an Only if may name: those a Case holds at any event.</summary>
    public static IReadOnlySet<PrincipalRuleFact> OnlyIfFacts { get; } = new HashSet<PrincipalRuleFact>
    {
        PrincipalRuleFact.ClaimSource,
        PrincipalRuleFact.Repairer,
        PrincipalRuleFact.CaseType,
        PrincipalRuleFact.Outcome,
        PrincipalRuleFact.InHire
    };

    /// <summary>The facts that are true or false and carry no values.</summary>
    public static IReadOnlySet<PrincipalRuleFact> FlagFacts { get; } = new HashSet<PrincipalRuleFact>
    {
        PrincipalRuleFact.PreviousTotalLoss,
        PrincipalRuleFact.ImagesComplete,
        PrincipalRuleFact.GarageAuthorised
    };

    /// <summary>The In hire values a rule may set.</summary>
    public static IReadOnlyList<string> SettableInHire { get; } = [CaseInHire.Yes, CaseInHire.No];

    /// <summary>Whether an action sets one value of the Case, which a rule may set only once.</summary>
    public static bool IsSet(PrincipalRuleActionKind kind) => kind is PrincipalRuleActionKind.SetInspectionDateToday
        or PrincipalRuleActionKind.SetReceivedDateToday
        or PrincipalRuleActionKind.SetInHire
        or PrincipalRuleActionKind.SetDueBy
        or PrincipalRuleActionKind.SetClaimSource
        or PrincipalRuleActionKind.SetRepairer
        or PrincipalRuleActionKind.SetRoadworthiness
        or PrincipalRuleActionKind.SetOutcome;

    /// <summary>
    /// The actions a rule on <paramref name="when"/> may take. A generated
    /// report is frozen with the facts the rule writes, so only the one
    /// action that is part of what it freezes is allowed there.
    /// </summary>
    public static bool Allows(PrincipalRuleEvent? when, PrincipalRuleActionKind kind) =>
        when != PrincipalRuleEvent.ReportGenerated || kind == PrincipalRuleActionKind.SetInspectionDateToday;

    /// <summary>
    /// The one shape a stored workflow takes: the current version; each
    /// requirement chosen once, relaxing only what can be relaxed; each rule
    /// with a unique id, one beginning, valid conditions and at least one
    /// valid action, each carrying only what its kind uses.
    /// </summary>
    public static PrincipalWorkflow Normalize(PrincipalWorkflow workflow)
    {
        ArgumentNullException.ThrowIfNull(workflow);
        if (workflow.Version != CurrentVersion)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownVersion, nameof(Version));
        }

        var requirements = NormalizeRequirements(workflow.Requirements ?? []);
        var ids = new HashSet<Guid>();
        var rules = new List<PrincipalRule>();
        var source = workflow.Rules ?? [];
        for (var index = 0; index < source.Count; index++)
        {
            var rule = NormalizeRule(source[index], index);
            if (!ids.Add(rule.Id))
            {
                throw new PrincipalWorkflowException(PrincipalWorkflowRule.RepeatedRuleId, nameof(PrincipalRule.Id), index);
            }
            rules.Add(rule);
        }

        return new(CurrentVersion, requirements, rules);
    }

    /// <summary>The setting the Principal chose for <paramref name="requirement"/>, or null for the standard.</summary>
    public PrincipalRequirementSetting? SettingFor(PrincipalRequirement requirement) =>
        Requirements.FirstOrDefault(choice => choice.Requirement == requirement)?.Setting;

    private static PrincipalRequirementChoice[] NormalizeRequirements(IReadOnlyList<PrincipalRequirementChoice> choices)
    {
        var seen = new HashSet<PrincipalRequirement>();
        var result = new List<PrincipalRequirementChoice>();
        foreach (var choice in choices)
        {
            ArgumentNullException.ThrowIfNull(choice);
            var field = choice.Requirement.ToString();
            if (!Enum.IsDefined(choice.Requirement) || !Enum.IsDefined(choice.Setting))
            {
                throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownKind, field);
            }
            if (!seen.Add(choice.Requirement))
            {
                throw new PrincipalWorkflowException(PrincipalWorkflowRule.RepeatedRequirement, field);
            }
            if (Extras.Contains(choice.Requirement) && choice.Setting == PrincipalRequirementSetting.NotRequired)
            {
                throw new PrincipalWorkflowException(PrincipalWorkflowRule.RequirementCannotBeRelaxed, field);
            }
            // An instruction item is required by the standard whenever
            // Instructions are: "required" would be stored and change nothing.
            if (PrincipalReviewRequirements.ItemFields.ContainsKey(choice.Requirement)
                && choice.Setting == PrincipalRequirementSetting.Required)
            {
                throw new PrincipalWorkflowException(PrincipalWorkflowRule.ItemAlreadyRequired, field);
            }
            result.Add(choice);
        }

        // One order, whatever was posted, so two equal workflows store the same text.
        return [.. result.OrderBy(choice => choice.Requirement)];
    }

    private static PrincipalRule NormalizeRule(PrincipalRule rule, int index)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.Id == Guid.Empty)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.MissingRuleId, nameof(PrincipalRule.Id), index);
        }
        if (rule.When is null && rule.If is null)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.NoBeginning, nameof(PrincipalRule.When), index);
        }
        if (rule.When is not null && rule.If is not null)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.TwoBeginnings, nameof(PrincipalRule.If), index);
        }
        if (rule.When is { } when && !Enum.IsDefined(when))
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownKind, nameof(PrincipalRule.When), index);
        }

        PrincipalRuleCondition? beginning = null;
        if (rule.If is { } condition)
        {
            // A rule begins when a fact becomes true, never when it is absent.
            if (condition.Not)
            {
                throw new PrincipalWorkflowException(PrincipalWorkflowRule.IfMustBePositive, condition.Fact.ToString(), index);
            }
            beginning = NormalizeCondition(condition, index);
        }

        PrincipalRuleCondition[][] onlyIf =
        [
            .. (rule.OnlyIf ?? [])
                .Where(group => group is { Count: > 0 })
                .Select(group => group.Select(item =>
                {
                    ArgumentNullException.ThrowIfNull(item);
                    return OnlyIfFacts.Contains(item.Fact)
                        ? NormalizeCondition(item, index)
                        : throw new PrincipalWorkflowException(PrincipalWorkflowRule.FactNotForOnlyIf, item.Fact.ToString(), index);
                }).ToArray())
        ];

        var actions = (rule.Then ?? []).Select(action => NormalizeAction(action, rule.When, index)).ToArray();
        if (actions.Length == 0)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.NoActions, nameof(PrincipalRule.Then), index);
        }

        // One value is set once in a rule: a second Set of the same thing
        // would contradict the first, or write it twice.
        if (actions.Where(action => IsSet(action.Kind)).GroupBy(action => action.Kind).FirstOrDefault(group => group.Count() > 1) is { } repeated)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.RepeatedSet, repeated.Key.ToString(), index);
        }

        return new(rule.Id, rule.On, rule.When, beginning, onlyIf, actions);
    }

    private static PrincipalRuleCondition NormalizeCondition(PrincipalRuleCondition condition, int index)
    {
        var field = condition.Fact.ToString();
        if (!Enum.IsDefined(condition.Fact))
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownKind, field, index);
        }
        if (FlagFacts.Contains(condition.Fact))
        {
            return new(condition.Fact, [], condition.Not);
        }

        var values = (condition.Values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .ToArray();
        if (values.Length == 0)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.EmptyCondition, field, index);
        }

        IReadOnlyList<string> normalized = condition.Fact switch
        {
            PrincipalRuleFact.ClaimSource or PrincipalRuleFact.Repairer =>
                values.Select(value => Guid.TryParse(value, out var id) && id != Guid.Empty
                        ? id.ToString("D")
                        : throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownValue, field, index))
                    .Distinct(StringComparer.Ordinal).ToArray(),
            PrincipalRuleFact.CaseType => Known(values, CaseTypeValues, field, index),
            PrincipalRuleFact.Outcome => Known(values, OutcomeCodes, field, index),
            PrincipalRuleFact.InHire => Known(values, CaseInHire.Values, field, index),
            _ => throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownKind, field, index)
        };
        return new(condition.Fact, normalized, condition.Not);
    }

    private static string[] Known(
        IEnumerable<string> values, IReadOnlyList<string> known, string field, int index) =>
        values.Select(value => known.Contains(value, StringComparer.Ordinal)
                ? value
                : throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownValue, field, index))
            .Distinct(StringComparer.Ordinal).ToArray();

    private static PrincipalRuleAction NormalizeAction(PrincipalRuleAction action, PrincipalRuleEvent? when, int index)
    {
        ArgumentNullException.ThrowIfNull(action);
        var field = action.Kind.ToString();
        if (!Enum.IsDefined(action.Kind))
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownKind, field, index);
        }
        if (!Allows(when, action.Kind))
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.ActionNotForEvent, field, index);
        }
        var normalized = action.Kind switch
        {
            PrincipalRuleActionKind.SetInspectionDateToday
                or PrincipalRuleActionKind.SetReceivedDateToday
                or PrincipalRuleActionKind.ReleaseHold
                or PrincipalRuleActionKind.ReturnToReview => new(action.Kind),
            // A rule sets In hire to Yes or No; clearing it to Not told is no rule's.
            PrincipalRuleActionKind.SetInHire => new(action.Kind, Value: Value(action, SettableInHire, field, index)),
            PrincipalRuleActionKind.SetRoadworthiness => new(action.Kind, Value: Value(action, RoadworthinessCodes, field, index)),
            PrincipalRuleActionKind.SetOutcome => new(action.Kind, Value: Value(action, OutcomeCodes, field, index)),
            PrincipalRuleActionKind.SetClaimSource
                or PrincipalRuleActionKind.SetRepairer
                or PrincipalRuleActionKind.AssignEngineer => action.TargetId is { } target && target != Guid.Empty
                    ? new(action.Kind, TargetId: target)
                    : throw new PrincipalWorkflowException(PrincipalWorkflowRule.TargetRequired, field, index),
            PrincipalRuleActionKind.AddCaseTask => new(action.Kind, Text: Text(action, int.MaxValue, field, index)),
            PrincipalRuleActionKind.AddCaseNote =>
                new(action.Kind, Text: Text(action, MaximumNoteLength, field, index), Pin: action.Pin),
            PrincipalRuleActionKind.RaiseAlert => new(action.Kind, Text: Text(action, MaximumAlertLength, field, index)),
            PrincipalRuleActionKind.PlaceOnHold => new(action.Kind, Text: Text(action, MaximumHoldReasonLength, field, index)),
            PrincipalRuleActionKind.SetDueBy => DueBy(action, field, index),
            _ => throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownKind, field, index)
        };
        // A well-formed action this release does not carry out yet is refused.
        return PrincipalRulePolicy.IsBuilt(action.Kind)
            ? normalized
            : throw new PrincipalWorkflowException(PrincipalWorkflowRule.ActionNotAvailable, field, index);
    }

    private static PrincipalRuleAction DueBy(PrincipalRuleAction action, string field, int index)
    {
        if ((action.Date is null) == (action.Days is null))
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.DueByNeedsOneOfDateOrDays, field, index);
        }
        if (action.Days is { } days && days is < 0 or > MaximumDueByDays)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.DaysOutOfRange, field, index);
        }
        return new(action.Kind, Date: action.Date, Days: action.Days);
    }

    private static string Value(PrincipalRuleAction action, IReadOnlyList<string> known, string field, int index)
    {
        var value = action.Value?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.ValueRequired, field, index);
        }
        return known.Contains(value, StringComparer.Ordinal)
            ? value
            : throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownValue, field, index);
    }

    private static string Text(PrincipalRuleAction action, int maximum, string field, int index)
    {
        var text = action.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.TextRequired, field, index);
        }
        return text.Length <= maximum
            ? text
            : throw new PrincipalWorkflowException(PrincipalWorkflowRule.TextTooLong, field, index);
    }

    /// <summary>The Case types a rule can name: every instructed type, so not Triage.</summary>
    public static IReadOnlyList<string> CaseTypeValues { get; } =
        [.. Enum.GetValues<CaseType>().Where(type => type != CaseType.Triage).Select(type => type.ToString())];

    private static IReadOnlyList<string> OutcomeCodes =>
        AssessmentVocabulary.Definitions[AssessmentVocabulary.Outcome].Codes!;

    private static IReadOnlyList<string> RoadworthinessCodes =>
        AssessmentVocabulary.Definitions[AssessmentVocabulary.LegalStatus].Codes!;

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// The stored text of a workflow, normalised first; null for the
    /// standard, so a Principal that changes nothing stores nothing.
    /// </summary>
    public static string? ToStoredText(PrincipalWorkflow workflow)
    {
        var normalized = Normalize(workflow);
        return normalized.IsStandard ? null : JsonSerializer.Serialize(normalized, SerializerOptions);
    }

    /// <summary>
    /// The workflow a stored text holds: the standard for none, and the
    /// normalised value otherwise. A text of another version, or one that
    /// does not normalise, is refused rather than read as the standard.
    /// </summary>
    public static PrincipalWorkflow FromStoredText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Standard;
        }

        using var document = JsonDocument.Parse(text);
        if (!document.RootElement.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var number)
            || number != CurrentVersion)
        {
            throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownVersion, nameof(Version));
        }

        return Normalize(JsonSerializer.Deserialize<PrincipalWorkflow>(text, SerializerOptions)
            ?? throw new PrincipalWorkflowException(PrincipalWorkflowRule.UnknownVersion, nameof(Version)));
    }

    /// <summary>
    /// One deterministic text for the whole value, which equality and a
    /// save's replay hash read. It is the value as it stands, not normalised:
    /// compare normalised values to compare what would be stored.
    /// </summary>
    public string Canonical() => JsonSerializer.Serialize(this, SerializerOptions);

    public bool Equals(PrincipalWorkflow? other) =>
        other is not null && string.Equals(Canonical(), other.Canonical(), StringComparison.Ordinal);

    public override int GetHashCode() => Canonical().GetHashCode(StringComparison.Ordinal);
}
