using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Lifecycle;

/// <summary>
/// The garage authorisation milestone of a Garage authorisation and invoice
/// Audit.
/// </summary>
public sealed class GarageAuthorisationTests
{
    private static readonly Guid CaseId = Guid.NewGuid();
    private static readonly Guid EngineerId = Guid.NewGuid();
    private static readonly ActionActor Actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);
    private static readonly CaseWorkflowConfiguration Configuration = new("case-workflow", 1);
    private static readonly CaseCompleteness Complete = new(true, true);

    private static CaseGarageFacts Garage(
        bool authorised = false,
        bool waived = false,
        bool externalEstimateFiled = false,
        bool repairInvoiceFiled = false) =>
        new(true, authorised, waived, externalEstimateFiled, repairInvoiceFiled);

    [Theory]
    [InlineData(CaseType.Audit, AuditWorkflowKind.GarageAuthorisationAndInvoice, true)]
    [InlineData(CaseType.Audit, AuditWorkflowKind.OriginalEngineerReport, false)]
    [InlineData(CaseType.Inspection, AuditWorkflowKind.GarageAuthorisationAndInvoice, false)]
    [InlineData(CaseType.InspectionAndAudit, AuditWorkflowKind.GarageAuthorisationAndInvoice, false)]
    public void TheMilestoneBelongsToAStandaloneAuditOnTheGarageWorkflowAlone(
        CaseType caseType, AuditWorkflowKind workflow, bool applies) =>
        Assert.Equal(applies, GarageAuthorisationPolicy.Applies(caseType, workflow));

    /// <summary>A total loss or a cash in lieu has no repair to authorise or to invoice.</summary>
    [Theory]
    [InlineData("total_loss", true)]
    [InlineData("cash_in_lieu", true)]
    [InlineData("repairable", false)]
    [InlineData("contract_repair", false)]
    [InlineData(null, false)]
    public void ATotalLossOrCashInLieuOutcomeWaivesTheMilestone(string? outcome, bool waived) =>
        Assert.Equal(waived, GarageAuthorisationPolicy.IsWaived(outcome));

    /// <summary>
    /// A new Garage authorisation and invoice Audit is Not ready until a
    /// confirmed External estimate is filed, beside its other requirements.
    /// Another Case never names it.
    /// </summary>
    [Fact]
    public void TheWayIntoReviewNeedsAnExternalEstimate()
    {
        var waiting = CaseCompletenessPolicy.VehicleGate(CaseLifecycleState.NotReady, "AB12CDE", 41_500, Garage());
        Assert.False(waiting.IsOpen);
        Assert.Equal(
            [CaseWorkflowConfiguration.ExternalEstimateRequirement],
            Configuration.MissingRequirements(Complete, waiting));
        Assert.False(CaseCompletenessPolicy.Evaluate(Complete, Configuration, waiting).SatisfiesPolicy);

        var created = CaseCompletenessPolicy.VehicleGate(null, "AB12CDE", 41_500, Garage());
        Assert.False(created.ExternalEstimateFiled);

        var filed = CaseCompletenessPolicy.VehicleGate(
            CaseLifecycleState.NotReady, "AB12CDE", 41_500, Garage(externalEstimateFiled: true));
        Assert.True(filed.IsOpen);
        Assert.True(CaseCompletenessPolicy.Evaluate(Complete, Configuration, filed).SatisfiesPolicy);

        var other = CaseCompletenessPolicy.VehicleGate(
            CaseLifecycleState.NotReady, "AB12CDE", 41_500, CaseGarageFacts.None);
        Assert.True(other.IsOpen);
    }

    /// <summary>The gate stands only on the way in: a Case past Not ready is never sent back for it.</summary>
    [Theory]
    [InlineData(CaseLifecycleState.Review)]
    [InlineData(CaseLifecycleState.ReportPreparation)]
    [InlineData(CaseLifecycleState.ReportSent)]
    public void ACasePastNotReadyHasPassedTheExternalEstimateGate(CaseLifecycleState state) =>
        Assert.True(CaseCompletenessPolicy.VehicleGate(state, null, null, Garage()).IsOpen);

    /// <summary>
    /// The garage's authorisation adds no Case requirement: the repairer's
    /// invoice is waited for on hold, never in Not ready, so an authorised
    /// Audit asks only what any Not ready Case asks.
    /// </summary>
    [Fact]
    public void AnAuthorisedCaseHasNoRepairInvoiceRequirement()
    {
        var authorised = CaseCompletenessPolicy.VehicleGate(
            CaseLifecycleState.NotReady, "AB12CDE", 41_500, Garage(authorised: true, externalEstimateFiled: true));
        Assert.True(authorised.IsOpen);
        Assert.Empty(Configuration.MissingRequirements(Complete, authorised));
    }

    /// <summary>
    /// Authorise garage is offered while the Audit is With Engineer with an
    /// Engineer, not yet authorised and not waived.
    /// </summary>
    [Fact]
    public void AuthoriseGarageIsOfferedWithEngineerUntilItIsDoneOrWaived()
    {
        Assert.True(GarageAuthorisationPolicy.CanAuthorise(
            CaseLifecycleState.ReportPreparation, EngineerId, Garage()));

        Assert.False(GarageAuthorisationPolicy.CanAuthorise(
            CaseLifecycleState.ReportPreparation, null, Garage()));
        Assert.False(GarageAuthorisationPolicy.CanAuthorise(
            CaseLifecycleState.ReportPreparation, EngineerId, Garage(authorised: true)));
        Assert.False(GarageAuthorisationPolicy.CanAuthorise(
            CaseLifecycleState.ReportPreparation, EngineerId, Garage(waived: true)));
        Assert.False(GarageAuthorisationPolicy.CanAuthorise(
            CaseLifecycleState.ReportPreparation, EngineerId, CaseGarageFacts.None));
        foreach (var other in Enum.GetValues<CaseLifecycleState>())
        {
            if (other != CaseLifecycleState.ReportPreparation)
            {
                Assert.False(GarageAuthorisationPolicy.CanAuthorise(other, EngineerId, Garage()));
            }
        }

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            GarageAuthorisationPolicy.RequireCanAuthorise(CaseLifecycleState.Review, EngineerId, Garage()));
        Assert.Equal(GarageAuthorisationPolicy.AuthoriseNotOffered, refusal.Message);
    }

    /// <summary>Undo is offered once the garage is authorised, on an open Case that is not held.</summary>
    [Theory]
    [InlineData(CaseLifecycleState.NotReady, true)]
    [InlineData(CaseLifecycleState.Review, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, true)]
    [InlineData(CaseLifecycleState.ReportSent, true)]
    [InlineData(CaseLifecycleState.Held, false)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false)]
    public void UndoIsOfferedOnAnOpenAuthorisedCaseThatIsNotHeld(CaseLifecycleState state, bool offered)
    {
        Assert.Equal(offered, GarageAuthorisationPolicy.CanUndo(state, isArchived: false, Garage(authorised: true)));
        Assert.False(GarageAuthorisationPolicy.CanUndo(state, isArchived: true, Garage(authorised: true)));
        Assert.False(GarageAuthorisationPolicy.CanUndo(state, isArchived: false, Garage()));
        Assert.False(GarageAuthorisationPolicy.CanUndo(state, isArchived: false, CaseGarageFacts.None));
    }

    [Fact]
    public void UndoRefusedNamesTheAct()
    {
        var refusal = Assert.Throws<InvalidOperationException>(() =>
            GarageAuthorisationPolicy.RequireCanUndo(CaseLifecycleState.ReportPreparation, false, Garage()));
        Assert.Equal(GarageAuthorisationPolicy.UndoNotOffered, refusal.Message);
    }

    /// <summary>
    /// An accepted send of the initial report holds a With Engineer garage
    /// Audit for its repairer's invoice: never a refused or unfinished send,
    /// another report or e-mail, a Case in another state or archived, one
    /// whose Repair invoice is already filed, or any other Case.
    /// </summary>
    [Theory]
    [InlineData("submitted", StaffMailPurpose.CaseReport, StaffMailState.Submitted, true, CaseLifecycleState.ReportPreparation, false, false, true)]
    [InlineData("sent", StaffMailPurpose.CaseReport, StaffMailState.Sent, true, CaseLifecycleState.ReportPreparation, false, false, true)]
    [InlineData("failed", StaffMailPurpose.CaseReport, StaffMailState.Failed, true, CaseLifecycleState.ReportPreparation, false, false, false)]
    [InlineData("unknown", StaffMailPurpose.CaseReport, StaffMailState.Unknown, true, CaseLifecycleState.ReportPreparation, false, false, false)]
    [InlineData("sending", StaffMailPurpose.CaseReport, StaffMailState.Sending, true, CaseLifecycleState.ReportPreparation, false, false, false)]
    [InlineData("realReport", StaffMailPurpose.CaseReport, StaffMailState.Sent, false, CaseLifecycleState.ReportPreparation, false, false, false)]
    [InlineData("correspondence", StaffMailPurpose.GeneralCorrespondence, StaffMailState.Sent, true, CaseLifecycleState.ReportPreparation, false, false, false)]
    [InlineData("held", StaffMailPurpose.CaseReport, StaffMailState.Sent, true, CaseLifecycleState.Held, false, false, false)]
    [InlineData("reportSent", StaffMailPurpose.CaseReport, StaffMailState.Sent, true, CaseLifecycleState.ReportSent, false, false, false)]
    [InlineData("archived", StaffMailPurpose.CaseReport, StaffMailState.Sent, true, CaseLifecycleState.ReportPreparation, true, false, false)]
    [InlineData("invoiceFiled", StaffMailPurpose.CaseReport, StaffMailState.Sent, true, CaseLifecycleState.ReportPreparation, false, true, false)]
    public void AnAcceptedInitialSendHoldsTheCaseForItsInvoice(
        string row,
        StaffMailPurpose purpose,
        StaffMailState sendState,
        bool initialReport,
        CaseLifecycleState state,
        bool archived,
        bool repairInvoiceFiled,
        bool holds)
    {
        Assert.NotEmpty(row);
        Assert.Equal(holds, GarageAuthorisationPolicy.HoldsForRepairInvoice(
            purpose,
            sendState,
            initialReport,
            state,
            archived,
            Garage(authorised: true, externalEstimateFiled: true, repairInvoiceFiled: repairInvoiceFiled)));
    }

    [Fact]
    public void AnotherCaseIsNeverHeldForAnInvoice() =>
        Assert.False(GarageAuthorisationPolicy.HoldsForRepairInvoice(
            StaffMailPurpose.CaseReport,
            StaffMailState.Sent,
            initialReport: true,
            CaseLifecycleState.ReportPreparation,
            isArchived: false,
            CaseGarageFacts.None));

    /// <summary>
    /// A confirmed Repair invoice releases the automatic hold alone: a hold
    /// staff placed, a Case not held or one with no invoice is left as it is.
    /// </summary>
    [Fact]
    public void AConfirmedInvoiceReleasesTheAutomaticHoldAlone()
    {
        var filed = Garage(authorised: true, externalEstimateFiled: true, repairInvoiceFiled: true);
        Assert.True(GarageAuthorisationPolicy.InvoiceReleasesHold(CaseLifecycleState.Held, true, filed));

        Assert.False(GarageAuthorisationPolicy.InvoiceReleasesHold(CaseLifecycleState.Held, false, filed));
        Assert.False(GarageAuthorisationPolicy.InvoiceReleasesHold(
            CaseLifecycleState.Held, true, Garage(authorised: true, externalEstimateFiled: true)));
        Assert.False(GarageAuthorisationPolicy.InvoiceReleasesHold(CaseLifecycleState.ReportPreparation, true, filed));
        Assert.False(GarageAuthorisationPolicy.InvoiceReleasesHold(CaseLifecycleState.Held, true, CaseGarageFacts.None));
    }

    /// <summary>The hold is asked for by the send it follows, and the store decides.</summary>
    [Fact]
    public async Task TheHoldIsAskedForBySend()
    {
        var store = new RecordingWaitStore();
        var sut = new PlaceRepairInvoiceHold(store);
        var operationId = Guid.NewGuid();

        Assert.True(await sut.ExecuteAsync(operationId, default));
        Assert.Equal(operationId, Assert.Single(store.Holds));
        await Assert.ThrowsAsync<ArgumentException>(() => sut.ExecuteAsync(Guid.Empty, default));
        Assert.Single(store.Holds);
    }

    /// <summary>
    /// The report an authorised garage Audit makes before its repair invoice
    /// is its initial report, once: a filed Repair invoice, an initial report
    /// already sent or a waiving Outcome makes the next one the real report,
    /// and an unauthorised garage or any other Case makes none.
    /// </summary>
    [Fact]
    public void TheInitialReportIsTheAuthorisedGarageAuditsReportBeforeItsInvoice()
    {
        Assert.True(GarageAuthorisationPolicy.MakesInitialReport(Garage(authorised: true)));
        Assert.True(GarageAuthorisationPolicy.MakesInitialReport(Garage(authorised: true, externalEstimateFiled: true)));

        Assert.False(GarageAuthorisationPolicy.MakesInitialReport(Garage()));
        Assert.False(GarageAuthorisationPolicy.MakesInitialReport(Garage(authorised: true, repairInvoiceFiled: true)));
        Assert.False(GarageAuthorisationPolicy.MakesInitialReport(Garage(authorised: true, waived: true)));
        Assert.False(GarageAuthorisationPolicy.MakesInitialReport(
            Garage(authorised: true) with { InitialReportSent = true }));
        Assert.False(GarageAuthorisationPolicy.MakesInitialReport(CaseGarageFacts.None));
        Assert.False(GarageAuthorisationPolicy.MakesInitialReport(
            new CaseGarageFacts(false, true, false, true, false)));
    }

    /// <summary>Mark done takes no reason from staff: Core writes the one the history shows.</summary>
    [Fact]
    public async Task MarkDoneRecordsCoresReasonWhateverTheCallerSent()
    {
        var store = new RecordingStore();

        await new AuthoriseGarage(store).ExecuteAsync(
            new(CaseId, 3, Actor, "authorise-garage", string.Empty, "lease-token"), default);
        await new AuthoriseGarage(store).ExecuteAsync(
            new(CaseId, 4, Actor, "authorise-garage-again", "The caller's own words.", "lease-token"), default);

        Assert.Equal(2, store.Authorisations.Count);
        Assert.All(store.Authorisations, request => Assert.Equal("Garage authorised.", request.Reason));
    }

    /// <summary>Undo garage authorisation takes its reason from staff and refuses without one.</summary>
    [Fact]
    public async Task UndoNeedsAReason()
    {
        var store = new RecordingStore();
        var sut = new UndoGarageAuthorisation(store);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => sut.ExecuteAsync(
            new(CaseId, 3, Actor, "undo-garage", " ", "lease-token"), default));
        Assert.Empty(store.Undos);

        await sut.ExecuteAsync(
            new(CaseId, 3, Actor, "undo-garage", "Marked on the wrong Case.", "lease-token"), default);
        Assert.Equal("Marked on the wrong Case.", Assert.Single(store.Undos).Reason);
    }

    private sealed class RecordingWaitStore : IGarageWaitStore
    {
        public List<Guid> Holds { get; } = [];

        public Task<int> ReconcileAsync(int limit, CancellationToken cancellationToken) => Task.FromResult(0);

        public Task<bool> HoldForRepairInvoiceAsync(Guid sendOperationId, CancellationToken cancellationToken)
        {
            Holds.Add(sendOperationId);
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingStore : IGarageAuthorisationStore
    {
        public List<AuthoriseGarageRequest> Authorisations { get; } = [];
        public List<UndoGarageAuthorisationRequest> Undos { get; } = [];

        public Task<CaseWorkflowRecord> AuthoriseGarageAsync(
            AuthoriseGarageRequest request, CancellationToken cancellationToken)
        {
            Authorisations.Add(request);
            return Task.FromResult(Workflow(CaseLifecycleState.ReportPreparation));
        }

        public Task<CaseWorkflowRecord> UndoGarageAuthorisationAsync(
            UndoGarageAuthorisationRequest request, CancellationToken cancellationToken)
        {
            Undos.Add(request);
            return Task.FromResult(Workflow(CaseLifecycleState.ReportPreparation));
        }

        private static CaseWorkflowRecord Workflow(CaseLifecycleState state) =>
            new(
                CaseId,
                new(CaseId, "ULA", 2026, 1, "a.ULA26001"),
                state,
                EngineerId,
                null,
                null,
                null,
                null,
                null,
                null,
                1);
    }
}
