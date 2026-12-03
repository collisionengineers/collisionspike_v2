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
/// Reads Case valuations and applied valuations, and owns the valuation writes
/// the Case workspace save performs (guide cards, the applied valuation,
/// report staleness).
/// </summary>
public sealed class EfValuationStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : IValuationStore, IAppliedValuationStore
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Records where a Case save's valuation came from, inside the Case save's
    /// own transaction (23 September 2026: one Save, which records only a
    /// calculation the operator changed). The Retail, Trade and Engineer's
    /// value boxes are ordinary fields the same save writes, typed or filled
    /// from the card (operator, 26 September 2026); this writes none of them.
    /// It records the calculated Engineer's Value row, with the Case's mileage
    /// when it has one, the applied snapshot naming the basis card, and its
    /// action-history entry. The basis card and the maintained presets are
    /// rechecked here — the form is the request, never the authority. The
    /// basis is the card as this save leaves it: when the save recorded the
    /// basis source's card for a new guide month, that new card is the one on
    /// screen, and a card typed in this same edit is chosen by its source.
    /// The claimant's VAT position is the one this save records. The Case
    /// save owns the version, the workflow event and the history line.
    /// No stamp is checked: the calculation is worked out here from the card
    /// as it is now, and the Engineer's Value box must still hold that figure.
    /// A card changed underneath the page (an AI research result is filed
    /// without the Case edit lease) therefore fails that check.
    /// Null when the Engineer typed a different figure over the Engineer's
    /// Value box: that figure is the Engineer's own, so it is not recorded as
    /// this card's calculation. When the card was chosen the same mismatch
    /// is refused instead.
    /// </summary>
    internal static async Task<(AppliedValuation Valuation, ValuationSource BasisSource)?> AdoptAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        ActionActor actor,
        string operationKey,
        ValuationCalculationSelection selection,
        IReadOnlyList<CaseValuationEntity> writtenBySave,
        CaseValuationEntity? postedGuide,
        bool claimantVatRegistered,
        string? engineerValueBox,
        long? caseMileageInMiles,
        long resultingCaseVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The adoption belongs to the work the Case save edits.
        CaseValuationEntity guideEntity;
        if (selection.GuideValuationId != Guid.Empty)
        {
            var posted = postedGuide
                ?? await RequiredGuideAsync(
                    context,
                    workId,
                    selection.GuideValuationId,
                    cancellationToken);
            guideEntity = writtenBySave.LastOrDefault(item => item.Source == posted.Source) ?? posted;
        }
        else
        {
            // A card typed in this edit is chosen by its source: the card this
            // save recorded, else that source's latest recorded card.
            var source = (selection.GuideSource
                ?? throw new InvalidOperationException("A guide valuation must be selected as the basis."))
                .ToString();
            guideEntity = writtenBySave.LastOrDefault(item => item.Source == source)
                ?? (await context.CaseValuations
                    .Where(item => item.WorkId == workId && item.Source == source)
                    .ToArrayAsync(cancellationToken))
                    .OrderByDescending(OrderKey)
                    .FirstOrDefault()
                ?? throw new InvalidOperationException(
                    "Enter the retail value on the card you chose to use.");
        }
        var basis = await ReadBasisAsync(
            context,
            workId,
            guideEntity,
            claimantVatRegistered,
            cancellationToken);
        var calculation = ValuationCalculationPolicy.Calculate(
            ValuationCalculationPolicy.Resolve(selection, basis));
        var accepted = ValuationCalculationPolicy.AcceptedValue(calculation);
        if (!ValuationCalculationPolicy.IsEngineerValueBox(accepted, engineerValueBox))
        {
            // A figure typed over a changed calculation is the Engineer's own.
            // An explicit Use is a decision, so it is refused, never dropped.
            return selection.Use
                ? throw new InvalidOperationException(ValuationCalculationPolicy.UseFigureChanged)
                : null;
        }

        // The calculated value, with the Case's own mileage when it has one:
        // a guide card carries none, and a value from a card needs none
        // (operator, 26 September 2026).
        var adopted = new CaseValuationEntity
        {
            Id = Guid.NewGuid(),
            WorkId = workId,
            Source = ValuationSource.EngineersValue.ToString(),
            Date = DateOnly.FromDateTime(now.UtcDateTime),
            Time = TimeOnly.FromDateTime(now.UtcDateTime),
            Mileage = caseMileageInMiles,
            RetailValue = accepted,
            TradeValue = 0m,
            RecordedBy = actor.SubjectId,
            RecordedAtUtc = now,
        };
        context.CaseValuations.Add(adopted);
        ValuationPolicy.ValidateDetails(Map(adopted).Details);

        var snapshot = new AppliedValuationSnapshot(
            resultingCaseVersion,
            basis.GuideValuationId,
            basis.GuideValuationStampUtc,
            calculation);
        var snapshotJson = JsonSerializer.Serialize(snapshot, SerializerOptions);
        const string reason = ValuationCalculationPolicy.AppliedReason;

        // The Case version this adoption produced is part of what it is, so
        // returning to an earlier calculation in a later save is a new
        // adoption rather than a repeat of the first.
        var snapshotHash = AppliedSnapshotHash(
            workflow.CaseId,
            snapshot.CaseVersion,
            snapshot.GuideValuationId,
            snapshot.GuideValuationStampUtc,
            snapshot.Calculation,
            accepted,
            reason);
        var entity = new AppliedValuationSnapshotEntity
        {
            Id = Guid.NewGuid(),
            WorkId = workId,
            SnapshotJson = snapshotJson,
            CalculationPolicyVersion = ValuationCalculationPolicy.PolicyStamp,
            GeneratedByKind = actor.Kind.ToString(),
            GeneratedBySubjectId = actor.SubjectId,
            SnapshotHash = snapshotHash,
            AcceptedEngineerValue = accepted,
            AcceptedBy = actor.SubjectId,
            AcceptedAtUtc = now,
            Reason = reason,
            PolicyVersion = $"{ValuationPolicy.PolicyKey}/v{ValuationPolicy.PolicyVersion}",
        };
        context.Set<AppliedValuationSnapshotEntity>().Add(entity);
        AddCalculationRows(context, entity.Id, snapshot);
        var result = Map(
            entity.Id,
            workflow.CaseId,
            snapshot,
            entity.AcceptedEngineerValue,
            entity.AcceptedBy,
            entity.AcceptedAtUtc,
            entity.Reason,
            entity.CalculationPolicyVersion);
        AddActionHistory(
            context,
            actor,
            "case_applied_valuation",
            result.Id,
            "valuation_applied",
            operationKey,
            reason,
            null,
            JsonSerializer.Serialize(new { AppliedValuation = result }, SerializerOptions),
            ValuationCalculationPolicy.PolicyStamp,
            now);
        return (result, Map(guideEntity).Details.Source);
    }

    /// <summary>The report's valuation dependencies once <paramref name="applied"/> stands.</summary>
    internal static CaseReportValuationDependencies WithApplied(
        CaseReportValuationDependencies dependencies,
        AppliedValuation applied) => dependencies with
        {
            AppliedValuationId = applied.Id,
            AcceptedEngineerValue = applied.AcceptedEngineerValue,
            AppliedValuationReason = applied.Reason,
        };

    /// <summary>
    /// Every adoption this case has recorded, newest first. Earlier rows stay
    /// exactly as they were applied: a correction adds a row, it never edits
    /// one.
    /// </summary>
    public async Task<IReadOnlyList<AppliedValuation>> ListAppliedAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var selectedWorkIds = CaseWorkScope.SelectedIds(context, caseId, work);
        // One command, and no SnapshotJson: the calculation and its additions
        // are read from their own rows.
        var additions = context.Set<AppliedValuationAdditionEntity>().AsNoTracking();
        var calculations = context.Set<AppliedValuationCalculationEntity>().AsNoTracking();
        var rows = await (
                from snapshot in context.Set<AppliedValuationSnapshotEntity>().AsNoTracking()
                where selectedWorkIds.Contains(snapshot.WorkId)
                join calculation in calculations on snapshot.Id equals calculation.SnapshotId into calculationRows
                from calculation in calculationRows.DefaultIfEmpty()
                select new
                {
                    snapshot.Id,
                    snapshot.AcceptedEngineerValue,
                    snapshot.AcceptedBy,
                    snapshot.AcceptedAtUtc,
                    snapshot.Reason,
                    snapshot.CalculationPolicyVersion,
                    Calculation = calculation,
                    Additions = additions
                        .Where(addition => addition.SnapshotId == snapshot.Id)
                        .OrderBy(addition => addition.Ordinal)
                        .ToList(),
                })
            .ToArrayAsync(cancellationToken);
        return rows
            .OrderByDescending(item => item.AcceptedAtUtc)
            .ThenByDescending(item => item.Id)
            .Select(item => Map(
                item.Id,
                caseId,
                SnapshotOf(
                    item.Calculation ?? throw new InvalidDataException(
                        "The persisted applied valuation has no calculation."),
                    item.Additions),
                item.AcceptedEngineerValue,
                item.AcceptedBy,
                item.AcceptedAtUtc,
                item.Reason,
                item.CalculationPolicyVersion))
            .ToArray();
    }

    /// <summary>
    /// The facts a calculation is measured against, each read from its own
    /// owner rather than from the form: the selected guide card and the
    /// moment it was last written, the claimant's own VAT position, the
    /// maintained presets, and the additions this Case has already recorded.
    /// The preview and the adoption read exactly this, so the figures on
    /// screen and the figures recorded come from one place.
    /// </summary>
    public async Task<ValuationCalculationBasis> ReadBasisAsync(
        Guid caseId,
        CaseWorkSelector work,
        Guid guideValuationId,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken);
        var guide = await RequiredGuideAsync(
            context,
            workId,
            guideValuationId,
            cancellationToken);
        var claimantVatField = await context.CaseAssessmentFields.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.WorkId == workId
                    && item.FieldPath == AssessmentVocabulary.SettlementClaimantVatRegistered,
                cancellationToken);
        return await ReadBasisAsync(
            context,
            workId,
            guide,
            string.Equals(claimantVatField?.Value, "true", StringComparison.Ordinal),
            cancellationToken);
    }

    public async Task<ValuationCalculationBasis> ReadCalculationContextAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken);
        var claimantVatField = await context.CaseAssessmentFields.AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.WorkId == workId
                    && item.FieldPath == AssessmentVocabulary.SettlementClaimantVatRegistered,
                cancellationToken);
        return await ReadBasisAsync(
            context,
            workId,
            Guid.Empty,
            DateTimeOffset.MinValue,
            0m,
            string.Equals(claimantVatField?.Value, "true", StringComparison.Ordinal),
            cancellationToken);
    }

    private static Task<ValuationCalculationBasis> ReadBasisAsync(
        PegasusDbContext context,
        Guid workId,
        CaseValuationEntity guideEntity,
        bool claimantVatRegistered,
        CancellationToken cancellationToken)
    {
        var guide = Map(guideEntity);
        return ReadBasisAsync(
            context,
            workId,
            guide.ValuationId,
            StampOf(guide),
            // The calculation starts from retail; a card recorded without one
            // is never offered as the basis, so this refuses only a stale page.
            guide.Details.RetailValue
                ?? throw new ArgumentException("The chosen guide valuation has no retail value to calculate from."),
            claimantVatRegistered,
            cancellationToken);
    }

    private static async Task<ValuationCalculationBasis> ReadBasisAsync(
        PegasusDbContext context,
        Guid workId,
        Guid guideValuationId,
        DateTimeOffset guideStamp,
        decimal guideRetail,
        bool claimantVatRegistered,
        CancellationToken cancellationToken)
    {
        // Every preset row, disabled and removed included: the selection
        // rules that refuse them live in Core, so the read stays a read.
        var presets = await context.Set<ValuationPresetEntity>()
            .AsNoTracking()
            .ToArrayAsync(cancellationToken);
        // The additions this Case recorded, read as rows: no snapshot is
        // loaded or deserialised.
        var recorded = await (
                from addition in context.Set<AppliedValuationAdditionEntity>().AsNoTracking()
                join snapshot in context.Set<AppliedValuationSnapshotEntity>().AsNoTracking()
                    on addition.SnapshotId equals snapshot.Id
                where snapshot.WorkId == workId && addition.PresetId != Guid.Empty
                select addition)
            .ToArrayAsync(cancellationToken);
        return new(
            guideValuationId,
            guideStamp,
            guideRetail,
            claimantVatRegistered,
            [.. presets.Select(EfValuationPresetStore.Map)])
        {
            RecordedAdditions =
            [
                .. recorded
                    .Select(MapAddition)
                    .DistinctBy(addition => (addition.PresetId, addition.PresetVersion))
            ]
        };
    }

    /// <summary>
    /// The report's Retail and Trade values a save carrying a chosen
    /// calculation writes (operator, 8 October 2026): the basis card's
    /// figures as the save leaves that card. That is the card this save
    /// records for the basis source, else the recorded card, resolved the way
    /// <see cref="AdoptAsync"/> resolves its basis but before the save writes
    /// its fields, so they are written whether or not the calculation itself
    /// is recorded (a figure typed over it is still the Engineer's own).
    /// The posted card, when one was posted, is returned for
    /// <see cref="AdoptAsync"/> to reuse rather than read again.
    /// </summary>
    internal static async Task<(IReadOnlyDictionary<string, string?> Values, CaseValuationEntity? PostedGuide)> ReportValuesAsync(
        PegasusDbContext context,
        Guid workId,
        ValuationCalculationSelection selection,
        IReadOnlyList<ValuationDetails> guideEntries,
        CancellationToken cancellationToken)
    {
        ValuationSource source;
        CaseValuationEntity? recorded;
        CaseValuationEntity? postedGuide = null;
        if (selection.GuideValuationId != Guid.Empty)
        {
            recorded = postedGuide = await RequiredGuideAsync(context, workId, selection.GuideValuationId, cancellationToken);
            source = Map(recorded).Details.Source;
        }
        else
        {
            source = selection.GuideSource
                ?? throw new InvalidOperationException("A guide valuation must be selected as the basis.");
            var sourceName = source.ToString();
            recorded = (await context.CaseValuations
                    .Where(item => item.WorkId == workId && item.Source == sourceName)
                    .ToArrayAsync(cancellationToken))
                .OrderByDescending(OrderKey)
                .FirstOrDefault();
        }
        if (guideEntries.LastOrDefault(entry => entry.Source == source) is { } entry)
        {
            return (ValuationPolicy.ReportValues(source, entry.RetailValue, entry.TradeValue), postedGuide);
        }
        return recorded is null
            ? throw new InvalidOperationException("Enter the retail value on the card you chose to use.")
            : (ValuationPolicy.ReportValues(source, recorded.RetailValue, recorded.TradeValue), postedGuide);
    }

    private static async Task<CaseValuationEntity> RequiredGuideAsync(
        PegasusDbContext context,
        Guid workId,
        Guid guideValuationId,
        CancellationToken cancellationToken)
    {
        var entity = await context.CaseValuations.SingleOrDefaultAsync(
            item => item.Id == guideValuationId && item.WorkId == workId,
            cancellationToken)
            ?? throw new InvalidOperationException(
                "The selected guide valuation was not found on this case.");
        if (Map(entity).Details.Source == ValuationSource.EngineersValue)
        {
            throw new InvalidOperationException(
                "An Engineer's Value cannot be the guide basis of another Engineer's Value.");
        }

        return entity;
    }

    /// <summary>
    /// A recorded card carries no version of its own, so the moment it was
    /// last written is what a calculation pins itself to.
    /// </summary>
    private static DateTimeOffset StampOf(CaseValuation valuation) =>
        valuation.LastEditedAtUtc ?? valuation.RecordedAtUtc;

    private static AppliedValuationSnapshot ReadSnapshot(AppliedValuationSnapshotEntity entity) =>
        JsonSerializer.Deserialize<AppliedValuationSnapshot>(entity.SnapshotJson, SerializerOptions)
            ?? throw new InvalidDataException(
                "The persisted applied valuation snapshot is invalid.");

    // The record's CaseId is the Case (plan 1.3): the caller names it, since
    // the row keys on its work.
    private static AppliedValuation Map(
        Guid id,
        Guid caseId,
        AppliedValuationSnapshot snapshot,
        decimal acceptedEngineerValue,
        string acceptedBy,
        DateTimeOffset acceptedAtUtc,
        string reason,
        string calculationPolicyVersion) =>
        new(
            id,
            caseId,
            snapshot.CaseVersion,
            snapshot.GuideValuationId,
            snapshot.GuideValuationStampUtc,
            snapshot.Calculation,
            acceptedEngineerValue,
            acceptedBy,
            acceptedAtUtc,
            reason,
            calculationPolicyVersion);

    internal sealed record AppliedValuationSnapshot(
        long CaseVersion,
        Guid GuideValuationId,
        DateTimeOffset GuideValuationStampUtc,
        ValuationCalculation Calculation);

    /// <summary>
    /// The query form of an applied valuation's snapshot, written beside the
    /// snapshot row in the same save: the calculation as columns and one row
    /// per addition, so a read never opens the JSON. The JSON stays the
    /// immutable record the hash covers.
    /// </summary>
    internal static void AddCalculationRows(
        PegasusDbContext context,
        Guid snapshotId,
        AppliedValuationSnapshot snapshot)
    {
        var calculation = snapshot.Calculation;
        context.Set<AppliedValuationCalculationEntity>().Add(new()
        {
            SnapshotId = snapshotId,
            CaseVersion = snapshot.CaseVersion,
            GuideValuationId = snapshot.GuideValuationId,
            GuideValuationStampUtc = snapshot.GuideValuationStampUtc,
            GuideRetailValue = calculation.GuideRetailValue,
            CommercialVatApplied = calculation.CommercialVatApplied,
            CommercialVatAmount = calculation.CommercialVatAmount,
            ValueIncludingVat = calculation.ValueIncludingVat,
            PriorTotalLossPercentage = calculation.PriorTotalLossPercentage,
            PriorTotalLossAmount = calculation.PriorTotalLossAmount,
            AdditionsTotal = calculation.AdditionsTotal,
            ConditionDeduction = calculation.ConditionDeduction,
            Proposal = calculation.Proposal,
        });
        context.Set<AppliedValuationAdditionEntity>().AddRange(
            calculation.Additions.Select((addition, ordinal) => new AppliedValuationAdditionEntity
            {
                SnapshotId = snapshotId,
                Ordinal = ordinal,
                PresetId = addition.PresetId,
                PresetVersion = addition.PresetVersion,
                Label = addition.Label,
                SuggestedAmount = addition.SuggestedAmount,
                Amount = addition.Amount,
            }));
    }

    private static AppliedValuationSnapshot SnapshotOf(
        AppliedValuationCalculationEntity calculation,
        IEnumerable<AppliedValuationAdditionEntity> additions) =>
        new(
            calculation.CaseVersion,
            calculation.GuideValuationId,
            calculation.GuideValuationStampUtc,
            new(
                calculation.GuideRetailValue,
                calculation.CommercialVatApplied,
                calculation.CommercialVatAmount,
                calculation.ValueIncludingVat,
                calculation.PriorTotalLossPercentage,
                calculation.PriorTotalLossAmount,
                [.. additions.Select(MapAddition)],
                calculation.AdditionsTotal,
                calculation.ConditionDeduction,
                calculation.Proposal));

    private static ValuationAddition MapAddition(AppliedValuationAdditionEntity addition) =>
        new(
            addition.PresetId,
            addition.PresetVersion,
            addition.Label,
            addition.SuggestedAmount,
            addition.Amount);

    /// <summary>
    /// The one hash of an applied valuation, including the Case version the
    /// adoption produced: returning to an earlier calculation in a later save
    /// is a new adoption rather than a repeat of the first.
    /// </summary>
    internal static string AppliedSnapshotHash(
        Guid caseId,
        long caseVersion,
        Guid guideValuationId,
        DateTimeOffset guideValuationStampUtc,
        ValuationCalculation calculation,
        decimal accepted,
        string reason) =>
        Hash(new
        {
            CaseId = caseId,
            CaseVersion = caseVersion,
            GuideValuationId = guideValuationId,
            GuideValuationStampUtc = guideValuationStampUtc,
            Calculation = calculation,
            Accepted = accepted,
            Reason = reason,
        });

    /// <summary>
    /// An applied valuation re-pointed at copied guide cards (Create audit's
    /// copy, whose guide cards carry new ids): the frozen snapshot with its
    /// guide id mapped, and the hash recomputed by <see cref="AppliedSnapshotHash"/>.
    /// </summary>
    internal static (string SnapshotJson, string SnapshotHash, AppliedValuationSnapshot Snapshot) RepointAppliedSnapshot(
        AppliedValuationSnapshotEntity entity,
        Guid caseId,
        IReadOnlyDictionary<Guid, Guid> guideValuationIds)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(guideValuationIds);
        var source = ReadSnapshot(entity);
        if (!guideValuationIds.TryGetValue(source.GuideValuationId, out var guideValuationId))
        {
            throw new InvalidDataException(
                "The applied valuation names a guide valuation that was not copied.");
        }

        // The adoption hashed the proposal at its own scale, which the stored
        // decimal(18,2) column does not keep, so the frozen proposal is hashed.
        var snapshot = source with { GuideValuationId = guideValuationId };
        return (
            JsonSerializer.Serialize(snapshot, SerializerOptions),
            AppliedSnapshotHash(
                caseId,
                snapshot.CaseVersion,
                snapshot.GuideValuationId,
                snapshot.GuideValuationStampUtc,
                snapshot.Calculation,
                snapshot.Calculation.Proposal,
                entity.Reason),
            snapshot);
    }

    public async Task<IReadOnlyList<CaseValuation>> ListForCaseAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var selectedWorkIds = CaseWorkScope.SelectedIds(context, caseId, work);
        var entities = await context.CaseValuations
            .AsNoTracking()
            .Where(item => selectedWorkIds.Contains(item.WorkId))
            .ToArrayAsync(cancellationToken);
        return entities.OrderByDescending(OrderKey).Select(Map).ToArray();
    }

    public async Task<decimal?> ReadSuggestedPriorTotalLossAsync(
        Guid caseId,
        CaseWorkSelector work,
        CancellationToken cancellationToken)
    {
        if (caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(caseId));
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var selectedWorkIds = CaseWorkScope.SelectedIds(context, caseId, work);
        var state = await context.CaseWorks.AsNoTracking()
            .Where(item => selectedWorkIds.Contains(item.Id))
            .Select(item => new
            {
                item.HistoryCheckPreviousTotalLoss,
                HasApplied = context.Set<AppliedValuationSnapshotEntity>().Any(applied => applied.WorkId == item.Id),
                HasEngineer = context.CaseAssessmentFields.Any(field =>
                    field.WorkId == item.Id
                    && field.FieldPath == AssessmentVocabulary.ValueEngineer
                    && field.Value != null
                    && field.Value != string.Empty)
            })
            .SingleOrDefaultAsync(cancellationToken);
        return state is null
            ? null
            : ValuationCalculationPolicy.PreselectedPriorTotalLossPercentage(
                state.HistoryCheckPreviousTotalLoss,
                state.HasApplied,
                state.HasEngineer);
    }

    /// <summary>
    /// The one order valuations are read in: the entered local date and time,
    /// newest first, with the audit time and the stable identity breaking
    /// exact ties.
    /// </summary>
    private static (DateOnly Date, TimeOnly Time, DateTimeOffset RecordedAtUtc, Guid Id) OrderKey(
        CaseValuationEntity item) => (item.Date, item.Time, item.RecordedAtUtc, item.Id);

    private static async Task<CaseReportValuationDependencies> ReadReportDependenciesAsync(
        PegasusDbContext context,
        Guid workId,
        CancellationToken cancellationToken)
    {
        var usesGlasses = await context.CaseValuations.AsNoTracking().AnyAsync(
            item => item.WorkId == workId
                && item.Source == nameof(ValuationSource.Glasses),
            cancellationToken);
        var engineersValue = await context.CaseAssessmentFields.AsNoTracking()
            .Where(item => item.WorkId == workId
                && item.FieldPath == AssessmentVocabulary.ValueEngineer)
            .Select(item => item.Value)
            .SingleOrDefaultAsync(cancellationToken);
        var applied = await context.Set<AppliedValuationSnapshotEntity>().AsNoTracking()
            .Where(item => item.WorkId == workId)
            .OrderByDescending(item => item.AcceptedAtUtc)
            .ThenByDescending(item => item.Id)
            .Select(item => new
            {
                item.Id,
                item.AcceptedEngineerValue,
                item.Reason,
            })
            .FirstOrDefaultAsync(cancellationToken);
        return new(
            usesGlasses,
            engineersValue,
            applied?.Id,
            applied?.AcceptedEngineerValue,
            applied?.Reason);
    }

    internal static async Task MarkStaleIfNeededAsync(
        PegasusDbContext context,
        Guid caseId,
        Guid workId,
        CaseReportValuationDependencies before,
        CaseReportValuationDependencies after,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var freshness = CaseReportFreshness.ClassifyValuation(before, after);
        if (freshness.IsStale)
        {
            await EfCaseReportGenerationStore.MarkWorkStaleAsync(
                context,
                caseId,
                workId,
                freshness.ReasonCode!,
                now,
                cancellationToken);
        }
    }

    private static string Hash<T>(T request) =>
        Convert.ToHexStringLower(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, SerializerOptions))));

    /// <summary>
    /// The existing card the incoming figures replace (<see cref="ValuationPolicy.Replaces"/>):
    /// same source, same guide month, on this Case. Null when the figures are a new card.
    /// </summary>
    internal static async Task<CaseValuationEntity?> FindReplacedAsync(
        PegasusDbContext context,
        Guid workId,
        ValuationDetails details,
        CancellationToken cancellationToken)
    {
        if (details.GuideMonth is not { } guideMonth)
        {
            return null;
        }

        var source = details.Source.ToString();
        return await context.CaseValuations
            .Where(item => item.WorkId == workId && item.Source == source && item.GuideMonth == guideMonth)
            .OrderByDescending(item => item.RecordedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    internal static void Write(
        CaseValuationEntity entity,
        ValuationDetails details,
        string? editedBy,
        DateTimeOffset now)
    {
        entity.Source = details.Source.ToString();
        entity.Date = details.Date;
        entity.Time = details.Time;
        entity.GuideMonth = details.GuideMonth;
        entity.Mileage = details.Mileage;
        entity.RetailValue = details.RetailValue;
        entity.TradeValue = details.TradeValue;
        if (editedBy is not null)
        {
            entity.LastEditedBy = editedBy;
            entity.LastEditedAtUtc = now;
        }
    }

    internal static CaseValuation Map(CaseValuationEntity entity)
    {
        if (!Enum.TryParse<ValuationSource>(entity.Source, out var source)
            || !ValuationSources.IsSupported(source))
        {
            throw new InvalidDataException(
                $"Unknown persisted valuation source '{entity.Source}'.");
        }

        return new(
            entity.Id,
            entity.Work.CaseId,
            new(
                source,
                entity.Date,
                entity.Time,
                entity.Mileage,
                entity.RetailValue,
                entity.TradeValue,
                entity.GuideMonth),
            entity.RecordedBy,
            entity.RecordedAtUtc,
            entity.LastEditedBy,
            entity.LastEditedAtUtc);
    }

    /// <summary>
    /// The guide source cards a Case save records, written inside the Case
    /// save's own transaction (23 September 2026: the source cards have no Save
    /// of their own). Each card replaces the same source's card for the same
    /// guide month (<see cref="FindReplacedAsync"/>). A card whose figures are
    /// already the recorded ones is left untouched, because rewriting it would
    /// move its last-written stamp. The Case save owns the version, the
    /// workflow event and the history line, so this writes only the rows and
    /// their action-history entries.
    /// </summary>
    internal static async Task<GuideEntriesRecorded> RecordGuideEntriesAsync(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        Guid workId,
        ActionActor actor,
        string operationKey,
        IReadOnlyList<ValuationDetails> entries,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var beforeDependencies = await ReadReportDependenciesAsync(context, workId, cancellationToken);
        var recorded = new List<ValuationDetails>(entries.Count);
        var written = new List<CaseValuationEntity>(entries.Count);
        foreach (var details in entries)
        {
            var replaced = await FindReplacedAsync(context, workId, details, cancellationToken);
            var before = replaced is null ? null : Map(replaced);
            if (before is not null && ValuationPolicy.IsUnchanged(details, before.Details))
            {
                continue;
            }

            var entity = replaced ?? new CaseValuationEntity
            {
                Id = Guid.NewGuid(),
                WorkId = workId,
                Source = details.Source.ToString(),
                RecordedBy = actor.SubjectId,
                RecordedAtUtc = now,
            };
            Write(entity, details, replaced is null ? null : actor.SubjectId, now);
            if (replaced is null)
            {
                context.CaseValuations.Add(entity);
            }

            var result = Map(entity);
            AddActionHistory(
                context,
                actor,
                "case_valuation",
                result.ValuationId,
                replaced is null ? "valuation_created" : "valuation_replaced",
                operationKey,
                "Valuation recorded.",
                before is null ? null : JsonSerializer.Serialize(new { Valuation = before }, SerializerOptions),
                JsonSerializer.Serialize(new { Valuation = result }, SerializerOptions),
                $"{ValuationPolicy.PolicyKey}/v{ValuationPolicy.PolicyVersion}",
                now);
            recorded.Add(details);
            written.Add(entity);
        }

        return new(
            recorded,
            written,
            beforeDependencies,
            beforeDependencies with
            {
                UsesGlassesValuationGuide = beforeDependencies.UsesGlassesValuationGuide
                    || recorded.Any(details => details.Source == ValuationSource.Glasses),
            });
    }

    /// <summary>The guide cards a Case save wrote, their rows, and the report's valuation dependencies either side of them.</summary>
    internal sealed record GuideEntriesRecorded(
        IReadOnlyList<ValuationDetails> Recorded,
        IReadOnlyList<CaseValuationEntity> Written,
        CaseReportValuationDependencies Before,
        CaseReportValuationDependencies After);

    /// <summary>
    /// The history of a valuation attached without a Case edit: an AI market
    /// research card. It records itself at the Case's current version, as an
    /// operator note does, so the Case and any open edit session are left as
    /// they were.
    /// </summary>
    internal static void AddHistory(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string operationKey,
        string reason,
        string eventKind,
        string requestHash,
        CaseValuation result,
        CaseValuation? before,
        DateTimeOffset now) =>
        AddHistory(
            context,
            workflow,
            actor,
            operationKey,
            reason,
            eventKind,
            requestHash,
            "case_valuation",
            result.ValuationId,
            JsonSerializer.Serialize(result, SerializerOptions),
            before is null ? null : JsonSerializer.Serialize(new { Valuation = before }, SerializerOptions),
            JsonSerializer.Serialize(new { Valuation = result }, SerializerOptions),
            $"{ValuationPolicy.PolicyKey}/v{ValuationPolicy.PolicyVersion}",
            now);

    /// <summary>One action-history entry for a valuation write.</summary>
    private static void AddActionHistory(
        PegasusDbContext context,
        ActionActor actor,
        string aggregateType,
        Guid aggregateId,
        string eventKind,
        string operationKey,
        string reason,
        string? beforeJson,
        string afterJson,
        string policyVersion,
        DateTimeOffset now) =>
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = aggregateType,
            AggregateId = aggregateId.ToString("D"),
            EventKind = eventKind,
            ActorKind = actor.Kind.ToString(),
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(actor.Roles.OrderBy(role => role), SerializerOptions),
            OccurredAtUtc = now,
            Outcome = "Succeeded",
            CorrelationId = operationKey,
            Reason = reason,
            BeforeJson = beforeJson,
            AfterJson = afterJson,
            PolicyVersion = policyVersion,
        });

    /// <summary>
    /// The history an attached valuation records: the replayable workflow
    /// event, the action-history entry with its before/after payload, and the
    /// Case history line, all at the Case's current version because the Case
    /// did not change. (A Case save's cards and adoption record only the
    /// action-history entry: the save owns the workflow event.)
    /// </summary>
    private static void AddHistory(
        PegasusDbContext context,
        CaseWorkflowEntity workflow,
        ActionActor actor,
        string operationKey,
        string reason,
        string eventKind,
        string requestHash,
        string aggregateType,
        Guid aggregateId,
        string resultJson,
        string? beforeJson,
        string afterJson,
        string policyVersion,
        DateTimeOffset now)
    {
        var beforeVersion = workflow.Version;
        var roles = JsonSerializer.Serialize(
            actor.Roles.OrderBy(role => role),
            SerializerOptions);
        context.CaseWorkflowEvents.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Workflow = workflow,
            EventType = eventKind,
            OperationKey = operationKey,
            RequestHash = requestHash,
            ActorKind = actor.Kind.ToString(),
            ViaConnector = actor.ViaConnector,
            ActorSubjectId = actor.SubjectId,
            ActorRolesJson = roles,
            Reason = reason.Trim(),
            OccurredAtUtc = now,
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version,
            ResultJson = resultJson,
        });
        AddActionHistory(
            context, actor, aggregateType, aggregateId, eventKind, operationKey,
            reason.Trim(), beforeJson, afterJson, policyVersion, now);
        context.CaseHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            CaseId = workflow.CaseId,
            Case = workflow.Case,
            EventType = eventKind,
            Actor = actor.SubjectId,
            Reason = reason.Trim(),
            OccurredAtUtc = now,
            OperationKey = operationKey,
            BeforeVersion = beforeVersion,
            AfterVersion = workflow.Version,
        });
    }
}

