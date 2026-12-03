using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The maintained valuation presets and the adoption of a calculated
/// Engineer's Value, proved against LocalDB.
/// </summary>
/// <remarks>
/// A partial of the assessment persistence tests so the adoption reuses that
/// file's <c>Harness</c> — the one accepted-case fixture with its lease,
/// version and assessment read — rather than seeding a second copy of it.
/// </remarks>
public sealed partial class AssessmentPersistenceIntegrationTests
{
    private static readonly Guid TowBarPresetId =
        Guid.Parse("00000000-0000-4000-8000-00000000f001");
    private static readonly Guid DecalsPresetId =
        Guid.Parse("00000000-0000-4000-8000-00000000f003");

    /// <summary>
    /// The five approved additions arrive with the schema. Nothing in Core or
    /// Infrastructure seeds them, so this is the only assertion of what they
    /// are.
    /// </summary>
    [Fact]
    public async Task TheApprovedValuationPresetsArriveWithTheSchema()
    {
        await using var harness = await Harness.CreateAsync();
        var presets = await new ListValuationPresets(
                new EfValuationPresetStore(harness.Factory, harness.Clock))
            .ExecuteAsync(harness.EngineerActor, CancellationToken.None);

        Assert.Equal(
            [
                ("Camper conversion", 0m),
                ("Decals", 500m),
                ("Driving tuition", 500m),
                ("PCO plated", 1500m),
                ("Tow bar", 300m)
            ],
            presets.Select(preset => (preset.Label, preset.SuggestedAmount)));
        Assert.All(
            presets,
            preset =>
            {
                Assert.True(preset.Active);
                Assert.Equal(1, preset.Version);
                Assert.Equal("system:v1-foundation", preset.UpdatedBy);
            });
        Assert.Equal(300m, presets.Single(preset => preset.Id == TowBarPresetId).SuggestedAmount);
    }

    /// <summary>
    /// Editing a preset versions it, disabling keeps it readable, a duplicate
    /// label is refused, and an expected version that has moved is refused
    /// with the version that is now current.
    /// </summary>
    [Fact]
    public async Task EditingVersionsAPresetAndDisablingKeepsItReadable()
    {
        await using var harness = await Harness.CreateAsync();
        var store = new EfValuationPresetStore(harness.Factory, harness.Clock);
        var save = new SaveValuationPreset(store);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        var edited = await save.ExecuteAsync(
            new(
                TowBarPresetId,
                "Tow bar",
                350m,
                Active: true,
                ExpectedVersion: 1,
                administrator,
                "valuation-preset-edit"),
            CancellationToken.None);
        Assert.Equal(2, edited.Version);
        Assert.Equal(350m, edited.SuggestedAmount);
        Assert.Equal(administrator.SubjectId, edited.UpdatedBy);

        var disabled = await save.ExecuteAsync(
            new(
                DecalsPresetId,
                "Decals",
                500m,
                Active: false,
                ExpectedVersion: 1,
                administrator,
                "valuation-preset-disable"),
            CancellationToken.None);
        Assert.False(disabled.Active);
        Assert.Equal(2, disabled.Version);

        await using (var historyContext = await harness.Factory.CreateDbContextAsync())
        {
            var history = await historyContext.ActionHistory.SingleAsync(item =>
                item.AggregateType == "valuation_preset"
                && item.CorrelationId == "valuation-preset-edit");
            Assert.Equal(administrator.SubjectId, history.ActorSubjectId);
            Assert.Equal("Staff", history.ActorKind);
            Assert.Equal("valuation-preset-edit", history.CorrelationId);
            Assert.Null(history.Reason);
            Assert.NotEqual(default, history.OccurredAtUtc);
            Assert.NotNull(history.BeforeJson);
            Assert.NotNull(history.AfterJson);
        }

        var presets = await store.ListAsync(CancellationToken.None);
        Assert.Equal(5, presets.Count);
        Assert.False(presets.Single(preset => preset.Id == DecalsPresetId).Active);

        var duplicate = await Assert.ThrowsAsync<ValuationPresetException>(() =>
            save.ExecuteAsync(
                new(
                    Guid.NewGuid(),
                    "  tow BAR  ",
                    100m,
                    Active: true,
                    ExpectedVersion: 0,
                    administrator,
                    "valuation-preset-duplicate"),
                CancellationToken.None));
        Assert.Equal(ValuationPresetError.DuplicateLabel, duplicate.Error);

        var stale = await Assert.ThrowsAsync<ValuationPresetException>(() =>
            save.ExecuteAsync(
                new(
                    TowBarPresetId,
                    "Tow bar",
                    400m,
                    Active: true,
                    ExpectedVersion: 1,
                    administrator,
                    "valuation-preset-stale"),
                CancellationToken.None));
        Assert.Equal(ValuationPresetError.VersionConflict, stale.Error);

        var missing = await Assert.ThrowsAsync<ValuationPresetException>(() =>
            save.ExecuteAsync(
                new(
                    Guid.NewGuid(),
                    "Unknown preset",
                    100m,
                    Active: true,
                    ExpectedVersion: 3,
                    administrator,
                    "valuation-preset-missing"),
                CancellationToken.None));
        Assert.Equal(ValuationPresetError.NotFound, missing.Error);
    }

