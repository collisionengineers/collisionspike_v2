using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Reads Matt Rowland Solicitors' attached Word letter: the Our Reference line
/// above its Dear Sirs salutation, and from the salutation to its Yours
/// faithfully closing the client, address and accident date rows, the accident
/// circumstances, and the sentences that name the vehicle and where it is
/// located.
/// </summary>
public sealed partial class MattInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "matt_instruction";
    public const int Version = 1;
    public const string SupportedPrincipalCode = "MATT";
    public const string DocumentProfileKeyValue = "matt_instruction_document";
    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new("Claimant name", ["Our Client"], PartyRole: "claimant"),
        new("Claim reference", ["Our Reference"], PartyRole: "principal", ReferenceRole: "principal"),
        new("Vehicle registration", ["Vehicle registration"], IsValidTyped: InstructionFieldEngine.IsUkRegistration, CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new("Incident date", ["Accident date"], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new("Vehicle model", ["Client vehicle model"], IsRequired: false, PartyRole: "claimant"),
        new("Accident circumstances", ["Circumstances"], IsRequired: false, PartyRole: "claimant"),
        new("Inspection address", ["Vehicle location"], IsRequired: false, PartyRole: "inspection-location"),
        new("Claimant address", ["Claimant address"], IsRequired: false, PartyRole: "claimant"),
        new("Claimant contact number", ["Claimant telephone"], IsRequired: false, PartyRole: "claimant")
    ];
    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);
    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => 1;
    public InstructionDocumentSignature Signature => new(InstructionDocumentSignature.InstructionRole,
        ["Matt Rowland Solicitors", "Our Reference:", "Our Clients Address:", "Accident Date:"],
        ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"]);
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        item => item.Name, item => new InstructionFieldRole(item.PartyRole, item.ReferenceRole), StringComparer.Ordinal);

    public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing, EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete)
            throw new ArgumentException("Matt Rowland extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal))
            throw new ArgumentException("The established principal is not MATT.", nameof(principalContext));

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
            InstructionFieldEngine.TypedString(values["Accident circumstances"], 2000),
            InstructionFieldEngine.ParseDate(values["Incident date"]),
            InstructionFieldEngine.TypedString(values["Inspection address"], 1000),
            ClaimantAddress: InstructionFieldEngine.TypedString(values["Claimant address"], 1000),
            ClaimantContactNumber: InstructionFieldEngine.TypedString(values["Claimant contact number"], 100));
        var evidence = new List<IntakeEvidence>(extracted)
        {
            new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal,
                "established-principal", $"Principal MATT was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.")
        };
        return new(InstructionPolicyApplicability.Applicable, evidence, fields, draft, missing, Key, Version);
    }

    private static IEnumerable<IntakeContentFragment> InstructionFields(IntakeContentFragment fragment)
    {
        var text = fragment.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var salutation = SalutationRegex().Match(text);
        if (!salutation.Success) yield break;
        var closing = ClosingRegex().Match(text, salutation.Index);
        if (!closing.Success) yield break;
        foreach (Match match in ReferenceRegex().Matches(text[..salutation.Index]))
        {
            if (Label(fragment, "Our Reference", match.Groups["value"].Value) is { } reference)
                yield return reference;
        }

        var body = text[salutation.Index..closing.Index];
        foreach (var (regex, label) in BodyFields)
        {
            foreach (Match match in regex.Matches(body))
            {
                if (Label(fragment, label, match.Groups["value"].Value) is { } labelled)
                    yield return labelled;
            }
        }

        // "the Client's Home Address" is the address the letter gives above.
        var location = LocationRegex().Match(body);
        if (location.Success)
        {
            var value = HomeAddressRegex().IsMatch(location.Groups["value"].Value)
                ? AddressRegex().Match(body).Groups["value"].Value
                : location.Groups["value"].Value;
            if (Label(fragment, "Vehicle location", value) is { } inspectionAddress)
                yield return inspectionAddress;
        }
    }

    private static readonly (Regex Regex, string Label)[] BodyFields =
    [
        (ClaimantRegex(), "Our Client"),
        (AccidentRegex(), "Accident date"),
        (AddressRegex(), "Claimant address"),
        (CircumstancesRegex(), "Circumstances"),
        (ModelRegex(), "Client vehicle model"),
        (RegistrationRegex(), "Vehicle registration"),
        (TelephoneRegex(), "Claimant telephone")
    ];

    private static IntakeContentFragment? Label(IntakeContentFragment origin, string label, string value)
    {
        var cleaned = Clean(value);
        return cleaned.Length == 0 ? null : origin with { Text = $"{label}: {cleaned}" };
    }

    private static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();

    [GeneratedRegex(@"(?im)^[^\S\n]*Dear[^\S\n]+Sirs,?[^\S\n]*$", RegexOptions.CultureInvariant, 100)] private static partial Regex SalutationRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Yours[^\S\n]+faithfully\b", RegexOptions.CultureInvariant, 100)] private static partial Regex ClosingRegex();
    // Anchored to the line start, so the empty "Your Reference:" line below it is not read.
    [GeneratedRegex(@"(?im)^[^\S\n]*Our[^\S\n]+Reference[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ReferenceRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Our[^\S\n]+Client[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ClaimantRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Our[^\S\n]+Clients[^\S\n]+Address[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AddressRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Accident[^\S\n]+Date[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AccidentRegex();
    [GeneratedRegex(@"(?is)accident\s+occurred\s+as\s+follows\s*:(?<value>.+?)(?=\n\s*Instructions\s+to\s+Expert)", RegexOptions.CultureInvariant, 100)] private static partial Regex CircumstancesRegex();
    [GeneratedRegex(@"(?i)\bThe\s+vehicle\s+is\s+an?\s+(?<value>[^\n]+?)\s*,\s*registration\s+number\b", RegexOptions.CultureInvariant, 100)] private static partial Regex ModelRegex();
    [GeneratedRegex(@"(?i)\bregistration\s+number\s+(?<value>[A-Z0-9][A-Z0-9 ]*?)\s*\.", RegexOptions.CultureInvariant, 100)] private static partial Regex RegistrationRegex();
    [GeneratedRegex(@"(?i)\bThe\s+vehicle\s+is\s+located\s+at\s+(?<value>[^\n]+?)\.?\s+Please\b", RegexOptions.CultureInvariant, 100)] private static partial Regex LocationRegex();
    [GeneratedRegex(@"(?i)^the\s+client['‘’]?s\s+home\s+address$", RegexOptions.CultureInvariant, 100)] private static partial Regex HomeAddressRegex();
    [GeneratedRegex(@"(?i)\bcall\s+our\s+client\s+on\s+(?<value>\d[\d ]{8,16}\d)\b", RegexOptions.CultureInvariant, 100)] private static partial Regex TelephoneRegex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 100)] private static partial Regex WhitespaceRegex();
}
