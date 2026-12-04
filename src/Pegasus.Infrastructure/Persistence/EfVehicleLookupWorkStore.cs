using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Reports;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

internal sealed class EfVehicleLookupWorkStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    PrefetchedExternalWork? prefetched = null)
    : IVehicleLookupWorkStore
{
    private const int MotJsonVersion = 1;
    private const int MileageEstimateJsonVersion = 1;
    private const string EstimateDisposedEventType = "case_mileage_estimate_disposed";
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public async Task<VehicleLookupWorkItem?> ClaimProcessingAsync(
        Guid workItemId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException(
                "A vehicle lookup work item identifier is required.",
                nameof(workItemId));
        }
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        var leaseToken = Guid.NewGuid().ToString("N");
        while (true)
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
            var work = prefetched?.Take(workItemId)
                ?? await context.ExternalWorkItems
                    .AsNoTracking()
                    .SingleOrDefaultAsync(item => item.Id == workItemId, cancellationToken)
                ?? throw new InvalidOperationException("The vehicle lookup work item is unavailable.");
            if (!string.Equals(work.Kind, Pegasus.Core.Custody.ExternalWorkKinds.VehicleLookup, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The external work item is not a vehicle lookup.");
            }
            if (work.State is "completed" or "failed")
            {
                return null;
            }
            if (work.State == "pending" && work.DueAtUtc > nowUtc)
            {
                return null;
            }
            if (work.State == "processing" && work.LeaseExpiresAtUtc > nowUtc)
            {
                throw new InvalidOperationException("The vehicle lookup work item is already leased.");
            }
            if (work.State is not ("pending" or "dispatching" or "queued" or "processing"))
            {
                throw new InvalidDataException(
                    $"The vehicle lookup work item has unknown state '{work.State}'.");
            }

            var request = await context.Set<VehicleLookupRequestEntity>()
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.WorkItemId == workItemId, cancellationToken)
                ?? throw new InvalidDataException(
                    "The vehicle lookup work item has no immutable request payload.");
            var leaseExpiresAtUtc = nowUtc.Add(leaseDuration);
            var claimed = await context.ExternalWorkItems
                .Where(item => item.Id == work.Id
                    && item.State == work.State
                    && item.AttemptCount == work.AttemptCount
                    && item.LeaseToken == work.LeaseToken
                    && item.LeaseExpiresAtUtc == work.LeaseExpiresAtUtc)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.State, "processing")
                    .SetProperty(item => item.AttemptCount, item => item.AttemptCount + 1)
                    .SetProperty(item => item.LeaseToken, leaseToken)
                    .SetProperty(item => item.LeaseExpiresAtUtc, leaseExpiresAtUtc)
                    .SetProperty(item => item.FailureCode, (string?)null)
                    .SetProperty(item => item.FailureReason, (string?)null),
                    cancellationToken);
            if (claimed == 1)
            {
                return new(
                    work.Id,
                    work.CaseId!.Value,
                    request.Registration,
                    request.OperationKey,
                    VehicleLookupWorkState.Processing,
                    checked(work.AttemptCount + 1),
                    work.DueAtUtc,
                    leaseToken,
                    leaseExpiresAtUtc);
            }
        }
    }

    public async Task RecordOutcomeAsync(
        Guid workItemId,
        string leaseToken,
        VehicleLookupProcessedOutcome outcome,
        VehicleLookupWorkState state,
        DateTimeOffset? dueAtUtc,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken)
    {
        if (workItemId == Guid.Empty)
        {
            throw new ArgumentException(
                "A vehicle lookup work item identifier is required.",
                nameof(workItemId));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseToken);
        ArgumentNullException.ThrowIfNull(outcome);
        if (state is not (
            VehicleLookupWorkState.Completed or
            VehicleLookupWorkState.Failed or
            VehicleLookupWorkState.RetryScheduled))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }
        if ((state == VehicleLookupWorkState.RetryScheduled) != dueAtUtc.HasValue)
        {
            throw new ArgumentException(
                "Only retry-scheduled vehicle work requires a due time.",
                nameof(dueAtUtc));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        await EfExternalWorkStore.LockAsync(context, workItemId, cancellationToken);
        var work = await context.ExternalWorkItems
            .SingleOrDefaultAsync(item => item.Id == workItemId, cancellationToken)
            ?? throw new InvalidOperationException("The vehicle lookup work item is unavailable.");
        if (!string.Equals(work.Kind, Pegasus.Core.Custody.ExternalWorkKinds.VehicleLookup, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The external work item is not a vehicle lookup.");
        }
        if (work.State is "completed" or "failed")
        {
            return;
        }
        if (!string.Equals(work.State, "processing", StringComparison.Ordinal)
            || !string.Equals(work.LeaseToken, leaseToken, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The vehicle lookup processing lease was lost before its outcome was recorded.");
        }

        var request = await context.Set<VehicleLookupRequestEntity>()
            .SingleAsync(item => item.WorkItemId == workItemId, cancellationToken);
        var workflow = await context.CaseWorkflows
            .SingleAsync(item => item.CaseId == work.CaseId, cancellationToken);
        var beforeCaseVersion = workflow.Version;
        CaseMutationGuard.Advance(workflow);
        var lookupRequest = new VehicleLookupRequest(request.Registration);
        outcome.Result.EnsureValidFor(lookupRequest);
        var expected = VehicleLookupProcessedOutcome.Derive(outcome.Result);
        if (outcome.Mileage != expected.Mileage)
        {
            throw new InvalidDataException(
                "The vehicle mileage calculation does not match the accepted deterministic policy.");
        }

        // The estimate holds lists, so it is compared by its serialized value.
        var estimateJson = SerializeEstimate(expected.Estimate, disposition: null);
        if (!string.Equals(SerializeEstimate(outcome.Estimate, disposition: null), estimateJson, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The MOT mileage estimate does not match the accepted deterministic policy.");
        }

        var result = outcome.Result;
        var observationId = Guid.NewGuid();
        context.Set<VehicleLookupObservationEntity>().Add(new()
        {
            Id = observationId,
            WorkItemId = workItemId,
            AttemptNumber = work.AttemptCount,
            Outcome = ToCode(result.Outcome),
            Registration = result.Registration,
            Provider = result.Provider,
            ProviderVersion = result.ProviderVersion,
            ResponseIdentity = result.ResponseIdentity,
            RetrievedAtUtc = result.RetrievedAtUtc,
            EffectiveAtUtc = result.EffectiveAtUtc,
            SourceObservedAtUtc = result.SourceObservedAtUtc,
            Make = result.Vehicle?.Make,
            Model = result.Vehicle?.Model,
            ManufactureYear = result.Vehicle?.ManufactureYear,
            EngineCapacityCc = result.Vehicle?.EngineCapacityCc,
            FuelType = result.Vehicle?.FuelType,
            TypeApproval = result.Vehicle?.TypeApproval,
            Wheelplan = result.Vehicle?.Wheelplan,
            RevenueWeightKg = result.Vehicle?.RevenueWeightKg,
            Colour = result.Vehicle?.Colour,
            TaxDueDate = result.Vehicle?.TaxDueDate,
            MotTestsJson = SerializeMotTests(result.MotTests),
            MileageValue = outcome.Mileage?.Value,
            MileageUnit = outcome.Mileage?.Unit.ToString(),
            MileageObservedOn = outcome.Mileage?.ObservedOn,
            MileageMethodKey = outcome.Mileage?.MethodKey,
            MileageMethodVersion = outcome.Mileage?.MethodVersion,
            MileageSupportingObservationCount = outcome.Mileage?.SupportingObservationCount,
            MileageEstimateJson = estimateJson,
            FailureCode = result.Failure?.Code,
            FailureRetryable = result.Failure?.Retryable,
            FailureRetryAfterTicks = result.Failure?.RetryAfter?.Ticks,
            RecordedAtUtc = recordedAtUtc
        });

        // Looked-up values fill the current work's empty fields when the answer
        // is for the registration that work now names.
        var workId = await CaseWorkScope.CurrentIdAsync(context, workflow.CaseId, cancellationToken);
        // A looked-up value can answer the last required instruction item, so
        // a Case whose instruction is still incomplete is re-checked once the
        // fields are filled, and so can the mileage a Not ready Case
        // waits for. Readiness belongs to the Case's own work
        // and moves only while it has no Audit (decision M). The snapshot is
        // tracked before the fill, so the fields the fill adds join it.
        var awaitsMileage = workflow.State == nameof(CaseLifecycleState.NotReady);
        var readinessSnapshot = workId == workflow.CaseId
            && (awaitsMileage
                || !await context.Cases
                    .Where(item => item.Id == workflow.CaseId)
                    .Select(item => item.InstructionComplete)
                    .SingleAsync(cancellationToken))
                ? await EfCaseDataStore.SnapshotQuery(context, tracking: true)
                    .SingleOrDefaultAsync(item => item.WorkId == workId, cancellationToken)
                : null;
        var mileageBefore = readinessSnapshot is null ? null : CaseInstructionCompleteness.Mileage(readinessSnapshot);
        var caseDataFields = await context.CaseDataFields
            .Where(item => item.WorkId == workId)
            .ToListAsync(cancellationToken);
        string[] assessmentPaths =
        [
            AssessmentVocabulary.VehicleType,
            .. AssessmentVocabulary.LookupDerivedPaths
        ];
        var assessmentRows = await context.CaseAssessmentFields
            .Where(item => item.WorkId == workId && assessmentPaths.Contains(item.FieldPath))
            .ToListAsync(cancellationToken);
        var beforeVehicle = ReportVehicleDependencies(caseDataFields);
        var (beforeAssessment, afterAssessment) = FillVehicleFields(
            context, caseDataFields, assessmentRows, workId, observationId, result, expected.Estimate, recordedAtUtc);
        if (readinessSnapshot is not null
            && (CaseInstructionCompleteness.CompleteIfPresent(readinessSnapshot)
                || (awaitsMileage
                    && mileageBefore is null
                    && CaseInstructionCompleteness.Mileage(readinessSnapshot) is not null)))
        {
            await CaseInstructionCompleteness.ApplyReadinessAsync(
                context, workflow, readinessSnapshot, recordedAtUtc, cancellationToken);
        }
        var freshness = CaseReportFreshness.ClassifyVehicle(
            beforeVehicle,
            ReportVehicleDependencies(caseDataFields));
        // The engine capacity and fuel the lookup records are printed assessment
        // facts, not Case-data vehicle dependencies: the assessment classifier
        // decides. The Vehicle type and the lookup's other facts print nowhere.
        if (!freshness.IsStale)
        {
            freshness = CaseReportFreshness.ClassifyAssessment(beforeAssessment, afterAssessment);
        }
        if (freshness.IsStale)
        {
            await EfCaseReportGenerationStore.MarkStaleAsync(
                context,
                workflow.CaseId,
                freshness.ReasonCode!,
                recordedAtUtc,
                cancellationToken);
        }

        work.State = state switch
        {
            VehicleLookupWorkState.RetryScheduled => "pending",
            VehicleLookupWorkState.Completed => "completed",
            VehicleLookupWorkState.Failed => "failed",
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
        work.DueAtUtc = dueAtUtc ?? recordedAtUtc;
        work.CompletedAtUtc = state == VehicleLookupWorkState.Completed ? recordedAtUtc : null;
        work.ExternalReceipt = result.ResponseIdentity;
        work.FailureCode = result.Failure?.Code;
        work.FailureReason = result.Failure is null
            ? null
            : $"Vehicle lookup returned the typed outcome '{ToCode(result.Outcome)}'.";
        work.LeaseToken = null;
        work.LeaseExpiresAtUtc = null;

        var filled = beforeAssessment.Keys.Union(afterAssessment.Keys, StringComparer.Ordinal)
            .Where(path => !string.Equals(
                beforeAssessment.GetValueOrDefault(path),
                afterAssessment.GetValueOrDefault(path),
                StringComparison.Ordinal))
            .ToDictionary(path => path, path => beforeAssessment.GetValueOrDefault(path), StringComparer.Ordinal);
        var outcomeHistory = new VehicleOutcomeHistory(
            observationId,
            workItemId,
            work.AttemptCount,
            ToCode(result.Outcome),
            filled.Count == 0 ? null : filled);
        var resultJson = JsonSerializer.Serialize(outcomeHistory, JsonOptions);
        var outcomeOperationKey = OutcomeOperationKey(workItemId, work.AttemptCount);
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = $"vehicle_lookup_{ToCode(result.Outcome)}",
            OperationKey = outcomeOperationKey,
            RequestHash = Hash(resultJson),
            ActorKind = ActorKind.SystemWorker.ToString(),
            ActorSubjectId = "vehicle-lookup",
            ActorRolesJson = "[]",
            Reason = result.Failure is null
                ? "Vehicle lookup outcome recorded."
                : $"Vehicle lookup outcome recorded with failure code '{result.Failure.Code}'.",
            OccurredAtUtc = recordedAtUtc,
            BeforeVersion = beforeCaseVersion,
            AfterVersion = workflow.Version,
            ResultJson = resultJson
        });

        context.Set<ActionHistoryEntity>().Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = "case",
            AggregateId = workflow.CaseId.ToString("D"),
            EventKind = $"vehicle_lookup_{ToCode(result.Outcome)}",
            ActorKind = "SystemWorker",
            ActorSubjectId = "vehicle-lookup",
            ActorRolesJson = "[]",
            OccurredAtUtc = recordedAtUtc,
            Outcome = state switch
            {
                VehicleLookupWorkState.RetryScheduled => "RetryScheduled",
                VehicleLookupWorkState.Completed => "Succeeded",
                VehicleLookupWorkState.Failed => "Failed",
                _ => throw new ArgumentOutOfRangeException(nameof(state))
            },
            CorrelationId = request.OperationKey,
            Reason = result.Failure?.Code,
            BeforeJson = null,
            AfterJson = resultJson,
            PolicyVersion = $"{VehicleMileagePolicy.MethodKey}/v{VehicleMileagePolicy.MethodVersion}"
        });

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// The lookup is enrichment, so what it learns fills the case's
    /// own empty vehicle fields instead of sitting beside them as a rival
    /// reading. A filled value is the case's working value from the moment it
    /// lands, carrying Lookup provenance so the report can still say where the
    /// figure came from.
    ///
    /// <see cref="Pegasus.Core.Vehicle.VehicleLookupFillPolicy.Fills"/> is the
    /// rule for the Case-data fields and the Vehicle type: it never overwrites
    /// an extracted fact or a staff value, and a field the case already
    /// answers is left alone. The facts only the lookup records
    /// (<see cref="AssessmentVocabulary.LookupDerivedPaths"/>) follow each
    /// answer as
    /// <see cref="Pegasus.Core.Vehicle.VehicleLookupFillPolicy.DerivedAssessmentWrites"/>
    /// says, recorded by the lookup. All of it applies only when the
    /// answer is for the work's current registration
    /// (<see cref="EfVehicleWorkflowStore.CurrentRegistration"/>). Returns the
    /// lookup-written assessment values before and after this answer, for
    /// report freshness.
    ///
    /// Runs inside the caller's transaction, alongside the observation it
    /// came from, so the two can never disagree about what the lookup said.
    /// </summary>
    private static (Dictionary<string, string?> Before, Dictionary<string, string?> After) FillVehicleFields(
        PegasusDbContext context,
        List<CaseDataFieldEntity> caseDataFields,
        List<CaseAssessmentFieldEntity> assessmentRows,
        Guid workId,
        Guid observationId,
        VehicleLookupResult result,
        MotMileageEstimate? estimate,
        DateTimeOffset recordedAtUtc)
    {
        // An answer describes the vehicle it looked up. One for a registration
        // the work no longer names (staff corrected it while the lookup was
        // queued or retrying) records its observation and changes nothing on
        // the work, so it can never replace or clear the current vehicle's facts.
        var currentRegistration = EfVehicleWorkflowStore.CurrentRegistration(
            caseDataFields
                .Where(item => item.FieldName == CaseDataFieldNames.VehicleRegistration)
                .Select(item => (item.ValueKind, item.Value)));
        if (!string.Equals(currentRegistration, result.Registration, StringComparison.Ordinal))
        {
            var unchanged = new Dictionary<string, string?>(StringComparer.Ordinal);
            return (unchanged, unchanged);
        }

        var answered = caseDataFields
            .Where(item => item.ValueKind is CaseDataCodes.Fact or CaseDataCodes.Confirmed)
            .ToArray();

        // Suggestion rows are no longer written, but an estate case looked up
        // before this change can still carry them. Clearing this case's
        // lookup-sourced suggestions leaves no orphan behind a value that now
        // outranks it, and re-running a lookup cannot accumulate two.
        var staleSuggestions = caseDataFields
            .Where(item => item.ValueKind == CaseDataCodes.Suggestion
                && item.SourceKind == CaseDataCodes.VehicleLookup)
            .ToArray();
        context.CaseDataFields.RemoveRange(staleSuggestions);
        foreach (var staleSuggestion in staleSuggestions)
        {
            caseDataFields.Remove(staleSuggestion);
        }

        var sourceIdentity = observationId.ToString("D");
        var sourceLabel = $"{result.Provider}/{result.ProviderVersion}";

        void Fill(string fieldName, string valueType, string? value, string policyKey, int policyVersion)
        {
            var hasFact = answered.Any(item =>
                item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Fact);
            var hasConfirmed = answered.Any(item =>
                item.FieldName == fieldName && item.ValueKind == CaseDataCodes.Confirmed);
            if (string.IsNullOrWhiteSpace(value)
                || !VehicleLookupFillPolicy.Fills(hasFact, hasConfirmed))
            {
                return;
            }

            var field = new CaseDataFieldEntity
            {
                WorkId = workId,
                FieldName = fieldName,
                ValueKind = CaseDataCodes.Fact,
                ValueType = valueType,
                Value = value,
                SourceKind = CaseDataCodes.VehicleLookup,
                SourceIdentity = sourceIdentity,
                SourceLabel = sourceLabel,
                PolicyKey = policyKey,
                PolicyVersion = policyVersion
            };
            context.CaseDataFields.Add(field);
            caseDataFields.Add(field);
        }

        Fill(
            CaseDataFieldNames.VehicleMake,
            CaseDataCodes.Text,
            result.Vehicle?.Make,
            VehicleLookupFillPolicy.PolicyKey,
            VehicleLookupFillPolicy.PolicyVersion);
        Fill(
            CaseDataFieldNames.VehicleModel,
            CaseDataCodes.Text,
            result.Vehicle?.Model,
            VehicleLookupFillPolicy.PolicyKey,
            VehicleLookupFillPolicy.PolicyVersion);
        Fill(
            CaseDataFieldNames.VehicleYear,
            CaseDataCodes.Text,
            result.Vehicle?.ManufactureYear?.ToString(CultureInfo.InvariantCulture),
            VehicleLookupFillPolicy.PolicyKey,
            VehicleLookupFillPolicy.PolicyVersion);
        // The mileage is the estimate for the day of the lookup (operator, 16
        // October 2026). Only an Exact or an Estimate carries a figure; a
        // qualified range or an abstention fills nothing. It carries the
        // figure's own key and version, not this rule's, because that is what
        // classifies an exact reading apart from an estimate wherever it is
        // later shown.
        if (estimate is { Miles: { } miles })
        {
            Fill(
                CaseDataFieldNames.VehicleMileage,
                CaseDataCodes.Integer,
                miles.ToString(CultureInfo.InvariantCulture),
                estimate.MethodKey,
                estimate.MethodVersion);
            Fill(
                CaseDataFieldNames.VehicleMileageUnit,
                CaseDataCodes.Text,
                nameof(VehicleMileageUnit.Miles),
                estimate.MethodKey,
                estimate.MethodVersion);
        }

        // The Vehicle type keeps its fill rule; the facts only the lookup records
        // follow each answer. Both are read once by the caller, so report
        // freshness compares their values before and after this answer.
        var before = Values(assessmentRows);

        void Write(CaseAssessmentFieldEntity? existing, string path, string value)
        {
            var written = AssessmentFieldWriter.Write(
                context, workId, existing, path, value,
                ActorKind.Automation, VehicleLookupFillPolicy.RecorderId, recordedAtUtc);
            if (existing is null)
            {
                assessmentRows.Add(written);
            }
        }

        // Vehicle type: a staff-editable value, filled only where no one has
        // recorded one on purpose, re-stamped only when it changes.
        var vehicleType = VehicleTypePolicy.Classify(result.Vehicle);
        var existingType = assessmentRows.SingleOrDefault(item => item.FieldPath == AssessmentVocabulary.VehicleType);
        if (vehicleType is not null
            && AssessmentPolicy.FillLands(AssessmentFieldWriter.RecordedByKind(existingType), existingType?.RecordedBy)
            && !string.Equals(existingType?.Value, vehicleType, StringComparison.Ordinal))
        {
            Write(existingType, AssessmentVocabulary.VehicleType, vehicleType);
        }
        else if (vehicleType is null
            && result is { Vehicle: not null, Failure: null }
            && existingType is { RecordedBy: VehicleLookupFillPolicy.RecorderId })
        {
            // A whole answer that no longer classifies the vehicle withdraws the
            // lookup's own earlier type, so staff pick it (operator, 5 November
            // 2026); a type anyone else recorded stays.
            context.CaseAssessmentFields.Remove(existingType);
            assessmentRows.Remove(existingType);
        }

        // The facts only the lookup records are its to replace and, on a complete
        // answer, to clear: recorded by the lookup whatever wrote the row before;
        // an unchanged value the lookup recorded is left as it stands.
        foreach (var (path, value) in VehicleLookupFillPolicy.DerivedAssessmentWrites(result))
        {
            var existing = assessmentRows.SingleOrDefault(item => item.FieldPath == path);
            if (value is null)
            {
                if (existing is not null)
                {
                    context.CaseAssessmentFields.Remove(existing);
                    assessmentRows.Remove(existing);
                }
            }
            else if (existing is not { RecordedBy: VehicleLookupFillPolicy.RecorderId }
                || !string.Equals(existing.Value, value, StringComparison.Ordinal))
            {
                Write(existing, path, value);
            }
        }

        return (before, Values(assessmentRows));

        static Dictionary<string, string?> Values(IEnumerable<CaseAssessmentFieldEntity> rows) =>
            rows.ToDictionary(item => item.FieldPath, item => (string?)item.Value, StringComparer.Ordinal);
    }

    private static CaseReportVehicleDependencies ReportVehicleDependencies(
        IReadOnlyList<CaseDataFieldEntity> fields)
    {
        string? Current(string fieldName) => CaseDataFieldValues.Current(fields, fieldName);
        var mileage = CaseDataFieldValues.CurrentField(fields, CaseDataFieldNames.VehicleMileage);
        return new(
            Current(CaseDataFieldNames.VehicleMake),
            Current(CaseDataFieldNames.VehicleModel),
            Current(CaseDataFieldNames.VehicleYear),
            mileage is null
                ? null
                : long.Parse(mileage.Value, NumberStyles.None, CultureInfo.InvariantCulture),
            Current(CaseDataFieldNames.VehicleMileageUnit),
            CaseVehicleMileageSourcePolicy.Resolve(
                mileage is null ? null : EfCaseDataStore.ParseSourceKind(mileage.SourceKind),
                mileage is not null));
    }

    internal static VehicleLookupObservation MapObservation(VehicleLookupObservationEntity entity)
    {
        var motTests = DeserializeMotTests(entity.MotTestsJson);
        var mileage = entity.MileageValue is { } mileageValue
            && entity.MileageUnit is { } mileageUnit
            && entity.MileageObservedOn is { } observedOn
            && entity.MileageMethodKey is { } methodKey
            && entity.MileageMethodVersion is { } methodVersion
            && entity.MileageSupportingObservationCount is { } supportingCount
                ? new VehicleMileageCalculation(
                    mileageValue,
                    Enum.Parse<VehicleMileageUnit>(mileageUnit, ignoreCase: false),
                    observedOn,
                    methodKey,
                    methodVersion,
                    supportingCount)
                : null;
        var failure = entity.FailureCode is null
            ? null
            : new VehicleLookupFailure(
                entity.FailureCode,
                entity.FailureRetryable
                    ?? throw new InvalidDataException("Persisted vehicle failure retryability is missing."),
                entity.FailureRetryAfterTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null);
        var estimate = DeserializeEstimate(entity.MileageEstimateJson);
        return new(
            entity.Id,
            entity.WorkItemId,
            entity.Request.CaseId,
            entity.AttemptNumber,
            ParseOutcome(entity.Outcome),
            entity.Registration,
            new(
                entity.Provider,
                entity.ProviderVersion,
                entity.ResponseIdentity,
                entity.RetrievedAtUtc,
                entity.EffectiveAtUtc,
                entity.SourceObservedAtUtc),
            entity.Make is null
                && entity.Model is null
                && entity.ManufactureYear is null
                && entity.EngineCapacityCc is null
                && entity.FuelType is null
                && entity.TypeApproval is null
                && entity.Wheelplan is null
                && entity.RevenueWeightKg is null
                && entity.Colour is null
                && entity.TaxDueDate is null
                    ? null
                    : new(
                        entity.Make,
                        entity.Model,
                        entity.ManufactureYear,
                        entity.EngineCapacityCc,
                        entity.FuelType,
                        entity.TypeApproval,
                        entity.Wheelplan,
                        entity.RevenueWeightKg,
                        entity.Colour,
                        entity.TaxDueDate),
            motTests,
            mileage,
            estimate?.Estimate,
            failure,
            entity.RecordedAtUtc,
            estimate?.Disposition);
    }

    internal static VehicleLookupWorkState MapWorkState(ExternalWorkItemEntity work) =>
        work.State switch
        {
            "pending" when work.AttemptCount > 0 => VehicleLookupWorkState.RetryScheduled,
            "pending" or "dispatching" or "queued" => VehicleLookupWorkState.Pending,
            "processing" => VehicleLookupWorkState.Processing,
            "completed" => VehicleLookupWorkState.Completed,
            "failed" => VehicleLookupWorkState.Failed,
            _ => throw new InvalidDataException(
                $"The persisted vehicle lookup state '{work.State}' is invalid.")
        };

    private static string SerializeMotTests(IReadOnlyList<MotTestObservation> observations)
    {
        var ordered = observations
            .OrderBy(item => item.TestDate)
            .ThenBy(item => item.TestStatus, StringComparer.Ordinal)
            .ThenBy(item => item.ExpiryDate)
            .ThenBy(item => item.Mileage)
            .ThenBy(item => item.MileageUnit)
            .ToArray();
        return JsonSerializer.Serialize(new MotTestEnvelope(MotJsonVersion, ordered), JsonOptions);
    }

    private static MotTestObservation[] DeserializeMotTests(string json)
    {
        var envelope = JsonSerializer.Deserialize<MotTestEnvelope>(json, JsonOptions)
            ?? throw new InvalidDataException("Persisted MOT evidence is missing.");
        if (envelope.Version != MotJsonVersion || envelope.Observations is null)
        {
            throw new InvalidDataException("Persisted MOT evidence has an unsupported version.");
        }
        return envelope.Observations;
    }

    private static string? SerializeEstimate(
        MotMileageEstimate? estimate,
        MotMileageEstimateDisposition? disposition) =>
        estimate is null
            ? null
            : JsonSerializer.Serialize(
                new MileageEstimateEnvelope(MileageEstimateJsonVersion, estimate, disposition),
                JsonOptions);

    /// <summary>The stored estimate and its disposition; none on an observation recorded before either existed.</summary>
    private static MileageEstimateEnvelope? DeserializeEstimate(string? json)
    {
        if (json is null)
        {
            return null;
        }

        var envelope = JsonSerializer.Deserialize<MileageEstimateEnvelope>(json, JsonOptions)
            ?? throw new InvalidDataException("Persisted MOT mileage estimate is missing.");
        if (envelope.Version != MileageEstimateJsonVersion || envelope.Estimate is null)
        {
            throw new InvalidDataException("Persisted MOT mileage estimate has an unsupported version.");
        }
        return envelope;
    }

    /// <summary>
    /// A save that left a Case mileage the MOT mileage estimate filled on
    /// another source, or none, records the disposition on the observation
    /// whose estimate it was, and one Case history event, inside the save's
    /// own transaction. Any other save
    /// records nothing.
    /// </summary>
    internal static async Task RecordEstimateDispositionAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        CaseDataSource? before,
        CaseDataFieldEntity? after,
        ActionActor actor,
        long beforeVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!MotMileageEstimateDisposition.Disposes(before, after is null ? null : EfCaseDataStore.Source(after)))
        {
            return;
        }

        var observationId = Guid.Parse(before!.Identity);
        var observation = await context.Set<VehicleLookupObservationEntity>()
            .SingleAsync(item => item.Id == observationId, cancellationToken);
        var stored = DeserializeEstimate(observation.MileageEstimateJson)
            ?? throw new InvalidDataException("The estimated Case mileage's observation holds no estimate.");
        var entered = after is null
            ? (long?)null
            : long.Parse(after.Value, NumberStyles.None, CultureInfo.InvariantCulture);
        observation.MileageEstimateJson = SerializeEstimate(
            stored.Estimate,
            MotMileageEstimateDisposition.For(stored.Estimate, entered, actor, now));
        context.CaseHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Case = workflow.Case,
            EventType = EstimateDisposedEventType,
            Actor = actor.SubjectId,
            Reason = string.Empty,
            OccurredAtUtc = now,
            OperationKey = $"{EstimateDisposedEventType}:{observationId:N}:{workflow.Version.ToString(CultureInfo.InvariantCulture)}",
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version
        });
    }

    private static string ToCode(VehicleLookupOutcome outcome) => outcome switch
    {
        VehicleLookupOutcome.Current => "current",
        VehicleLookupOutcome.Stale => "stale",
        VehicleLookupOutcome.Partial => "partial",
        VehicleLookupOutcome.NotFound => "not_found",
        VehicleLookupOutcome.Throttled => "throttled",
        VehicleLookupOutcome.Unavailable => "unavailable",
        VehicleLookupOutcome.Failed => "error",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    private static VehicleLookupOutcome ParseOutcome(string outcome) => outcome switch
    {
        "current" => VehicleLookupOutcome.Current,
        "stale" => VehicleLookupOutcome.Stale,
        "partial" => VehicleLookupOutcome.Partial,
        "not_found" => VehicleLookupOutcome.NotFound,
        "throttled" => VehicleLookupOutcome.Throttled,
        "unavailable" => VehicleLookupOutcome.Unavailable,
        "error" => VehicleLookupOutcome.Failed,
        _ => throw new InvalidDataException($"Persisted vehicle outcome '{outcome}' is invalid.")
    };

    private static string OutcomeOperationKey(Guid workItemId, int attemptNumber) =>
        $"vehicle-outcome:{workItemId:D}:{attemptNumber.ToString(CultureInfo.InvariantCulture)}";

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        return options;
    }

    private sealed record MotTestEnvelope(int Version, MotTestObservation[] Observations);

    private sealed record MileageEstimateEnvelope(
        int Version,
        MotMileageEstimate Estimate,
        MotMileageEstimateDisposition? Disposition);

    /// <summary>
    /// The assessment values lookups, Glass's VIN fills
    /// (<see cref="GlassVinFillWriter"/>), capture documents
    /// (<see cref="EfVehicleCaptureFill"/>) and linked Triage findings
    /// (<see cref="TriageFindingFillWriter"/>) filled on the Case since
    /// <paramref name="sinceVersion"/>, each with its value before the first of
    /// them: what a Save prepared at that version shows for those fields. A
    /// Principal's rule's fills count too, only for the work it filled.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, string?>> FilledSinceAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        long sinceVersion,
        CancellationToken cancellationToken)
    {
        var outcomes = await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId
                && item.AfterVersion > sinceVersion
                && (item.EventType.StartsWith("vehicle_lookup_")
                    || item.EventType == GlassVinFillWriter.EventType
                    || item.EventType == EfVehicleCaptureFill.EventType
                    || item.EventType == TriageFindingFillWriter.EventType
                    || item.EventType == Pegasus.Core.Workflow.PrincipalRulePolicy.RunEventType)
                && item.ResultJson != null)
            .OrderBy(item => item.AfterVersion)
            .Select(item => item.ResultJson!)
            .ToListAsync(cancellationToken);
        var filledFrom = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var json in outcomes)
        {
            var history = JsonSerializer.Deserialize<FilledHistory>(json, JsonOptions);
            if (history?.WorkId is { } filledWork && filledWork != workId)
            {
                continue;
            }

            foreach (var (path, before) in history?.Filled ?? new Dictionary<string, string?>())
            {
                filledFrom.TryAdd(path, before);
            }
        }

        return filledFrom;
    }

    /// <summary>
    /// The Case-data fields system work filled since <paramref name="sinceVersion"/>
    /// (<see cref="CaseWorkspacePolicy.KeepSystemCaseDataFills"/>): a lookup's
    /// own facts, named by its observation among <paramref name="fields"/>; the
    /// fields a capture document, a photo link or a WhatsApp chat's contact named as filled; and the
    /// mileage and Inspection date an original report filled when it was
    /// recorded, named by the report's version among <paramref name="fields"/>
    /// (<see cref="OriginalReportPrefillWriter"/>); and the mileage
    /// a filed estimate's reading named as filled. With them, the Inspection
    /// date an original report first replaced since then. A Principal's rule
    /// names the work it filled, and counts only for that work's save.
    /// </summary>
    internal static async Task<FilledCaseData> FilledCaseDataSinceAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        long sinceVersion,
        IReadOnlyList<CaseDataFieldEntity> fields,
        CancellationToken cancellationToken)
    {
        var outcomes = await context.CaseWorkflowEvents.AsNoTracking()
            .Where(item => item.CaseId == caseId
                && item.AfterVersion > sinceVersion
                && (item.EventType.StartsWith("vehicle_lookup_")
                    || item.EventType == EfVehicleCaptureFill.EventType
                    || item.EventType == EfPhotoCaptureCaseWriter.FilledEventType
                    || item.EventType == EfWhatsAppPartyFillStore.EventType
                    || item.EventType == EfDocumentCustodyStore.OriginalReportRecordedEventKind
                    || item.EventType == EfDocumentCustodyStore.EstimateReadEventKind
                    || item.EventType == Pegasus.Core.Workflow.PrincipalRulePolicy.RunEventType)
                && item.ResultJson != null)
            .OrderBy(item => item.AfterVersion)
            .Select(item => new { item.EventType, item.OperationKey, ResultJson = item.ResultJson! })
            .ToListAsync(cancellationToken);
        // An original report's result names the date it replaced but not a
        // fill of an empty one: its History line lists every field it wrote,
        // the Inspection date among them, by the same operation key.
        var reportKeys = outcomes
            .Where(item => item.EventType == EfDocumentCustodyStore.OriginalReportRecordedEventKind)
            .Select(item => item.OperationKey)
            .ToList();
        var datedReports = new HashSet<string>(StringComparer.Ordinal);
        if (reportKeys.Count > 0)
        {
            var aggregateId = caseId.ToString("D");
            foreach (var line in await context.ActionHistory.AsNoTracking()
                         .Where(item => item.AggregateType == "case"
                             && item.AggregateId == aggregateId
                             && item.EventKind == EfDocumentCustodyStore.OriginalReportRecordedEventKind
                             && reportKeys.Contains(item.CorrelationId)
                             && item.AfterJson != null)
                         .Select(item => new { item.CorrelationId, AfterJson = item.AfterJson! })
                         .ToListAsync(cancellationToken))
            {
                using var after = JsonDocument.Parse(line.AfterJson);
                if (after.RootElement.TryGetProperty("Fields", out var written)
                    && written.ValueKind == JsonValueKind.Object
                    && written.TryGetProperty(CaseDataFieldNames.InspectionDate, out _))
                {
                    datedReports.Add(line.CorrelationId);
                }
            }
        }

        var filled = new HashSet<string>(StringComparer.Ordinal);
        DateOnly? replacedInspectionDate = null;
        // The Case's own dates belong to no one work.
        FilledDate? receivedDate = null;
        FilledDate? dueBy = null;
        // The first fill of the Inspection date since the page's version says
        // what the page showed, even an empty box.
        var inspectionDateFilled = false;
        // What a rule replaced, as the page showed it, by field.
        var ruleReplaced = new Dictionary<string, string>(StringComparer.Ordinal);
        var reportOccurrenceIds = new List<Guid>();
        foreach (var outcome in outcomes)
        {
            var history = JsonSerializer.Deserialize<FilledCaseDataHistory>(outcome.ResultJson, JsonOptions);
            receivedDate ??= history?.ReceivedDate;
            dueBy ??= history?.DueBy;
            if (history?.WorkId is { } filledWork && filledWork != workId)
            {
                continue;
            }

            if (history?.ObservationId is { } observationId)
            {
                var identity = observationId.ToString("D");
                filled.UnionWith(fields
                    .Where(field => field.ValueKind == CaseDataCodes.Fact
                        && field.SourceKind == CaseDataCodes.VehicleLookup
                        && field.SourceIdentity == identity)
                    .Select(field => field.FieldName));
            }

            if (history?.DocumentOccurrenceId is { } occurrenceId)
            {
                reportOccurrenceIds.Add(occurrenceId);
            }

            if (!inspectionDateFilled
                && (history?.ReplacedInspectionDate is not null
                    || history?.Facts?.Contains(CaseDataFieldNames.InspectionDate, StringComparer.Ordinal) == true
                    || datedReports.Contains(outcome.OperationKey)))
            {
                inspectionDateFilled = true;
                replacedInspectionDate = history?.ReplacedInspectionDate;
            }

            foreach (var (field, change) in history?.Changed ?? new Dictionary<string, FilledChange>())
            {
                if (field is CaseDataFieldNames.InHire or CaseDataFieldNames.ClaimSourceId or CaseDataFieldNames.RepairerId)
                {
                    ruleReplaced.TryAdd(field, change.Before ?? string.Empty);
                }
            }

            filled.UnionWith(history?.Facts ?? []);
        }

        if (reportOccurrenceIds.Count > 0)
        {
            var reportVersions = (await context.Set<DocumentOccurrenceEntity>().AsNoTracking()
                    .Where(item => reportOccurrenceIds.Contains(item.Id))
                    .Select(item => item.VersionId)
                    .ToListAsync(cancellationToken))
                .Select(versionId => versionId.ToString("D"))
                .ToHashSet(StringComparer.Ordinal);
            filled.UnionWith(fields
                .Where(field => field.ValueKind == CaseDataCodes.Fact
                    && (field.PolicyKey == OriginalReportPrefillPolicy.MileagePolicyKey
                        || field.PolicyKey == OriginalReportPrefillPolicy.InspectionDatePolicyKey)
                    && reportVersions.Contains(field.SourceIdentity))
                .Select(field => field.FieldName));
        }

        return new(filled, replacedInspectionDate, receivedDate, dueBy, ruleReplaced);
    }

    /// <summary>
    /// One lookup outcome's history. <see cref="Filled"/> is each assessment
    /// value the outcome changed, with its value before.
    /// </summary>
    private sealed record VehicleOutcomeHistory(
        Guid ObservationId,
        Guid WorkItemId,
        int AttemptNumber,
        string Outcome,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyDictionary<string, string?>? Filled = null);

    /// <summary>What <see cref="FilledSinceAsync"/> reads of a filling event's history.</summary>
    private sealed record FilledHistory(IReadOnlyDictionary<string, string?>? Filled, Guid? WorkId = null);

    /// <summary>
    /// What <see cref="FilledCaseDataSinceAsync"/> reads of a filling event's
    /// history: a lookup's observation, the Case-data fields a capture
    /// document or a photo link filled, or the original report recorded
    /// (<see cref="Pegasus.Core.Documents.OriginalReportRecorded"/>).
    /// </summary>
    private sealed record FilledCaseDataHistory(
        Guid? ObservationId,
        IReadOnlyList<string>? Facts,
        Guid? DocumentOccurrenceId,
        DateOnly? ReplacedInspectionDate,
        Guid? WorkId = null,
        FilledDate? ReceivedDate = null,
        FilledDate? DueBy = null,
        IReadOnlyDictionary<string, FilledChange>? Changed = null);

    /// <summary>One value a Principal's rule changed, as its History line records it.</summary>
    internal sealed record FilledChange(string? Before, string? After);

    /// <summary>A Case date a Principal's rule changed, with the date shown before it.</summary>
    internal sealed record FilledDate(DateOnly? Before);

    /// <summary>
    /// What system work filled since a page's version (<see cref="FilledCaseDataSinceAsync"/>):
    /// the work's fields, the Inspection date it replaced, and a rule's
    /// change of the Case's Received date or Due by.
    /// </summary>
    internal sealed record FilledCaseData(
        IReadOnlySet<string> Names,
        DateOnly? ReplacedInspectionDate,
        FilledDate? ReceivedDate,
        FilledDate? DueBy,
        IReadOnlyDictionary<string, string> RuleReplaced);
}
