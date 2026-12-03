using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// Persists the assessment surface with exactly the guards and evidence of a
/// staff case save: one transaction under the Case's workflow lock,
/// operation-key replay via
/// the case workflow event stream, optimistic case version, the server-owned
/// edit lease, and the same three history records (workflow event, permanent
/// action history with before/after values, case history). An Automation
/// save differs from a staff save only in the stored provenance.
/// </summary>
public sealed class EfCaseAssessmentStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : ICaseAssessmentStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<CaseAssessmentProjection?> GetAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .SingleOrDefaultAsync(item => item.CaseId == caseId, cancellationToken);
        if (workflow is null)
        {
            return null;
        }

        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken);
        var fields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == workId)
            .OrderBy(item => item.FieldPath)
            .ToArrayAsync(cancellationToken);
        var lines = await CurrentLinesAsync(context, workId, cancellationToken);
        var caseDataFields = await context.CaseDataFields.AsNoTracking()
            .Where(item => item.WorkId == workId)
            .ToArrayAsync(cancellationToken);
        var workContext = await WorkContextAsync(context, workId, cancellationToken);
        return Map(workflow, fields, lines, caseDataFields, workContext.OriginReceivedAtUtc, workContext.HistoryCheckPreviousTotalLoss);
    }

    public Task<CaseAssessmentProjection> SaveAsync(
        SaveAssessmentRequest request,
        CancellationToken cancellationToken) =>
        StoreConcurrencyRetry.ExecuteAsync(token => SaveOnceAsync(request, token), cancellationToken);

    private async Task<CaseAssessmentProjection> SaveOnceAsync(
        SaveAssessmentRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request = AssessmentPolicy.ValidateAndNormalize(request);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfCaseWorkflowStore.AcquireWorkflowMutationLockAsync(context, request.CaseId, cancellationToken);
        var requestHash = RequestHash(request);
        var replayed = await CaseOperationReplay.FindAsync(
            context, request.CaseId, request.OperationKey, requestHash, cancellationToken);
        if (replayed)
        {
            return await GetRequiredAsync(context, request.CaseId, cancellationToken);
        }

        var workflow = await context.CaseWorkflows
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .SingleOrDefaultAsync(item => item.CaseId == request.CaseId, cancellationToken)
            ?? throw new KeyNotFoundException($"Case '{request.CaseId}' was not found.");
        CaseMutationGuard.RequireWriteVersion(workflow, request.Actor, request.ExpectedVersion);
        AssessmentPolicy.RequireOriginalReportScope(
            request.Fields.Keys,
            CaseTypeCodes.Parse(workflow.Case.Type),
            PrincipalAuditWorkflowPolicy.Parse(workflow.Case.AuditWorkflow));
        var now = UtcNow();
        CaseMutationGuard.RequireLease(workflow, request.Actor, request.EditLeaseToken, now);
        CaseMutationGuard.RequireMutable(workflow);
        if (!Enum.TryParse<CaseLifecycleState>(workflow.State, out var state)
            || !AssessmentPolicy.IsWritableState(state))
        {
            throw new InvalidOperationException(
                "The assessment cannot be saved in its current state.");
        }

        // The save writes the current work, resolved after the guards.
        var workId = await CaseWorkScope.CurrentIdAsync(context, request.CaseId, cancellationToken);
        if (request.HistoryCheckPreviousTotalLoss is { } historyCheckPreviousTotalLoss)
        {
            var work = await context.CaseWorks.SingleAsync(item => item.Id == workId, cancellationToken);
            work.HistoryCheckPreviousTotalLoss = historyCheckPreviousTotalLoss;
        }
        var fields = await context.CaseAssessmentFields
            .Where(item => item.WorkId == workId)
            .ToListAsync(cancellationToken);
        var beforeAssessment = fields.ToDictionary(
            item => item.FieldPath, item => (string?)item.Value, StringComparer.Ordinal);
        var (fieldsToWrite, merged) = AssessmentWriteSet.Build(request.Fields, fields);
        var (beforeFields, afterFields) = AssessmentWriteSet.Apply(
            context,
            workId,
            fields,
            fieldsToWrite,
            request.Actor,
            now);
        var afterAssessment = merged.ToDictionary(
            item => item.Key,
            item => (string?)item.Value,
            StringComparer.Ordinal);
        ValuationCommentaryFillWriter.RecordClearedTextIfNeeded(
            fields,
            beforeAssessment,
            afterAssessment,
            now);
        if (!string.Equals(
                beforeAssessment.GetValueOrDefault(AssessmentVocabulary.ValueEngineer),
                afterAssessment.GetValueOrDefault(AssessmentVocabulary.ValueEngineer),
                StringComparison.Ordinal))
        {
            await ValuationCommentaryFillWriter.ReconcileAsync(
                context,
                workId,
                fields,
                adopted: null,
                beforeAssessment,
                beforeFields,
                afterFields,
                afterAssessment,
                now,
                cancellationToken);
        }

        var beforeVersion = workflow.Version;
        workflow.Version++;
        CaseMutationGuard.EndWriteLease(workflow);
        CaseMutationHistory.Add(
            context,
            workflow,
            request.Actor,
            request.OperationKey,
            request.Reason,
            "case_assessment_saved",
            requestHash,
            beforeVersion,
            workflow.Version,
            JsonSerializer.Serialize(
                new { Fields = beforeFields },
                JsonOptions),
            JsonSerializer.Serialize(
                new { Fields = afterFields },
                JsonOptions),
            $"{AssessmentPolicy.PolicyKey}/v{AssessmentPolicy.PolicyVersion}",
            now);

        var freshness = CaseReportFreshness.ClassifyAssessment(beforeAssessment, afterAssessment);
        if (freshness.IsStale)
        {
            await EfCaseReportGenerationStore.MarkStaleAsync(
                context, request.CaseId, freshness.ReasonCode!, now, cancellationToken);
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new CaseVersionConflictException(
                request.CaseId,
                request.ExpectedVersion,
                request.ExpectedVersion + 1);
        }

        return await ReadCurrentAsync(context, workflow, cancellationToken);
    }

    private static async Task<CaseAssessmentProjection> GetRequiredAsync(
        PegasusDbContext context,
        Guid caseId,
        CancellationToken cancellationToken)
    {
        var workflow = await context.CaseWorkflows.AsNoTracking()
            .Include(item => item.Case)
            .ThenInclude(item => item.Principal)
            .SingleAsync(item => item.CaseId == caseId, cancellationToken);
        return await ReadCurrentAsync(context, workflow, cancellationToken);
    }

    private static async Task<CaseAssessmentProjection> ReadCurrentAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        CancellationToken cancellationToken)
    {
        var caseId = workflow.CaseId;
        var workId = await CaseWorkScope.CurrentIdAsync(context, caseId, cancellationToken);
        var fields = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == workId)
            .OrderBy(item => item.FieldPath)
            .ToArrayAsync(cancellationToken);
        var lines = await CurrentLinesAsync(context, workId, cancellationToken);
        var caseDataFields = await context.CaseDataFields.AsNoTracking()
            .Where(item => item.WorkId == workId)
            .ToArrayAsync(cancellationToken);
        var workContext = await WorkContextAsync(context, workId, cancellationToken);
        return Map(workflow, fields, lines, caseDataFields, workContext.OriginReceivedAtUtc, workContext.HistoryCheckPreviousTotalLoss);
    }

    /// <summary>
    /// The work's current specification's lines in one statement, in order;
    /// none when the work has no current specification.
    /// </summary>
    private static Task<CaseEstimateLineEntity[]> CurrentLinesAsync(
        PegasusDbContext context,
        Guid workId,
        CancellationToken cancellationToken)
    {
        var current = EfRepairSpecificationStore.CurrentQuery(context, workId);
        return context.CaseEstimateLines.AsNoTracking()
            .Where(item => item.WorkId == workId
                && current.Any(specification => specification.Id == item.RepairSpecificationId))
            .OrderBy(item => item.Position)
            .ToArrayAsync(cancellationToken);
    }

    /// <summary>
    /// The received time <see cref="Map"/> takes (staff's date, else the origin receipt's) and the latest
    /// Experian total-loss flag, read together off the work's snapshot.
    /// </summary>
    private static async Task<(DateTimeOffset? OriginReceivedAtUtc, bool HistoryCheckPreviousTotalLoss)> WorkContextAsync(
        PegasusDbContext context,
        Guid workId,
        CancellationToken cancellationToken)
    {
        var row = await context.CaseDataSnapshots.AsNoTracking()
            .Where(item => item.WorkId == workId)
            .Select(item => new { OriginReceivedAtUtc = item.Work.Case.CorrectedReceivedAtUtc ?? item.OriginReceivedAtUtc, item.Work.HistoryCheckPreviousTotalLoss })
            .SingleOrDefaultAsync(cancellationToken);
        return row is null
            ? (null, false)
            : (row.OriginReceivedAtUtc, row.HistoryCheckPreviousTotalLoss);
    }

    /// <summary>
    /// <paramref name="originReceivedAtUtc"/> is the Case's
    /// <c>CorrectedReceivedAtUtc</c>, else the work's case data snapshot's
    /// <c>OriginReceivedAtUtc</c>: when the Case's origin receipt was received,
    /// or null for a manual Case, which has none.
    /// </summary>
    internal static CaseAssessmentProjection Map(
        CaseWorkflowEntity workflow,
        IReadOnlyList<CaseAssessmentFieldEntity> fields,
        IReadOnlyList<CaseEstimateLineEntity> lines,
        IReadOnlyList<CaseDataFieldEntity> caseDataFields,
        DateTimeOffset? originReceivedAtUtc,
        bool historyCheckPreviousTotalLoss) => new(
        workflow.CaseId,
        workflow.Case.Reference,
        workflow.Version,
        Enum.TryParse<CaseLifecycleState>(workflow.State, out var state)
            ? state
            : throw new InvalidDataException(
                $"Unknown persisted case lifecycle state '{workflow.State}'."),
        workflow.AssignedEngineerId,
        fields.Select(item => new AssessmentFieldValue(
                item.FieldPath,
                item.Value,
                ParseActorKind(item.RecordedByKind),
                item.RecordedBy,
                item.RecordedAtUtc))
            .ToArray(),
        lines.Select(item => new CaseEstimateLineRecord(
                item.Id,
                item.Position,
                item.LineType,
                item.GuideCode,
                item.Description,
                item.WorkUnits,
                item.Price,
                item.Unpriced,
                item.PartNumber,
                item.Betterment,
                item.EvidenceLabel,
                item.Justification,
                ParseActorKind(item.RecordedByKind),
                item.RecordedBy,
                item.RecordedAtUtc,
                item.PaintWorkUnits,
                item.Quantity))
            .ToArray(),
        MapCaseOwned(workflow.Case, caseDataFields, originReceivedAtUtc))
    {
        HistoryCheckPreviousTotalLoss = historyCheckPreviousTotalLoss
    };

    private static AssessmentCaseOwnedData MapCaseOwned(
        CaseEntity caseEntity,
        IReadOnlyList<CaseDataFieldEntity> caseDataFields,
        DateTimeOffset? originReceivedAtUtc)
    {
        string? Current(string fieldName) => CaseDataFieldValues.Current(caseDataFields, fieldName);

        DateOnly? CurrentDate(string fieldName) =>
            Current(fieldName) is { } value
                ? DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                : null;

        // The report's mileage-source sentence is derived from where the case's
        // mileage came from, so it is read off the winning mileage row's own
        // provenance.
        var mileageField = CaseDataFieldValues.CurrentField(
            caseDataFields,
            CaseDataFieldNames.VehicleMileage);
        var mileageSource = CaseVehicleMileageSourcePolicy.Resolve(
            mileageField is null ? null : EfCaseDataStore.ParseSourceKind(mileageField.SourceKind),
            mileageField is not null);
        // The Case's Received date (CaseDataPolicy.ReceivedDate); the report
        // prints it as the date instructions were received.
        var receivedDate = CaseDataPolicy.ReceivedDate(originReceivedAtUtc, caseEntity.CreatedAtUtc);
        return new(
            Current(CaseDataFieldNames.VehicleRegistration),
            Current(CaseDataFieldNames.VehicleMake),
            Current(CaseDataFieldNames.VehicleModel),
            Current(CaseDataFieldNames.VehicleYear),
            mileageField is { } mileage
                ? long.Parse(mileage.Value, NumberStyles.None, CultureInfo.InvariantCulture)
                : null,
            Current(CaseDataFieldNames.VehicleMileageUnit),
            mileageSource,
            CurrentDate(CaseDataFieldNames.IncidentDate),
            receivedDate,
            Current(CaseDataFieldNames.InspectionAddress),
            CurrentDate(CaseDataFieldNames.InspectionDate),
            Current(CaseDataFieldNames.ClaimantName),
            Current(CaseDataFieldNames.ClaimNumber),
            Current(CaseDataFieldNames.ClaimantAddress),
            // Every caller loads the Case with its Principal; a one-off is a
            // Case of the Principal referenced by registration.
            PrivateCustomer: caseEntity.Principal.ReferenceScheme == PrincipalReferenceSchemes.Registration);
    }

    private static ActorKind ParseActorKind(string value) =>
        Enum.TryParse<ActorKind>(value, out var kind)
            ? kind
            : throw new InvalidDataException($"Unknown persisted actor kind '{value}'.");

    private DateTimeOffset UtcNow()
    {
        var now = timeProvider.GetUtcNow();
        return now.Offset == TimeSpan.Zero ? now : now.ToUniversalTime();
    }

    private static string RequestHash(SaveAssessmentRequest request)
    {
        var roles = request.Actor.Roles
            .OrderBy(role => role)
            .Select(role => role.ToString())
            .ToArray();
        var fields = request.Fields.OrderBy(pair => pair.Key, StringComparer.Ordinal);
        var material = request.HistoryCheckPreviousTotalLoss is { } previousTotalLoss
            ? JsonSerializer.Serialize(new
            {
                Command = "save_assessment",
                request.CaseId,
                request.ExpectedVersion,
                ActorKind = request.Actor.Kind.ToString(),
                request.Actor.SubjectId,
                Roles = roles,
                request.OperationKey,
                request.Reason,
                request.EditLeaseToken,
                Fields = fields,
                HistoryCheckPreviousTotalLoss = previousTotalLoss
            }, JsonOptions)
            : JsonSerializer.Serialize(new
            {
                Command = "save_assessment",
                request.CaseId,
                request.ExpectedVersion,
                ActorKind = request.Actor.Kind.ToString(),
                request.Actor.SubjectId,
                Roles = roles,
                request.OperationKey,
                request.Reason,
                request.EditLeaseToken,
                Fields = fields
            }, JsonOptions);
        return CaseOperationReplay.Hash(material);
    }
}

