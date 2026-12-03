using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Fills an Audit's Original report cells, its empty mileage and its
/// Inspection date, inside the caller's transaction — the Case's acceptance or the Mark as
/// original report — as <see cref="OriginalReportPrefillPolicy"/> decides. A
/// cell staff recorded is never touched and no cell is cleared; each value lands as
/// <see cref="OriginalReportPrefillPolicy.RecorderId"/>, so the section tags it
/// Extracted until staff change it.
/// </summary>
internal static class OriginalReportPrefillWriter
{
    /// <summary>
    /// Returns the cells it wrote, each with its value before and after, for
    /// the caller's history record.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, (string? Before, string After)>> ApplyAsync(
        PegasusDbContext context,
        Guid workId,
        OriginalReportReading? reading,
        AuditAssessment? intakeVerdict,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var writes = OriginalReportPrefillPolicy.Writes(reading, intakeVerdict);
        var written = new Dictionary<string, (string? Before, string After)>(StringComparer.Ordinal);
        if (writes.Count == 0)
        {
            return written;
        }

        var paths = writes.Keys.ToArray();
        var rows = await context.CaseAssessmentFields
            .Where(item => item.WorkId == workId && paths.Contains(item.FieldPath))
            .ToListAsync(cancellationToken);
        foreach (var (path, value) in writes)
        {
            var existing = rows.SingleOrDefault(item => item.FieldPath == path);
            if (!AssessmentPolicy.FillLands(AssessmentFieldWriter.RecordedByKind(existing), existing?.RecordedBy)
                || string.Equals(existing?.Value, value, StringComparison.Ordinal))
            {
                continue;
            }

            var before = existing?.Value;
            AssessmentFieldWriter.Write(
                context, workId, existing, path, value,
                ActorKind.Automation, OriginalReportPrefillPolicy.RecorderId, now);
            written[path] = (before, value);
        }

        return written;
    }

    /// <summary>
    /// Gives a standalone Audit's work the date of its original report as its
    /// Inspection date (<see cref="OriginalReportPrefillPolicy.InspectionDate"/>),
    /// in place of a date the instruction or an earlier report gave, never one
    /// staff set, cleared or typed
    /// (<see cref="OriginalReportPrefillPolicy.FillsInspectionDate"/>). It lands
    /// as intake evidence, as the mileage does. Returns the value before and
    /// after, or null when nothing changed.
    /// </summary>
    public static (string? Before, string After)? FillInspectionDate(
        CaseDataSnapshotEntity snapshot,
        OriginalReportReading? reading,
        string sourceIdentity,
        string sourceLabel)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (OriginalReportPrefillPolicy.InspectionDate(reading) is not { } date)
        {
            return null;
        }

        var value = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var rows = snapshot.Fields
            .Where(item => item.FieldName == CaseDataFieldNames.InspectionDate)
            .ToArray();
        var fact = rows.SingleOrDefault(item => item.ValueKind == CaseDataCodes.Fact);
        if (!OriginalReportPrefillPolicy.FillsInspectionDate(
                rows.Any(item => item.ValueKind == CaseDataCodes.Confirmed),
                fact?.SourceKind == CaseDataCodes.StaffCorrection)
            || fact?.Value == value)
        {
            return null;
        }

        var before = fact?.Value;
        if (fact is null)
        {
            snapshot.Fields.Add(new()
            {
                WorkId = snapshot.WorkId,
                Snapshot = snapshot,
                FieldName = CaseDataFieldNames.InspectionDate,
                ValueKind = CaseDataCodes.Fact,
                ValueType = CaseDataCodes.Date,
                Value = value,
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = sourceIdentity,
                SourceLabel = sourceLabel,
                PolicyKey = OriginalReportPrefillPolicy.InspectionDatePolicyKey,
                PolicyVersion = OriginalReportPrefillPolicy.InspectionDatePolicyVersion
            });
        }
        else
        {
            fact.Value = value;
            fact.SourceKind = CaseDataCodes.IntakeEvidence;
            fact.SourceIdentity = sourceIdentity;
            fact.SourceLabel = sourceLabel;
            fact.PolicyKey = OriginalReportPrefillPolicy.InspectionDatePolicyKey;
            fact.PolicyVersion = OriginalReportPrefillPolicy.InspectionDatePolicyVersion;
        }

        return (before, value);
    }

    /// <summary>
    /// Fills the work's empty mileage, with its unit, from the mileage the
    /// report states, on the snapshot's own field list: the caller's
    /// acceptance snapshot before its gate is evaluated, or a tracked one. It
    /// fills where the work holds neither an extracted fact nor a confirmed
    /// value (<see cref="VehicleLookupFillPolicy.Fills"/>), so a mileage from
    /// the instruction, a lookup or staff is never replaced. It lands as
    /// intake evidence, the provenance an engineer report has, so the
    /// report prints the principal mileage sentence. Returns the fields it
    /// filled, by name, with their values: none, or the mileage and, where
    /// the work holds no unit of its own, its unit.
    /// </summary>
    public static Dictionary<string, string> FillMileage(
        CaseDataSnapshotEntity snapshot,
        OriginalReportReading? reading,
        string sourceIdentity,
        string sourceLabel) =>
        FillMileage(
            snapshot, reading?.Mileage, reading?.MileageUnit, sourceIdentity, sourceLabel,
            OriginalReportPrefillPolicy.MileagePolicyKey, OriginalReportPrefillPolicy.MileagePolicyVersion);

    /// <summary>
    /// The same fill from any document that states a reading: a filed
    /// estimate's records its own <paramref name="policyKey"/>.
    /// </summary>
    public static Dictionary<string, string> FillMileage(
        CaseDataSnapshotEntity snapshot,
        long? reading,
        string? readingUnit,
        string sourceIdentity,
        string sourceLabel,
        string policyKey,
        int policyVersion)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var filled = new Dictionary<string, string>(StringComparer.Ordinal);
        if (reading is not { } mileage
            || readingUnit is not { } unit
            || !Fills(snapshot, CaseDataFieldNames.VehicleMileage))
        {
            return filled;
        }

        Add(CaseDataFieldNames.VehicleMileage, CaseDataCodes.Integer, mileage.ToString(CultureInfo.InvariantCulture));
        if (Fills(snapshot, CaseDataFieldNames.VehicleMileageUnit))
        {
            Add(CaseDataFieldNames.VehicleMileageUnit, CaseDataCodes.Text, unit);
        }

        return filled;

        void Add(string fieldName, string valueType, string value)
        {
            snapshot.Fields.Add(new()
            {
                WorkId = snapshot.WorkId,
                Snapshot = snapshot,
                FieldName = fieldName,
                ValueKind = CaseDataCodes.Fact,
                ValueType = valueType,
                Value = value,
                SourceKind = CaseDataCodes.IntakeEvidence,
                SourceIdentity = sourceIdentity,
                SourceLabel = sourceLabel,
                PolicyKey = policyKey,
                PolicyVersion = policyVersion
            });
            filled[fieldName] = value;
        }
    }

    private static bool Fills(CaseDataSnapshotEntity snapshot, string fieldName) =>
        VehicleLookupFillPolicy.Fills(
            snapshot.Fields.Any(item => item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Fact),
            snapshot.Fields.Any(item => item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Confirmed));
}
