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
