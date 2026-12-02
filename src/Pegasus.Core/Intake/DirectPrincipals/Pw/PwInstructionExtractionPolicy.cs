using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Reads Porter Wood Law's letter, a Word document or its PDF: the Our Ref
/// above its Dear Sirs salutation, and from the salutation to its Yours
/// faithfully closing the client, accident date, address, telephone, vehicle
/// and registration rows, which print their colon or leave it out. The letter
/// gives no inspection address.
/// </summary>
public sealed partial class PwInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "pw_instruction";
    public const int Version = 1;
    public const string SupportedPrincipalCode = "PW";
    public const string DocumentProfileKeyValue = "pw_instruction_document";
    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new("Claimant name", ["Our Client"], PartyRole: "claimant"),
        new("Claim reference", ["Our Reference"], PartyRole: "principal", ReferenceRole: "principal"),
        new("Vehicle registration", ["Client vehicle registration"], IsValidTyped: InstructionFieldEngine.IsUkRegistration, CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new("Vehicle model", ["Client vehicle model"], IsRequired: false, PartyRole: "claimant"),
        new("Incident date", ["Accident"], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new("Claimant address", ["Claimant address"], IsRequired: false, PartyRole: "claimant"),
        new("Claimant contact number", ["Claimant telephone"], IsRequired: false, PartyRole: "claimant")
    ];
    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);
    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => 1;
    public InstructionDocumentSignature Signature => new(InstructionDocumentSignature.InstructionRole,
        ["Porter Wood Law", "Our Client:", "Vehicle Details", "Reg. No"],
        ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"]);
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        item => item.Name, item => new InstructionFieldRole(item.PartyRole, item.ReferenceRole), StringComparer.Ordinal);

    public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing, EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete)
            throw new ArgumentException("Porter Wood extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal))
            throw new ArgumentException("The established principal is not PW.", nameof(principalContext));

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
            null,
            ClaimantAddress: InstructionFieldEngine.TypedString(values["Claimant address"], 1000),
            ClaimantContactNumber: InstructionFieldEngine.TypedString(values["Claimant contact number"], 100));
        var evidence = new List<IntakeEvidence>(extracted)
        {
            new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal,
                "established-principal", $"Principal PW was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.")
        };
        return new(InstructionPolicyApplicability.Applicable, evidence, fields, draft, missing, Key, Version);
    }

    private static IEnumerable<IntakeContentFragment> InstructionFields(IntakeContentFragment fragment)
    {
        // The Word main story already carries the heading table's text.
        if (fragment.Locator?.Kind is IntakeLocatorKind.TableCell or IntakeLocatorKind.FormField)
            yield break;

        // The template leaves zero-width spaces beside the values.
        var text = fragment.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Replace("\u200B", string.Empty, StringComparison.Ordinal);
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
        (ClaimantRegex(), "Our Client"), (AccidentRegex(), "Accident"), (AddressRegex(), "Claimant address"),
        (TelephoneRegex(), "Claimant telephone"), (VehicleRegex(), "Client vehicle model"),
        (RegistrationRegex(), "Client vehicle registration")
    ];

    private static IntakeContentFragment? Label(IntakeContentFragment origin, string label, string value)
    {
        var cleaned = Clean(value);
        return cleaned.Length == 0 ? null : origin with { Text = $"{label}: {cleaned}" };
    }

    private static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();

    [GeneratedRegex(@"(?im)^[^\S\n]*Dear[^\S\n]+Sirs,?[^\S\n]*$", RegexOptions.CultureInvariant, 100)] private static partial Regex SalutationRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Yours[^\S\n]+faithfully\b", RegexOptions.CultureInvariant, 100)] private static partial Regex ClosingRegex();
    // The Word letter prints the reference on the line below its label, the PDF
    // beside it with the next label after it.
    [GeneratedRegex(@"(?im)^[^\S\n]*Our[^\S\n]+Ref[^\S\n]*:\s*(?<value>\S+/\S+)", RegexOptions.CultureInvariant, 100)] private static partial Regex ReferenceRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Our[^\S\n]+client[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ClaimantRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*(?:RTA|Road[^\S\n]+Traffic[^\S\n]+Accident)\b[^\S\n]*:?(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AccidentRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Address[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AddressRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Telephone[^\S\n]+number\b[^\S\n]*:?(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex TelephoneRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Vehicle[^\S\n]+Details\b[^\S\n]*:?(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex VehicleRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Reg\.?[^\S\n]*No\b\.?[^\S\n]*:?(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex RegistrationRegex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 100)] private static partial Regex WhitespaceRegex();
}
