using Pegasus.Core.AiWork;
using Pegasus.Core.Assessment;
using Pegasus.Core.Cases;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Frozen repair specification versions (v28 P43) against SQL Server: the
/// numbering per specification, the unchanged-draft reuse, the acts that
/// always leave their own mark, and the round trip of a version's header
/// and lines.
/// </summary>
public sealed partial class AssessmentPersistenceIntegrationTests
{
    [Fact]
    public async Task RepairSpecificationVersionsAreNumberedAndReuseAnUnchangedDraft()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("spec-snapshot-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var save = new SaveEstimate(harness.RepairSpecifications, jobs);
        var snapshots = new EfRepairSpecificationSnapshotStore(harness.Factory, harness.Clock);
        var lines = new EstimateLineInput[]
        {
            new("new_part", null, "Door skin", null, 500m, false, "P-1", null, "official", null, Quantity: 1),
            new("repair", null, "Repair door", 4m, null, false, null, null, "judgement", null),
        };

        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "spec-snapshot-lease-1");
        var specification = await save.ExecuteAsync(
            new(caseId, lease.Version, engineer, "spec-snapshot-save-1", "Recorded the repairer's estimate.",
                lease.Token, null,
                new("Repairer", 80m, null, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
                lines, new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);

        var first = await snapshots.FreezeAsync(
            new(caseId, specification.SpecificationId, engineer, RepairSpecificationSnapshotKind.BeforeScaling, "Before scaling"),
            CancellationToken.None);
        Assert.Equal(1, first.Number);
        Assert.Equal(2, first.Lines.Count);
        Assert.Equal(80m, first.Details.BaseHourlyRate);
        Assert.Equal(EstimateTotals.Compute(specification).Printed.Gross, first.Gross);
        Assert.False(first.SentOnReport);

        // Restore is an explicit act: even unchanged content gets its own mark.
        var again = await snapshots.FreezeAsync(
            new(caseId, specification.SpecificationId, engineer, RepairSpecificationSnapshotKind.BeforeRestore, "Before a restore"),
            CancellationToken.None);
        Assert.NotEqual(first.Id, again.Id);
        Assert.Equal(2, again.Number);

        // Scaled leaves its own version. Sent requires observed mail evidence.
        var scaled = await snapshots.FreezeAsync(
            new(caseId, specification.SpecificationId, engineer, RepairSpecificationSnapshotKind.Scaled, "Scaled: nothing moved"),
            CancellationToken.None);
        Assert.Equal(3, scaled.Number);
        await Assert.ThrowsAsync<InvalidOperationException>(() => snapshots.FreezeAsync(
            new(caseId, specification.SpecificationId, engineer, RepairSpecificationSnapshotKind.Sent, "As sent on the report"),
            CancellationToken.None));

        // A changed draft freezes a version of its own.
        var editLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "spec-snapshot-lease-2");
        await save.ExecuteAsync(
            new(caseId, editLease.Version, engineer, "spec-snapshot-save-2", "Repriced at the agreed rate.",
                editLease.Token, specification.SpecificationId,
                specification.Details with { LabourRate = 55m }, lines, specification.Source),
            CancellationToken.None);
        var repriced = await snapshots.FreezeAsync(
            new(caseId, specification.SpecificationId, engineer, RepairSpecificationSnapshotKind.BeforeScaling, "Before scaling"),
            CancellationToken.None);
        Assert.Equal(4, repriced.Number);
        Assert.Equal(55m, repriced.Details.BaseHourlyRate);

        var listed = await snapshots.ListAsync(caseId, specification.SpecificationId, CancellationToken.None);
        Assert.Equal([1, 2, 3, 4], listed.Select(version => version.Number));
        var read = Assert.Single(listed, version => version.Id == repriced.Id);
        Assert.Equal(repriced.Origin, read.Origin);
        Assert.Equal("Door skin", read.Lines[0].Description);
    }