/// <summary>
/// Persists the maintained valuation additions an Engineer may select. The
/// approved five arrive with the schema, so this store never seeds: it reads
/// what is there and records the Administrator's own changes against it,
/// version by version.
/// </summary>
public sealed class EfValuationPresetStore(
    IDbContextFactory<PegasusDbContext> contextFactory,
    TimeProvider timeProvider) : IValuationPresetStore
{
    private const string AggregateType = "valuation_preset";
    private const string EventKind = "valuation_preset_saved";
    private const string RemovedEventKind = "valuation_preset_removed";

    private static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<ValuationPreset>> ListAsync(
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = await context.Set<ValuationPresetEntity>()
            .AsNoTracking()
            .Where(item => item.RemovedAtUtc == null)
            .ToArrayAsync(cancellationToken);

        // Disabled presets are listed too: history keeps naming them, and
        // the selection rule that refuses them lives in Core, not in the
        // read. A removed preset is the one thing the list drops, because it
        // is no longer maintained at all.
        return [.. entities
            .OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Id)
            .Select(Map)];
    }

    public async Task<ValuationPreset> SaveAsync(
        SaveValuationPresetRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);
        // The label's live row, or the gap a new one would fill, is the first
        // lock, so a second save of the label waits, then replays or is
        // refused as a duplicate.
        await context.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM [ValuationPresets] WITH (UPDLOCK, HOLDLOCK) WHERE [Label] = {request.Label} AND [RemovedAtUtc] IS NULL",
            cancellationToken);

        var replay = await context.ActionHistory.AsNoTracking().SingleOrDefaultAsync(
            item => item.AggregateType == AggregateType
                && item.CorrelationId == request.OperationKey,
            cancellationToken);
        if (replay is not null)
        {
            var replayed = Replay(request, replay);
            await transaction.CommitAsync(cancellationToken);
            return replayed;
        }

        var entities = await context.Set<ValuationPresetEntity>().ToArrayAsync(cancellationToken);
        var entity = entities.SingleOrDefault(item => item.Id == request.PresetId);
        if (entity?.RemovedAtUtc is not null)
        {
            throw new ValuationPresetException(ValuationPresetError.Removed);
        }

        // A removed preset frees its label: the label is unique
        // among the presets kept, and history tells two holders of one label
        // apart by their Ids.
        if (entities.Any(item => item.Id != request.PresetId
            && item.RemovedAtUtc is null
            && string.Equals(item.Label, request.Label, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ValuationPresetException(ValuationPresetError.DuplicateLabel);
        }

        var now = timeProvider.GetUtcNow();
        ValuationPreset? before = null;
        if (request.ExpectedVersion == 0)
        {
            if (entity is not null)
            {
                throw new ValuationPresetException(ValuationPresetError.VersionConflict);
            }

            entity = new()
            {
                Id = request.PresetId,
                Label = request.Label,
                SuggestedAmount = request.SuggestedAmount,
                Active = request.Active,
                UpdatedBy = request.Actor.SubjectId,
                UpdatedAtUtc = now,
                Version = 1,
                ConcurrencyToken = Guid.NewGuid(),
            };
            context.Set<ValuationPresetEntity>().Add(entity);
        }
        else
        {
            if (entity is null)
            {
                throw new ValuationPresetException(ValuationPresetError.NotFound);
            }
            if (entity.Version != request.ExpectedVersion)
            {
                throw new ValuationPresetException(ValuationPresetError.VersionConflict);
            }

            before = Map(entity);
            entity.Label = request.Label;
            entity.SuggestedAmount = request.SuggestedAmount;
            entity.Active = request.Active;
            entity.UpdatedBy = request.Actor.SubjectId;
            entity.UpdatedAtUtc = now;
            entity.Version = checked(entity.Version + 1);
            entity.ConcurrencyToken = Guid.NewGuid();
        }

        var after = Map(entity);
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = AggregateType,
            AggregateId = entity.Id.ToString("D"),
            EventKind = EventKind,
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                request.Actor.Roles.OrderBy(role => role),
                SerializerOptions),
            OccurredAtUtc = now,
            Outcome = "Succeeded",
            CorrelationId = request.OperationKey,
            BeforeJson = before is null
                ? null
                : JsonSerializer.Serialize(before, SerializerOptions),
            AfterJson = JsonSerializer.Serialize(after, SerializerOptions),
            PolicyVersion = ValuationCalculationPolicy.PolicyStamp,
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return after;
    }

    /// <summary>
    /// Removes one preset from the maintained list after checking its expected
    /// version and replay key. The preset row remains so recorded valuations
    /// and history stay readable; only <c>RemovedAtUtc</c> is written.
    /// </summary>
    public async Task<ValuationPreset> RemoveAsync(
        RemoveValuationPresetRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginReadCommittedAsync(cancellationToken);

        var replay = await context.ActionHistory.AsNoTracking().SingleOrDefaultAsync(
            item => item.AggregateType == AggregateType
                && item.CorrelationId == request.OperationKey,
            cancellationToken);
        if (replay is not null)
        {
            var replayed = Replay(request, replay);
            await transaction.CommitAsync(cancellationToken);
            return replayed;
        }

        var entity = await context.Set<ValuationPresetEntity>().SingleOrDefaultAsync(
                item => item.Id == request.PresetId,
                cancellationToken)
            ?? throw new ValuationPresetException(ValuationPresetError.NotFound);
        if (entity.RemovedAtUtc is not null)
        {
            throw new ValuationPresetException(ValuationPresetError.Removed);
        }
        if (entity.Version != request.ExpectedVersion)
        {
            throw new ValuationPresetException(ValuationPresetError.VersionConflict);
        }

        var now = timeProvider.GetUtcNow();
        var before = Map(entity);
        entity.RemovedAtUtc = now;
        entity.UpdatedBy = request.Actor.SubjectId;
        entity.UpdatedAtUtc = now;
        entity.Version = checked(entity.Version + 1);
        entity.ConcurrencyToken = Guid.NewGuid();
        var after = Map(entity);
        context.ActionHistory.Add(new()
        {
            Id = Guid.NewGuid(),
            AggregateType = AggregateType,
            AggregateId = entity.Id.ToString("D"),
            EventKind = RemovedEventKind,
            ActorKind = request.Actor.Kind.ToString(),
            ActorSubjectId = request.Actor.SubjectId,
            ActorRolesJson = JsonSerializer.Serialize(
                request.Actor.Roles.OrderBy(role => role),
                SerializerOptions),
            OccurredAtUtc = now,
            Outcome = "Succeeded",
            CorrelationId = request.OperationKey,
            Reason = request.Reason,
            BeforeJson = JsonSerializer.Serialize(before, SerializerOptions),
            AfterJson = JsonSerializer.Serialize(after, SerializerOptions),
            PolicyVersion = ValuationCalculationPolicy.PolicyStamp,
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return after;
    }

    private static ValuationPreset Replay(
        SaveValuationPresetRequest request,
        ActionHistoryEntity history)
    {
        if (history.EventKind != EventKind
            || history.AggregateId != request.PresetId.ToString("D")
            || history.ActorSubjectId != request.Actor.SubjectId
            || history.AfterJson is null)
        {
            throw new ValuationPresetException(ValuationPresetError.OperationConflict);
        }

        var replayed = JsonSerializer.Deserialize<ValuationPreset>(
                history.AfterJson,
                SerializerOptions)
            ?? throw new ValuationPresetException(ValuationPresetError.OperationConflict);
        if (replayed.Version != checked(request.ExpectedVersion + 1)
            || !string.Equals(replayed.Label, request.Label, StringComparison.Ordinal)
            || replayed.SuggestedAmount != request.SuggestedAmount
            || replayed.Active != request.Active)
        {
            throw new ValuationPresetException(ValuationPresetError.OperationConflict);
        }

        return replayed;
    }

    private static ValuationPreset Replay(
        RemoveValuationPresetRequest request,
        ActionHistoryEntity history)
    {
        if (history.EventKind != RemovedEventKind
            || history.AggregateId != request.PresetId.ToString("D")
            || history.ActorSubjectId != request.Actor.SubjectId
            || history.AfterJson is null)
        {
            throw new ValuationPresetException(ValuationPresetError.OperationConflict);
        }

        var replayed = JsonSerializer.Deserialize<ValuationPreset>(
                history.AfterJson,
                SerializerOptions)
            ?? throw new ValuationPresetException(ValuationPresetError.OperationConflict);
        if (replayed.Version != checked(request.ExpectedVersion + 1)
            || replayed.RemovedAtUtc is null)
        {
            throw new ValuationPresetException(ValuationPresetError.OperationConflict);
        }

        return replayed;
    }

    internal static ValuationPreset Map(ValuationPresetEntity entity) => new(
        entity.Id,
        entity.Label,
        entity.SuggestedAmount,
        entity.Active,
        entity.Version,
        entity.UpdatedBy,
        entity.UpdatedAtUtc)
    {
        RemovedAtUtc = entity.RemovedAtUtc,
    };
}