/// <summary>
/// The value a Case currently stands on for a field: a confirmed value, else
/// an extracted fact, else a suggestion. One owner for every reader of the
/// Case's own fields.
/// </summary>
/// <remarks>
/// A box staff emptied is recorded as staff's confirmed row with an empty
/// value: the field then has no value, and the fact or suggestion
/// behind it is neither shown nor used, though it stays in history. A SQL
/// projection that cannot call <see cref="IsCleared(CaseDataFieldEntity)"/>
/// compares the confirmed row's value with <see cref="ClearedValue"/>.
/// </remarks>
internal static class CaseDataFieldValues
{
    /// <summary>The value of staff's confirmed row for a box staff emptied.</summary>
    internal const string ClearedValue = "";

    /// <summary>Whether a row records that staff emptied the box.</summary>
    internal static bool IsCleared(CaseDataFieldEntity field) =>
        IsCleared(field.ValueKind, field.Value);

    /// <summary>Whether a row of this kind and value records that staff emptied the box.</summary>
    internal static bool IsCleared(string valueKind, string? value) =>
        valueKind == CaseDataCodes.Confirmed && value is { Length: 0 };

    /// <summary>Whether staff emptied the field's box.</summary>
    internal static bool IsClearedField(IReadOnlyList<CaseDataFieldEntity> fields, string fieldName) =>
        fields.Any(item => item.FieldName == fieldName && IsCleared(item));

