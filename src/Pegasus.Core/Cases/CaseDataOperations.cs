using Pegasus.Core.Address;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Cases;

public static class CaseCompletenessPolicy
{
    /// <param name="vehicleGate">The Case's vehicle gate (<see cref="VehicleGate"/>).</param>
    public static CaseCompletenessEvaluation Evaluate(
        CaseCompleteness completeness,
        CaseWorkflowConfiguration configuration,
        CaseVehicleGate vehicleGate)
    {
        CaseDataPolicy.ValidateCompleteness(completeness);
        return EvaluateAcceptanceCommand(completeness, configuration, vehicleGate);
    }

    /// <summary>
    /// What the vehicle gate lets into Review: a Case with no mileage stays
    /// Not ready, and a new Case with none is created Not ready, on every
    /// route; so does a Case with no
    /// registration, even when its mileage is recorded, the one exception to
    /// the automatic route's waiver. The
    /// gate stands only on the way in: a Case already past Not ready has
    /// passed it, so clearing either fact, or reading a Case that reached
    /// Review before the gate, never sends it back (as it does for the
    /// instruction).
    /// </summary>
    /// <remarks>
    /// A Garage authorisation and invoice Audit also needs a confirmed
    /// External estimate on its way into Review, a gate that likewise stands
    /// only on the way in.
    /// </remarks>
    /// <param name="state">The Case's state, or null for a Case being created.</param>
    /// <param name="garage">The Case's garage facts; <see cref="CaseGarageFacts.None"/> for any other Case.</param>
    public static CaseVehicleGate VehicleGate(
        CaseLifecycleState? state,
        string? registration,
        long? mileage,
        CaseGarageFacts garage) =>
        VehicleGate(state, !string.IsNullOrWhiteSpace(registration), mileage is not null, garage);

    /// <summary>The same gate, for a reader that holds whether each vehicle fact is recorded.</summary>
    public static CaseVehicleGate VehicleGate(
        CaseLifecycleState? state,
        bool registrationRecorded,
        bool mileageRecorded,
        CaseGarageFacts garage)
    {
        var passed = state is not (null or CaseLifecycleState.NotReady);
        return new(passed || registrationRecorded, passed || mileageRecorded)
        {
            ExternalEstimateFiled = passed || !garage.Applies || garage.ExternalEstimateFiled
        };
    }

    internal static CaseCompletenessEvaluation EvaluateAcceptanceCommand(
        CaseCompleteness completeness,
        CaseWorkflowConfiguration configuration,
        CaseVehicleGate vehicleGate)
    {
        ArgumentNullException.ThrowIfNull(completeness);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration.PolicyKey);
        if (configuration.PolicyKey.Length > 100 || configuration.PolicyVersion < 1)
        {
            throw new InvalidOperationException(
                "The current case-workflow policy identity is invalid.");
        }

        var missingRequirements = configuration.MissingRequirements(completeness, vehicleGate);

        return new(
            missingRequirements.Count == 0,
            configuration.PolicyKey,
            configuration.PolicyVersion) { MissingRequirements = missingRequirements };
    }
}

public static class CaseDataPolicy
{
    public const string EditPolicyKey = "case-data-edit";
    public const int EditPolicyVersion = 1;

    /// <summary>
    /// Completeness records the two factual instruction and image values.
    /// </summary>
    public static void ValidateCompleteness(CaseCompleteness completeness) =>
        ArgumentNullException.ThrowIfNull(completeness);

    /// <summary>
    /// The Case's Received date, as its Received cell shows it: the London
    /// calendar date of its origin receipt's received time, or of its creation
    /// for a manual Case, which has no receipt; a date staff set stands in
    /// place of either (<see cref="CorrectedReceivedAt"/>). It is the Case's one instruction
    /// date (operator, 24 September 2026): the report prints it as the date
    /// instructions were received and the case export writes it as Instruction Date.
    /// </summary>
    public static DateOnly ReceivedDate(DateTimeOffset? originReceivedAtUtc, DateTimeOffset caseCreatedAtUtc) =>
        LondonCalendar.DateAt(originReceivedAtUtc ?? caseCreatedAtUtc);

