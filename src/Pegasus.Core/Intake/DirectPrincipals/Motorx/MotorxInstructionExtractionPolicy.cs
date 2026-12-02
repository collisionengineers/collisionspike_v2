using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Reads Motor X Assistance's RTA claim form, the PDF attached to its
/// "new instructions" e-mail. The form prints each label and its value on one
/// line with no colon; the client's name is a First Name line and a Surname
/// line, the address is the block between the DOB and NI No lines, and the
/// accident description runs to the Google Link line. The form names no work.
/// </summary>
public sealed partial class MotorxInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "motorx_instruction";
    public const int Version = 1;
    public const string SupportedPrincipalCode = "MOTORX";
    public const string DocumentProfileKeyValue = "motorx_instruction_document";

    // The synthesized labels are written only into the rewritten rows this
    // policy appends, so none of them competes with a printed label.
    private const string NameField = "Claimant name";
    private const string ReferenceField = "Claim reference";
    private const string RegistrationField = "Vehicle registration";
    private const string MakeField = "Vehicle make";
    private const string ModelField = "Vehicle model";
    private const string IncidentDateField = "Incident date";
    private const string AddressField = "Claimant address";
    private const string CircumstancesField = "Accident circumstances";

    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new(NameField, [NameField], PartyRole: "claimant"),
        new(ReferenceField, [ReferenceField], PartyRole: "principal", ReferenceRole: "principal"),
        new(RegistrationField, [RegistrationField], IsValidTyped: InstructionFieldEngine.IsUkRegistration, CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new(MakeField, [MakeField], IsRequired: false, AcceptsValue: InstructionFieldEngine.IsPlausibleVehicleMakeModel, PartyRole: "claimant"),
        new(ModelField, [ModelField], IsRequired: false, AcceptsValue: InstructionFieldEngine.IsPlausibleVehicleMakeModel, PartyRole: "claimant"),
        new(IncidentDateField, [IncidentDateField], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new(AddressField, [AddressField], IsRequired: false, PartyRole: "claimant"),
        new(CircumstancesField, [CircumstancesField], IsRequired: false, PartyRole: "claimant")
    ];
    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);
    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => 1;
    // The form carries no firm name, so the form's own title and labels are
    // the signal; the sender's route says whose it is.
    public InstructionDocumentSignature Signature => new(InstructionDocumentSignature.InstructionRole,
        ["RTA Claim Form", "Clients Vehicle Reg", "Accident Description"],
        ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"]);
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        item => item.Name, item => new InstructionFieldRole(item.PartyRole, item.ReferenceRole), StringComparer.Ordinal);

    public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing, EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete) throw new ArgumentException("MOTORX extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal)) throw new ArgumentException("The established principal is not MOTORX.", nameof(principalContext));
        var scoped = readResult.Content.SelectMany(InstructionFields).ToArray();
        var (fields, missing, extracted) = InstructionFieldEngine.ExtractFields(scoped, Definitions, Cache, timing);
        var values = fields.ToDictionary(field => field.Name, field => field.SuggestedValue, StringComparer.Ordinal);
        var draft = new InstructionDraft(SupportedPrincipalCode, InstructionFieldEngine.TypedString(values[NameField], 300),
            InstructionFieldEngine.TypedString(values[ReferenceField], 100), InstructionFieldEngine.NormalizeRegistration(values[RegistrationField]),
            InstructionFieldEngine.TypedString(values[MakeField], 100), InstructionFieldEngine.TypedString(values[ModelField], 100),
            null, InstructionFieldEngine.TypedString(values[CircumstancesField], 2000), InstructionFieldEngine.ParseDate(values[IncidentDateField]), null,
            ClaimantAddress: InstructionFieldEngine.TypedString(values[AddressField], 1000));
        var evidence = new List<IntakeEvidence>(extracted) { new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal, "established-principal", $"Principal MOTORX was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.") };
        return new(InstructionPolicyApplicability.Applicable, evidence, fields, draft, missing, Key, Version);
    }

    private static IEnumerable<IntakeContentFragment> InstructionFields(IntakeContentFragment fragment)
    {
        var text = fragment.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (!TitleRegex().IsMatch(text)) yield break;
        foreach (Match match in ReferenceRegex().Matches(text)) yield return Label(fragment, ReferenceField, match.Groups["value"].Value);
        var first = FirstNameRegex().Match(text);
        var surname = SurnameRegex().Match(text);
        if (first.Success && surname.Success)
            yield return Label(fragment, NameField, $"{Clean(first.Groups["value"].Value)} {Clean(surname.Groups["value"].Value)}");
        foreach (var (regex, label) in LineFields) foreach (Match match in regex.Matches(text)) yield return Label(fragment, label, match.Groups["value"].Value);
        foreach (Match match in AddressRegex().Matches(text))
            yield return Label(fragment, AddressField, string.Join(", ", match.Groups["value"].Value
                .Split('\n').Select(Clean).Where(line => line.Length > 0)));
        foreach (Match match in CircumstancesRegex().Matches(text)) yield return Label(fragment, CircumstancesField, match.Groups["value"].Value);
    }
    private static readonly (Regex Regex, string Label)[] LineFields =
    [
        (RegistrationRegex(), RegistrationField), (MakeRegex(), MakeField),
        (ModelRegex(), ModelField), (AccidentDateRegex(), IncidentDateField)
    ];
    private static IntakeContentFragment Label(IntakeContentFragment origin, string label, string value) => origin with { Text = $"{label}: {Clean(value)}" };
    private static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();
    [GeneratedRegex(@"(?im)^[^\S\n]*RTA[^\S\n]+Claim[^\S\n]+Form\b", RegexOptions.CultureInvariant, 100)] private static partial Regex TitleRegex();
    // "Ref 1525031PI Repair Hire Recovery Storage": the file number, then the
    // run-together service headings.
    [GeneratedRegex(@"(?im)^[^\S\n]*Ref[^\S\n]+(?<value>\d{4,10})", RegexOptions.CultureInvariant, 100)] private static partial Regex ReferenceRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*First[^\S\n]+Name[^\S\n]+(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex FirstNameRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Surname[^\S\n]+(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex SurnameRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Clients?[^\S\n]+Vehicle[^\S\n]+Reg[^\S\n]+(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex RegistrationRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Clients?[^\S\n]+Vehicle[^\S\n]+Make[^\S\n]+(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex MakeRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Clients?[^\S\n]+Vehicle[^\S\n]+Model[^\S\n]+(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ModelRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Date[^\S\n]+(?<value>\d{1,2}/\d{1,2}/\d{2,4})[^\S\n]+Time\b", RegexOptions.CultureInvariant, 100)] private static partial Regex AccidentDateRegex();
    [GeneratedRegex(@"(?ims)^[^\S\n]*DOB\b[^\n]*\n(?<value>.*?)^[^\S\n]*NI[^\S\n]+No\b", RegexOptions.CultureInvariant, 100)] private static partial Regex AddressRegex();
    [GeneratedRegex(@"(?ims)^[^\S\n]*Accident[^\S\n]+Description[^\S\n]+(?<value>.*?)^[^\S\n]*Google[^\S\n]+Link\b", RegexOptions.CultureInvariant, 100)] private static partial Regex CircumstancesRegex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 100)] private static partial Regex WhitespaceRegex();
}
