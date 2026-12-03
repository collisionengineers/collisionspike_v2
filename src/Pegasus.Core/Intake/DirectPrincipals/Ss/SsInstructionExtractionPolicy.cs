using System.Text.RegularExpressions;

namespace Pegasus.Core.Intake;

/// <summary>
/// Reads Savas &amp; Savage's two Word templates. The "Initial Instructions"
/// letter prints its file reference alone on its first line and then a block of
/// labelled lines from "Our Client" to its closing. The "Inspection Request
/// Sheet" is a table of label and value cells; its cells are read where they
/// stand, and the sheet names no work.
/// </summary>
public sealed partial class SsInstructionExtractionPolicy
    : IInstructionExtractionPolicy, IInstructionDocumentProfile, IInstructionFieldRoles
{
    public const string Key = "ss_instruction";
    public const int Version = 1;
    public const string SupportedPrincipalCode = "SS";
    public const string DocumentProfileKeyValue = "ss_instruction_document";
    public const string LetterVariantKey = "ss_initial_instructions_letter";
    public const string SheetVariantKey = "ss_inspection_request_sheet";

    private static readonly string[] NegativeSignals = ["Connexus Vehicle Assessors", "Exclusive Vehicle Assessors"];

    // The firm's own domain is the one tell both templates print: in the
    // fee earner's address under the letter and in the sheet's file handler
    // cell.
    private static readonly InstructionDocumentSignature DocumentSignature = new(
        InstructionDocumentSignature.InstructionRole, ["savasandsavage.co.uk"], NegativeSignals);

    private static readonly InstructionTemplateVariant[] TemplateVariants =
    [
        new(LetterVariantKey, new(InstructionDocumentSignature.InstructionRole,
            ["savasandsavage.co.uk", "Our Client", "Accident on", "Vehicle Registration"], NegativeSignals)),
        new(SheetVariantKey, new(InstructionDocumentSignature.InstructionRole,
            ["savasandsavage.co.uk", "File Ref No.", "Client or Third Party", "Registration No."], NegativeSignals))
    ];

    private static readonly InstructionFieldEngine.FieldDefinition[] Definitions =
    [
        new("Claimant name", ["Client or Third Party", "Our Client"], PartyRole: "claimant"),
        new("Claim reference", ["File Ref No", "Our Ref"], PartyRole: "principal", ReferenceRole: "principal"),
        new("Vehicle registration", ["Registration No", "Vehicle Registration"], IsValidTyped: InstructionFieldEngine.IsUkRegistration, CanonicalValue: InstructionFieldEngine.NormalizeRegistration, PartyRole: "claimant"),
        new("Incident date", ["Accident Date", "Accident on"], IsValidTyped: value => InstructionFieldEngine.ParseDate(value) is not null, CanonicalValue: InstructionFieldEngine.CanonicalDate, PartyRole: "claimant"),
        new("Vehicle make", ["Vehicle Make"], IsRequired: false, AcceptsValue: InstructionFieldEngine.IsPlausibleVehicleMakeModel, PartyRole: "claimant"),
        new("Vehicle model", ["Vehicle Model"], IsRequired: false, AcceptsValue: InstructionFieldEngine.IsPlausibleVehicleMakeModel, PartyRole: "claimant"),
        new("Claimant address", ["Clients Address"], IsRequired: false, PartyRole: "claimant")
    ];
    private static readonly InstructionFieldEngine.LabelRegexCache Cache = new(Definitions);
    public string PrincipalCode => SupportedPrincipalCode;
    public string DocumentProfileKey => DocumentProfileKeyValue;
    public int DocumentProfileVersion => 1;
    public InstructionDocumentSignature Signature => DocumentSignature;
    public IReadOnlyList<InstructionTemplateVariant> Variants => TemplateVariants;
    public IReadOnlyDictionary<string, InstructionFieldRole> FieldRoles { get; } = Definitions.ToDictionary(
        item => item.Name, item => new InstructionFieldRole(item.PartyRole, item.ReferenceRole), StringComparer.Ordinal);

    public InstructionExtractionResult Extract(IntakeSourceReadResult readResult, InstructionExtractionTiming timing, EstablishedPrincipalContext principalContext)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        ArgumentNullException.ThrowIfNull(principalContext);
        if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete) throw new ArgumentException("SS extraction requires complete readable content.", nameof(readResult));
        if (!string.Equals(principalContext.PrincipalCode, SupportedPrincipalCode, StringComparison.Ordinal)) throw new ArgumentException("The established principal is not SS.", nameof(principalContext));
        var scoped = readResult.Content.SelectMany(InstructionFields).ToArray();
        var (fields, missing, extracted) = InstructionFieldEngine.ExtractFields(scoped, Definitions, Cache, timing);
        var values = fields.ToDictionary(field => field.Name, field => field.SuggestedValue, StringComparer.Ordinal);
        var draft = new InstructionDraft(SupportedPrincipalCode, InstructionFieldEngine.TypedString(values["Claimant name"], 300),
            InstructionFieldEngine.TypedString(values["Claim reference"], 100), InstructionFieldEngine.NormalizeRegistration(values["Vehicle registration"]),
            InstructionFieldEngine.TypedString(values["Vehicle make"], 100), InstructionFieldEngine.TypedString(values["Vehicle model"], 100),
            null, null, InstructionFieldEngine.ParseDate(values["Incident date"]), null,
            ClaimantAddress: InstructionFieldEngine.TypedString(values["Claimant address"], 1000));
        var evidence = new List<IntakeEvidence>(extracted) { new(IntakeEvidenceSource.Sender, IntakeEvidenceStrength.Strong, IntakeEvidenceFinding.SupportsPrincipal, "established-principal", $"Principal SS was established by {principalContext.PolicyKey} v{principalContext.PolicyVersion}.") };
        return new(InstructionPolicyApplicability.Applicable, evidence, fields, draft, missing, Key, Version);
    }

    private static IEnumerable<IntakeContentFragment> InstructionFields(IntakeContentFragment fragment)
    {
        if (fragment.Locator?.Kind == IntakeLocatorKind.TableCell)
        {
            yield return fragment;
            yield break;
        }

        var text = fragment.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var client = ClaimantRegex().Match(text);
        if (!client.Success) yield break;
        var closing = ClosingRegex().Match(text, client.Index);
        if (!closing.Success) yield break;
        foreach (Match match in ReferenceRegex().Matches(text[..client.Index])) yield return Label(fragment, "Our Ref", match.Groups["value"].Value);
        var body = text[client.Index..closing.Index];
        foreach (var (regex, label) in LineFields) foreach (Match match in regex.Matches(body)) yield return Label(fragment, label, match.Groups["value"].Value);
    }
    private static readonly (Regex Regex, string Label)[] LineFields =
    [
        (ClaimantRegex(), "Our Client"), (AccidentRegex(), "Accident on"), (AddressRegex(), "Clients Address"),
        (MakeRegex(), "Vehicle Make"), (ModelRegex(), "Vehicle Model"), (RegistrationRegex(), "Vehicle Registration")
    ];
    private static IntakeContentFragment Label(IntakeContentFragment origin, string label, string value) => origin with { Text = $"{label}: {Clean(value)}" };
    private static string Clean(string value) => WhitespaceRegex().Replace(value, " ").Trim();
    // The file reference stands alone on a line above the salutation, in
    // initials-then-number segments with the client's surname last.
    [GeneratedRegex(@"(?im)^[^\S\n]*(?<value>[A-Z]{2,4}(?:/[A-Z]{2,4}){1,3}/\d{4,6}/[A-Za-z][A-Za-z '’-]*?)[^\S\n]*$", RegexOptions.CultureInvariant, 100)] private static partial Regex ReferenceRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Our[^\S\n]+Client[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ClaimantRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Accident[^\S\n]+on[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AccidentRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Clients?[^\S\n]+Address[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex AddressRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Vehicle[^\S\n]+Make[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex MakeRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Vehicle[^\S\n]+Model[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex ModelRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Vehicle[^\S\n]+Registration[^\S\n]*:(?<value>[^\n]*)", RegexOptions.CultureInvariant, 100)] private static partial Regex RegistrationRegex();
    [GeneratedRegex(@"(?im)^[^\S\n]*Yours[^\S\n]+(?:faithfully|sincerely)\b", RegexOptions.CultureInvariant, 100)] private static partial Regex ClosingRegex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, 100)] private static partial Regex WhitespaceRegex();
}
