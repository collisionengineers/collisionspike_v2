using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The one place a case assessment field row is materialised with its
/// provenance. The assessment save and the Case save write the whole surface
/// through it, <c>assessment.values.engineer</c> among the rest as an ordinary
/// field and <c>assessment.values.retail</c> and <c>assessment.values.trade</c>
/// from the chosen guide card, and
/// the vehicle lookup, the report date a generation records and the
/// original-report prefill write the values they fill through it, so the row
/// shape and the provenance stamped on it have exactly one owner. A recorded
/// value is the Case's value whoever recorded it (operator, 25 September
/// 2026); there is no confirmation state.
/// </summary>
internal static class AssessmentFieldWriter
{
    /// <summary>
    /// Adds or restamps one field row. The caller supplies the provenance
    /// because it may come from the current request or from a selected source
    /// row; deciding that source is business policy.
    /// </summary>
    public static CaseAssessmentFieldEntity Write(
        PegasusDbContext context,
        Guid workId,
        CaseAssessmentFieldEntity? existing,
        string path,
        string value,
        ActorKind recordedByKind,
        string recordedBy,
        DateTimeOffset recordedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (existing is null)
        {
            var created = new CaseAssessmentFieldEntity
            {
                WorkId = workId,
                FieldPath = path,
                Value = value,
                RecordedByKind = recordedByKind.ToString(),
                RecordedBy = recordedBy,
                RecordedAtUtc = recordedAtUtc
            };
            context.CaseAssessmentFields.Add(created);
            return created;
        }

        existing.Value = value;
        existing.RecordedByKind = recordedByKind.ToString();
        existing.RecordedBy = recordedBy;
        existing.RecordedAtUtc = recordedAtUtc;
        return existing;
    }

    /// <summary>The kind of actor that recorded the row, or null when there is no row.</summary>
    public static ActorKind? RecordedByKind(CaseAssessmentFieldEntity? existing) =>
        existing is null ? null : Enum.Parse<ActorKind>(existing.RecordedByKind);
}

/// <summary>
/// The write set one assessment save turns into row changes: the fields the
/// caller asked for plus their coupled writes, and the merged state the
/// cross-field rules are checked against. The assessment command and the Case
/// workspace save share it, so a value cannot be recorded one way through one
/// route and a different way through the other.
/// </summary>
internal static class AssessmentWriteSet
{
    public static (Dictionary<string, string?> ToWrite, Dictionary<string, string> Merged) Build(
        IReadOnlyDictionary<string, string?> requested,
        IEnumerable<CaseAssessmentFieldEntity> persisted)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(persisted);
        var merged = persisted.ToDictionary(
            item => item.FieldPath,
            item => item.Value,
            StringComparer.Ordinal);
        var toWrite = new Dictionary<string, string?>(requested, StringComparer.Ordinal);
        AssessmentPolicy.CompleteCoupledWrites(toWrite, merged);
        // What an untouched control posts over no row is nobody's choice: it
        // is neither written nor counted as a change to the report.
        var unchosen = toWrite
            .Where(item => item.Value is { } value
                && !merged.ContainsKey(item.Key)
                && AssessmentPolicy.IsUnchosen(item.Key, value))
            .Select(item => item.Key)
            .ToArray();
        foreach (var path in unchosen)
        {
            toWrite.Remove(path);
        }

        foreach (var (path, value) in toWrite)
        {
            if (value is null)
            {
                merged.Remove(path);
            }
            else
            {
                merged[path] = value;
            }
        }
        AssessmentPolicy.RequireSkipOnlyWithoutImpacts(merged);