    internal static string? Current(IReadOnlyList<CaseDataFieldEntity> fields, string fieldName) =>
        CurrentField(fields, fieldName)?.Value;

    /// <summary>The accepted value: confirmed, else the intake fact; never a suggestion.</summary>
    internal static string? Accepted(IReadOnlyList<CaseDataFieldEntity> fields, string fieldName) =>
        AcceptedField(fields, fieldName)?.Value;

    /// <summary>
    /// The accepted row itself: the staff-confirmed row, else the intake fact,
    /// never a suggestion. The value the Case shows and the one Save posts
    /// back, so the editable-data reader and the field writer both read it
    /// (#837). A field staff emptied has none: the fact behind it is not
    /// read.
    /// </summary>
    internal static CaseDataFieldEntity? AcceptedField(IReadOnlyList<CaseDataFieldEntity> fields, string fieldName)
    {
        var values = fields.Where(item => item.FieldName == fieldName).ToArray();
        if (values.SingleOrDefault(item => item.ValueKind == CaseDataCodes.Confirmed) is { } confirmed)
        {
            return IsCleared(confirmed) ? null : confirmed;
        }

        return values.SingleOrDefault(item => item.ValueKind == CaseDataCodes.Fact);
    }

    /// <summary>
    /// The winning row itself, for the one reader that needs more than the
    /// value: the report's mileage source is derived from the row's provenance.
    /// A field staff emptied has none: neither the fact nor the suggestion
    /// behind it is read.
    /// </summary>
    internal static CaseDataFieldEntity? CurrentField(
        IReadOnlyList<CaseDataFieldEntity> fields,
        string fieldName)
    {
        if (IsClearedField(fields, fieldName))
        {
            return null;
        }

        return AcceptedField(fields, fieldName)
            ?? fields
                .Where(item => item.FieldName == fieldName)
                .SingleOrDefault(item => item.ValueKind == CaseDataCodes.Suggestion);
    }
}