    /// <summary>The policy identity of an Inspection date taken from the Received date.</summary>
    public const string ReceivedInspectionDatePolicyKey = "case-received-inspection-date";
    public const int ReceivedInspectionDatePolicyVersion = 1;

    /// <summary>
    /// Whether a new Case of this type takes the Received date as its
    /// Inspection date. A standalone Audit does not: it reviews a third party's
    /// report, whose date is its Inspection date
    /// (<see cref="Assessment.OriginalReportPrefillPolicy.InspectionDate"/>).
    /// </summary>
    public static bool TakesReceivedInspectionDate(CaseType caseType) => caseType != CaseType.Audit;

    /// <summary>
    /// The inspection date a person typed while creating a Case, where the
    /// draft's date is theirs and not the instruction's; null otherwise. Where
    /// the Case takes the <see cref="ReceivedDate"/>
    /// (<see cref="TakesReceivedInspectionDate"/>) it does so for every
    /// Principal, in place of any date but this one. <paramref name="candidates"/>
    /// are the received item's recorded sources for the draft's inspection
    /// date. Due by is a different date and stays the instruction's.
    /// </summary>
    public static DateOnly? InspectionDateTypedByAPerson(
        DateOnly? draftDate,
        IReadOnlyCollection<InstructionFieldCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return draftDate is { } date && GivenOnlyBy(date, candidates, IntakeEvidenceSource.StaffCorrection)
            ? date
            : null;
    }

    /// <summary>
    /// Whether the draft's Inspection date is only extraction's stand-in for a
    /// date the instruction does not give, the day it was received. A
    /// standalone Audit never takes that day.
    /// </summary>
    public static bool IsDefaultedInspectionDate(
        DateOnly? draftDate,
        IReadOnlyCollection<InstructionFieldCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return draftDate is { } date && GivenOnlyBy(date, candidates, IntakeEvidenceSource.SystemDefault);
    }

    private static bool GivenOnlyBy(
        DateOnly date,
        IReadOnlyCollection<InstructionFieldCandidate> candidates,
        IntakeEvidenceSource only)
    {
        var givenBy = candidates
            .Where(candidate => InstructionFieldEngine.ParseDate(candidate.Value) == date)
            .Select(candidate => candidate.Source)
            .ToArray();
        return givenBy.Length > 0 && Array.TrueForAll(givenBy, source => source == only);
    }

    /// <summary>
    /// What is stored when staff set the Received date: the London start of
    /// that day, or nothing when it is the day the Case was in fact received,
    /// so that day keeps its real time.
    /// </summary>
    public static DateTimeOffset? CorrectedReceivedAt(
        DateOnly received,
        DateTimeOffset? originReceivedAtUtc,
        DateTimeOffset caseCreatedAtUtc) =>
        received == ReceivedDate(originReceivedAtUtc, caseCreatedAtUtc)
            ? null
            : LondonCalendar.StartOfDay(received);