    /// <summary>
    /// The Case page lists every specification's versions in one read: one
    /// command for any number of specifications, none for none, and for each
    /// specification the rows <c>ListAsync</c> returns.
    /// </summary>
    [Fact]
    public async Task ListingSeveralSpecificationsReadsTheirVersionsInOneCommand()
    {
        var counter = new SqlStatementCounter();
        await using var harness = await Harness.CreateAsync(shared, counter);
        var caseId = (await harness.AcceptAsync("spec-snapshot-batch-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var workspace = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);
        var snapshots = new EfRepairSpecificationSnapshotStore(harness.Factory, harness.Clock);
        var caseVersion = 0L;

        // Each Case Save of a new typed spec adds one more to the Case.
        async Task<Guid> AddSpecificationAsync(string name)
        {
            var lease = await harness.AcquireLeaseAsync(caseId, caseVersion, engineer, $"{name}-lease");
            var saved = await workspace.SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, engineer, $"{name}-save", null, lease.Token)
                {
                    Estimate = new(null, new(name, 40m, 0m, 20m),
                        [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)]),
                },
                CancellationToken.None);
            caseVersion = saved.Version;
            return Assert.IsType<RepairSpecificationVersion>(saved.Estimate).SpecificationId;
        }

        Task<RepairSpecificationSnapshot> FreezeAsync(Guid specificationId, RepairSpecificationSnapshotKind kind) =>
            snapshots.FreezeAsync(new(caseId, specificationId, engineer, kind, kind.ToString()), CancellationToken.None);

        var first = await AddSpecificationAsync("Repairer");
        var second = await AddSpecificationAsync("Engineer");
        var unlisted = await AddSpecificationAsync("Unlisted");
        await FreezeAsync(first, RepairSpecificationSnapshotKind.BeforeScaling);
        await FreezeAsync(first, RepairSpecificationSnapshotKind.BeforeRestore);
        await FreezeAsync(second, RepairSpecificationSnapshotKind.BeforeScaling);
        await FreezeAsync(unlisted, RepairSpecificationSnapshotKind.BeforeScaling);

        counter.Reset();
        var listed = await snapshots.ListForSpecificationsAsync(caseId, [first, second], CancellationToken.None);

        Assert.Equal(1, counter.ReaderCount);
        Assert.Equal([1, 2], listed.Where(item => item.SpecificationId == first).Select(item => item.Number));
        Assert.Equal([1], listed.Where(item => item.SpecificationId == second).Select(item => item.Number));
        Assert.Equal(3, listed.Count);
        // By specification, then number.
        Assert.Equal(
            listed.GroupBy(item => item.SpecificationId).SelectMany(group => group.OrderBy(item => item.Number)).Select(item => item.Id),
            listed.Select(item => item.Id));
        foreach (var specificationId in new[] { first, second })
        {
            var single = await snapshots.ListAsync(caseId, specificationId, CancellationToken.None);
            Assert.Equal(
                single.Select(item => (item.Id, item.Number, item.Kind, item.Origin, item.Gross, item.Details.Name, item.Lines.Count)),
                listed.Where(item => item.SpecificationId == specificationId)
                    .Select(item => (item.Id, item.Number, item.Kind, item.Origin, item.Gross, item.Details.Name, item.Lines.Count)));
        }

