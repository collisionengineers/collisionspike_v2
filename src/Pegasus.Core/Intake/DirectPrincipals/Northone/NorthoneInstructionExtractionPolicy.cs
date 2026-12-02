using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Reads Northone Solicitors' instruction, which is the e-mail's own body: the
/// client, accident date and registration rows and the address it asks for the
/// inspection at. The reference stands only in the subject.
/// </summary>
public sealed partial class NorthoneInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "northone_instruction";
    public const int Version = 1;
    public const string SupportedPrincipalCode = "NORTHONE";
    public const string DocumentProfileKeyValue = "northone_instruction_document";
    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new("Claimant name", ["Our Client"], PartyRole: "claimant"),
        new("Claim reference", ["Our Reference"], PartyRole: "principal", ReferenceRole: "principal"),
        new("Vehicle registration", ["Vehicle registration"], IsValidTyped: InstructionFieldEngine.IsUkRegistration, CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new("Incident date", ["Accident date"], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new("Inspection address", ["Inspection address"], IsRequired: false, PartyRole: "inspection-location")
    ];
    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);
    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => 1;
    public InstructionDocumentSignature Signature => new(InstructionDocumentSignature.InstructionRole,
        ["Northone Solicitors", "Our Client:", "Accident Date:", "Client Reg:"],
        ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"]);
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        item => item.Name, item => new InstructionFieldRole(item.PartyRole, item.ReferenceRole), StringComparer.Ordinal);

    public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing, EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete)
            throw new ArgumentException("Northone extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal))
            throw new ArgumentException("The established principal is not NORTHONE.", nameof(principalContext));

        IntakeContentFragment[] scoped = [.. readResult.Content.SelectMany(InstructionFields), .. SubjectReference(readResult)];
        var (fields, missing, extracted) = InstructionFieldEngine.ExtractFields(scoped, Definitions, Cache, timing);
        var values = fields.ToDictionary(field => field.Name, field => field.SuggestedValue, StringComparer.Ordinal);
        var draft = new InstructionDraft(SupportedPrincipalCode,
            InstructionFieldEngine.TypedString(values["Claimant name"], 300),
            InstructionFieldEngine.TypedString(values["Claim reference"], 100),
            InstructionFieldEngine.NormalizeRegistration(values["Vehicle registration"]),
            null,
            null,
            null,
            null,
            InstructionFieldEngine.ParseDate(values["Incident date"]),
            InstructionFieldEngine.TypedString(values["Inspection address"], 1000));
        var evidence = new List<IntakeEvidence>(extracted)
        {
            new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal,
                "established-principal", $"Principal NORTHONE was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.")
        };
        return new(InstructionPolicyApplicability.Applicable, evidence, fields, draft, missing, Key, Version);
    }

    private static IEnumerable<IntakeContentFragment> InstructionFields(IntakeContentFragment fragment)
    {
        var text = fragment.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var start = ClaimantRegex().Match(text);
        if (!start.Success) yield break;
        var closing = ClosingRegex().Match(text, start.Index);
        if (!closing.Success) yield break;
        var body = text[start.Index..closing.Index];
        foreach (var (regex, label) in BodyFields)
        {
            foreach (Match match in regex.Matches(body))
            {
                if (Label(fragment, label, match.Groups["value"].Value) is { } labelled)
                    yield return labelled;
            }
        }

        // Printed with full stops: "30.07.2026".
        foreach (Match match in AccidentRegex().Matches(body))
        {
            if (Label(fragment, "Accident date", match.Groups["value"].Value.Replace('.', '/')) is { } accident)
                yield return accident;
        }

        // A telephone number can stand on its own line under the address.
        var address = AddressRegex().Match(body);
        if (address.Success)
        {
            var lines = address.Groups["value"].Value
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => !TelephoneLineRegex().IsMatch(line));
            if (Label(fragment, "Inspection address", string.Join(", ", lines).TrimEnd('.')) is { } inspectionAddress)
                yield return inspectionAddress;
        }
    }

    private static IEnumerable<IntakeContentFragment> SubjectReference(IntakeSourceReadResult readResult) =>
        readResult.TransportEvidence
            .Where(item => item.Source == IntakeEvidenceSource.Subject && item.SenderIdentityKind == IntakeSenderIdentityKind.Transport)
            .Select(item => SubjectReferenceRegex().Match(item.Value))
            .Where(match => match.Success)
            .Select(match => new IntakeContentFragment(
                IntakeEvidenceSource.Subject, "message subject", $"Our Reference: {match.Groups["value"].Value}"));

    private static readonly (Regex Regex, string Label)[] BodyFields =
    [
        (ClaimantRegex(), "Our Client"),
        (RegistrationRegex(), "Vehicle registration")
    ];

    private static IntakeContentFragment? Label(IntakeContentFragment origin, string label, string value)
    {
        var cleaned = Clean(value);
        return cleaned.Length == 0 ? null : origin with { Text = $"{label}: {cleaned}" };
    }

    private static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();

    [GeneratedRegex(@"(?im)^[^\S\n]*(?:Re[^\S\n]*:[^\S\n]*)?Our[^\S\n]+Client[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ClaimantRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Accident[^\S\n]+Date[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AccidentRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Client[^\S\n]+Reg[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex RegistrationRegex();
    [GeneratedRegex(@"(?is)at\s+the\s+following\s+address\s*:(?<value>.+?)(?=\n\s*We\s+await\b|\z)", RegexOptions.CultureInvariant, 100)] private static partial Regex AddressRegex();
    [GeneratedRegex(@"^\+?\d[\d ]{8,16}\d$", RegexOptions.CultureInvariant, 100)] private static partial Regex TelephoneLineRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Kind[^\S\n]+Regards\b", RegexOptions.CultureInvariant, 100)] private static partial Regex ClosingRegex();
    [GeneratedRegex(@"(?i)^\s*(?:(?:RE|FWD?)\s*:\s*)*(?<value>C\d{6})\b", RegexOptions.CultureInvariant, 100)] private static partial Regex SubjectReferenceRegex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 100)] private static partial Regex WhitespaceRegex();
}