    /// <summary>
    /// The one place the report-address treatment becomes the stored address
    /// and the mode kept beside it. Every Case's inspection type is Image
    /// Based Assessment, so the treatment describes only what Inspect
    /// at holds for the report, never attendance: it is blank, the words
    /// Image Based Assessment, or a physical vehicle location.
    /// </summary>
    public static (string? Address, CaseInspectionMode? Mode) ResolveInspection(
        CaseReportAddressTreatment treatment,
        string? address)
    {
        if (!Enum.IsDefined(treatment))
        {
            throw new ArgumentOutOfRangeException(
                nameof(treatment),
                "The report-address treatment is invalid.");
        }

        var trimmed = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
        switch (treatment)
        {
            case CaseReportAddressTreatment.Undetermined:
                if (trimmed is not null)
                {
                    throw new InvalidOperationException(
                        "An undetermined report location cannot carry an address.");
                }

                return (null, null);

            case CaseReportAddressTreatment.ImageBasedAssessment:
                if (trimmed is not null && !IsImageBasedAssessment(trimmed))
                {
                    throw new InvalidOperationException(
                        "Image Based Assessment requires the exact accepted instruction value.");
                }

                return (
                    Ext18InspectionAddressPolicy.ImageBasedAssessment,
                    CaseInspectionMode.ImageBasedAssessment);

            default:
                if (trimmed is null)
                {
                    throw new InvalidOperationException(
                        "A physical vehicle location requires an address.");
                }

                if (IsImageBasedAssessment(trimmed))
                {
                    throw new InvalidOperationException(
                        "The Image Based Assessment value cannot be saved as a physical address.");
                }

                return (trimmed, CaseInspectionMode.PhysicalAddress);
        }
    }

    /// <summary>
    /// What an inspection address is: none, the words Image Based Assessment
    /// in any letter case, or a place.
    /// </summary>
    public static CaseInspectionMode? InferInspectionMode(string? address) =>
        string.IsNullOrWhiteSpace(address)
            ? null
            : IsImageBasedAssessment(address.Trim())
                ? CaseInspectionMode.ImageBasedAssessment
                : CaseInspectionMode.PhysicalAddress;

    // One comparison for the words: typed in another letter case they are
    // still the words, and are stored as the exact value.
    private static bool IsImageBasedAssessment(string trimmed) =>
        string.Equals(
            trimmed,
            Ext18InspectionAddressPolicy.ImageBasedAssessment,
            StringComparison.OrdinalIgnoreCase);

