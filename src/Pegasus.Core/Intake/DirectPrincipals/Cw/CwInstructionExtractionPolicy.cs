using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Reads Countrywide's instruction, which is the e-mail's own body: the
/// labelled block from its Clients Name line to its Date of instruction line.
/// The area of impact and the date of instruction are not Case facts this
/// profile reads.
/// </summary>
public sealed partial class CwInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "cw_instruction";
    public const int Version = 1;
    public const string SupportedPrincipalCode = "CW";
    public const string DocumentProfileKeyValue = "cw_instruction_document";
    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new("Claimant name", ["Clients Name"], PartyRole: "claimant"),
        new("Claim reference", ["Our reference number"], PartyRole: "principal", ReferenceRole: "principal"),
        new("Vehicle registration", ["Vehicle Reg"], IsValidTyped: InstructionFieldEngine.IsUkRegistration, CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new("Vehicle model", ["Make/Model"], IsRequired: false, PartyRole: "claimant"),
        new("Incident date", ["Accident date"], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new("Inspection address", ["Vehicle location"], IsRequired: false, PartyRole: "inspection-location"),
        new("Claimant contact number", ["Clients Number"], IsRequired: false, PartyRole: "claimant")
    ];
    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);
    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => 1;
    // The body prints no firm name; its five labels together are no other
    // Principal's.
    public InstructionDocumentSignature Signature => new(InstructionDocumentSignature.InstructionRole,
        ["Clients Name:", "Vehicle Reg:", "Make/Model:", "Area of impact / related damage:", "Our reference number:"],
        ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"]);
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        item => item.Name, item => new InstructionFieldRole(item.PartyRole, item.ReferenceRole), StringComparer.Ordinal);

    public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing, EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete)
            throw new ArgumentException("Countrywide extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal))
            throw new ArgumentException("The established principal is not CW.", nameof(principalContext));

        var scoped = readResult.Content.SelectMany(InstructionFields).ToArray();
        var (fields, missing, extracted) = InstructionFieldEngine.ExtractFields(scoped, Definitions, Cache, timing);
        var values = fields.ToDictionary(field => field.Name, field => field.SuggestedValue, StringComparer.Ordinal);
        var draft = new InstructionDraft(SupportedPrincipalCode,
            InstructionFieldEngine.TypedString(values["Claimant name"], 300),
            InstructionFieldEngine.TypedString(values["Claim reference"], 100),
            InstructionFieldEngine.NormalizeRegistration(values["Vehicle registration"]),
            null,
            InstructionFieldEngine.TypedString(values["Vehicle model"], 100),
            null,
            null,
            InstructionFieldEngine.ParseDate(values["Incident date"]),
            InstructionFieldEngine.TypedString(values["Inspection address"], 1000),
            ClaimantContactNumber: InstructionFieldEngine.TypedString(values["Claimant contact number"], 100));
        var evidence = new List<IntakeEvidence>(extracted)
        {
            new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal,
                "established-principal", $"Principal CW was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.")
        };
        return new(InstructionPolicyApplicability.Applicable, evidence, fields, draft, missing, Key, Version);
    }

    private static IEnumerable<IntakeContentFragment> InstructionFields(IntakeContentFragment fragment)
    {
        var text = fragment.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var start = ClaimantRegex().Match(text);
        if (!start.Success) yield break;
        var end = InstructionDateRegex().Match(text, start.Index);
        if (!end.Success) yield break;
        var body = text[start.Index..end.Index];
        foreach (var (regex, label) in BodyFields)
        {
            foreach (Match match in regex.Matches(body))
            {
                if (Label(fragment, label, match.Groups["value"].Value) is { } labelled)
                    yield return labelled;
            }
        }

        // The location can wrap onto a second line, and "N/A" names none.
        var location = LocationRegex().Match(body);
        if (location.Success
            && !NotApplicableRegex().IsMatch(location.Groups["value"].Value)
            && Label(fragment, "Vehicle location", location.Groups["value"].Value) is { } inspectionAddress)
        {
            yield return inspectionAddress;
        }
    }

    private static readonly (Regex Regex, string Label)[] BodyFields =
    [
        (ClaimantRegex(), "Clients Name"), (TelephoneRegex(), "Clients Number"), (RegistrationRegex(), "Vehicle Reg"),
        (ModelRegex(), "Make/Model"), (AccidentRegex(), "Accident date"), (ReferenceRegex(), "Our reference number")
    ];

    private static IntakeContentFragment? Label(IntakeContentFragment origin, string label, string value)
    {
        var cleaned = Clean(value);
        return cleaned.Length == 0 ? null : origin with { Text = $"{label}: {cleaned}" };
    }

    private static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();

    [GeneratedRegex(@"(?im)^[^\S\n]*Clients[^\S\n]+Name[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ClaimantRegex();
    // "Clients Number" also carries "N/A" or a place; only a telephone number is read.
    [GeneratedRegex(@"(?im)^[^\S\n]*Clients[^\S\n]+Number[^\S\n]*:[^\S\n]*(?<value>\+?[\d(][\d ()]{8,18})[^\S\n]*$", RegexOptions.CultureInvariant, 100)] private static partial Regex TelephoneRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Vehicle[^\S\n]+Reg[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex RegistrationRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Make/Model[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ModelRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Accident[^\S\n]+date[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AccidentRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Our[^\S\n]+reference[^\S\n]+number[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ReferenceRegex();
    [GeneratedRegex(@"(?ims)^[^\S\n]*Vehicle[^\S\n]+location[^\S\n]*:(?<value>.*)\z", RegexOptions.CultureInvariant, 100)] private static partial Regex LocationRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Date[^\S\n]+of[^\S\n]+instruction[^\S\n]*:", RegexOptions.CultureInvariant, 100)] private static partial Regex InstructionDateRegex();
    [GeneratedRegex(@"(?i)^\s*N/?A\s*$", RegexOptions.CultureInvariant, 100)] private static partial Regex NotApplicableRegex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 100)] private static partial Regex WhitespaceRegex();
}