    /// <summary>
    /// Removing a preset is soft: the maintained list drops it while the row,
    /// its history and its recorded valuations stay. A retried post replays
    /// the same removal, and afterwards neither a second removal nor an edit
    /// is accepted.
    /// </summary>
    [Fact]
    public async Task RemovingAPresetHidesItFromTheListAndRefusesFurtherChanges()
    {
        await using var harness = await Harness.CreateAsync();
        var store = new EfValuationPresetStore(harness.Factory, harness.Clock);
        var remove = new RemoveValuationPreset(store);
        var save = new SaveValuationPreset(store);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var request = new RemoveValuationPresetRequest(
            DecalsPresetId,
            ExpectedVersion: 1,
            administrator,
            "valuation-preset-remove",
            "The addition is no longer offered.");

        var removed = await remove.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(2, removed.Version);
        Assert.NotNull(removed.RemovedAtUtc);
        Assert.Equal(administrator.SubjectId, removed.UpdatedBy);

        var presets = await store.ListAsync(CancellationToken.None);
        Assert.Equal(4, presets.Count);
        Assert.DoesNotContain(DecalsPresetId, presets.Select(preset => preset.Id));

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var history = await context.ActionHistory.SingleAsync(item =>
                item.AggregateType == "valuation_preset"
                && item.CorrelationId == "valuation-preset-remove");
            Assert.Equal("valuation_preset_removed", history.EventKind);
            Assert.Equal(administrator.SubjectId, history.ActorSubjectId);
            Assert.Equal("The addition is no longer offered.", history.Reason);
            Assert.NotNull(history.BeforeJson);
            Assert.NotNull(history.AfterJson);

            // The row itself is kept, which is what lets history and any
            // recorded valuation that names this preset stay readable.
            Assert.NotNull(await context.Set<ValuationPresetEntity>()
                .SingleOrDefaultAsync(item => item.Id == DecalsPresetId));
        }

        var replayed = await remove.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(removed, replayed);

        var again = await Assert.ThrowsAsync<ValuationPresetException>(() =>
            remove.ExecuteAsync(
                request with { OperationKey = "valuation-preset-remove-again" },
                CancellationToken.None));
        Assert.Equal(ValuationPresetError.Removed, again.Error);