        return (toWrite, merged);
    }

    /// <summary>
    /// Applies the write set to the tracked rows and returns the before/after
    /// values the history record carries. A value that has not changed is
    /// left as it stands, whoever posted it: the one Case Save posts every
    /// control, and an untouched value keeps its provenance and its source
    /// tag (operator, 25 September 2026). Only a changed value is recorded
    /// with the actor's provenance.
    /// </summary>
    public static (Dictionary<string, object?> Before, Dictionary<string, object?> After) Apply(
        PegasusDbContext context,
        Guid workId,
        List<CaseAssessmentFieldEntity> fields,
        IReadOnlyDictionary<string, string?> toWrite,
        ActionActor actor,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(toWrite);
        ArgumentNullException.ThrowIfNull(actor);
        var before = new Dictionary<string, object?>(StringComparer.Ordinal);
        var after = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (path, value) in toWrite)
        {
            var existing = fields.SingleOrDefault(item => item.FieldPath == path);
            before[path] = existing?.Value;
            if (value is null)
            {
                if (existing is not null)
                {
                    context.CaseAssessmentFields.Remove(existing);
                    fields.Remove(existing);
                }
                after[path] = null;
                continue;
            }

            if (existing is null)
            {
                fields.Add(AssessmentFieldWriter.Write(
                    context, workId, null, path, value, actor.Kind, actor.SubjectId, now));
            }
            else if (!string.Equals(existing.Value, value, StringComparison.Ordinal))
            {
                AssessmentFieldWriter.Write(
                    context, workId, existing, path, value, actor.Kind, actor.SubjectId, now);
            }

            after[path] = value;
        }

        return (before, after);
    }
}

/// <summary>
/// Reconciles automatic PAV commentary against the valuation the work holds
/// after a save: either a newly adopted valuation or the latest applied one
/// while <c>assessment.values.engineer</c> still matches its accepted figure;
/// when the Engineer overrides that box (or clears it), automatic commentary
/// clears too while still untouched.
/// </summary>
internal static class ValuationCommentaryFillWriter
{
    /// <summary>
    /// Remembers when a save clears existing PAV commentary text while leaving
    /// the switch ticked, borrowing <see cref="ValuationCommentaryFillPolicy.RecorderId"/>
    /// as the cleared-box marker without adding a column (distinguishing a
    /// cleared box from a switch ticked with no text ever typed; the Report
    /// switch displays no source tag, and Create audit omits rows marked with
    /// the fill recorder when opening valuation).
    /// </summary>
    public static void RecordClearedTextIfNeeded(
        List<CaseAssessmentFieldEntity> assessmentFields,
        IReadOnlyDictionary<string, string?> beforeAssessment,
        IReadOnlyDictionary<string, string?> afterAssessment,
        DateTimeOffset now)
    {
        if (!beforeAssessment.ContainsKey(AssessmentVocabulary.ReportValuationCommentaryText)
            || afterAssessment.ContainsKey(AssessmentVocabulary.ReportValuationCommentaryText))
        {
            return;
        }

        var flagRow = assessmentFields.SingleOrDefault(
            item => item.FieldPath == AssessmentVocabulary.ReportValuationCommentary);
        if (flagRow is { Value: "true" }
            && !string.Equals(flagRow.RecordedBy, ValuationCommentaryFillPolicy.RecorderId, StringComparison.Ordinal))
        {
            flagRow.RecordedByKind = nameof(ActorKind.Automation);
            flagRow.RecordedBy = ValuationCommentaryFillPolicy.RecorderId;
            flagRow.RecordedAtUtc = now;
        }
    }

