using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Reads Williams and Co's attached Urgent Vehicle Inspection Required letter:
/// the Our ref above its Dear Sirs salutation, and from the salutation to its
/// Yours sincerely closing the client, address, telephone, vehicle and accident
/// rows and the accident circumstances. The letter gives no inspection address.
/// </summary>
public sealed partial class WilInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "wil_instruction";
    public const int Version = 1;
    public const string SupportedPrincipalCode = "WIL";
    public const string DocumentProfileKeyValue = "wil_instruction_document";
    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new("Claimant name", ["Our Client"], PartyRole: "claimant"),
        new("Claim reference", ["Our Reference"], PartyRole: "principal", ReferenceRole: "principal"),
        new("Vehicle registration", ["Vehicle registration"], IsValidTyped: InstructionFieldEngine.IsUkRegistration, CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new("Incident date", ["Accident date"], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new("Vehicle make", ["Client vehicle make"], IsRequired: false, PartyRole: "claimant"),
        new("Accident circumstances", ["Circumstances"], IsRequired: false, PartyRole: "claimant"),
        new("Claimant address", ["Claimant address"], IsRequired: false, PartyRole: "claimant"),
        new("Claimant contact number", ["Claimant telephone"], IsRequired: false, PartyRole: "claimant")
    ];
    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);
    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => 1;
    // The firm's name is what tells this letter from the other firms' letters
    // with the same heading.
    public InstructionDocumentSignature Signature => new(InstructionDocumentSignature.InstructionRole,
        ["Williams & Co", "Urgent Vehicle Inspection Required", "Our ref", "Our Client:"],
        ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"]);
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        item => item.Name, item => new InstructionFieldRole(item.PartyRole, item.ReferenceRole), StringComparer.Ordinal);

    public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing, EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete)
            throw new ArgumentException("Williams extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal))
            throw new ArgumentException("The established principal is not WIL.", nameof(principalContext));

        var scoped = readResult.Content.SelectMany(InstructionFields).ToArray();
        var (fields, missing, extracted) = InstructionFieldEngine.ExtractFields(scoped, Definitions, Cache, timing);
        var values = fields.ToDictionary(field => field.Name, field => field.SuggestedValue, StringComparer.Ordinal);
        var draft = new InstructionDraft(SupportedPrincipalCode,
            InstructionFieldEngine.TypedString(values["Claimant name"], 300),
            InstructionFieldEngine.TypedString(values["Claim reference"], 100),
            InstructionFieldEngine.NormalizeRegistration(values["Vehicle registration"]),
            InstructionFieldEngine.TypedString(values["Vehicle make"], 100),
            null,
            null,
            InstructionFieldEngine.TypedString(values["Accident circumstances"], 2000),
            InstructionFieldEngine.ParseDate(values["Incident date"]),
            null,
            ClaimantAddress: InstructionFieldEngine.TypedString(values["Claimant address"], 1000),
            ClaimantContactNumber: InstructionFieldEngine.TypedString(values["Claimant contact number"], 100));
        var evidence = new List<IntakeEvidence>(extracted)
        {
            new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal,
                "established-principal", $"Principal WIL was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.")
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
    }

    private static readonly (Regex Regex, string Label)[] BodyFields =
    [
        (ClaimantRegex(), "Our Client"),
        (AccidentRegex(), "Accident date"),
        (AddressRegex(), "Claimant address"),
        (TelephoneRegex(), "Claimant telephone"),
        (MakeRegex(), "Client vehicle make"),
        (RegistrationRegex(), "Vehicle registration"),
        (CircumstancesRegex(), "Circumstances")
    ];

    private static IntakeContentFragment? Label(IntakeContentFragment origin, string label, string value)
    {
        var cleaned = Clean(value);
        return cleaned.Length == 0 ? null : origin with { Text = $"{label}: {cleaned}" };
    }

    private static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();

    [GeneratedRegex(@"(?im)^[^\S\n]*Dear[^\S\n]+Sirs,?[^\S\n]*$", RegexOptions.CultureInvariant, 100)] private static partial Regex SalutationRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Yours[^\S\n]+sincerely\b", RegexOptions.CultureInvariant, 100)] private static partial Regex ClosingRegex();
    // The reference follows the date on one line.
    [GeneratedRegex(@"(?im)\bOur[^\S\n]+ref[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ReferenceRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Our[^\S\n]+Client[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ClaimantRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Accident[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AccidentRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Address[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AddressRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Telephone[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex TelephoneRegex();
    // "Make – registration", or the registration alone.
    [GeneratedRegex(@"(?im)^[^\S\n]*Vehicle[^\S\n]*:[^\S\n]*(?<value>[^\n]+?)[^\S\n]+[-–][^\S\n]+", RegexOptions.CultureInvariant, 100)] private static partial Regex MakeRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Vehicle[^\S\n]*:(?:[^\n]*[^\S\n][-–][^\S\n])?(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex RegistrationRegex();
    [GeneratedRegex(@"(?is)accident\s+circumstances\s+are\s+as\s+follows\s*:(?<value>.+?)(?=\n\s*We\s+would\s+be\s+obliged)", RegexOptions.CultureInvariant, 100)] private static partial Regex CircumstancesRegex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 100)] private static partial Regex WhitespaceRegex();
}