        // A specification of another Case, or none at all, yields nothing.
        Assert.Empty(await snapshots.ListForSpecificationsAsync(Guid.NewGuid(), [first, second], CancellationToken.None));
        Assert.Empty(await snapshots.ListForSpecificationsAsync(caseId, [Guid.NewGuid()], CancellationToken.None));
        counter.Reset();
        Assert.Empty(await snapshots.ListForSpecificationsAsync(caseId, [], CancellationToken.None));
        Assert.Equal(0, counter.ReaderCount);
    }

    /// <summary>
    /// One version of the named specification is one command, and null for a
    /// version of another specification, of another Case or that is not there.
    /// The scalar summary of a specification's versions is one command and
    /// carries the columns the list returns, by number.
    /// </summary>
    [Fact]
    public async Task OneVersionAndTheScalarSummaryAreEachOneCommandAndAgreeWithTheList()
    {
        var counter = new SqlStatementCounter();
        await using var harness = await Harness.CreateAsync(counter);
        var caseId = (await harness.AcceptAsync("spec-snapshot-one-version")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var workspace = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);
        var snapshots = new EfRepairSpecificationSnapshotStore(harness.Factory, harness.Clock);
        var caseVersion = 0L;

        async Task<Guid> AddSpecificationAsync(string name)
        {
            var lease = await harness.AcquireLeaseAsync(caseId, caseVersion, engineer, $"{name}-lease");
            var saved = await workspace.SaveAsync(
                new SaveCaseWorkspaceRequest(caseId, lease.Version, engineer, $"{name}-save", null, lease.Token)
                {
                    Estimate = new(null, new(name, 40m, 0m, 20m),
                        [new("repair", null, "Repair door", 2m, null, false, null, null, "judgement", null)]),
                },
                CancellationToken.None);
            caseVersion = saved.Version;
            return Assert.IsType<RepairSpecificationVersion>(saved.Estimate).SpecificationId;
        }

        Task<RepairSpecificationSnapshot> FreezeAsync(Guid specificationId, RepairSpecificationSnapshotKind kind) =>
            snapshots.FreezeAsync(new(caseId, specificationId, engineer, kind, kind.ToString()), CancellationToken.None);

        var first = await AddSpecificationAsync("Repairer");
        var second = await AddSpecificationAsync("Engineer");
        await FreezeAsync(first, RepairSpecificationSnapshotKind.BeforeScaling);
        await FreezeAsync(first, RepairSpecificationSnapshotKind.BeforeRestore);
        var elsewhere = await FreezeAsync(second, RepairSpecificationSnapshotKind.BeforeScaling);
        var listed = await snapshots.ListAsync(caseId, first, CancellationToken.None);

        counter.Reset();
        var summaries = await snapshots.ListSummariesAsync(caseId, first, CancellationToken.None);

        Assert.Equal(1, counter.ReaderCount);
        Assert.Equal(
            listed.Select(item => (item.Id, item.Number, item.Kind, item.CreatedAtUtc, item.Gross)),
            summaries.Select(item => (item.Id, item.Number, item.Kind, item.CreatedAtUtc, item.Gross)));
        Assert.Empty(await snapshots.ListSummariesAsync(Guid.NewGuid(), first, CancellationToken.None));

        counter.Reset();
        var one = await snapshots.GetAsync(caseId, first, listed[1].Id, CancellationToken.None);

        Assert.Equal(1, counter.ReaderCount);
        Assert.NotNull(one);
        Assert.Equal(
            (listed[1].Id, listed[1].Number, listed[1].Kind, listed[1].Origin, listed[1].Gross, listed[1].Details.Name, listed[1].Lines.Count),
            (one.Id, one.Number, one.Kind, one.Origin, one.Gross, one.Details.Name, one.Lines.Count));
        // The specification filter stays: another specification's version is not found under this one.
        Assert.Null(await snapshots.GetAsync(caseId, first, elsewhere.Id, CancellationToken.None));
        Assert.Null(await snapshots.GetAsync(Guid.NewGuid(), first, listed[1].Id, CancellationToken.None));
        Assert.Null(await snapshots.GetAsync(caseId, first, Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task RestoreIsAtomicAndRecordsTheBeforeAndRestoredVersions()
    {
        await using var harness = await Harness.CreateAsync(shared);
        var caseId = (await harness.AcceptAsync("spec-restore-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var save = new SaveEstimate(harness.RepairSpecifications, jobs);
        var snapshots = new EfRepairSpecificationSnapshotStore(harness.Factory, harness.Clock);
        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "spec-restore-save-lease");
        var specification = await save.ExecuteAsync(
            new(
                caseId,
                lease.Version,
                engineer,
                "spec-restore-save",
                "Recorded the repairer's estimate.",
                lease.Token,
                null,
                new("Repairer", 80m, null, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
                [new("new_part", null, "Door skin", null, 500m, false, "P-1", null, "official", null, Quantity: 1)],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        var version = await snapshots.FreezeAsync(
            new(caseId, specification.SpecificationId, engineer, RepairSpecificationSnapshotKind.Imported, "Initial import"),
            CancellationToken.None);
        await using (var changed = await harness.Factory.CreateDbContextAsync())
        {
            var row = await changed.CaseRepairSpecifications.SingleAsync(item => item.Id == specification.SpecificationId);
            row.SupplementaryOfSnapshotId = Guid.NewGuid();
            row.SupplementaryReason = "estimate";
            row.SupplementaryExplainOnReport = true;
            row.SupplementaryStatement = "Later supplementary wording.";
            await changed.SaveChangesAsync();
        }
        var metadataOnly = await snapshots.FreezeAsync(
            new(caseId, specification.SpecificationId, engineer, RepairSpecificationSnapshotKind.Imported, "Supplementary changed"),
            CancellationToken.None);
        Assert.NotEqual(version.Id, metadataOnly.Id);
        Assert.Equal("Later supplementary wording.", metadataOnly.Supplementary?.Statement);
        var restore = new RestoreRepairSpecificationSnapshot(harness.RepairSpecifications);

        // The estimate save ended the lease it was made under.
        await Assert.ThrowsAsync<CaseEditLeaseExpiredException>(() =>
            restore.ExecuteAsync(
                new(caseId, lease.Version, engineer, "spec-restore-stale", lease.Token, specification.SpecificationId, version.Id),
                CancellationToken.None));
        Assert.Equal(2, (await snapshots.ListAsync(caseId, specification.SpecificationId, CancellationToken.None)).Count);

        var restoreLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "spec-restore-lease");
        await restore.ExecuteAsync(
            new(caseId, restoreLease.Version, engineer, "spec-restore", restoreLease.Token, specification.SpecificationId, version.Id),
            CancellationToken.None);

        var versions = await snapshots.ListAsync(caseId, specification.SpecificationId, CancellationToken.None);
        Assert.Equal(
            [
                RepairSpecificationSnapshotKind.Imported,
                RepairSpecificationSnapshotKind.Imported,
                RepairSpecificationSnapshotKind.BeforeRestore,
                RepairSpecificationSnapshotKind.Restored,
            ],
            versions.Select(item => item.Kind));
        Assert.Contains("Restored from v1", versions[^1].Origin, StringComparison.Ordinal);
        Assert.Null(versions[^1].Supplementary);
        Assert.Null((await harness.RepairSpecifications.GetVersionAsync(
            caseId, specification.SpecificationId, CancellationToken.None))?.Supplementary);
    }

    /// <summary>
    /// The Engineer's Apply and Remove scaling through the real store: the
    /// draft is frozen, the scaled figures are persisted, and removing the
    /// scaling puts the specification back exactly as it stood.
    /// </summary>
    [Fact]
    public async Task ScalingARepairSpecificationIsFrozenAndReversible()
    {
        // A database of its own: it changes the labour rate cards every Case prices from.
        await using var harness = await Harness.CreateAsync();
        var caseId = (await harness.AcceptAsync("spec-scale-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var jobs = new EfAiJobStore(harness.Factory, harness.Clock);
        var save = new SaveEstimate(harness.RepairSpecifications, jobs);
        var snapshots = new EfRepairSpecificationSnapshotStore(harness.Factory, harness.Clock);
        var rateCards = new EfLabourRateCardStore(harness.Factory, harness.Clock, new MemoryCache(new MemoryCacheOptions()));
        var standard = LabourRateCardAdministration.ForNewSpecification(await rateCards.ListAsync(CancellationToken.None))!;
        var rateCard = await rateCards.SaveAsync(
            new(standard.Id, 80m, standard.Version,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                "Set scaling rate", "spec-scale-rate-set"),
            CancellationToken.None);

        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "spec-scale-lease-1");
        var specification = await save.ExecuteAsync(
            new(caseId, lease.Version, engineer, "spec-scale-save", "Recorded the repairer's estimate.",
                lease.Token, null,
                new("Repairer", 80m, null, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
                [
                    new("new_part", null, "Door skin", null, 500m, false, "P-1", null, "official", null, Quantity: 1),
                    new("repair", null, "Repair door", 4m, null, false, null, null, "judgement", null),
                ],
                new(RepairSpecificationSourceRoute.Manual, null, null, null))
            {
                SelectedRateCardId = rateCard.Id,
                SelectedRateCardVersion = rateCard.Version,
            },
            CancellationToken.None);
        var before = EstimateTotals.Compute(specification).Printed.Gross;

        // The Engineer's Value is adopted through the Case save: a Glass's
        // card with the Case's own mileage, then the calculation, whose
        // proposal is the guide retail, so the Engineer's Value is £5,000.
        var workspace = new EfCaseWorkspaceStore(harness.Factory, harness.Clock);
        var guideLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "spec-scale-guide-lease");
        await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                guideLease.Version,
                engineer,
                "spec-scale-guide",
                null,
                guideLease.Token)
            {
                Vehicle = new(
                    // The extracted registration as the page shows it: an
                    // emptied box would record a clear.
                    "AB12 CDE",
                    null,
                    null,
                    new(42_000, CaseOdometerUnit.Miles, null),
                    new Dictionary<string, string?>(StringComparer.Ordinal)),
                Valuation = new(
                [
                    new(
                        ValuationSource.Glasses,
                        new DateOnly(2031, 5, 8),
                        new TimeOnly(9, 0),
                        42000,
                        5000m,
                        3000m,
                        new DateOnly(2031, 5, 1))
                ])
            },
            CancellationToken.None);
        var guideId = Assert.Single(await harness.Valuations.ListForCaseAsync(
            caseId,
            CaseWorkSelector.Current,
            CancellationToken.None)).ValuationId;
        var valueLease = await harness.AcquireLeaseAsync(caseId, 2, engineer, "spec-scale-value-lease");
        await workspace.SaveAsync(
            new SaveCaseWorkspaceRequest(
                caseId,
                valueLease.Version,
                engineer,
                "spec-scale-value",
                null,
                valueLease.Token)
            {
                // The Save records the Engineer's Value the calculation
                // filled, beside the calculation that says where it came
                // from; the report's Retail and Trade follow the card.
                Valuation = new(
                    [],
                    new ValuationCalculationSelection(guideId, false, null, [], 0m),
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        [AssessmentVocabulary.ValueEngineer] = "5000.00"
                    })
            },
            CancellationToken.None);

        var scaleLease = await harness.AcquireLeaseAsync(caseId, 3, engineer, "spec-scale-lease-2");
        var assessment = new EfCaseAssessmentStore(harness.Factory, harness.Clock);
        // Apply scales the saved spec (one Save, 23 September 2026).
        var scaled = await new ScaleRepairSpecification(assessment, harness.RepairSpecifications).ExecuteAsync(
            new(
                caseId,
                scaleLease.Version,
                engineer,
                "spec-scale-apply",
                scaleLease.Token,
                specification.SpecificationId,
                // The spec is about £984 against a £5,000 Engineer's Value, so a
                // 45% target sits above it and scaling would have nothing to do.
                // 15% asks for a real reduction, which is what this test proves.
                15m,
                ScalingFloors.Default),
            CancellationToken.None);

        Assert.True(EstimateTotals.Compute(scaled).Printed.Gross < before);
        Assert.True(scaled.Details.BaseHourlyRate < 80m);
        Assert.Null(scaled.Details.Rate);
        // Hours never move.
        Assert.Equal(4m, scaled.Lines.Single(line => line.Type == "repair").WorkUnits);
        var versions = await snapshots.ListAsync(caseId, specification.SpecificationId, CancellationToken.None);
        Assert.Equal(
            [RepairSpecificationSnapshotKind.BeforeScaling, RepairSpecificationSnapshotKind.Scaled],
            versions.Select(version => version.Kind));
        Assert.Equal(new EstimateRateSnapshot(rateCard.Id, rateCard.Version, 80m), versions[0].Details.Rate);
        Assert.Null(versions[1].Details.Rate);
        Assert.Contains("Repair spec scaled:", versions[1].Origin, StringComparison.Ordinal);
        var restoreLease = await harness.AcquireLeaseAsync(caseId, 4, engineer, "spec-scale-restore-lease");
        await new RestoreRepairSpecificationSnapshot(harness.RepairSpecifications).ExecuteAsync(
            new(caseId, restoreLease.Version, engineer, "spec-scale-restore",
                restoreLease.Token, specification.SpecificationId, versions[1].Id),
            CancellationToken.None);
        var afterRestore = await snapshots.ListAsync(caseId, specification.SpecificationId, CancellationToken.None);
        Assert.Equal([1, 2, 3, 4], afterRestore.Select(version => version.Number));
        Assert.Equal(RepairSpecificationSnapshotKind.Restored, afterRestore[^1].Kind);

        var removeLease = await harness.AcquireLeaseAsync(caseId, 5, engineer, "spec-scale-lease-3");
        var removal = new RemoveRepairSpecificationScalingRequest(
            caseId, removeLease.Version, engineer, "spec-scale-remove", removeLease.Token, specification.SpecificationId);
        var restored = await new RemoveRepairSpecificationScaling(harness.RepairSpecifications).ExecuteAsync(
            removal, CancellationToken.None);

        Assert.Equal(80m, restored.Details.BaseHourlyRate);
        Assert.Equal(new EstimateRateSnapshot(rateCard.Id, rateCard.Version, 80m), restored.Details.Rate);
        Assert.Equal(500m, restored.Lines.Single(line => line.Type == "new_part").Price);
        Assert.Equal(before, EstimateTotals.Compute(restored).Printed.Gross);
        var versionsAfterRemoval = await snapshots.ListAsync(caseId, specification.SpecificationId, CancellationToken.None);
        Assert.Equal(RepairSpecificationSnapshotKind.ScalingRemoved, versionsAfterRemoval[^1].Kind);
        Assert.Equal(5, versionsAfterRemoval[^1].Number);
        var replay = await new RemoveRepairSpecificationScaling(harness.RepairSpecifications).ExecuteAsync(
            removal, CancellationToken.None);
        Assert.Equal(restored.SpecificationId, replay.SpecificationId);
        Assert.Equal(5, (await snapshots.ListAsync(caseId, specification.SpecificationId, CancellationToken.None)).Count);

        var laterEditLease = await harness.AcquireLeaseAsync(caseId, 6, engineer, "spec-scale-lease-4");
        var later = await save.ExecuteAsync(
            new(caseId, laterEditLease.Version, engineer, "spec-scale-later-edit", "Revised after scaling removal.",
                laterEditLease.Token, specification.SpecificationId,
                restored.Details with { LabourRate = 72m },
                restored.Lines.Select(RepairSpecificationScaling.ToInput).ToArray(),
                restored.Source,
                ExistingLineIds: restored.Lines.Select(line => (Guid?)line.Id).ToArray()),
            CancellationToken.None);
        Assert.Equal(72m, later.Details.BaseHourlyRate);

        var secondRemovalLease = await harness.AcquireLeaseAsync(caseId, 7, engineer, "spec-scale-lease-5");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new RemoveRepairSpecificationScaling(harness.RepairSpecifications).ExecuteAsync(
                new(caseId, secondRemovalLease.Version, engineer, "spec-scale-remove-again", secondRemovalLease.Token, specification.SpecificationId),
                CancellationToken.None));
    }

    /// <summary>
    /// A version frozen before Registered became the default can say Unknown;
    /// the live row it restores to records Registered, hand-picked categories
    /// kept, and the frozen version still says what it was frozen as.
    /// </summary>
    [Theory]
    [InlineData("plain", false)]
    [InlineData("handpicked", true)]
    public async Task RestoringAVersionFrozenAsUnknownRecordsRegistered(string variant, bool handPickedParts)
    {
        await using var harness = await Harness.CreateAsync();
        var caseId = (await harness.AcceptAsync($"spec-restore-unknown-{variant}")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var save = new SaveEstimate(harness.RepairSpecifications, new EfAiJobStore(harness.Factory, harness.Clock));
        var snapshots = new EfRepairSpecificationSnapshotStore(harness.Factory, harness.Clock);
        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, $"spec-restore-unknown-lease-{variant}");
        var specification = await save.ExecuteAsync(
            new(caseId, lease.Version, engineer, $"spec-restore-unknown-save-{variant}", "Recorded the estimate.",
                lease.Token, null,
                new("Repairer", 80m, null, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
                [new("new_part", null, "Door skin", null, 500m, false, "P-1", null, "official", null, Quantity: 1)],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        await SetLiveVatAsync(harness, specification.SpecificationId, "Unknown", handPickedParts);
        var unknownVersion = await snapshots.FreezeAsync(
            new(caseId, specification.SpecificationId, engineer, RepairSpecificationSnapshotKind.Imported, "Frozen as Unknown"),
            CancellationToken.None);
        await SetLiveVatAsync(harness, specification.SpecificationId, "NotRegistered", false);

        var restoreLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, $"spec-restore-unknown-restore-lease-{variant}");
        var restored = await new RestoreRepairSpecificationSnapshot(harness.RepairSpecifications).ExecuteAsync(
            new(caseId, restoreLease.Version, engineer, $"spec-restore-unknown-restore-{variant}",
                restoreLease.Token, specification.SpecificationId, unknownVersion.Id),
            CancellationToken.None);

        Assert.Equal(RepairerVatStatus.Registered, restored.Details.VatPolicy.RepairerStatus);
        await AssertLiveRegisteredAsync(harness, specification.SpecificationId, handPickedParts);
        await AssertFrozenAsUnknownAsync(harness, unknownVersion.Id);
    }

    /// <summary>
    /// Scale freezes the live row as it stands, here Unknown, and writes the
    /// scaled figures as Registered; Remove scaling restores the version
    /// frozen as Unknown and it comes back as Registered.
    /// </summary>
    [Fact]
    public async Task RemovingScalingFromAVersionFrozenAsUnknownRecordsRegistered()
    {
        await using var harness = await Harness.CreateAsync();
        var caseId = (await harness.AcceptAsync("spec-scale-unknown-case")).Identity.CaseId;
        var engineer = harness.EngineerActor;
        var save = new SaveEstimate(harness.RepairSpecifications, new EfAiJobStore(harness.Factory, harness.Clock));
        var snapshots = new EfRepairSpecificationSnapshotStore(harness.Factory, harness.Clock);
        var lease = await harness.AcquireLeaseAsync(caseId, 0, engineer, "spec-scale-unknown-lease-1");
        var specification = await save.ExecuteAsync(
            new(caseId, lease.Version, engineer, "spec-scale-unknown-save", "Recorded the estimate.",
                lease.Token, null,
                new("Repairer", 80m, null, 20m, Vat: EstimateVatPolicy.For(RepairerVatStatus.Registered)),
                [
                    new("new_part", null, "Door skin", null, 500m, false, "P-1", null, "official", null, Quantity: 1),
                    new("repair", null, "Repair door", 4m, null, false, null, null, "judgement", null),
                ],
                new(RepairSpecificationSourceRoute.Manual, null, null, null)),
            CancellationToken.None);
        await SetLiveVatAsync(harness, specification.SpecificationId, "Unknown", true);

        // The store scales the live row as it stands (the act only reads the
        // Engineer's Value, which this test supplies): Scale freezes the
        // Unknown row as BeforeScaling through the real Freeze, then writes
        // the scaled figures through ApplyDetails.
        var scaleLease = await harness.AcquireLeaseAsync(caseId, 1, engineer, "spec-scale-unknown-lease-2");
        var scaled = await harness.RepairSpecifications.ScaleAsync(
            new(caseId, scaleLease.Version, engineer, "spec-scale-unknown-apply", scaleLease.Token,
                specification.SpecificationId, 15m, ScalingFloors.Default, 5000m),
            CancellationToken.None);

        Assert.Equal(RepairerVatStatus.Registered, scaled.Details.VatPolicy.RepairerStatus);
        await AssertLiveRegisteredAsync(harness, specification.SpecificationId, true);
        var versions = await snapshots.ListAsync(caseId, specification.SpecificationId, CancellationToken.None);
        Assert.Equal(
            [RepairSpecificationSnapshotKind.BeforeScaling, RepairSpecificationSnapshotKind.Scaled],
            versions.Select(version => version.Kind));
        await AssertFrozenAsUnknownAsync(harness, versions[0].Id);

        var removeLease = await harness.AcquireLeaseAsync(caseId, 2, engineer, "spec-scale-unknown-lease-3");
        var restored = await new RemoveRepairSpecificationScaling(harness.RepairSpecifications).ExecuteAsync(
            new(caseId, removeLease.Version, engineer, "spec-scale-unknown-remove", removeLease.Token, specification.SpecificationId),
            CancellationToken.None);

        Assert.Equal(RepairerVatStatus.Registered, restored.Details.VatPolicy.RepairerStatus);
        await AssertLiveRegisteredAsync(harness, specification.SpecificationId, true);
        await AssertFrozenAsUnknownAsync(harness, versions[0].Id);
    }

    /// <summary>The live row's status, and the four category flags: Parts only when hand-picked, else none.</summary>
    private static async Task SetLiveVatAsync(Harness harness, Guid specificationId, string status, bool handPickedParts)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        var row = await context.CaseRepairSpecifications.SingleAsync(item => item.Id == specificationId);
        row.RepairerVatStatus = status;
        row.LabourVatApplicable = handPickedParts ? false : (bool?)null;
        row.PartsVatApplicable = handPickedParts ? true : (bool?)null;
        row.MaterialsVatApplicable = handPickedParts ? false : (bool?)null;
        row.SpecialistVatApplicable = handPickedParts ? false : (bool?)null;
        await context.SaveChangesAsync();
    }

    private static async Task AssertLiveRegisteredAsync(Harness harness, Guid specificationId, bool handPickedParts)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        var row = await context.CaseRepairSpecifications.AsNoTracking().SingleAsync(item => item.Id == specificationId);
        Assert.Equal("Registered", row.RepairerVatStatus);
        Assert.Equal(handPickedParts ? false : (bool?)null, row.LabourVatApplicable);
        Assert.Equal(handPickedParts ? true : (bool?)null, row.PartsVatApplicable);
        Assert.Equal(handPickedParts ? false : (bool?)null, row.MaterialsVatApplicable);
        Assert.Equal(handPickedParts ? false : (bool?)null, row.SpecialistVatApplicable);
    }

    private static async Task AssertFrozenAsUnknownAsync(Harness harness, Guid snapshotId)
    {
        await using var context = await harness.Factory.CreateDbContextAsync();
        var json = await context.CaseRepairSpecificationSnapshots.AsNoTracking()
            .Where(item => item.Id == snapshotId)
            .Select(item => item.DetailsJson)
            .SingleAsync();
        Assert.Contains("\"RepairerStatus\":0,", json, StringComparison.Ordinal);
    }
}
