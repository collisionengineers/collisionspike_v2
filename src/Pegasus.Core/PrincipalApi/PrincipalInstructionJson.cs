using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;

namespace Pegasus.Core.PrincipalApi;

/// <summary>
/// The Principal API's wire schema and its one parser (API-01).
///
/// It lives in Core, and there is exactly one of it, because two owners read
/// the same bytes: the endpoint parses the incoming request, and intake parses
/// the retained body again to recover the files as attachments. A second copy
/// of this shape would let those two disagree about what a submission said.
///
/// The request is read with <see cref="StrictOptions"/> (R1344): a number
/// sent as a string and a member sent twice are refused as a bad body.
/// <see cref="Options"/> serves everything else: the stored declaration, the
/// retained body intake reads again (<see cref="ParseFiles"/>) and the
/// responses. A retained body keeps the reading it was accepted under, so a
/// submission kept before R1344 stays readable.
/// </summary>
public static class PrincipalInstructionJson
{
    /// <summary>
    /// The stored declaration, the retained body (<see cref="ParseFiles"/>) and
    /// the responses; the request itself is read with
    /// <see cref="StrictOptions"/>. Enums are written by name, so a retained
    /// declaration still says what it said after an enum gains or reorders a
    /// member.
    /// </summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// <see cref="Options"/> for reading the request only (R1344): numbers must
    /// be JSON numbers and a member may appear once.
    /// </summary>
    private static readonly JsonSerializerOptions StrictOptions = new(Options)
    {
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false
    };

    /// <summary>The characters a file name may not hold: a directory part on any host, or a drive.</summary>
    private static readonly SearchValues<char> FileNameSeparators =
        SearchValues.Create("/\\:");

    public static string Serialize(PrincipalInstruction instruction) =>
        JsonSerializer.Serialize(instruction, Options);