        var edited = await Assert.ThrowsAsync<ValuationPresetException>(() =>
            save.ExecuteAsync(
                new(
                    DecalsPresetId,
                    "Decals",
                    600m,
                    Active: true,
                    ExpectedVersion: 2,
                    administrator,
                    "valuation-preset-edit-removed"),
                CancellationToken.None));
        Assert.Equal(ValuationPresetError.Removed, edited.Error);
    }

    /// <summary>
    /// A removed preset frees its label: a new preset takes the
    /// label under its own Id, both Ids keep their history, and the label is
    /// still unique among the presets kept. The database's unique index is
    /// filtered the same way, so the save reaches it and is not refused there.
    /// </summary>
    [Fact]
    public async Task ARemovedPresetFreesItsLabelForANewPreset()
    {
        await using var harness = await Harness.CreateAsync();
        var store = new EfValuationPresetStore(harness.Factory, harness.Clock);
        var save = new SaveValuationPreset(store);
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        await new RemoveValuationPreset(store).ExecuteAsync(
            new(TowBarPresetId, ExpectedVersion: 1, administrator, "valuation-preset-remove-tow-bar", Reason: null),
            CancellationToken.None);

        var newPresetId = Guid.NewGuid();
        var readded = await save.ExecuteAsync(
            new(
                newPresetId,
                "Tow bar",
                325m,
                Active: true,
                ExpectedVersion: 0,
                administrator,
                "valuation-preset-readd-tow-bar"),
            CancellationToken.None);
        Assert.Equal(newPresetId, readded.Id);
        Assert.Equal(1, readded.Version);

        var listed = Assert.Single(
            await store.ListAsync(CancellationToken.None),
            preset => preset.Label == "Tow bar");
        Assert.Equal(newPresetId, listed.Id);
        Assert.Equal(325m, listed.SuggestedAmount);

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var history = await context.ActionHistory
                .Where(item => item.AggregateType == "valuation_preset")
                .Select(item => new { item.AggregateId, item.EventKind })
                .ToArrayAsync();
            Assert.Contains(
                history,
                item => item.AggregateId == TowBarPresetId.ToString("D")
                    && item.EventKind == "valuation_preset_removed");
            Assert.Contains(
                history,
                item => item.AggregateId == newPresetId.ToString("D")
                    && item.EventKind == "valuation_preset_saved");

            var removed = await context.Set<ValuationPresetEntity>()
                .SingleAsync(item => item.Id == TowBarPresetId);
            Assert.Equal("Tow bar", removed.Label);
            Assert.NotNull(removed.RemovedAtUtc);
        }

        var duplicate = await Assert.ThrowsAsync<ValuationPresetException>(() =>
            save.ExecuteAsync(
                new(
                    Guid.NewGuid(),
                    "tow BAR",
                    100m,
                    Active: true,
                    ExpectedVersion: 0,
                    administrator,
                    "valuation-preset-second-tow-bar"),
                CancellationToken.None));
        Assert.Equal(ValuationPresetError.DuplicateLabel, duplicate.Error);
    }

    /// <summary>
    /// A retried post replays its own recorded result; the same key carrying a
    /// different request is a conflict, not a second edit.
    /// </summary>
    [Fact]
    public async Task ARepeatedPresetOperationKeyReplaysAndADifferentRequestConflicts()
    {
        await using var harness = await Harness.CreateAsync();
        var save = new SaveValuationPreset(
            new EfValuationPresetStore(harness.Factory, harness.Clock));
        var administrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var request = new SaveValuationPresetRequest(
            Guid.NewGuid(),
            "Roof rack",
            125m,
            Active: true,
            ExpectedVersion: 0,
            administrator,
            "valuation-preset-create");

        var created = await save.ExecuteAsync(request, CancellationToken.None);
        var replayed = await save.ExecuteAsync(request, CancellationToken.None);

        Assert.Equal(created, replayed);

        var conflict = await Assert.ThrowsAsync<ValuationPresetException>(() =>
            save.ExecuteAsync(
                request with { SuggestedAmount = 200m },
                CancellationToken.None));
        Assert.Equal(ValuationPresetError.OperationConflict, conflict.Error);

        await using var context = await harness.Factory.CreateDbContextAsync();
        Assert.Equal(
            1,
            await context.Set<ValuationPresetEntity>()
                .CountAsync(item => item.Id == request.PresetId));
    }

    /// <summary>
    /// The calculation is part of the one Case Save (23 September 2026) and of
    /// its one transaction: the Engineer's Value box the calculation filled
    /// reaches the <c>assessment.values.engineer</c> field and the whole
    /// ordered calculation reaches the snapshot table, or neither does. A retried
    /// operation key replays that same save, a preset that moved underneath
    /// the form is refused before anything is written, and returning to an
    /// earlier calculation later is a new adoption.
    /// </summary>
    [Fact]
    public async Task ApplyingAValuationStoresTheEngineersValueAndItsCalculationSnapshot()
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("valuation-apply-accept-case");
        var caseId = outcome.Identity.CaseId;
        var engineer = harness.EngineerActor;
        var presets = new EfValuationPresetStore(harness.Factory, harness.Clock);
        var workspace = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);
        var preview = new PreviewValuationCalculation(harness.Valuations);
        long version = 0;

        async Task<CaseEditLease> LeaseAsync(string key) =>
            await harness.AcquireLeaseAsync(caseId, version, engineer, key);

        var guideLease = await LeaseAsync("valuation-apply-guide-lease");
        await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                guideLease.Version,
                engineer,
                "valuation-apply-guide",
                null,
                guideLease.Token)
            {
                Valuation = new(
                [
                    new(
                        ValuationSource.Glasses,
                        new DateOnly(2031, 5, 8),
                        new TimeOnly(9, 0),
                        42000,
                        3100m,
                        2800m,
                        new DateOnly(2031, 5, 1))
                ])
            },
            CancellationToken.None);
        var guide = Assert.Single(await harness.Valuations.ListForCaseAsync(
            caseId,
            CaseWorkSelector.Current,
            CancellationToken.None));
        version++;
        Assert.Null(await ReadEngineersValueAsync(harness, caseId));
        var guideStamp = (await harness.Valuations.ReadBasisAsync(
            caseId,
            CaseWorkSelector.Current,
            guide.ValuationId,
            CancellationToken.None)).GuideValuationStampUtc;

        var selection = new ValuationCalculationSelection(
            guide.ValuationId,
            CommercialVat: true,
            PriorTotalLossPercentage: 0.20m,
            [new(TowBarPresetId, 1, null, 300m)],
            ConditionDeduction: 100m);

        var previewed = await preview.ExecuteAsync(
            new(caseId, engineer, selection),
            CancellationToken.None);
        Assert.Equal(3176m, previewed.Calculation.Proposal);
        Assert.Equal("Tow bar", Assert.Single(previewed.Calculation.Additions).Label);
        Assert.Null(await ReadEngineersValueAsync(harness, caseId));

        // A preset that moved after the form was rendered is refused, and the
        // refusal leaves the Case exactly as it was.
        var presetAdministrator = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        await new SaveValuationPreset(presets).ExecuteAsync(
            new(
                TowBarPresetId,
                "Tow bar",
                350m,
                Active: true,
                ExpectedVersion: 1,
                presetAdministrator,
                "valuation-apply-preset-edit"),
            CancellationToken.None);
        var applyLease = await LeaseAsync("valuation-apply-lease");
        var stale = await Assert.ThrowsAsync<ValuationPresetException>(() =>
            workspace.SaveAsync(
                AdoptRequest(applyLease, selection, "valuation-apply-stale", "3176"),
                CancellationToken.None));
        Assert.Equal(ValuationPresetError.VersionConflict, stale.Error);
        Assert.Null(await ReadEngineersValueAsync(harness, caseId));

        // The refusal left the Case exactly as it was, edit lease and version
        // included, so the corrected save carries on with the same lease.
        selection = selection with { Additions = [new(TowBarPresetId, 2, null, 300m)] };
        var request = AdoptRequest(applyLease, selection, "valuation-apply", "3176");
        var saved = await workspace.SaveAsync(request, CancellationToken.None);
        version++;
        Assert.Equal(version, saved.Version);

        var applied = Assert.Single(await new ListAppliedValuations(harness.Valuations)
            .ExecuteAsync(caseId, CaseWorkSelector.Current, CancellationToken.None));
        Assert.Equal(3176m, applied.AcceptedEngineerValue);
        Assert.Equal(guide.ValuationId, applied.GuideValuationId);
        Assert.Equal(guideStamp, applied.GuideValuationStampUtc);
        Assert.Equal(3100m, applied.Calculation.GuideRetailValue);
        Assert.True(applied.Calculation.CommercialVatApplied);
        Assert.Equal(620m, applied.Calculation.CommercialVatAmount);
        Assert.Equal(744m, applied.Calculation.PriorTotalLossAmount);
        Assert.Equal(350m, Assert.Single(applied.Calculation.Additions).SuggestedAmount);
        Assert.Equal(300m, Assert.Single(applied.Calculation.Additions).Amount);
        Assert.Equal(version, applied.CaseVersion);
        Assert.Equal(ValuationCalculationPolicy.AppliedReason, applied.Reason);
        Assert.Equal(ValuationCalculationPolicy.PolicyStamp, applied.CalculationPolicyVersion);

        var replayed = await workspace.SaveAsync(request, CancellationToken.None);
        Assert.True(replayed.WasReplay);
        Assert.Equal(version, replayed.Version);

        var field = Assert.IsType<AssessmentFieldValue>(
            await ReadEngineersValueAsync(harness, caseId));
        Assert.Equal("3176.00", field.Value);
        Assert.Equal(engineer.SubjectId, field.RecordedBy);

        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            var snapshot = await context.Set<AppliedValuationSnapshotEntity>()
                .SingleAsync(item => item.WorkId == caseId);
            Assert.Equal(applied.Id, snapshot.Id);
            Assert.Equal(3176m, snapshot.AcceptedEngineerValue);
            Assert.Equal(engineer.SubjectId, snapshot.AcceptedBy);
            Assert.Contains("\"proposal\":3176", snapshot.SnapshotJson, StringComparison.Ordinal);
            // The calculation and its additions are written beside the snapshot
            // in the same save, so the reads open no JSON.
            var calculation = await context.Set<AppliedValuationCalculationEntity>()
                .SingleAsync(item => item.SnapshotId == snapshot.Id);
            Assert.Equal(guide.ValuationId, calculation.GuideValuationId);
            Assert.Equal(3100m, calculation.GuideRetailValue);
            Assert.Equal(3176m, calculation.Proposal);
            Assert.Equal(0.20m, calculation.PriorTotalLossPercentage);
            var addition = await context.Set<AppliedValuationAdditionEntity>()
                .SingleAsync(item => item.SnapshotId == snapshot.Id);
            Assert.Equal(
                (0, TowBarPresetId, 2L, "Tow bar", (decimal?)350m, 300m),
                (addition.Ordinal, addition.PresetId, addition.PresetVersion, addition.Label, addition.SuggestedAmount, addition.Amount));
            // One Save, one workflow event: the adoption is the save's own
            // action-history entry, named in its history line.
            var saveEvent = await context.CaseWorkflowEvents.SingleAsync(
                item => item.CaseId == caseId && item.OperationKey == "valuation-apply");
            Assert.Equal("case_workspace_saved", saveEvent.EventType);
            Assert.Contains("Engineer's Value applied", saveEvent.Reason, StringComparison.Ordinal);
            Assert.Equal(
                1,
                await context.ActionHistory.CountAsync(
                    item => item.AggregateType == "case_applied_valuation"
                        && item.EventKind == "valuation_applied"
                        && item.CorrelationId == "valuation-apply"));
        }

        // A later save with changed inputs records its own calculated proposal
        // as a further snapshot row.
        harness.Advance(TimeSpan.FromMinutes(1));
        var correctionLease = await LeaseAsync("valuation-correction-lease");
        await workspace.SaveAsync(
            AdoptRequest(correctionLease, selection with { ConditionDeduction = 26m }, "valuation-correction", "3250"),
            CancellationToken.None);
        version++;
        Assert.Equal(
            "3250.00",
            Assert.IsType<AssessmentFieldValue>(
                await ReadEngineersValueAsync(harness, caseId)).Value);

        // Returning to the earlier calculation is a new adoption, not a repeat
        // of the first: the Case version it produced is part of what it is.
        harness.Advance(TimeSpan.FromMinutes(1));
        var returnLease = await LeaseAsync("valuation-return-lease");
        await workspace.SaveAsync(
            AdoptRequest(returnLease, selection, "valuation-return", "3176"),
            CancellationToken.None);
        version++;
        Assert.Equal(
            "3176.00",
            Assert.IsType<AssessmentFieldValue>(
                await ReadEngineersValueAsync(harness, caseId)).Value);

        // The Case's own recorded additions travel with the basis, which is
        // what makes a recorded valuation immune to later preset maintenance:
        // re-applying reads them back instead of resolving the preset again.
        var recordedBasis = await harness.Valuations.ReadBasisAsync(
            caseId,
            CaseWorkSelector.Current,
            guide.ValuationId,
            CancellationToken.None);
        Assert.Equal(
            [(TowBarPresetId, 2L, "Tow bar")],
            recordedBasis.RecordedAdditions.Select(item =>
                (item.PresetId, item.PresetVersion, item.Label)));

        var history = await new ListAppliedValuations(harness.Valuations)
            .ExecuteAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(
            [3176m, 3250m, 3176m],
            history.Select(item => item.AcceptedEngineerValue));
        Assert.Equal(applied.Id, history[^1].Id);

        // Neither read opens a snapshot's JSON: with every snapshot's
        // JSON blanked, the history and the recorded additions read the same.
        await using (var context = await harness.Factory.CreateDbContextAsync())
        {
            await context.Set<AppliedValuationSnapshotEntity>()
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SnapshotJson, "{}"));
        }
        var blanked = await new ListAppliedValuations(harness.Valuations)
            .ExecuteAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        Assert.Equal(
            history.Select(item => (item.Id, item.CaseVersion, item.Calculation.Proposal,
                string.Join(",", item.Calculation.Additions.Select(addition => $"{addition.Label}={addition.Amount}")))),
            blanked.Select(item => (item.Id, item.CaseVersion, item.Calculation.Proposal,
                string.Join(",", item.Calculation.Additions.Select(addition => $"{addition.Label}={addition.Amount}")))));
        Assert.Equal(
            [(TowBarPresetId, 2L, "Tow bar")],
            (await harness.Valuations.ReadBasisAsync(
                    caseId, CaseWorkSelector.Current, guide.ValuationId, CancellationToken.None))
                .RecordedAdditions.Select(item => (item.PresetId, item.PresetVersion, item.Label)));

        SaveCaseWorkspaceRequest AdoptRequest(
            CaseEditLease lease,
            ValuationCalculationSelection chosen,
            string operationKey,
            string engineersValue) => new(
            caseId,
            lease.Version,
            engineer,
            operationKey,
            null,
            lease.Token)
        {
            // A calculated Engineer's Value records the Case's own mileage
            // when it has one, recorded here by the same save.
            Vehicle = new(
                // The extracted registration as the page shows it: an emptied
                // box would record a clear.
                "AB12 CDE",
                null,
                null,
                new(42_000, CaseOdometerUnit.Miles, null),
                new Dictionary<string, string?>(StringComparer.Ordinal)),
            // The Engineer's Value box, as the calculation filled it on the page.
            Valuation = new(
                [],
                chosen,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [AssessmentVocabulary.ValueEngineer] = engineersValue
                })
        };
    }

    /// <summary>
    /// Adopting a Brego card or a prior total loss deduction fills and ticks PAV
    /// commentary automatically, keeps it updated or clears it while untouched,
    /// and never overwrites once staff edit, untick or empty it.
    /// </summary>
    [Fact]
    public async Task ValuationAdoptionFillsUpdatesClearsAndRespectsStaffOverridesOnPavCommentary()
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("pav-fill-accept-case");
        var caseId = outcome.Identity.CaseId;
        var engineer = harness.EngineerActor;
        var workspace = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);
        var assessments = new GetCaseAssessment(new EfCaseAssessmentStore(harness.Factory, harness.Clock));
        long version = 0;

        async Task<CaseEditLease> LeaseAsync(string key) =>
            await harness.AcquireLeaseAsync(caseId, version, engineer, key);

        var cardsLease = await LeaseAsync("pav-fill-cards-lease");
        await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId, cardsLease.Version, engineer, "pav-fill-cards", null, cardsLease.Token)
            {
                Valuation = new(
                [
                    new(ValuationSource.Brego, new DateOnly(2031, 5, 8), new TimeOnly(9, 0), 42000, 10000m, 8000m, new DateOnly(2031, 5, 1)),
                    new(ValuationSource.Glasses, new DateOnly(2031, 5, 8), new TimeOnly(9, 5), 42000, 10000m, 8000m, new DateOnly(2031, 5, 1)),
                ])
            },
            CancellationToken.None);
        version++;

        var guides = await harness.Valuations.ListForCaseAsync(caseId, CaseWorkSelector.Current, CancellationToken.None);
        var brego = guides.Single(item => item.Details.Source == ValuationSource.Brego);
        var glasses = guides.Single(item => item.Details.Source == ValuationSource.Glasses);

        async Task AdoptAsync(
            Guid guideId,
            decimal? ptl,
            string engineersValue,
            string operationKey,
            IReadOnlyDictionary<string, string?>? reportFields = null)
        {
            var lease = await LeaseAsync(operationKey + "-lease");
            await workspace.SaveAsync(
                new SaveCaseWorkspaceRequest(
                    caseId, lease.Version, engineer, operationKey, null, lease.Token)
                {
                    Report = reportFields is null ? null : new CaseWorkspaceReport(reportFields, null, null),
                    Valuation = new(
                        [],
                        new(guideId, CommercialVat: false, ptl, [], 0m),
                        new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            [AssessmentVocabulary.ValueEngineer] = engineersValue
                        })
                },
                CancellationToken.None);
            version++;
        }

        // 1. Brego alone ticks PAV commentary and writes "Value based on Brego".
        await AdoptAsync(brego.ValuationId, null, "10000", "pav-fill-brego");
        var afterBrego = Assert.IsType<CaseAssessmentProjection>(
            await assessments.ExecuteAsync(caseId, CancellationToken.None));
        Assert.Equal("true", afterBrego.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value);
        Assert.Equal(ValuationCommentaryFillPolicy.RecorderId, afterBrego.Field(AssessmentVocabulary.ReportValuationCommentary)?.RecordedBy);
        Assert.Equal("Value based on Brego", afterBrego.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.Value);
        Assert.Equal(ValuationCommentaryFillPolicy.RecorderId, afterBrego.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.RecordedBy);

        // 1a. A follow-up save posting the carried-forward fill keeps RecorderId provenance.
        harness.Advance(TimeSpan.FromMinutes(1));
        var followUpLease = await LeaseAsync("pav-fill-followup-lease");
        await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId, followUpLease.Version, engineer, "pav-fill-followup", null, followUpLease.Token)
            {
                Report = new CaseWorkspaceReport(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ReportValuationCommentary] = "true",
                        [AssessmentVocabulary.ReportValuationCommentaryText] = "Value based on Brego",
                    },
                    null,
                    null)
            },
            CancellationToken.None);
        version++;
        var afterFollowUp = Assert.IsType<CaseAssessmentProjection>(
            await assessments.ExecuteAsync(caseId, CancellationToken.None));
        Assert.Equal(ValuationCommentaryFillPolicy.RecorderId, afterFollowUp.Field(AssessmentVocabulary.ReportValuationCommentary)?.RecordedBy);
        Assert.Equal(ValuationCommentaryFillPolicy.RecorderId, afterFollowUp.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.RecordedBy);

        // 1b. Typing a different Engineer's Value via CaseWorkspace clears untouched auto-fill.
        harness.Advance(TimeSpan.FromMinutes(1));
        var overrideLease = await LeaseAsync("pav-fill-override-lease");
        await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId, overrideLease.Version, engineer, "pav-fill-override", null, overrideLease.Token)
            {
                Valuation = new(
                    [],
                    null,
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ValueEngineer] = "9999"
                    })
            },
            CancellationToken.None);
        version++;
        var afterOverride = Assert.IsType<CaseAssessmentProjection>(
            await assessments.ExecuteAsync(caseId, CancellationToken.None));
        Assert.Null(afterOverride.Field(AssessmentVocabulary.ReportValuationCommentary));
        Assert.Null(afterOverride.Field(AssessmentVocabulary.ReportValuationCommentaryText));

        // 2. Adding 20% prior total loss writes both lines in order.
        harness.Advance(TimeSpan.FromMinutes(1));
        await AdoptAsync(brego.ValuationId, 0.20m, "8000", "pav-fill-brego-ptl20");
        var afterBrego20 = Assert.IsType<CaseAssessmentProjection>(
            await assessments.ExecuteAsync(caseId, CancellationToken.None));
        Assert.Equal("true", afterBrego20.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value);
        Assert.Equal(
            "Value based on Brego\n20% deducted for previous total loss.",
            afterBrego20.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.Value);

        // 2b. Overriding Engineer's Value via SaveAssessment (pegasus_assessment_update) also clears untouched auto-fill.
        harness.Advance(TimeSpan.FromMinutes(1));
        var assessOverrideLease = await LeaseAsync("pav-fill-assess-override-lease");
        var saveAssessment = new SaveAssessment(new EfCaseAssessmentStore(harness.Factory, harness.Clock));
        await saveAssessment.ExecuteAsync(
            new(
                caseId,
                assessOverrideLease.Version,
                engineer,
                "pav-fill-assess-override",
                "Engineer typed custom figure.",
                assessOverrideLease.Token,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [AssessmentVocabulary.ValueEngineer] = "9500"
                }),
            CancellationToken.None);
        version++;
        var afterAssessOverride = Assert.IsType<CaseAssessmentProjection>(
            await assessments.ExecuteAsync(caseId, CancellationToken.None));
        Assert.Null(afterAssessOverride.Field(AssessmentVocabulary.ReportValuationCommentary));
        Assert.Null(afterAssessOverride.Field(AssessmentVocabulary.ReportValuationCommentaryText));

        // 3. Switching to Glass's with 10% PTL updates the fill to 10% only.
        harness.Advance(TimeSpan.FromMinutes(1));
        await AdoptAsync(glasses.ValuationId, 0.10m, "9000", "pav-fill-glasses-ptl10");
        var afterGlasses10 = Assert.IsType<CaseAssessmentProjection>(
            await assessments.ExecuteAsync(caseId, CancellationToken.None));
        Assert.Equal("true", afterGlasses10.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value);
        Assert.Equal(
            "10% deducted for previous total loss.",
            afterGlasses10.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.Value);

        // 4. Switching to Glass's with no PTL removes both untouched fill rows.
        harness.Advance(TimeSpan.FromMinutes(1));
        await AdoptAsync(glasses.ValuationId, null, "10000", "pav-fill-clear");
        var afterClear = Assert.IsType<CaseAssessmentProjection>(
            await assessments.ExecuteAsync(caseId, CancellationToken.None));
        Assert.Null(afterClear.Field(AssessmentVocabulary.ReportValuationCommentary));
        Assert.Null(afterClear.Field(AssessmentVocabulary.ReportValuationCommentaryText));

        // 5. Re-adopting Brego re-fills, then staff unticking blocks later fills.
        harness.Advance(TimeSpan.FromMinutes(1));
        await AdoptAsync(brego.ValuationId, null, "10000", "pav-fill-reapply");
        harness.Advance(TimeSpan.FromMinutes(1));
        var untickLease = await LeaseAsync("pav-fill-untick-lease");
        await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId, untickLease.Version, engineer, "pav-fill-untick", null, untickLease.Token)
            {
                Report = new CaseWorkspaceReport(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ReportValuationCommentary] = "false",
                        [AssessmentVocabulary.ReportValuationCommentaryText] = null,
                    },
                    null,
                    null)
            },
            CancellationToken.None);
        version++;

        harness.Advance(TimeSpan.FromMinutes(1));
        await AdoptAsync(brego.ValuationId, 0.20m, "8000", "pav-fill-after-untick");
        var afterUntick = Assert.IsType<CaseAssessmentProjection>(
            await assessments.ExecuteAsync(caseId, CancellationToken.None));
        Assert.Equal("false", afterUntick.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value);
        Assert.Null(afterUntick.Field(AssessmentVocabulary.ReportValuationCommentaryText));

        // 6. Emptying the text while leaving the switch ticked also keeps later fills off.
        await using var emptyCaseHarness = await Harness.CreateAsync();
        var case2 = (await emptyCaseHarness.AcceptAsync("pav-empty-accept")).Identity.CaseId;
        long v2 = 0;
        var l1 = await emptyCaseHarness.AcquireLeaseAsync(case2, v2, engineer, "pav-empty-cards-lease");
        await new EfCaseWorkspaceStore(emptyCaseHarness.Factory, emptyCaseHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case2, l1.Version, engineer, "pav-empty-cards", null, l1.Token)
            {
                Valuation = new([new(ValuationSource.Brego, new DateOnly(2031, 5, 8), new TimeOnly(9, 0), 42000, 10000m, 8000m, new DateOnly(2031, 5, 1))])
            },
            CancellationToken.None);
        v2++;
        var b2 = Assert.Single(await emptyCaseHarness.Valuations.ListForCaseAsync(case2, CaseWorkSelector.Current, CancellationToken.None));
        var l2 = await emptyCaseHarness.AcquireLeaseAsync(case2, v2, engineer, "pav-empty-adopt1-lease");
        await new EfCaseWorkspaceStore(emptyCaseHarness.Factory, emptyCaseHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case2, l2.Version, engineer, "pav-empty-adopt1", null, l2.Token)
            {
                Valuation = new([], new(b2.ValuationId, false, 0.20m, [], 0m), new Dictionary<string, string?>(StringComparer.Ordinal) { [AssessmentVocabulary.ValueEngineer] = "8000" })
            },
            CancellationToken.None);
        v2++;

        // Staff keep switch ticked and clear the text row.
        var l3 = await emptyCaseHarness.AcquireLeaseAsync(case2, v2, engineer, "pav-empty-clear-text-lease");
        await new EfCaseWorkspaceStore(emptyCaseHarness.Factory, emptyCaseHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case2, l3.Version, engineer, "pav-empty-clear-text", null, l3.Token)
            {
                Report = new CaseWorkspaceReport(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ReportValuationCommentary] = "true",
                        [AssessmentVocabulary.ReportValuationCommentaryText] = null,
                    },
                    null,
                    null)
            },
            CancellationToken.None);
        v2++;

        var l4 = await emptyCaseHarness.AcquireLeaseAsync(case2, v2, engineer, "pav-empty-adopt2-lease");
        await new EfCaseWorkspaceStore(emptyCaseHarness.Factory, emptyCaseHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case2, l4.Version, engineer, "pav-empty-adopt2", null, l4.Token)
            {
                Valuation = new([], new(b2.ValuationId, false, 0.10m, [], 0m), new Dictionary<string, string?>(StringComparer.Ordinal) { [AssessmentVocabulary.ValueEngineer] = "9000" })
            },
            CancellationToken.None);
        var case2Assessment = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(new EfCaseAssessmentStore(emptyCaseHarness.Factory, emptyCaseHarness.Clock))
                .ExecuteAsync(case2, CancellationToken.None));
        Assert.Equal("true", case2Assessment.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value);
        Assert.Null(case2Assessment.Field(AssessmentVocabulary.ReportValuationCommentaryText));

        // 7. Staff-written commentary stays untouched across Brego/Glass's adoptions.
        var l5 = await emptyCaseHarness.AcquireLeaseAsync(case2, v2 + 1, engineer, "pav-staff-text-lease");
        await new EfCaseWorkspaceStore(emptyCaseHarness.Factory, emptyCaseHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case2, l5.Version, engineer, "pav-staff-text", null, l5.Token)
            {
                Report = new CaseWorkspaceReport(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ReportValuationCommentary] = "true",
                        [AssessmentVocabulary.ReportValuationCommentaryText] = "Staff note stays.",
                    },
                    null,
                    null),
                Valuation = new([], new(b2.ValuationId, false, null, [], 0m), new Dictionary<string, string?>(StringComparer.Ordinal) { [AssessmentVocabulary.ValueEngineer] = "10000" })
            },
            CancellationToken.None);
        var case2AfterStaff = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(new EfCaseAssessmentStore(emptyCaseHarness.Factory, emptyCaseHarness.Clock))
                .ExecuteAsync(case2, CancellationToken.None));
        Assert.Equal("Staff note stays.", case2AfterStaff.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.Value);
        Assert.Equal(engineer.SubjectId, case2AfterStaff.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.RecordedBy);

        // 8. Switch ticked by staff with no text typed still receives automatic fill.
        await using var tickedEmptyHarness = await Harness.CreateAsync();
        var case3 = (await tickedEmptyHarness.AcceptAsync("pav-ticked-empty-accept")).Identity.CaseId;
        var t1 = await tickedEmptyHarness.AcquireLeaseAsync(case3, 0, engineer, "pav-ticked-empty-cards-lease");
        await new EfCaseWorkspaceStore(tickedEmptyHarness.Factory, tickedEmptyHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case3, t1.Version, engineer, "pav-ticked-empty-cards", null, t1.Token)
            {
                Report = new CaseWorkspaceReport(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ReportValuationCommentary] = "true",
                    },
                    null,
                    null),
                Valuation = new([new(ValuationSource.Brego, new DateOnly(2031, 5, 8), new TimeOnly(9, 0), 42000, 10000m, 8000m, new DateOnly(2031, 5, 1))])
            },
            CancellationToken.None);
        var b3 = Assert.Single(await tickedEmptyHarness.Valuations.ListForCaseAsync(case3, CaseWorkSelector.Current, CancellationToken.None));
        var t2 = await tickedEmptyHarness.AcquireLeaseAsync(case3, 1, engineer, "pav-ticked-empty-adopt-lease");
        await new EfCaseWorkspaceStore(tickedEmptyHarness.Factory, tickedEmptyHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case3, t2.Version, engineer, "pav-ticked-empty-adopt", null, t2.Token)
            {
                Valuation = new([], new(b3.ValuationId, false, null, [], 0m), new Dictionary<string, string?>(StringComparer.Ordinal) { [AssessmentVocabulary.ValueEngineer] = "10000" })
            },
            CancellationToken.None);
        var case3After = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(new EfCaseAssessmentStore(tickedEmptyHarness.Factory, tickedEmptyHarness.Clock))
                .ExecuteAsync(case3, CancellationToken.None));
        Assert.Equal("true", case3After.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value);
        Assert.Equal("Value based on Brego", case3After.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.Value);
        Assert.Equal(ValuationCommentaryFillPolicy.RecorderId, case3After.Field(AssessmentVocabulary.ReportValuationCommentaryText)?.RecordedBy);

        // 9. Staff tick with no text survives saves that have nothing to fill (typed Engineer's Value or Glass's with no PTL).
        await using var keepTickHarness = await Harness.CreateAsync();
        var case4 = (await keepTickHarness.AcceptAsync("pav-keep-tick-accept")).Identity.CaseId;
        var k1 = await keepTickHarness.AcquireLeaseAsync(case4, 0, engineer, "pav-keep-tick-cards-lease");
        await new EfCaseWorkspaceStore(keepTickHarness.Factory, keepTickHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case4, k1.Version, engineer, "pav-keep-tick-cards", null, k1.Token)
            {
                Report = new CaseWorkspaceReport(
                    new Dictionary<string, string?>(StringComparer.Ordinal) { [AssessmentVocabulary.ReportValuationCommentary] = "true" },
                    null,
                    null),
                Valuation = new([new(ValuationSource.Glasses, new DateOnly(2031, 5, 8), new TimeOnly(9, 0), 42000, 10000m, 8000m, new DateOnly(2031, 5, 1))])
            },
            CancellationToken.None);
        var g4 = Assert.Single(await keepTickHarness.Valuations.ListForCaseAsync(case4, CaseWorkSelector.Current, CancellationToken.None));
        var k2 = await keepTickHarness.AcquireLeaseAsync(case4, 1, engineer, "pav-keep-tick-glasses-lease");
        await new EfCaseWorkspaceStore(keepTickHarness.Factory, keepTickHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case4, k2.Version, engineer, "pav-keep-tick-glasses", null, k2.Token)
            {
                Valuation = new([], new(g4.ValuationId, false, null, [], 0m), new Dictionary<string, string?>(StringComparer.Ordinal) { [AssessmentVocabulary.ValueEngineer] = "10000" })
            },
            CancellationToken.None);
        var k3 = await keepTickHarness.AcquireLeaseAsync(case4, 2, engineer, "pav-keep-tick-override-lease");
        await new EfCaseWorkspaceStore(keepTickHarness.Factory, keepTickHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case4, k3.Version, engineer, "pav-keep-tick-override", null, k3.Token)
            {
                Valuation = new([], null, new Dictionary<string, string?>(StringComparer.Ordinal) { [AssessmentVocabulary.ValueEngineer] = "9500" })
            },
            CancellationToken.None);
        var case4After = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(new EfCaseAssessmentStore(keepTickHarness.Factory, keepTickHarness.Clock))
                .ExecuteAsync(case4, CancellationToken.None));
        Assert.Equal("true", case4After.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value);
        Assert.Equal(engineer.SubjectId, case4After.Field(AssessmentVocabulary.ReportValuationCommentary)?.RecordedBy);
        Assert.Null(case4After.Field(AssessmentVocabulary.ReportValuationCommentaryText));

        // 10. Clearing text staff typed while leaving switch ticked marks the switch so later Brego adoption stays empty.
        await using var clearStaffTextHarness = await Harness.CreateAsync();
        var case5 = (await clearStaffTextHarness.AcceptAsync("pav-clear-staff-accept")).Identity.CaseId;
        var c1 = await clearStaffTextHarness.AcquireLeaseAsync(case5, 0, engineer, "pav-clear-staff-type-lease");
        await new EfCaseWorkspaceStore(clearStaffTextHarness.Factory, clearStaffTextHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case5, c1.Version, engineer, "pav-clear-staff-type", null, c1.Token)
            {
                Report = new CaseWorkspaceReport(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ReportValuationCommentary] = "true",
                        [AssessmentVocabulary.ReportValuationCommentaryText] = "Staff note.",
                    },
                    null,
                    null),
                Valuation = new([new(ValuationSource.Brego, new DateOnly(2031, 5, 8), new TimeOnly(9, 0), 42000, 10000m, 8000m, new DateOnly(2031, 5, 1))])
            },
            CancellationToken.None);
        var b5 = Assert.Single(await clearStaffTextHarness.Valuations.ListForCaseAsync(case5, CaseWorkSelector.Current, CancellationToken.None));
        var c2 = await clearStaffTextHarness.AcquireLeaseAsync(case5, 1, engineer, "pav-clear-staff-clear-lease");
        await new EfCaseWorkspaceStore(clearStaffTextHarness.Factory, clearStaffTextHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case5, c2.Version, engineer, "pav-clear-staff-clear", null, c2.Token)
            {
                Report = new CaseWorkspaceReport(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ReportValuationCommentary] = "true",
                        [AssessmentVocabulary.ReportValuationCommentaryText] = null,
                    },
                    null,
                    null)
            },
            CancellationToken.None);
        var c3 = await clearStaffTextHarness.AcquireLeaseAsync(case5, 2, engineer, "pav-clear-staff-adopt-lease");
        await new EfCaseWorkspaceStore(clearStaffTextHarness.Factory, clearStaffTextHarness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(case5, c3.Version, engineer, "pav-clear-staff-adopt", null, c3.Token)
            {
                Valuation = new([], new(b5.ValuationId, false, null, [], 0m), new Dictionary<string, string?>(StringComparer.Ordinal) { [AssessmentVocabulary.ValueEngineer] = "10000" })
            },
            CancellationToken.None);
        var case5After = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(new EfCaseAssessmentStore(clearStaffTextHarness.Factory, clearStaffTextHarness.Clock))
                .ExecuteAsync(case5, CancellationToken.None));
        Assert.Equal("true", case5After.Field(AssessmentVocabulary.ReportValuationCommentary)?.Value);
        Assert.Null(case5After.Field(AssessmentVocabulary.ReportValuationCommentaryText));
    }

    [Fact]
    public async Task RunVehicleHistoryCheckPersistsWhetherTheLatestCheckFoundAPreviousTotalLoss()
    {
        await using var harness = await Harness.CreateAsync();
        var outcome = await harness.AcceptAsync("experian-ptl-accept");
        var caseId = outcome.Identity.CaseId;
        var assessments = new EfCaseAssessmentStore(harness.Factory, harness.Clock);
        var caseData = new EfCaseDataStore(harness.Factory);

        var lease1 = await harness.AcquireLeaseAsync(caseId, 0, harness.EngineerActor, "experian-ptl-lease-1");
        var writeOffCheck = new RunVehicleHistoryCheck(
            [new FixedHistoryCheckProvider(VehicleHistoryCheckResult.Found([new("CAT N", "NOT STOLEN", new DateOnly(2025, 1, 10))]))],
            caseData,
            new SaveAssessment(assessments));
        await writeOffCheck.ExecuteAsync(
            new(caseId, lease1.Version, harness.EngineerActor, "experian-ptl-1", lease1.Token, "AB12CDE"),
            CancellationToken.None);

        var afterWriteOff = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(assessments).ExecuteAsync(caseId, CancellationToken.None));
        Assert.True(afterWriteOff.HistoryCheckPreviousTotalLoss);

        // Real Case page source (EfAssessmentWorkspaceSource) also projects the flag.
        var realWorkspace = Assert.IsType<AssessmentWorkspace>(
            await new GetAssessmentWorkspace(new EfAssessmentWorkspaceSource(harness.Factory))
                .ExecuteAsync(new(caseId, harness.EngineerActor), CancellationToken.None));
        Assert.True(realWorkspace.Assessment.HistoryCheckPreviousTotalLoss);

        // Changing the accepted registration clears the prior vehicle's write-off flag.
        var regLease = await harness.AcquireLeaseAsync(caseId, afterWriteOff.CaseVersion, harness.EngineerActor, "experian-ptl-reg-lease");
        await new EfCaseWorkspaceStore(harness.Factory, harness.Clock).SaveAsync(
            new SaveCaseWorkspaceRequest(caseId, regLease.Version, harness.EngineerActor, "experian-ptl-reg", null, regLease.Token)
            {
                Vehicle = new(
                    "CD34EFG",
                    null,
                    null,
                    new(42_000, CaseOdometerUnit.Miles, null),
                    new Dictionary<string, string?>(StringComparer.Ordinal))
            },
            CancellationToken.None);
        var afterRegChange = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(assessments).ExecuteAsync(caseId, CancellationToken.None));
        Assert.False(afterRegChange.HistoryCheckPreviousTotalLoss);

        var lease2 = await harness.AcquireLeaseAsync(caseId, afterRegChange.CaseVersion, harness.EngineerActor, "experian-ptl-lease-2");
        await writeOffCheck.ExecuteAsync(
            new(caseId, lease2.Version, harness.EngineerActor, "experian-ptl-2", lease2.Token, "CD34EFG"),
            CancellationToken.None);
        var afterSecondWriteOff = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(assessments).ExecuteAsync(caseId, CancellationToken.None));
        Assert.True(afterSecondWriteOff.HistoryCheckPreviousTotalLoss);

        var lease3 = await harness.AcquireLeaseAsync(caseId, afterSecondWriteOff.CaseVersion, harness.EngineerActor, "experian-ptl-lease-3");
        var cleanCheck = new RunVehicleHistoryCheck(
            [new FixedHistoryCheckProvider(VehicleHistoryCheckResult.Found([]))],
            caseData,
            new SaveAssessment(assessments));
        await cleanCheck.ExecuteAsync(
            new(caseId, lease3.Version, harness.EngineerActor, "experian-ptl-3", lease3.Token, "CD34EFG"),
            CancellationToken.None);

        var afterClean = Assert.IsType<CaseAssessmentProjection>(
            await new GetCaseAssessment(assessments).ExecuteAsync(caseId, CancellationToken.None));
        Assert.False(afterClean.HistoryCheckPreviousTotalLoss);
    }

    private sealed class FixedHistoryCheckProvider(VehicleHistoryCheckResult result) : IVehicleHistoryCheckProvider
    {
        public Task<VehicleHistoryCheckResult> CheckAsync(string registration, CancellationToken cancellationToken) =>
            Task.FromResult(result);
    }
}