    public static async Task ReconcileAsync(
        PegasusDbContext context,
        Guid workId,
        List<CaseAssessmentFieldEntity> assessmentFields,
        (ValuationSource BasisSource, decimal? PriorTotalLossPercentage)? adopted,
        Dictionary<string, string?> beforeAssessment,
        Dictionary<string, object?> beforeFields,
        Dictionary<string, object?> afterFields,
        Dictionary<string, string?> afterAssessment,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var flagRow = assessmentFields.SingleOrDefault(
            item => item.FieldPath == AssessmentVocabulary.ReportValuationCommentary);
        var textRow = assessmentFields.SingleOrDefault(
            item => item.FieldPath == AssessmentVocabulary.ReportValuationCommentaryText);
        var textClearedByCaller = beforeAssessment.ContainsKey(AssessmentVocabulary.ReportValuationCommentaryText)
            && !afterAssessment.ContainsKey(AssessmentVocabulary.ReportValuationCommentaryText);
        if (!ValuationCommentaryFillPolicy.CanFill(
                AssessmentFieldWriter.RecordedByKind(flagRow),
                flagRow?.RecordedBy,
                flagRow?.Value,
                AssessmentFieldWriter.RecordedByKind(textRow),
                textRow?.RecordedBy,
                textRow?.Value,
                textClearedByCaller))
        {
            return;
        }

        string? desiredText = null;
        if (adopted is { } justAdopted)
        {
            desiredText = ValuationCommentaryFillPolicy.Compose(
                justAdopted.BasisSource, justAdopted.PriorTotalLossPercentage);
        }
        else
        {
            var engineerValueBox = afterAssessment.GetValueOrDefault(AssessmentVocabulary.ValueEngineer);
            if (!string.IsNullOrWhiteSpace(engineerValueBox))
            {
                var latest = await (
                    from snapshot in context.Set<AppliedValuationSnapshotEntity>().AsNoTracking()
                    join calculation in context.Set<AppliedValuationCalculationEntity>().AsNoTracking()
                        on snapshot.Id equals calculation.SnapshotId
                    join guide in context.CaseValuations.AsNoTracking()
                        on calculation.GuideValuationId equals guide.Id
                    where snapshot.WorkId == workId
                    orderby snapshot.AcceptedAtUtc descending, snapshot.Id descending
                    select new
                    {
                        snapshot.AcceptedEngineerValue,
                        guide.Source,
                        calculation.PriorTotalLossPercentage
                    })
                    .FirstOrDefaultAsync(cancellationToken);
                if (latest is not null
                    && ValuationCalculationPolicy.IsEngineerValueBox(latest.AcceptedEngineerValue, engineerValueBox))
                {
                    desiredText = ValuationCommentaryFillPolicy.Compose(
                        Enum.Parse<ValuationSource>(latest.Source),
                        latest.PriorTotalLossPercentage);
                }
            }
        }

        if (desiredText is null)
        {
            RemoveFillRow(context, assessmentFields, flagRow, beforeFields, afterFields, afterAssessment);
            RemoveFillRow(context, assessmentFields, textRow, beforeFields, afterFields, afterAssessment);
            return;
        }

        WriteRow(
            context,
            workId,
            assessmentFields,
            flagRow,
            AssessmentVocabulary.ReportValuationCommentary,
            "true",
            beforeFields,
            afterFields,
            afterAssessment,
            now);
        WriteRow(
            context,
            workId,
            assessmentFields,
            textRow,
            AssessmentVocabulary.ReportValuationCommentaryText,
            desiredText,
            beforeFields,
            afterFields,
            afterAssessment,
            now);
    }

    private static void WriteRow(
        PegasusDbContext context,
        Guid workId,
        List<CaseAssessmentFieldEntity> assessmentFields,
        CaseAssessmentFieldEntity? existing,
        string path,
        string value,
        Dictionary<string, object?> beforeFields,
        Dictionary<string, object?> afterFields,
        Dictionary<string, string?> afterAssessment,
        DateTimeOffset now)
    {
        if (existing is not null
            && existing.RecordedByKind == nameof(ActorKind.Automation)
            && existing.RecordedBy == ValuationCommentaryFillPolicy.RecorderId
            && string.Equals(existing.Value, value, StringComparison.Ordinal))
        {
            return;
        }

        beforeFields.TryAdd(path, existing?.Value);
        var written = AssessmentFieldWriter.Write(
            context,
            workId,
            existing,
            path,
            value,
            ActorKind.Automation,
            ValuationCommentaryFillPolicy.RecorderId,
            now);
        if (existing is null)
        {
            assessmentFields.Add(written);
        }

        afterFields[path] = value;
        afterAssessment[path] = value;
    }

    private static void RemoveFillRow(
        PegasusDbContext context,
        List<CaseAssessmentFieldEntity> assessmentFields,
        CaseAssessmentFieldEntity? existing,
        Dictionary<string, object?> beforeFields,
        Dictionary<string, object?> afterFields,
        Dictionary<string, string?> afterAssessment)
    {
        if (existing is null
            || !string.Equals(existing.RecordedBy, ValuationCommentaryFillPolicy.RecorderId, StringComparison.Ordinal))
        {
            return;
        }

        beforeFields.TryAdd(existing.FieldPath, existing.Value);
        context.CaseAssessmentFields.Remove(existing);
        assessmentFields.Remove(existing);
        afterFields[existing.FieldPath] = null;
        afterAssessment.Remove(existing.FieldPath);
    }
}