    public static PrincipalInstruction? Deserialize(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<PrincipalInstruction>(json, Options);

    /// <summary>
    /// The declared instruction and its files, or a
    /// <see cref="PrincipalInstructionValidationException"/> naming the field at
    /// fault. Text is normalised and bounded exactly as the case store does it.
    /// </summary>
    public static (PrincipalInstruction Instruction, IReadOnlyList<PrincipalSubmissionFile> Files) Parse(
        ReadOnlyMemory<byte> body)
    {
        var parsed = Read(body, StrictOptions);
        return (Instruction(parsed), Files(parsed));
    }

    /// <summary>
    /// Only the files, for intake recovering them from a retained body. The
    /// instruction was checked when the body was received and is read from
    /// the stored declaration, not from here. The body keeps the JSON reading
    /// it was accepted under (<see cref="Options"/>, R1344); the file-name
    /// rules still apply to it (R1365).
    /// </summary>
    public static IReadOnlyList<PrincipalSubmissionFile> ParseFiles(ReadOnlyMemory<byte> body) =>
        Files(Read(body, Options));

    private static PrincipalSubmissionBody Read(ReadOnlyMemory<byte> body, JsonSerializerOptions options)
    {
        try
        {
            return JsonSerializer.Deserialize<PrincipalSubmissionBody>(body.Span, options)
                ?? throw new PrincipalInstructionValidationException("body", "The submission body is empty.");
        }
        catch (JsonException exception)
        {
            throw new PrincipalInstructionValidationException(
                "body",
                $"The submission is not valid JSON: {exception.Message}");
        }
    }

    private static PrincipalInstruction Instruction(PrincipalSubmissionBody body)
    {
        var caseType = PrincipalInstructionVocabulary.CaseTypes.TryGetValue(body.CaseType?.Trim() ?? string.Empty, out var type)
            ? type
            : throw new PrincipalInstructionValidationException(
                "caseType",
                $"The case type must be one of: {string.Join(", ", PrincipalInstructionVocabulary.CaseTypes.Keys)}.");
        AuditAssessment? verdict = null;
        if (!string.IsNullOrWhiteSpace(body.OriginalReportVerdict))
        {
            verdict = PrincipalInstructionVocabulary.ReportVerdicts.TryGetValue(body.OriginalReportVerdict.Trim(), out var value)
                ? value
                : throw new PrincipalInstructionValidationException(
                    "originalReportVerdict",
                    $"The original report verdict must be one of: {string.Join(", ", PrincipalInstructionVocabulary.ReportVerdicts.Keys)}.");
        }

        // Only a standalone Audit audits another firm's report, so only it
        // states a verdict on one. The report file itself is optional and may
        // arrive later (operator, 2026-09-28).
        if (caseType == CaseType.Audit && verdict is null)
        {
            throw new PrincipalInstructionValidationException(
                "originalReportVerdict",
                "An Audit instruction must state the original report verdict.");
        }
        if (caseType != CaseType.Audit && verdict is not null)
        {
            throw new PrincipalInstructionValidationException(
                "originalReportVerdict",
                "Only an Audit instruction carries an original report verdict.");
        }

        // Only a standalone Audit audits another firm's report, so only it
        // carries one (FRD-09 § Accepted API-01 submission contract).
        if (caseType != CaseType.Audit && body.OriginalReport is not null)
        {
            throw new PrincipalInstructionValidationException(
                "originalReport",
                "Only an Audit instruction carries an original report.");
        }

        var claimant = body.Claimant ?? new();
        var vehicle = body.Vehicle ?? new();
        var incident = body.Incident ?? new();
        var inspection = body.Inspection ?? new();
        var repairer = body.Repairer ?? new();
        if (vehicle.Mileage < 0)
        {
            throw new PrincipalInstructionValidationException(
                "vehicle.mileage",
                "The vehicle mileage cannot be negative.");
        }

        // The two units the Case's odometer converts between, as the New case
        // page and the Automation tool offer them; one the odometer cannot
        // read would otherwise be shown as miles.
        string? mileageUnit = null;
        if (!string.IsNullOrWhiteSpace(vehicle.MileageUnit))
        {
            mileageUnit = CaseOdometer.TryParseUnit(vehicle.MileageUnit, out var unit)
                ? CaseOdometer.Format(unit)
                : throw new PrincipalInstructionValidationException(
                    "vehicle.mileageUnit",
                    "The mileage unit must be miles or kilometres.");
        }

        // The case store's own normalisation and bounds, reporting the field by
        // its path in the request body.
        PrincipalInstruction instruction;
        try
        {
            var draft = new InstructionDraft(
                SuggestedPrincipalCode: null,
                ClaimantName: CaseDataPolicy.Text(claimant.Name, CaseDataLimits.PersonName, "claimant.name"),
                ClaimNumber: CaseDataPolicy.Text(body.ClaimNumber, CaseDataLimits.ClaimNumber, "claimNumber"),
                VehicleRegistration: CaseDataPolicy.Registration(vehicle.Registration, "vehicle.registration"),
                VehicleMake: CaseDataPolicy.Text(vehicle.Make, CaseDataLimits.VehicleText, "vehicle.make"),
                VehicleModel: CaseDataPolicy.Text(vehicle.Model, CaseDataLimits.VehicleText, "vehicle.model"),
                VehicleMileage: vehicle.Mileage,
                AccidentCircumstances: CaseDataPolicy.Paragraphs(
                    incident.Circumstances, CaseDataLimits.AccidentCircumstances, "incident.circumstances"),
                DateOfIncident: incident.DateOfIncident,
                InspectionAddress: CaseDataPolicy.Text(inspection.Location, CaseDataLimits.Address, "inspection.location"),
                InspectionDate: inspection.DateRequested,
                VehicleMileageUnit: mileageUnit,
                VatStatus: CaseDataPolicy.Text(body.VatStatus, CaseDataLimits.VatStatus, "vatStatus"),
                ClaimantAddress: CaseDataPolicy.Paragraphs(claimant.Address, CaseDataLimits.Address, "claimant.address"),
                ClaimantContactNumber: CaseDataPolicy.Text(claimant.ContactNumber, CaseDataLimits.Telephone, "claimant.contactNumber"),
                Notes: CaseDataPolicy.Paragraphs(body.Notes, AddCaseNote.MaximumLength, "notes"));
            instruction = new(
                caseType,
                verdict,
                draft,
                RepairerName: CaseDataPolicy.Text(repairer.Name, ContactDirectoryPolicy.MaximumNameLength, "repairer.name"),
                RepairerAddress: CaseDataPolicy.Paragraphs(repairer.Address, CaseDataLimits.Address, "repairer.address"),
                ClaimSource: CaseDataPolicy.Text(body.ClaimSource, ContactDirectoryPolicy.MaximumNameLength, "claimSource"));
        }
        catch (ArgumentException exception) when (exception.ParamName is { } field)
        {
            throw new PrincipalInstructionValidationException(field, exception.Message);
        }

        // A submission is accepted or rejected at the door, never left for
        // staff to sort (R1360): one that names no vehicle is refused here, for
        // every case type, once every other field has given its own answer.
        if (instruction.Draft.VehicleRegistration is null)
        {
            throw new PrincipalInstructionValidationException(
                "vehicle.registration",
                "The vehicle registration is required.");
        }

        return instruction;
    }

    /// <summary>
    /// The files in the order sent, then the original report. A Principal may
    /// declare an instruction with no files at all (operator, 2026-09-28).
    /// </summary>
    private static PrincipalSubmissionFile[] Files(PrincipalSubmissionBody body)
    {
        var files = (body.Files ?? [])
            .Select((file, index) => File(file, $"files[{index}]", PrincipalInstructionPolicy.AssetSourceLabel(index)));
        return body.OriginalReport is { } report
            ? [.. files, File(report, "originalReport", PrincipalInstructionPolicy.OriginalReportSourceLabel)]
            : [.. files];
    }

    /// <summary>
    /// One file, typed by its extension as every other intake route types a
    /// file it is given by name. The name is judged by explicit rules that do
    /// not depend on the host (R1365): not blank, within the length bound, no
    /// <c>/</c>, <c>\</c> or <c>:</c>, no control character, and not
    /// <c>.</c> or <c>..</c>.
    /// </summary>
    private static PrincipalSubmissionFile File(PrincipalSubmissionFileBody file, string field, string sourceLabel)
    {
        if (string.IsNullOrWhiteSpace(file.FileName)
            || file.FileName.Length > PrincipalSubmissionPolicy.MaximumFileNameLength
            || file.FileName.AsSpan().ContainsAny(FileNameSeparators)
            || file.FileName.Any(char.IsControl)
            || file.FileName is "." or "..")
        {
            throw new PrincipalInstructionValidationException(
                $"{field}.fileName",
                $"A file name of at most {PrincipalSubmissionPolicy.MaximumFileNameLength} characters, with no directory part, colon or control character, is required.");
        }

        var mediaType = IntakeUploadFilePolicy.MediaTypeFor(file.FileName)
            ?? throw new PrincipalInstructionValidationException(
                $"{field}.fileName",
                "The file type is not supported.");
        if (string.IsNullOrWhiteSpace(file.ContentBase64))
        {
            throw new PrincipalInstructionValidationException($"{field}.contentBase64", "File content is required.");
        }

        try
        {
            return new(field, sourceLabel, file.FileName, mediaType, Convert.FromBase64String(file.ContentBase64));
        }
        catch (FormatException)
        {
            throw new PrincipalInstructionValidationException(
                $"{field}.contentBase64",
                "The file content is not valid base64.");
        }
    }
}

public sealed record PrincipalSubmissionFileBody(
    string? FileName = null,
    string? ContentBase64 = null);

public sealed record PrincipalInstructionClaimantBody(
    string? Name = null,
    string? ContactNumber = null,
    string? Address = null);

public sealed record PrincipalInstructionVehicleBody(
    string? Registration = null,
    string? Make = null,
    string? Model = null,
    long? Mileage = null,
    string? MileageUnit = null);

public sealed record PrincipalInstructionIncidentBody(
    DateOnly? DateOfIncident = null,
    string? Circumstances = null);

public sealed record PrincipalInstructionRepairerBody(
    string? Name = null,
    string? Address = null);

public sealed record PrincipalInstructionInspectionBody(
    DateOnly? DateRequested = null,
    string? Location = null);

/// <summary>
/// API-01's request body. It has no instruction date: the time Pegasus received
/// the submission is the Case's Received date, which is its instruction date
/// (operator, 24 September 2026). A member this contract does not name is
/// ignored rather than refused (System.Text.Json's default unmapped-member
/// handling).
/// </summary>
public sealed record PrincipalSubmissionBody(
    string? ClaimNumber = null,
    string? CaseType = null,
    string? OriginalReportVerdict = null,
    PrincipalInstructionClaimantBody? Claimant = null,
    PrincipalInstructionVehicleBody? Vehicle = null,
    PrincipalInstructionIncidentBody? Incident = null,
    PrincipalInstructionInspectionBody? Inspection = null,
    PrincipalInstructionRepairerBody? Repairer = null,
    string? ClaimSource = null,
    string? VatStatus = null,
    string? Notes = null,
    IReadOnlyList<PrincipalSubmissionFileBody>? Files = null,
    PrincipalSubmissionFileBody? OriginalReport = null);