    public static CaseEditableData Normalize(CaseEditableData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.VehicleMileage < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(data),
                "Vehicle mileage cannot be negative.");
        }

        if (data.InspectionMode is { } mode && !Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(
                nameof(data),
                "The inspection mode is invalid.");
        }

        ValidateDate(data.IncidentDate, nameof(data.IncidentDate));
        ValidateDate(data.InspectionDate, nameof(data.InspectionDate));
        ValidateDate(data.InspectionDeadline, nameof(data.InspectionDeadline));
        ValidateDate(data.DueBy, nameof(data.DueBy));
        ValidateDate(data.ReceivedDate, nameof(data.ReceivedDate));

        var normalized = data with
        {
            ClaimantName = Text(data.ClaimantName, CaseDataLimits.PersonName, nameof(data.ClaimantName)),
            ClaimantContactNumber = Text(data.ClaimantContactNumber, CaseDataLimits.Telephone, nameof(data.ClaimantContactNumber)),
            ClaimantAddress = Paragraphs(data.ClaimantAddress, CaseDataLimits.Address, nameof(data.ClaimantAddress)),
            ClaimNumber = Text(data.ClaimNumber, CaseDataLimits.ClaimNumber, nameof(data.ClaimNumber)),
            VehicleRegistration = Registration(data.VehicleRegistration, nameof(data.VehicleRegistration)),
            VehicleMake = Text(data.VehicleMake, CaseDataLimits.VehicleText, nameof(data.VehicleMake)),
            VehicleModel = Text(data.VehicleModel, CaseDataLimits.VehicleText, nameof(data.VehicleModel)),
            VehicleYear = Text(data.VehicleYear, 10, nameof(data.VehicleYear)),
            VehicleMileageUnit = Text(data.VehicleMileageUnit, CaseDataLimits.MileageUnit, nameof(data.VehicleMileageUnit)),
            AccidentCircumstances = Paragraphs(data.AccidentCircumstances, CaseDataLimits.AccidentCircumstances, nameof(data.AccidentCircumstances)),
            VatStatus = Text(data.VatStatus, CaseDataLimits.VatStatus, nameof(data.VatStatus)),
            InspectionAddress = Text(data.InspectionAddress, CaseDataLimits.Address, nameof(data.InspectionAddress)),
            StorageLocation = Text(data.StorageLocation, 1000, nameof(data.StorageLocation)),
            RepairerAddress = Paragraphs(data.RepairerAddress, 1000, nameof(data.RepairerAddress)),
            ClaimSourceName = Text(data.ClaimSourceName, 300, nameof(data.ClaimSourceName)),
            ClaimSourceContactName = Text(data.ClaimSourceContactName, 300, nameof(data.ClaimSourceContactName)),
            ClaimSourceContactTelephone = Text(data.ClaimSourceContactTelephone, 100, nameof(data.ClaimSourceContactTelephone)),
            ClaimSourceContactEmailAddress = Text(data.ClaimSourceContactEmailAddress, 320, nameof(data.ClaimSourceContactEmailAddress)),
            VehicleMileageDisplayUnit = OdometerUnit(data.VehicleMileageDisplayUnit),
            InspectionLocationSourceLabel = Text(data.InspectionLocationSourceLabel, 300, nameof(data.InspectionLocationSourceLabel)),
            InspectionCondition = Text(data.InspectionCondition, 300, nameof(data.InspectionCondition)),
            InspectionNotes = Paragraphs(data.InspectionNotes, 2000, nameof(data.InspectionNotes)),
            PrincipalNotes = Paragraphs(data.PrincipalNotes, 2000, nameof(data.PrincipalNotes)),
            ClaimSourceNotes = Paragraphs(data.ClaimSourceNotes, 2000, nameof(data.ClaimSourceNotes)),
            ClaimSourceOverrideContactName = Text(data.ClaimSourceOverrideContactName, 300, nameof(data.ClaimSourceOverrideContactName)),
            ClaimSourceOverrideContactTelephone = Text(data.ClaimSourceOverrideContactTelephone, 100, nameof(data.ClaimSourceOverrideContactTelephone)),
            ClaimSourceOverrideContactEmailAddress = Text(data.ClaimSourceOverrideContactEmailAddress, 300, nameof(data.ClaimSourceOverrideContactEmailAddress))
        };

        if (normalized.ClaimSourceId is null)
        {
            normalized = normalized with
            {
                ClaimSourceOverrideContactName = null,
                ClaimSourceOverrideContactTelephone = null,
                ClaimSourceOverrideContactEmailAddress = null
            };
        }

        if (normalized.VehicleMileage.HasValue != (normalized.VehicleMileageUnit is not null))
        {
            throw new InvalidOperationException(
                "Vehicle mileage and mileage unit must be saved together.");
        }

        ValidateEnum(normalized.InspectionAddressTreatment, nameof(data.InspectionAddressTreatment));
        ValidateEnum(normalized.InspectionLocationChoice, nameof(data.InspectionLocationChoice));
        ValidateEnum(normalized.InspectionLocationSource, nameof(data.InspectionLocationSource));
        RequireTogether(
            normalized.ClaimSourceId.HasValue,
            normalized.ClaimSourceVersion.HasValue,
            "A claim source identifier and its version must be saved together.");
        RequireTogether(
            normalized.InspectionLocationSourceId.HasValue,
            normalized.InspectionLocationSourceVersion.HasValue,
            "An inspection location source identifier and its version must be saved together.");
        if (normalized.InspectionLocationSourceId.HasValue
            && normalized.InspectionLocationSource is null)
        {
            throw new InvalidOperationException(
                "An inspection location source identifier requires the source kind it came from.");
        }

        if (normalized.ClaimSourceId == Guid.Empty
            || normalized.InspectionLocationSourceId == Guid.Empty)
        {
            throw new ArgumentException(
                "A recorded source identifier cannot be empty.",
                nameof(data));
        }

        ValidateInspection(normalized);
        return normalized;
    }

    private static void RequireTogether(bool left, bool right, string message)
    {
        if (left != right)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void ValidateEnum<T>(T? value, string parameterName)
        where T : struct, Enum
    {
        if (value is { } present && !Enum.IsDefined(present))
        {
            throw new ArgumentOutOfRangeException(parameterName, "The value is invalid.");
        }
    }

    /// <summary>
    /// The canonical spelling of a recorded odometer unit. The stored original
    /// keeps whatever unit it was read in; the display unit is one of the two
    /// the record converts between, so an unrecognized one fails closed rather
    /// than becoming a silent third unit.
    /// </summary>
    private static string? OdometerUnit(string? value)
    {
        var normalized = Text(value, 40, nameof(CaseEditableData.VehicleMileageDisplayUnit));
        if (normalized is null)
        {
            return null;
        }

        return CaseOdometer.TryParseUnit(normalized, out var unit)
            ? CaseOdometer.Format(unit)
            : throw new ArgumentException(
                "The odometer display unit must be miles or kilometres.",
                nameof(value));
    }

    private static void ValidateInspection(CaseEditableData data)
    {
        if (data.InspectionMode is null && data.InspectionAddress is not null
            || data.InspectionMode is not null && data.InspectionAddress is null)
        {
            throw new InvalidOperationException(
                "A confirmed inspection address and inspection mode must be saved together.");
        }

        if (data.InspectionMode == CaseInspectionMode.ImageBasedAssessment
            && !string.Equals(
                data.InspectionAddress,
                Ext18InspectionAddressPolicy.ImageBasedAssessment,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Image Based Assessment requires the exact accepted instruction value.");
        }

        if (data.InspectionMode == CaseInspectionMode.PhysicalAddress
            && string.Equals(
                data.InspectionAddress,
                Ext18InspectionAddressPolicy.ImageBasedAssessment,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The Image Based Assessment value cannot be saved as a physical address.");
        }
    }

    public static string? Registration(string? value, string parameterName)
    {
        var normalized = Text(value, CaseDataLimits.VehicleRegistration, parameterName)?
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();
        if (normalized is not null && normalized.Any(character => !char.IsAsciiLetterOrDigit(character)))
        {
            throw new ArgumentException(
                "The vehicle registration can contain only letters, digits and spaces.",
                parameterName);
        }

        return normalized;
    }

    /// <summary>
    /// The accident circumstances are the one case text field that keeps its
    /// line structure. Every other field is a single line, so <see cref="Text"/>
    /// flattens it; the circumstances carry a labelled damage-area block below
    /// the prose, separated by a blank line, and the case export writes that shape
    /// verbatim. Within a line whitespace still collapses, and runs
    /// of blank lines collapse to one, so the value cannot carry the reader's
    /// layout noise.
    /// </summary>
    public static string? Paragraphs(string? value, int maximumLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var lines = value
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(line => string.Join(
                ' ',
                line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .ToList();

        var normalized = new List<string>(lines.Count);
        foreach (var line in lines)
        {
            if (line.Length == 0 && (normalized.Count == 0 || normalized[^1].Length == 0))
            {
                continue;
            }

            normalized.Add(line);
        }

        while (normalized.Count > 0 && normalized[^1].Length == 0)
        {
            normalized.RemoveAt(normalized.Count - 1);
        }

        return Bounded(string.Join('\n', normalized), maximumLength, parameterName);
    }

    public static string? Text(string? value, int maximumLength, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Bounded(
            string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            maximumLength,
            parameterName);
    }

    /// <summary>The one length rule every normalized case text field obeys.</summary>
    private static string? Bounded(string value, int maximumLength, string parameterName)
    {
        if (value.Length > maximumLength)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                $"The value cannot exceed {maximumLength} characters.");
        }

        return value.Length == 0 ? null : value;
    }

    private static void ValidateDate(DateOnly? value, string parameterName)
    {
        if (value == DateOnly.MinValue)
        {
            throw new ArgumentOutOfRangeException(parameterName, "A persisted date is required.");
        }
    }
}
