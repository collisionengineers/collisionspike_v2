using Pegasus.Core.Cases;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Tests.Assessment;

public sealed class ValuationCalculationTests
{
    private static readonly DateTimeOffset Now = new(2030, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly Guid CaseId = Guid.NewGuid();
    private static readonly Guid GuideId = Guid.NewGuid();
    private static readonly Guid TowBarId = Guid.Parse("00000000-0000-4000-8000-00000000f001");
    private static readonly Guid DecalsId = Guid.Parse("00000000-0000-4000-8000-00000000f003");
    private static readonly ActionActor Engineer =
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Engineer]);
    private static readonly ActionActor Administrator =
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
    private static readonly ActionActor User =
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    private static readonly ValuationPreset TowBar =
        new(TowBarId, "Tow bar", 300m, true, 1, "system:v1-foundation", Now);
    private static readonly ValuationPreset Decals =
        new(DecalsId, "Decals", 500m, true, 1, "system:v1-foundation", Now);

    /// <summary>
    /// The worked example the business gave: £3,100 guide retail, commercial
    /// VAT, a 20% prior total loss, a £300 addition and a £100 condition
    /// deduction come to £3,176, printed to the penny.
    /// </summary>
    [Fact]
    public void TheWorkedExampleCalculatesAndPrintsAsTheBusinessStatesIt()
    {
        var calculation = ValuationCalculationPolicy.Calculate(
            Input(
                3100m,
                commercialVat: true,
                priorTotalLoss: 0.20m,
                additions: [Addition(TowBar, 300m)],
                conditionDeduction: 100m));

        Assert.Equal(3100m, calculation.GuideRetailValue);
        Assert.True(calculation.CommercialVatApplied);
        Assert.Equal(620m, calculation.CommercialVatAmount);
        Assert.Equal(3720m, calculation.ValueIncludingVat);
        Assert.Equal(0.20m, calculation.PriorTotalLossPercentage);
        Assert.Equal(744m, calculation.PriorTotalLossAmount);
        Assert.Equal(300m, calculation.AdditionsTotal);
        Assert.Equal(100m, calculation.ConditionDeduction);
        Assert.Equal(3176m, calculation.Proposal);
        Assert.Equal("£3,176.00", ValuationCalculationPolicy.FormatMoney(calculation.Proposal));
        Assert.Equal("£3,100.00", ValuationCalculationPolicy.FormatMoney(3100m));
        Assert.Equal("£0.00", ValuationCalculationPolicy.FormatMoney(0m));
    }

    /// <summary>
    /// Every step rounds to whole pounds away from zero, and it rounds where
    /// the business rounds: the VAT, the prior-loss reduction and the
    /// proposal are each rounded on their own, never once at the end.
    /// </summary>
    [Theory]
    // VAT midpoint: 20% of 12.50 is 2.50, which rounds away from zero to 3.
    [InlineData(12.5, true, null, 3, 15.5, 0, 16)]
    // VAT non-midpoint: 20% of 12.49 is 2.498, which rounds down to 2.
    [InlineData(12.49, true, null, 2, 14.49, 0, 14)]
    // Prior-loss midpoint: 10% of 105 is 10.50, which rounds up to 11.
    [InlineData(105, false, 0.10, 0, 105, 11, 94)]
    // Prior-loss non-midpoint: 10% of 104 is 10.40, which rounds down to 10.
    [InlineData(104, false, 0.10, 0, 104, 10, 94)]
    // Proposal midpoint: 100.50 rounds up to 101.
    [InlineData(100.5, false, null, 0, 100.5, 0, 101)]
    // Proposal non-midpoint: 100.49 rounds down to 100.
    [InlineData(100.49, false, null, 0, 100.49, 0, 100)]
    public void EveryStepRoundsToWholePoundsAwayFromZero(
        double guideRetail,
        bool commercialVat,
        double? priorTotalLoss,
        double expectedVat,
        double expectedIncludingVat,
        double expectedPriorLoss,
        double expectedProposal)
    {
        var calculation = ValuationCalculationPolicy.Calculate(
            Input(
                (decimal)guideRetail,
                commercialVat,
                priorTotalLoss is null ? null : (decimal)priorTotalLoss.Value));

        Assert.Equal((decimal)expectedVat, calculation.CommercialVatAmount);
        Assert.Equal((decimal)expectedIncludingVat, calculation.ValueIncludingVat);
        Assert.Equal((decimal)expectedPriorLoss, calculation.PriorTotalLossAmount);
        Assert.Equal((decimal)expectedProposal, calculation.Proposal);
    }

    [Fact]
    public void APriorTotalLossIsTenOrTwentyPercentAndNothingElse()
    {
        Assert.Equal([0.10m, 0.20m], ValuationCalculationPolicy.PriorTotalLossPercentages);
        Assert.Equal(
            1000m,
            ValuationCalculationPolicy.Calculate(Input(10000m, priorTotalLoss: 0.10m))
                .PriorTotalLossAmount);
        Assert.Equal(
            2000m,
            ValuationCalculationPolicy.Calculate(Input(10000m, priorTotalLoss: 0.20m))
                .PriorTotalLossAmount);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ValuationCalculationPolicy.Calculate(Input(10000m, priorTotalLoss: 0.15m)));
    }

    /// <summary>
    /// A guide card without a retail figure is not a basis: there is nothing
    /// to calculate from, so the calculator refuses rather than treating the
    /// gap as zero.
    /// </summary>
    [Fact]
    public void AGuideCardWithoutARetailValueIsNotABasis()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ValuationCalculationPolicy.Calculate(Input(0m)));
        Assert.Throws<InvalidOperationException>(() =>
            ValuationCalculationPolicy.Calculate(Input(-1m)));
    }

    /// <summary>
    /// A VAT-registered claimant reclaims the VAT, so there was never a
    /// commercial addition to make: the flag is cleared rather than refused,
    /// and the recorded snapshot says it was not applied.
    /// </summary>
    [Fact]
    public void AVatRegisteredClaimantClearsCommercialVat()
    {
        var calculation = ValuationCalculationPolicy.Calculate(
            Input(3100m, commercialVat: true, claimantVatRegistered: true));

        Assert.False(calculation.CommercialVatApplied);
        Assert.Equal(0m, calculation.CommercialVatAmount);
        Assert.Equal(3100m, calculation.ValueIncludingVat);
        Assert.Equal(3100m, calculation.Proposal);
    }

    [Fact]
    public void NegativeAdditionsDeductionsAndProposalsAreAllRefused()
    {
        Assert.Throws<ArgumentException>(() =>
            ValuationCalculationPolicy.Calculate(Input(3100m, conditionDeduction: -1m)));
        Assert.Throws<ArgumentException>(() =>
            ValuationCalculationPolicy.Calculate(
                Input(3100m, additions: [Addition(TowBar, -1m)])));
        Assert.Throws<InvalidOperationException>(() =>
            ValuationCalculationPolicy.Calculate(Input(3100m, conditionDeduction: 3101m)));
    }

    /// <summary>
    /// The maintained label and suggestion come from the preset record, not
    /// from the form, and the Engineer's own amount rides beside them: the
    /// snapshot therefore says both what was suggested and what was chosen.
    /// </summary>
    [Fact]
    public void SelectingAPresetCopiesItsLabelAndSuggestionAndKeepsTheChosenAmount()
    {
        var input = ValuationCalculationPolicy.Resolve(
            Selection(additions: [new(TowBarId, 1, "Tampered label", 450m)]),
            Basis(3100m));

        var addition = Assert.Single(input.Additions);
        Assert.Equal(TowBarId, addition.PresetId);
        Assert.Equal(1, addition.PresetVersion);
        Assert.Equal("Tow bar", addition.Label);
        Assert.Equal(300m, addition.SuggestedAmount);
        Assert.Equal(450m, addition.Amount);
    }

    [Fact]
    public void ACustomAdditionCarriesItsOwnLabelAndNoSuggestion()
    {
        var input = ValuationCalculationPolicy.Resolve(
            Selection(additions: [new(Guid.Empty, 0, "  Roof rack  ", 75m)]),
            Basis(3100m));

        var addition = Assert.Single(input.Additions);
        Assert.Equal(Guid.Empty, addition.PresetId);
        Assert.Equal("Roof rack", addition.Label);
        Assert.Null(addition.SuggestedAmount);
        Assert.Equal(75m, addition.Amount);

        Assert.Throws<ArgumentException>(() =>
            ValuationCalculationPolicy.ValidateSelection(
                Selection(additions: [new(Guid.Empty, 0, "   ", 75m)]),
                "selection"));
    }

    /// <summary>
    /// A disabled preset stays readable wherever history names it, but it can
    /// never be selected onto a new calculation.
    /// </summary>
    [Fact]
    public void ADisabledPresetCannotBeSelectedAgain()
    {
        var exception = Assert.Throws<ValuationPresetException>(() =>
            ValuationCalculationPolicy.Resolve(
                Selection(additions: [new(DecalsId, 1, null, 500m)]),
                Basis(3100m, presets: [TowBar, Decals with { Active = false }])));

        Assert.Equal(ValuationPresetError.NotSelectable, exception.Error);
    }

    /// <summary>
    /// A removed preset is refused exactly as a disabled one is: it has left
    /// the maintained list, and the basis carries every row precisely so the
    /// refusal is made here rather than by the query.
    /// </summary>
    [Fact]
    public void ARemovedPresetCannotBeSelectedAgain()
    {
        var exception = Assert.Throws<ValuationPresetException>(() =>
            ValuationCalculationPolicy.Resolve(
                Selection(additions: [new(DecalsId, 1, null, 500m)]),
                Basis(3100m, presets: [TowBar, Decals with { RemovedAtUtc = Now }])));

        Assert.Equal(ValuationPresetError.NotSelectable, exception.Error);
    }

    /// <summary>
    /// A recorded addition is the Case's own snapshot, so maintaining the
    /// preset it came from can never reach back into it: amending the
    /// suggestion, disabling the preset and removing it altogether all leave
    /// the recorded selection resolvable at the label and suggestion it was
    /// recorded with, while the Engineer's amount stays the form's to choose.
    /// </summary>
    [Fact]
    public void ARecordedAdditionSurvivesAPresetAmendmentDisableAndRemoval()
    {
        var recorded = Addition(TowBar, 300m);
        ValuationPreset[] maintained =
        [
            TowBar with { Version = 2, SuggestedAmount = 350m },
            TowBar with { Active = false },
            TowBar with { RemovedAtUtc = Now }
        ];

        foreach (var preset in maintained)
        {
            var input = ValuationCalculationPolicy.Resolve(
                Selection(additions: [new(TowBarId, 1, null, 275m)]),
                Basis(3100m, presets: [preset], recordedAdditions: [recorded]));

            var addition = Assert.Single(input.Additions);
            Assert.Equal(TowBarId, addition.PresetId);
            Assert.Equal(1, addition.PresetVersion);
            Assert.Equal("Tow bar", addition.Label);
            Assert.Equal(300m, addition.SuggestedAmount);
            Assert.Equal(275m, addition.Amount);
        }
    }

    /// <summary>
    /// The match is against what the Case recorded, not against the pair the
    /// form posted: a version this Case never recorded is a new selection and
    /// is resolved — and here refused — like any other.
    /// </summary>
    [Fact]
    public void ARecordedAdditionAtAnotherVersionDoesNotCoverANewSelection()
    {
        var exception = Assert.Throws<ValuationPresetException>(() =>
            ValuationCalculationPolicy.Resolve(
                Selection(additions: [new(TowBarId, 1, null, 300m)]),
                Basis(
                    3100m,
                    presets: [TowBar with { Version = 2, SuggestedAmount = 350m }],
                    recordedAdditions: [Addition(TowBar with { Version = 3 }, 300m)])));

        Assert.Equal(ValuationPresetError.VersionConflict, exception.Error);
    }

    [Fact]
    public void AnUnknownPresetCannotBeSelected()
    {
        var exception = Assert.Throws<ValuationPresetException>(() =>
            ValuationCalculationPolicy.Resolve(
                Selection(additions: [new(Guid.NewGuid(), 1, null, 500m)]),
                Basis(3100m)));

        Assert.Equal(ValuationPresetError.NotSelectable, exception.Error);
    }

    /// <summary>
    /// A preset that moved after the form was rendered is refused, so the
    /// Engineer re-reads the maintained amount rather than applying the one
    /// they were shown.
    /// </summary>
    [Fact]
    public void APresetThatMovedUnderTheFormIsRefused()
    {
        var exception = Assert.Throws<ValuationPresetException>(() =>
            ValuationCalculationPolicy.Resolve(
                Selection(additions: [new(TowBarId, 1, null, 300m)]),
                Basis(3100m, presets: [TowBar with { Version = 2, SuggestedAmount = 350m }])));

        Assert.Equal(ValuationPresetError.VersionConflict, exception.Error);
    }

    /// <summary>
    /// Two cards may carry the same guide name and differ only in the month
    /// they were published. They are two records with two identities, and the
    /// basis is whichever one the Engineer selected.
    /// </summary>
    [Fact]
    public async Task TwoCardsFromTheSameGuideAreTwoSeparateBases()
    {
        var april = Guid.NewGuid();
        var may = Guid.NewGuid();
        var store = new RecordingStore
        {
            Bases =
            {
                [april] = new(april, Now.AddDays(-30), 3100m, false, [TowBar]),
                [may] = new(may, Now, 3250m, false, [TowBar])
            }
        };
        var preview = new PreviewValuationCalculation(store);

        var first = await preview.ExecuteAsync(
            new(CaseId, Engineer, Selection(guideValuationId: april)),
            CancellationToken.None);
        var second = await preview.ExecuteAsync(
            new(CaseId, Engineer, Selection(guideValuationId: may)),
            CancellationToken.None);

        Assert.Equal(april, first.GuideValuationId);
        Assert.Equal(3100m, first.Calculation.Proposal);
        Assert.Equal(may, second.GuideValuationId);
        Assert.Equal(3250m, second.Calculation.Proposal);
    }

    /// <summary>
    /// A preview is a reading, not a finding: it takes ordinary casework
    /// authority and writes nothing at all.
    /// </summary>
    [Fact]
    public async Task PreviewingNeverAdoptsAnEngineersValue()
    {
        var store = new RecordingStore { Bases = { [GuideId] = Basis(3100m) } };
        var preview = new PreviewValuationCalculation(store);

        var result = await preview.ExecuteAsync(
            new(CaseId, User, Selection(commercialVat: true, priorTotalLoss: 0.20m)),
            CancellationToken.None);

        Assert.Equal(2976m, result.Calculation.Proposal);
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            preview.ExecuteAsync(
                new(CaseId, ActionActor.Principal(Guid.NewGuid()), Selection()),
                CancellationToken.None));
    }

    /// <summary>
    /// The preview shows what the Save will use (operator, 28 September 2026):
    /// the basis retail as the Engineer has typed it, not the recorded one,
    /// through the same Core arithmetic. A card typed in this edit has no
    /// recorded row, so it is previewed from the typed retail alone.
    /// </summary>
    [Fact]
    public async Task ThePreviewCalculatesFromTheUnsavedRetailTheSaveWillUse()
    {
        var store = new RecordingStore
        {
            Bases = { [GuideId] = Basis(12_500m) },
            Context = Basis(0m) with { GuideValuationId = Guid.Empty },
        };
        var preview = new PreviewValuationCalculation(store);

        // Saved retail is £12,500; the Engineer typed £13,000.
        var typed = await preview.ExecuteAsync(
            new(CaseId, Engineer, Selection())
            {
                GuideRetailValue = 13_000m,
            },
            CancellationToken.None);
        var recorded = await preview.ExecuteAsync(
            new(CaseId, Engineer, Selection()),
            CancellationToken.None);

        Assert.Equal(13_000m, typed.Calculation.GuideRetailValue);
        Assert.Equal(13_000m, typed.Calculation.Proposal);
        Assert.Equal(GuideId, typed.GuideValuationId);
        Assert.Equal(12_500m, recorded.Calculation.Proposal);

        // A card that is not recorded yet is chosen by its source and has no
        // recorded retail to read: only the typed figure can be previewed.
        var newCard = new ValuationCalculationSelection(Guid.Empty, false, null, [], 0m)
        {
            GuideSource = ValuationSource.Brego,
        };
        var fromSource = await preview.ExecuteAsync(
            new(CaseId, Engineer, newCard) { GuideRetailValue = 9_800m },
            CancellationToken.None);
        Assert.Equal(9_800m, fromSource.Calculation.Proposal);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            preview.ExecuteAsync(new(CaseId, Engineer, newCard), CancellationToken.None));
    }

    /// <summary>
    /// The claimant's VAT position is the one the form holds, not the recorded
    /// one, because the Save records the form's and adopts from it.
    /// </summary>
    [Fact]
    public async Task ThePreviewUsesTheClaimantVatPositionTheFormHolds()
    {
        var store = new RecordingStore { Bases = { [GuideId] = Basis(3_100m, claimantVatRegistered: false) } };
        var preview = new PreviewValuationCalculation(store);
        var withVat = Selection(commercialVat: true);

        var recorded = await preview.ExecuteAsync(new(CaseId, Engineer, withVat), CancellationToken.None);
        var registered = await preview.ExecuteAsync(
            new(CaseId, Engineer, withVat) { ClaimantVatRegistered = true },
            CancellationToken.None);

        Assert.Equal(3_720m, recorded.Calculation.Proposal);
        Assert.False(registered.Calculation.CommercialVatApplied);
        Assert.Equal(3_100m, registered.Calculation.Proposal);
    }

    /// <summary>
    /// A calculation that cannot be worked out fails with Core's own reason,
    /// which the page shows instead of an empty state.
    /// </summary>
    [Fact]
    public async Task DeductionsBeyondTheValueRefuseWithTheirOwnReason()
    {
        var store = new RecordingStore { Bases = { [GuideId] = Basis(1_000m) } };
        var preview = new PreviewValuationCalculation(store);

        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            preview.ExecuteAsync(
                new(CaseId, Engineer, Selection(conditionDeduction: 5_000m)),
                CancellationToken.None));

        Assert.Contains("deductions exceed the value", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A figure typed over the Engineer's Value box is the Engineer's own: the
    /// Save records the calculation against a guide card only while the box
    /// still holds the calculated figure. No box, or an empty one, is no objection.
    /// </summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("15000", true)]
    [InlineData("15000.00", true)]
    [InlineData("14999.50", false)]
    [InlineData("not a number", false)]
    public void TheEngineersValueBoxDecidesWhetherTheCalculationIsRecorded(string? box, bool recorded) =>
        Assert.Equal(recorded, ValuationCalculationPolicy.IsEngineerValueBox(15_000m, box));

    /// <summary>
    /// A basis is a recorded card by its identity or, for a card typed in the
    /// same edit, a guide source; anything else names no basis.
    /// </summary>
    [Fact]
    public void ABasisIsARecordedCardOrAGuideSource()
    {
        var byId = ValuationCalculationPolicy.ValidateSelection(Selection(), "selection");
        Assert.Equal(GuideId, byId.GuideValuationId);

        var bySource = ValuationCalculationPolicy.ValidateSelection(
            new ValuationCalculationSelection(Guid.Empty, false, null, [], 0m) { GuideSource = ValuationSource.Cap },
            "selection");
        Assert.Equal(ValuationSource.Cap, bySource.GuideSource);

        // Neither the Engineer's own figure nor AI research is a guide source.
        foreach (var notGuide in new[] { ValuationSource.EngineersValue, ValuationSource.AiMarketResearch })
        {
            Assert.Throws<ArgumentException>(() => ValuationCalculationPolicy.ValidateSelection(
                new ValuationCalculationSelection(Guid.Empty, false, null, [], 0m) { GuideSource = notGuide },
                "selection"));
        }
    }

    /// <summary>
    /// The Case Save adopts a calculation (one Save, 23 September 2026); it
    /// names its basis card, and the adoptions are listed for a named Case.
    /// </summary>
    [Fact]
    public async Task AnAdoptionMustNameACaseAndAGuideCard()
    {
        Assert.Throws<ArgumentException>(() =>
            ValuationCalculationPolicy.ValidateSelection(Selection(guideValuationId: Guid.Empty), "selection"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new ListAppliedValuations(new RecordingStore()).ExecuteAsync(Guid.Empty, CaseWorkSelector.Current, CancellationToken.None));
    }

    /// <summary>
    /// Maintaining the presets is Administrator configuration, and the
    /// suggested amount is money like every other figure here.
    /// </summary>
    [Fact]
    public async Task MaintainingAPresetIsAdministratorConfiguration()
    {
        var store = new RecordingPresetStore();
        var save = new SaveValuationPreset(store);
        var list = new ListValuationPresets(store);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            save.ExecuteAsync(PresetRequest(Engineer), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            save.ExecuteAsync(
                PresetRequest(Administrator) with { SuggestedAmount = -1m },
                CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            save.ExecuteAsync(
                PresetRequest(Administrator) with { Label = "  " },
                CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            save.ExecuteAsync(
                PresetRequest(Administrator) with { PresetId = Guid.Empty },
                CancellationToken.None));

        var saved = await save.ExecuteAsync(
            PresetRequest(Administrator) with { Label = "  Tow bar  " },
            CancellationToken.None);
        Assert.Equal("Tow bar", saved.Label);
        Assert.Equal("Tow bar", Assert.Single(store.Saves).Label);
        Assert.Equal([saved], await list.ExecuteAsync(Engineer, CancellationToken.None));
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            list.ExecuteAsync(ActionActor.Principal(Guid.NewGuid()), CancellationToken.None));
    }

    /// <summary>
    /// A suggested amount above the most a preset keeps is refused before the
    /// store sees it; the maximum itself is saved.
    /// </summary>
    [Fact]
    public async Task APresetAmountAboveTheMaximumIsRefusedAndTheMaximumIsSaved()
    {
        var store = new RecordingPresetStore();
        var save = new SaveValuationPreset(store);

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            save.ExecuteAsync(
                PresetRequest(Administrator) with
                {
                    SuggestedAmount = ValuationCalculationPolicy.MaximumPresetAmount + 0.01m
                },
                CancellationToken.None));
        Assert.Empty(store.Saves);

        var saved = await save.ExecuteAsync(
            PresetRequest(Administrator) with
            {
                SuggestedAmount = ValuationCalculationPolicy.MaximumPresetAmount
            },
            CancellationToken.None);
        Assert.Equal(ValuationCalculationPolicy.MaximumPresetAmount, saved.SuggestedAmount);
        Assert.False(ValuationCalculationPolicy.IsPresetAmountInRange(10_000_000_000_000_000m));
        Assert.True(ValuationCalculationPolicy.IsPresetAmountInRange(0m));
    }

    /// <summary>
    /// A label is in range at Core's maximum once trimmed and out of range one
    /// character over it or holding a control character.
    /// </summary>
    [Fact]
    public void AnAdditionLabelIsInRangeUpToItsMaximumWithNoControlCharacter()
    {
        var longest = new string('a', ValuationCalculationPolicy.MaximumAdditionLabelLength);
        Assert.True(ValuationCalculationPolicy.IsAdditionLabelInRange($"  {longest}  "));
        Assert.False(ValuationCalculationPolicy.IsAdditionLabelInRange(longest + "a"));
        Assert.False(ValuationCalculationPolicy.IsAdditionLabelInRange("Tow\tbar"));
    }

    /// <summary>
    /// Removing a preset is Administrator configuration like maintaining one,
    /// and it is a reasoned change to a known version rather than a silent
    /// disappearance.
    /// </summary>
    [Fact]
    public async Task RemovingAPresetIsAdministratorConfigurationWithAnOptionalReason()
    {
        var store = new RecordingPresetStore();
        var remove = new RemoveValuationPreset(store);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            remove.ExecuteAsync(RemoveRequest(Engineer), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            remove.ExecuteAsync(
                RemoveRequest(Administrator) with { ExpectedVersion = 0 },
                CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            remove.ExecuteAsync(
                RemoveRequest(Administrator) with { PresetId = Guid.Empty },
                CancellationToken.None));
        Assert.Empty(store.Removals);

        var removed = await remove.ExecuteAsync(
            RemoveRequest(Administrator) with { Reason = "  No longer offered.  " },
            CancellationToken.None);

        Assert.NotNull(removed.RemovedAtUtc);
        Assert.Equal(2, removed.Version);
        Assert.Equal("No longer offered.", store.Removals[0].Reason);

        await remove.ExecuteAsync(
            RemoveRequest(Administrator) with { Reason = "  " },
            CancellationToken.None);
        Assert.Null(store.Removals[1].Reason);
    }

    [Theory]
    [InlineData(ValuationSource.Brego, null, "Value based on Brego")]
    [InlineData(ValuationSource.Glasses, 0.10, "10% deducted for previous total loss.")]
    [InlineData(ValuationSource.Glasses, 0.20, "20% deducted for previous total loss.")]
    [InlineData(ValuationSource.Brego, 0.10, "Value based on Brego\n10% deducted for previous total loss.")]
    [InlineData(ValuationSource.Brego, 0.20, "Value based on Brego\n20% deducted for previous total loss.")]
    [InlineData(ValuationSource.Glasses, null, null)]
    [InlineData(ValuationSource.Cazana, null, null)]
    public void PavCommentaryTextFollowsTheAdoptedSourceAndDeduction(
        ValuationSource basisSource,
        double? priorTotalLoss,
        string? expected)
    {
        var percentage = priorTotalLoss is { } value ? (decimal?)Convert.ToDecimal(value) : null;
        Assert.Equal(expected, ValuationCommentaryFillPolicy.Compose(basisSource, percentage));
    }

    [Theory]
    [InlineData(null, null, null, null, null, null, false, true)]
    [InlineData(ActorKind.Staff, "staff-1", "true", null, null, null, false, true)]
    [InlineData(ActorKind.Automation, ValuationCommentaryFillPolicy.RecorderId, "true", ActorKind.Automation, ValuationCommentaryFillPolicy.RecorderId, "Value based on Brego", false, true)]
    [InlineData(ActorKind.Staff, "staff-1", "false", ActorKind.Automation, ValuationCommentaryFillPolicy.RecorderId, "Value based on Brego", false, false)]
    [InlineData(ActorKind.Automation, ValuationCommentaryFillPolicy.RecorderId, "true", ActorKind.Staff, "staff-1", "Engineer note", false, false)]
    [InlineData(ActorKind.Automation, "mcp-1", "true", ActorKind.Automation, ValuationCommentaryFillPolicy.RecorderId, "Value based on Brego", false, false)]
    [InlineData(ActorKind.Automation, ValuationCommentaryFillPolicy.RecorderId, "true", null, null, null, false, false)]
    [InlineData(null, null, null, null, null, null, true, false)]
    public void PavCommentaryFillRespectsStaffUntickingEditingAndEmptying(
        ActorKind? flagKind,
        string? flagBy,
        string? flagValue,
        ActorKind? textKind,
        string? textBy,
        string? textValue,
        bool textClearedByCaller,
        bool expected)
    {
        Assert.Equal(
            expected,
            ValuationCommentaryFillPolicy.CanFill(
                flagKind, flagBy, flagValue, textKind, textBy, textValue, textClearedByCaller));
    }

    [Theory]
    [InlineData(true, false, false, 0.20)]
    [InlineData(false, false, false, null)]
    [InlineData(true, true, false, null)]
    [InlineData(true, false, true, null)]
    public void ExperianPreselectsTwentyPercentOnlyBeforeAValuationIsSaved(
        bool historyCheckPreviousTotalLoss,
        bool hasSavedValuation,
        bool hasEngineerValue,
        double? expectedPercentage)
    {
        var expected = expectedPercentage is { } value ? (decimal?)Convert.ToDecimal(value) : null;
        Assert.Equal(
            expected,
            ValuationCalculationPolicy.PreselectedPriorTotalLossPercentage(
                historyCheckPreviousTotalLoss, hasSavedValuation, hasEngineerValue));
    }

    private static RemoveValuationPresetRequest RemoveRequest(ActionActor actor) => new(
        TowBarId,
        ExpectedVersion: 1,
        actor,
        "valuation-preset-remove",
        "The addition is no longer offered.");

    private static SaveValuationPresetRequest PresetRequest(ActionActor actor) => new(
        TowBarId,
        "Tow bar",
        300m,
        Active: true,
        ExpectedVersion: 1,
        actor,
        "valuation-preset-save");

    private static ValuationCalculationSelection Selection(
        Guid? guideValuationId = null,
        bool commercialVat = false,
        decimal? priorTotalLoss = null,
        IReadOnlyList<ValuationAdditionSelection>? additions = null,
        decimal conditionDeduction = 0m) => new(
        guideValuationId ?? GuideId,
        commercialVat,
        priorTotalLoss,
        additions ?? [],
        conditionDeduction);

    private static ValuationCalculationBasis Basis(
        decimal guideRetailValue,
        bool claimantVatRegistered = false,
        IReadOnlyList<ValuationPreset>? presets = null,
        IReadOnlyList<ValuationAddition>? recordedAdditions = null) => new(
        GuideId,
        Now,
        guideRetailValue,
        claimantVatRegistered,
        presets ?? [TowBar, Decals])
    {
        RecordedAdditions = recordedAdditions ?? []
    };

    private static ValuationCalculationInput Input(
        decimal guideRetailValue,
        bool commercialVat = false,
        decimal? priorTotalLoss = null,
        bool claimantVatRegistered = false,
        IReadOnlyList<ValuationAddition>? additions = null,
        decimal conditionDeduction = 0m) => new(
        guideRetailValue,
        commercialVat,
        claimantVatRegistered,
        priorTotalLoss,
        additions ?? [],
        conditionDeduction);

    private static ValuationAddition Addition(ValuationPreset preset, decimal amount) => new(
        preset.Id,
        preset.Version,
        preset.Label,
        preset.SuggestedAmount,
        amount);

    /// <summary>
    /// Stands in for the persistence boundary: it holds the basis each guide
    /// card would be read at.
    /// </summary>
    private sealed class RecordingStore : IAppliedValuationStore
    {
        public Dictionary<Guid, ValuationCalculationBasis> Bases { get; } = [];

        /// <summary>The facts that are not the card: presets, recorded additions and the recorded VAT position.</summary>
        public ValuationCalculationBasis Context { get; init; } =
            new(Guid.Empty, DateTimeOffset.MinValue, 0m, false, [TowBar, Decals]);

        public Task<ValuationCalculationBasis> ReadCalculationContextAsync(
            Guid caseId,
            CaseWorkSelector work,
            CancellationToken cancellationToken) =>
            Task.FromResult(Context);

        public Task<ValuationCalculationBasis> ReadBasisAsync(
            Guid caseId,
            CaseWorkSelector work,
            Guid guideValuationId,
            CancellationToken cancellationToken) =>
            Bases.TryGetValue(guideValuationId, out var basis)
                ? Task.FromResult(basis)
                : throw new InvalidOperationException(
                    "The selected guide valuation was not found on this case.");

        public Task<IReadOnlyList<AppliedValuation>> ListAppliedAsync(
            Guid caseId,
            CaseWorkSelector work, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<AppliedValuation>>([]);

        public Task<decimal?> ReadSuggestedPriorTotalLossAsync(
            Guid caseId,
            CaseWorkSelector work,
            CancellationToken cancellationToken) =>
            Task.FromResult<decimal?>(null);
    }

    private sealed class RecordingPresetStore : IValuationPresetStore
    {
        public List<SaveValuationPresetRequest> Saves { get; } = [];

        public List<RemoveValuationPresetRequest> Removals { get; } = [];

        private readonly List<ValuationPreset> _presets = [];

        public Task<IReadOnlyList<ValuationPreset>> ListAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ValuationPreset>>([.. _presets]);

        public Task<ValuationPreset> SaveAsync(
            SaveValuationPresetRequest request,
            CancellationToken cancellationToken)
        {
            Saves.Add(request);
            var preset = new ValuationPreset(
                request.PresetId,
                request.Label,
                request.SuggestedAmount,
                request.Active,
                request.ExpectedVersion + 1,
                request.Actor.SubjectId,
                Now);
            _presets.Add(preset);
            return Task.FromResult(preset);
        }

        public Task<ValuationPreset> RemoveAsync(
            RemoveValuationPresetRequest request,
            CancellationToken cancellationToken)
        {
            Removals.Add(request);
            var preset = _presets.SingleOrDefault(item => item.Id == request.PresetId)
                ?? new ValuationPreset(
                    request.PresetId,
                    "Tow bar",
                    300m,
                    Active: true,
                    request.ExpectedVersion,
                    request.Actor.SubjectId,
                    Now);
            _presets.Remove(preset);
            return Task.FromResult(preset with
            {
                Version = request.ExpectedVersion + 1,
                UpdatedBy = request.Actor.SubjectId,
                RemovedAtUtc = Now
            });
        }
    }
}
