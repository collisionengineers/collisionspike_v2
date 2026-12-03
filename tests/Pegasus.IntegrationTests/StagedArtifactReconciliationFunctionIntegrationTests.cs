using Pegasus.Core.Assessment;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Documents;
using Pegasus.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Vehicle;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;
using Pegasus.Core.Identity;
using Pegasus.Core.Notifications;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Reports;
using Pegasus.Infrastructure.Custody;
using Pegasus.Worker;
using Pegasus.IntegrationTests.Support;

namespace Pegasus.IntegrationTests;

public sealed class StagedArtifactReconciliationFunctionIntegrationTests
{
    [Fact]
    public async Task TimerCallsTheBoundedReconcilerAndLogsEveryResultField()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var pendingCustodyFactory = new CountingContextFactory(contextFactory);
        var workStore = new ReconciliationWorkStore(recoveredLeases: 7);
        var reconciler = new ReconcileStagedArtifacts(
            workStore,
            new RejectingStagedArtifactAuthority(),
            new EmptyStagedArtifactStore(),
            new StagedArtifactSweepCursor(),
            TimeProvider.System);
        var groupedImageReconciler = new ReconcileGroupedImageIntake(
            new EmptyIntakeReceiptQueries(),
            new UnreachableGroupStore(),
            workStore,
            new UnreachableProcessQueuedIntake(),
            new RegisterUnidentifiedSubmissionGroup(null!, new UnreachableRegisterUnidentified()));
        var unidentifiedReconciler = new ReconcileUnidentifiedDestinations(
            new EmptyUnidentifiedStore(),
            new UnreachableResolveUnidentified(),
            new EmptyIntakeReceiptQueries(),
            new UnreachableImageIntakeQueries(),
            new UnreachableTriageQueries(),
            TimeProvider.System,
            new UnreachableGroupStore(),
            new EmptyQueuedIntakeStatuses());
        var vehicleLookupReconciler = new ReconcileAutomaticVehicleLookups(
            new UnreachableAutomaticVehicleLookupStore(),
            VehicleLookupAvailability.Unavailable);
        var principalSubmissionReconciler = new ReconcilePrincipalSubmissions(
            new EmptyPrincipalSubmissionStore(),
            new UnreachableActionHistoryWriter(),
            TimeProvider.System);
        var logger = new RecordingLogger<StagedArtifactReconciliationFunction>();
        var thumbnailCandidates = new RecordingThumbnailCandidates();
        var estimateCandidates = new RecordingEstimateCandidates();
        var pairing = new RecordingPairing();
        var triagePairing = new RecordingTriagePairing();
        var settlement = new RecordingSettlement();
        var caseFilings = new EmptyCaseFilingReplayStore();
        var purgeNotifications = new EmptyStaffNotificationStore();
        var function = new StagedArtifactReconciliationFunction(
            reconciler,
            new EmptyCacheCleanup(),
            new ReconcilePendingArtifactCustody(
                pendingCustodyFactory,
                new EmptyDocumentContentStore(),
                new EmptyStagedArtifactStore()),
            settlement,
            groupedImageReconciler,
            NoThreadSiblings(),
            CaseFilingReplay(caseFilings),
            pairing,
            triagePairing,
            unidentifiedReconciler,
            vehicleLookupReconciler,
            principalSubmissionReconciler,
            new PurgeStaffNotifications(purgeNotifications, TimeProvider.System),
            new StaffNotificationPurgeSchedule(TimeProvider.System),
            new SweepAbandonedDocumentUploads(
                new RecordingUploadStaging(), new DocumentUploadSweepCursor(), TimeProvider.System),
            new DocumentUploadSweepSchedule(TimeProvider.System),
            NoWhatsAppPurge(),
            new WhatsAppRetentionPurgeSchedule(TimeProvider.System),
            NoWhatsAppSuggestions(),
            new WhatsAppLinkSuggestionSchedule(TimeProvider.System),
            NoWhatsAppAssociation(),
            NoWhatsAppBursts(),
            NoWhatsAppPartyFill(),
            new PrepareDocumentThumbnails(thumbnailCandidates, new UnreachableDocumentThumbnails()),
            new RecogniseFiledEstimates(estimateCandidates, new UnreachableDocumentReads(), []),
            NoDeferredOriginalReports(),
            NoGarageWaits(),
            new Pegasus.Core.Workflow.ReconcileRelaxedRequirements(new EmptyRelaxedRequirementStore()),
            logger);

        await function.RunAsync(null!, CancellationToken.None);

        Assert.Equal(50, workStore.MaximumItems);
        Assert.True(pendingCustodyFactory.CreateCount > 0);
        Assert.Equal(50, settlement.MaximumItems);
        // The Case-filing replay asks for a page of 50; with none due it logs nothing.
        Assert.Equal(50, caseFilings.MaximumItems);
        Assert.Equal(50, pairing.MaximumItems);
        Assert.Equal(50, triagePairing.MaximumItems);
        // The thumbnail sweep asks for a dozen each run; with none to make it
        // logs nothing.
        Assert.Equal(12, thumbnailCandidates.MaximumItems);
        // Estimate recognition asks for sixty, and with none to read it logs nothing.
        Assert.Equal(60, estimateCandidates.MaximumItems);
        Assert.Equal(1, purgeNotifications.Purges);
        // Four steps counted something: staged artifacts, the report settlement and both
        // pairings. The grouped-image, Unidentified, vehicle-lookup, Principal-submission
        // and purge steps ran and counted nothing, so they wrote no line. The per-attempt
        // cause of a failed custody item is logged by the sweep's own logger, not by this
        // function's. The upload sweep found nothing to delete, so it logs nothing.
        Assert.Equal(4, logger.States.Count);
        // A result line that counts failures is a Warning; the same line with none stays
        // Information. Only the image pairing (2 failures) and Triage pairing (1) counted any.
        Assert.Equal(LogLevel.Warning, logger.Entries[2].Level);
        Assert.Equal(LogLevel.Warning, logger.Entries[3].Level);
        Assert.All(
            logger.Entries.Where((_, index) => index is not (2 or 3)),
            entry => Assert.Equal(LogLevel.Information, entry.Level));
        var state = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(logger.States[0]);
        Assert.Equal(7, state["RecoveredWorkItems"]);
        Assert.Equal(0, state["Completed"]);
        Assert.Equal(0, state["Expired"]);
        Assert.Equal(0, state["Retained"]);
        Assert.Equal(0, state["Orphans"]);
        Assert.Equal(0, state["Unmatched"]);
        Assert.Equal(0, state["UnmatchedKept"]);
        Assert.Equal(0, state["Failures"]);

        // The settle pass runs straight after the pending-custody reconciliation.
        var settlementState = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(logger.States[1]);
        Assert.Equal(3, settlementState["Settled"]);

        var pairingState = logger.States[2];
        Assert.Equal(7, pairingState["Candidates"]);
        Assert.Equal(3, pairingState["Merged"]);
        Assert.Equal(2, pairingState["Failures"]);
        Assert.Equal(nameof(IntakeAssociationConflictException), pairingState["FirstFailure"]);

        var triagePairingState = logger.States[3];
        Assert.Equal(4, triagePairingState["Candidates"]);
        Assert.Equal(2, triagePairingState["Linked"]);
        Assert.Equal(1, triagePairingState["Failures"]);
        Assert.Equal(nameof(TriageVersionConflictException), triagePairingState["FirstFailure"]);
    }

    /// <summary>
    /// A tick that found nothing writes no result line: every step answers zero.
    /// </summary>
    [Fact]
    public async Task AnIdleTickLogsNoResultLine()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var logger = new RecordingLogger<StagedArtifactReconciliationFunction>();
        var notifications = new EmptyStaffNotificationStore();

        await RunPairingTimerAsync(
            new IdlePairing(),
            contextFactory,
            new IdleSettlement(),
            logger,
            notifications: notifications,
            triagePairing: new IdleTriagePairing());

        Assert.Equal(1, notifications.Purges);
        Assert.Empty(logger.Entries);
    }


    /// <summary>
    /// A report that cannot be settled is named with its cause and the steps
    /// after it still run: filing a report never holds up intake.
    /// </summary>
    [Fact]
    public async Task ASettlementFailureIsLoggedAndTheRestOfTheSweepStillRuns()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var pairing = new RecordingPairing();
        var logger = new RecordingLogger<StagedArtifactReconciliationFunction>();
        var notifications = new EmptyStaffNotificationStore();

        await RunPairingTimerAsync(
            pairing, contextFactory, new FailingSettlement(), logger, notifications: notifications);

        var failure = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.IsType<InvalidOperationException>(failure.Exception);
        Assert.DoesNotContain(logger.States, state => state.ContainsKey("Settled"));
        Assert.Equal(50, pairing.MaximumItems);
        Assert.Equal(1, notifications.Purges);
    }

    /// <summary>
    /// The function class is built for every tick, so the purge gate is shared
    /// between instances: two ticks inside an hour purge once, and the next hour
    /// purges again.
    /// </summary>
    [Fact]
    public async Task TheStaffNotificationPurgeRunsAboutHourlyAcrossTicks()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var clock = new SteppedClock(new DateTimeOffset(2026, 10, 10, 9, 0, 0, TimeSpan.Zero));
        var schedule = new StaffNotificationPurgeSchedule(clock);
        var store = new EmptyStaffNotificationStore();

        await RunPairingTimerAsync(new RecordingPairing(), contextFactory, purgeSchedule: schedule, notifications: store);
        clock.Advance(TimeSpan.FromSeconds(10));
        await RunPairingTimerAsync(new RecordingPairing(), contextFactory, purgeSchedule: schedule, notifications: store);
        Assert.Equal(1, store.Purges);

        clock.Advance(TimeSpan.FromHours(1));
        await RunPairingTimerAsync(new RecordingPairing(), contextFactory, purgeSchedule: schedule, notifications: store);
        Assert.Equal(2, store.Purges);
    }

    /// <summary>
    /// The abandoned-upload sweep shares the minute timer behind its own
    /// hourly gate: two ticks inside an hour list once, the next hour lists
    /// again, and an idle sweep logs nothing.
    /// </summary>
    [Fact]
    public async Task TheAbandonedUploadSweepRunsAboutHourlyAcrossTicks()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var clock = new SteppedClock(new DateTimeOffset(2026, 10, 23, 9, 0, 0, TimeSpan.Zero));
        var schedule = new DocumentUploadSweepSchedule(clock);
        var uploads = new RecordingUploadStaging();
        var logger = new RecordingLogger<StagedArtifactReconciliationFunction>();

        await RunPairingTimerAsync(new RecordingPairing(), contextFactory, logger: logger, uploads: uploads, uploadSchedule: schedule);
        clock.Advance(TimeSpan.FromSeconds(10));
        await RunPairingTimerAsync(new RecordingPairing(), contextFactory, uploads: uploads, uploadSchedule: schedule);
        Assert.Equal(1, uploads.Listings);

        clock.Advance(TimeSpan.FromHours(1));
        await RunPairingTimerAsync(new RecordingPairing(), contextFactory, uploads: uploads, uploadSchedule: schedule);
        Assert.Equal(2, uploads.Listings);
        Assert.DoesNotContain(logger.States, state => state.ContainsKey("Deleted"));
    }

    /// <summary>
    /// A step that throws is logged by name and the later steps still run; the
    /// tick then fails with the original exception so the failed request reaches
    /// the exception alert.
    /// </summary>
    [Fact]
    public async Task AFailingFirstStepStillRunsEveryLaterStepAndThenFailsTheTick()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var failure = new InvalidOperationException("The work store is unavailable.");
        var pairing = new RecordingPairing();
        var thumbnailCandidates = new RecordingThumbnailCandidates();
        var estimateCandidates = new RecordingEstimateCandidates();
        var logger = new RecordingLogger<StagedArtifactReconciliationFunction>();
        var notifications = new EmptyStaffNotificationStore();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => RunPairingTimerAsync(
            pairing,
            contextFactory,
            logger: logger,
            notifications: notifications,
            workStore: new ReconciliationWorkStore(0, failure),
            thumbnailCandidates: thumbnailCandidates,
            estimateCandidates: estimateCandidates));

        Assert.Same(failure, thrown);
        Assert.Equal(50, pairing.MaximumItems);
        Assert.Equal(1, notifications.Purges);
        Assert.Equal(12, thumbnailCandidates.MaximumItems);
        Assert.Equal(60, estimateCandidates.MaximumItems);
        var logged = Assert.Single(FailedSteps(logger));
        Assert.Equal("staged artifacts", logged.Step);
        Assert.Same(failure, logged.Exception);
    }

    [Fact]
    public async Task FailuresInTwoStepsAreRethrownTogetherInStepOrder()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var cacheFailure = new InvalidOperationException("The cache is unavailable.");
        var pairingFailure = new TimeoutException("Image pairing timed out.");
        var thumbnailCandidates = new RecordingThumbnailCandidates();
        var estimateCandidates = new RecordingEstimateCandidates();
        var logger = new RecordingLogger<StagedArtifactReconciliationFunction>();
        var triagePairing = new RecordingTriagePairing();
        var unidentifiedStore = new EmptyUnidentifiedStore();
        var vehicleLookups = new CountingVehicleLookupStore();
        var principalSubmissions = new EmptyPrincipalSubmissionStore();
        var notifications = new EmptyStaffNotificationStore();

        var thrown = await Assert.ThrowsAsync<AggregateException>(() => RunPairingTimerAsync(
            new RecordingPairing(pairingFailure),
            contextFactory,
            logger: logger,
            notifications: notifications,
            triagePairing: triagePairing,
            unidentifiedStore: unidentifiedStore,
            vehicleLookups: vehicleLookups,
            principalSubmissions: principalSubmissions,
            cacheCleanup: new FailingCacheCleanup(cacheFailure),
            thumbnailCandidates: thumbnailCandidates,
            estimateCandidates: estimateCandidates));

        Assert.Collection(
            thrown.InnerExceptions,
            first => Assert.Same(cacheFailure, first),
            second => Assert.Same(pairingFailure, second));
        Assert.Equal(
            ["document cache cleanup", "image pairing"],
            FailedSteps(logger).Select(logged => logged.Step));
        Assert.Equal(50, triagePairing.MaximumItems);
        Assert.Equal(1, unidentifiedStore.Lists);
        Assert.Equal(1, vehicleLookups.Enqueues);
        Assert.Equal(1, principalSubmissions.AcceptRecoveryLists);
        Assert.Equal(1, notifications.Purges);
        Assert.Equal(12, thumbnailCandidates.MaximumItems);
        Assert.Equal(60, estimateCandidates.MaximumItems);
    }

    [Fact]
    public async Task HostShutdownDuringAStepStopsTheTickWithoutLoggingAFailure()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PegasusDbContext>>();
        var laterSteps = new CountingContextFactory(contextFactory);
        var pairing = new RecordingPairing();
        var logger = new RecordingLogger<StagedArtifactReconciliationFunction>();
        using var shutdown = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunPairingTimerAsync(
            pairing,
            laterSteps,
            logger: logger,
            cacheCleanup: new ShutdownCacheCleanup(shutdown),
            cancellationToken: shutdown.Token));

        Assert.Equal(0, laterSteps.CreateCount);
        Assert.Equal(0, pairing.MaximumItems);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    private static (string Step, Exception? Exception)[] FailedSteps(
        RecordingLogger<StagedArtifactReconciliationFunction> logger) =>
        logger.Entries
            .Select((entry, index) => (entry, index))
            .Where(logged => logged.entry.Level == LogLevel.Error)
            .Select(logged => ((string)logger.States[logged.index]["Step"]!, logged.entry.Exception))
            .ToArray();

    private sealed class SteppedClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    internal static Task RunPairingTimerAsync(
        IImageIntakeCasePairing pairing,
        IDbContextFactory<PegasusDbContext> contextFactory,
        ISettleFiledCaseReportArtifacts? settlement = null,
        ILogger<StagedArtifactReconciliationFunction>? logger = null,
        StaffNotificationPurgeSchedule? purgeSchedule = null,
        IStaffNotificationStore? notifications = null,
        IIntakeWorkStore? workStore = null,
        ITriageCasePairing? triagePairing = null,
        EmptyUnidentifiedStore? unidentifiedStore = null,
        CountingVehicleLookupStore? vehicleLookups = null,
        EmptyPrincipalSubmissionStore? principalSubmissions = null,
        IDocumentContentCacheCleanup? cacheCleanup = null,
        IListDocumentThumbnailCandidates? thumbnailCandidates = null,
        IEstimateRecognitionCandidates? estimateCandidates = null,
        IDocumentUploadStaging? uploads = null,
        DocumentUploadSweepSchedule? uploadSchedule = null,
        CancellationToken cancellationToken = default)
    {
        workStore ??= new ReconciliationWorkStore(0);
        var receipts = new EmptyIntakeReceiptQueries();
        var function = new StagedArtifactReconciliationFunction(
            new ReconcileStagedArtifacts(workStore, new RejectingStagedArtifactAuthority(),
                new EmptyStagedArtifactStore(), new StagedArtifactSweepCursor(), TimeProvider.System),
            cacheCleanup ?? new EmptyCacheCleanup(),
            new ReconcilePendingArtifactCustody(contextFactory, new EmptyDocumentContentStore(), new EmptyStagedArtifactStore()),
            settlement ?? new EfSettleFiledCaseReportArtifacts(contextFactory, TimeProvider.System),
            new ReconcileGroupedImageIntake(receipts, new UnreachableGroupStore(), workStore,
                new UnreachableProcessQueuedIntake(),
                new RegisterUnidentifiedSubmissionGroup(null!, new UnreachableRegisterUnidentified())),
            NoThreadSiblings(),
            CaseFilingReplay(new EmptyCaseFilingReplayStore()),
            pairing,
            triagePairing ?? new TriageCasePairing(new EfTriageStore(contextFactory,
                [new PrincipalCaseMatchPolicy(new QdosInstructionExtractionPolicy())])),
            new ReconcileUnidentifiedDestinations(unidentifiedStore ?? new EmptyUnidentifiedStore(), new UnreachableResolveUnidentified(),
                receipts, new UnreachableImageIntakeQueries(), new UnreachableTriageQueries(), TimeProvider.System,
                new UnreachableGroupStore(), new EmptyQueuedIntakeStatuses()),
            vehicleLookups is null
                ? new ReconcileAutomaticVehicleLookups(new UnreachableAutomaticVehicleLookupStore(), VehicleLookupAvailability.Unavailable)
                : new ReconcileAutomaticVehicleLookups(vehicleLookups, VehicleLookupAvailability.ProductionLive),
            new ReconcilePrincipalSubmissions(
                principalSubmissions ?? new EmptyPrincipalSubmissionStore(), new UnreachableActionHistoryWriter(), TimeProvider.System),
            new PurgeStaffNotifications(notifications ?? new EmptyStaffNotificationStore(), TimeProvider.System),
            purgeSchedule ?? new StaffNotificationPurgeSchedule(TimeProvider.System),
            new SweepAbandonedDocumentUploads(
                uploads ?? new RecordingUploadStaging(), new DocumentUploadSweepCursor(), TimeProvider.System),
            uploadSchedule ?? new DocumentUploadSweepSchedule(TimeProvider.System),
            NoWhatsAppPurge(),
            new WhatsAppRetentionPurgeSchedule(TimeProvider.System),
            NoWhatsAppSuggestions(),
            new WhatsAppLinkSuggestionSchedule(TimeProvider.System),
            NoWhatsAppAssociation(),
            NoWhatsAppBursts(),
            NoWhatsAppPartyFill(),
            new PrepareDocumentThumbnails(
                thumbnailCandidates ?? new NoDocumentThumbnailCandidates(), new UnreachableDocumentThumbnails()),
            new RecogniseFiledEstimates(
                estimateCandidates ?? new RecordingEstimateCandidates(), new UnreachableDocumentReads(), []),
            NoDeferredOriginalReports(),
            NoGarageWaits(),
            new Pegasus.Core.Workflow.ReconcileRelaxedRequirements(new EmptyRelaxedRequirementStore()),
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<StagedArtifactReconciliationFunction>.Instance);
        return function.RunAsync(null!, cancellationToken);
    }

    /// <summary>A Case-filing replay over an empty page: the filer is never reached.</summary>
    private static AssociateThreadSiblings NoThreadSiblings() =>
        new(new EmptyThreadSiblingCandidates(), new EmptyIntakeReceiptQueries(),
            new AssociateRetainedMailWithCase(null!, null!, TimeProvider.System),
            new TimeProviderStoreClock(TimeProvider.System));

    private sealed class EmptyThreadSiblingCandidates : IThreadSiblingAssociationCandidates
    {
        public Task<IReadOnlyList<Guid>> ListAsync(
            DateTimeOffset completedAfterUtc,
            int maximumItems,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);
    }

    private static ReplayCaseFilings CaseFilingReplay(ICaseFilingReplayStore store) =>
        new(store, new EmptyIntakeReceiptQueries(), new PromoteAssociatedIntakeCaseEvidence(null!, null!, null!),
            TimeProvider.System, new TimeProviderStoreClock(TimeProvider.System));

    private static RetryDeferredOriginalReportRecognition NoDeferredOriginalReports() =>
        new(new NoOriginalReportRecognitionDeferrals(), new EmptyIntakeReceiptQueries());

    /// <summary>A garage wait reconciliation with no Case waiting.</summary>
    private static Pegasus.Core.Lifecycle.ReconcileGarageWaits NoGarageWaits() =>
        new(new EmptyGarageWaitStore());

    private sealed class EmptyRelaxedRequirementStore : Pegasus.Core.Workflow.IRelaxedRequirementStore
    {
        public Task<int> MoveOnAsync(int limit, CancellationToken cancellationToken) => Task.FromResult(0);
    }

    /// <summary>A WhatsApp purge with nothing to delete, so the sweep's other tests do not read it.</summary>
    private static Pegasus.Core.WhatsApp.PurgeExpiredWhatsAppData NoWhatsAppPurge() =>
        new(new EmptyWhatsAppStore(), new UnreachableWhatsAppMediaStaging(), TimeProvider.System);

    /// <summary>A contact matching pass with nothing to read, so the sweep's other tests do not match chats.</summary>
    private static Pegasus.Core.WhatsApp.SuggestWhatsAppContactLinks NoWhatsAppSuggestions() =>
        new(new EmptyWhatsAppContactLinks(), Pegasus.Core.WhatsApp.WhatsAppOwnNumbers.None, TimeProvider.System);

    /// <summary>A Case association pass with nothing to read, so the sweep's other tests do not link messages.</summary>
    private static Pegasus.Core.WhatsApp.SettleWhatsAppMediaBursts NoWhatsAppBursts() =>
        new(new EmptyWhatsAppBursts(), new UnreachableWhatsAppStaging(), new UnreachableGroupedSubmission(), TimeProvider.System);

    private sealed class EmptyWhatsAppBursts : Pegasus.Core.WhatsApp.IWhatsAppBurstStore
    {
        public Task<IReadOnlyList<Pegasus.Core.WhatsApp.WhatsAppBurst>> ListSettledAsync(
            DateTimeOffset nowUtc, int maximumBursts, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.WhatsApp.WhatsAppBurst>>([]);

        public Task MarkSubmittedAsync(
            IReadOnlyList<Pegasus.Core.WhatsApp.WhatsAppBurstMember> members, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<int> LinkReceiptsAsync(int maximum, CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed class UnreachableWhatsAppStaging : Pegasus.Core.WhatsApp.IWhatsAppMediaStaging
    {
        public Task<string> StoreAsync(
            string sha256, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) =>
            throw new InvalidOperationException();
    }

    private sealed class UnreachableGroupedSubmission : Pegasus.Core.Intake.IGroupedIntakeSubmission
    {
        public Task<Pegasus.Core.Intake.GroupedIntakeSubmissionResult> ExecuteStreamedAsync(
            Pegasus.Core.Intake.StreamedGroupedIntakeSubmissionRequest request,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException();
    }

    private static Pegasus.Core.WhatsApp.FillCasePartiesFromWhatsApp NoWhatsAppPartyFill() =>
        new(new EmptyWhatsAppPartyFills(), new Pegasus.Core.WhatsApp.WhatsAppPartyFillCursor(), TimeProvider.System);

    private sealed class EmptyWhatsAppPartyFills : Pegasus.Core.WhatsApp.IWhatsAppPartyFillStore
    {
        public Task<IReadOnlyList<Guid>> ListCasesAsync(
            Guid? afterCaseId, int maximum, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<Pegasus.Core.WhatsApp.WhatsAppPartyEvidence?> ReadEvidenceAsync(
            Guid caseId, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<bool> FillAsync(
            Pegasus.Core.WhatsApp.WhatsAppPartyFill fill, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    private static Pegasus.Core.WhatsApp.AssociateRetainedWhatsAppWithCase NoWhatsAppAssociation() =>
        new(new EmptyWhatsAppCaseAssociations(), new Pegasus.Core.WhatsApp.WhatsAppAssociationSweepCursor(), TimeProvider.System);

    private sealed class EmptyWhatsAppCaseAssociations : Pegasus.Core.WhatsApp.IWhatsAppCaseAssociationStore
    {
        public Task<IReadOnlyList<Pegasus.Core.WhatsApp.WhatsAppAssociationPosition>> ListUnlinkedAsync(
            Pegasus.Core.WhatsApp.WhatsAppAssociationPosition? after, int maximum, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.WhatsApp.WhatsAppAssociationPosition>>([]);

        public Task<IReadOnlyList<Pegasus.Core.WhatsApp.WhatsAppAssociationPosition>> ListRetainedSinceAsync(
            DateTimeOffset? sinceUtc, int maximum, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Pegasus.Core.WhatsApp.WhatsAppAssociationPosition>>([]);

        public Task<Pegasus.Core.WhatsApp.WhatsAppAssociationEvidence?> ReadEvidenceAsync(
            Guid messageId, CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<bool> LinkAutomaticallyAsync(
            Guid messageId, Pegasus.Core.WhatsApp.WhatsAppAssociationTarget target, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<Pegasus.Core.WhatsApp.WhatsAppLinkMessagesResult> LinkAsync(
            Pegasus.Core.WhatsApp.WhatsAppManualCaseLink request, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new InvalidOperationException();

        public Task<Pegasus.Core.WhatsApp.WhatsAppUnlinkResult> UnlinkAsync(
            Pegasus.Core.WhatsApp.WhatsAppManualCaseUnlink request, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    private sealed class EmptyWhatsAppContactLinks : Pegasus.Core.WhatsApp.IWhatsAppContactLinks
    {
        public Task<Pegasus.Core.WhatsApp.WhatsAppLinkingInput> ReadLinkingInputAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new Pegasus.Core.WhatsApp.WhatsAppLinkingInput(
                [],
                [],
                new HashSet<(Guid, Guid)>(),
                new Dictionary<Guid, IReadOnlySet<Pegasus.Core.Cases.ContactRole>>(),
                new Dictionary<Guid, IReadOnlySet<string>>()));

        public Task<IReadOnlyDictionary<Guid, long>> ReadLinkVersionsAsync(Guid chatId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, long>>(new Dictionary<Guid, long>());

        public Task<int> AddSuggestionsAsync(
            IReadOnlyList<Pegasus.Core.WhatsApp.WhatsAppSuggestion> suggestions,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => Task.FromResult(0);

        public Task<Pegasus.Core.WhatsApp.WhatsAppLinkDecisionResult> DecideAsync(
            Pegasus.Core.WhatsApp.WhatsAppLinkDecision decision,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new InvalidOperationException();
    }

    private sealed class EmptyWhatsAppStore : Pegasus.Core.WhatsApp.IWhatsAppStore
    {
        public Task<Pegasus.Core.WhatsApp.WhatsAppApplyResult> ApplyBatchAsync(
            Pegasus.Core.WhatsApp.WhatsAppIngestBatch batch,
            Pegasus.Core.WhatsApp.WhatsAppOwnNumbers ownNumbers,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Pegasus.Core.WhatsApp.WhatsAppBridgeInstructions> GetInstructionsAsync(
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Pegasus.Core.WhatsApp.WhatsAppMediaTarget?> FindMediaTargetAsync(
            string providerMessageId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> RecordStagedMediaAsync(
            string providerMessageId, string storageKey, string sha256, DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> GetRetentionDaysAsync(CancellationToken cancellationToken) => Task.FromResult(14);

        public Task<Pegasus.Core.WhatsApp.WhatsAppPurgeResult> PurgeExpiredAsync(
            DateTimeOffset cutoffUtc, int maximumMessages, CancellationToken cancellationToken) =>
            Task.FromResult(new Pegasus.Core.WhatsApp.WhatsAppPurgeResult(0, []));
    }

    private sealed class UnreachableWhatsAppMediaStaging : Pegasus.Core.WhatsApp.IWhatsAppMediaStaging
    {
        public Task<string> StoreAsync(
            string sha256, ReadOnlyMemory<byte> content, string contentType,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>?> ReadAsync(string storageKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteAsync(string storageKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class EmptyGarageWaitStore : Pegasus.Core.Lifecycle.IGarageWaitStore
    {
        public Task<int> ReconcileAsync(int limit, CancellationToken cancellationToken) => Task.FromResult(0);

        public Task<bool> HoldForRepairInvoiceAsync(Guid sendOperationId, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class NoOriginalReportRecognitionDeferrals : IOriginalReportRecognitionDeferrals
    {
        public Task RecordAsync(Guid caseId, Guid receiptId, long intakeVersion, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<OriginalReportRecognitionDeferral>> ListAsync(
            int maximumItems, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OriginalReportRecognitionDeferral>>([]);

        public Task SettleAsync(OriginalReportRecognitionDeferral deferral, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class EmptyCaseFilingReplayStore : ICaseFilingReplayStore
    {
        public int MaximumItems { get; private set; }

        public Task<IReadOnlyList<CaseFilingReplayCandidate>> ListDueAsync(
            CaseFilingReplayCursor? after,
            DateTimeOffset systemAssociationCutoff,
            int maximumItems,
            CancellationToken cancellationToken)
        {
            MaximumItems = maximumItems;
            return Task.FromResult<IReadOnlyList<CaseFilingReplayCandidate>>([]);
        }

        public Task RecordAsync(CaseFilingReplayRecord entry, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An empty Case-filing page must not record a replay.");
    }

    private sealed class RecordingTriagePairing : ITriageCasePairing
    {
        public int MaximumItems { get; private set; }
        public Task<TriageCasePairingResult> ReconcileAsync(int maximumItems, CancellationToken cancellationToken)
        {
            MaximumItems = maximumItems;
            return Task.FromResult(new TriageCasePairingResult(4, 2, 1, nameof(TriageVersionConflictException)));
        }
        public Task<TriageCasePairingResult> PairAcceptedCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<TriageCasePairingResult> PairTriageAsync(Guid triageCaseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class IdleTriagePairing : ITriageCasePairing
    {
        public Task<TriageCasePairingResult> ReconcileAsync(int maximumItems, CancellationToken cancellationToken) =>
            Task.FromResult(new TriageCasePairingResult(0, 0, 0));
        public Task<TriageCasePairingResult> PairAcceptedCaseAsync(Guid caseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<TriageCasePairingResult> PairTriageAsync(Guid triageCaseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class IdleSettlement : ISettleFiledCaseReportArtifacts
    {
        public Task<int> ExecuteAsync(int maximumItems, CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed class IdlePairing : IImageIntakeCasePairing
    {
        public Task<ImageIntakePairingResult> ReconcileAsync(int maximumItems, CancellationToken cancellationToken) =>
            Task.FromResult(new ImageIntakePairingResult(0, 0, 0));
        public Task<ImageIntakePairingResult> PairAcceptedCaseAsync(Guid caseId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ImageIntakePairingResult> PairRegisteredReceiptAsync(Guid receiptId, CancellationToken cancellationToken, ImageIntakeDetail? registered = null) => throw new NotSupportedException();
    }

    private sealed class RecordingSettlement : ISettleFiledCaseReportArtifacts
    {
        public int MaximumItems { get; private set; }
        public Task<int> ExecuteAsync(int maximumItems, CancellationToken cancellationToken)
        {
            MaximumItems = maximumItems;
            return Task.FromResult(3);
        }
    }

    private sealed class FailingSettlement : ISettleFiledCaseReportArtifacts
    {
        public Task<int> ExecuteAsync(int maximumItems, CancellationToken cancellationToken) =>
            Task.FromException<int>(new InvalidOperationException("The report could not be settled."));
    }

    private sealed class RecordingPairing(Exception? failure = null) : IImageIntakeCasePairing
    {
        public int MaximumItems { get; private set; }
        public Task<ImageIntakePairingResult> ReconcileAsync(int maximumItems, CancellationToken cancellationToken)
        {
            MaximumItems = maximumItems;
            return failure is null
                ? Task.FromResult(new ImageIntakePairingResult(7, 3, 2, nameof(IntakeAssociationConflictException)))
                : Task.FromException<ImageIntakePairingResult>(failure);
        }
        public Task<ImageIntakePairingResult> PairAcceptedCaseAsync(Guid caseId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ImageIntakePairingResult> PairRegisteredReceiptAsync(Guid receiptId, CancellationToken cancellationToken, ImageIntakeDetail? registered = null) => throw new NotSupportedException();
    }


    private sealed class EmptyDocumentContentStore : IDocumentContentStore
    {
        public Task StoreAsync(Guid caseId, string caseReference, Guid versionId,
            ReadOnlyMemory<byte> content, string expectedSha256,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An empty pending-custody batch must not store content.");

        public Task<DocumentContentWriteResult> StoreVersionAsync(
            ManagedDocumentContentAddress address,
            Stream content,
            long contentLength,
            string expectedSha256,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An empty pending-custody batch must not store content.");

        public Task<Stream> OpenReadAsync(Guid caseId, string caseReference, Guid versionId,
            string expectedSha256, long expectedLength, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An empty pending-custody batch must not read content.");

        public Task DeleteAsync(Guid caseId, string caseReference, Guid versionId,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An empty pending-custody batch must not delete content.");
    }

    private sealed class CountingContextFactory(
        IDbContextFactory<PegasusDbContext> inner) : IDbContextFactory<PegasusDbContext>
    {
        public int CreateCount { get; private set; }

        public PegasusDbContext CreateDbContext()
        {
            CreateCount++;
            return inner.CreateDbContext();
        }

        public Task<PegasusDbContext> CreateDbContextAsync(
            CancellationToken cancellationToken = default)
        {
            CreateCount++;
            return inner.CreateDbContextAsync(cancellationToken);
        }
    }
    private sealed class EmptyStaffNotificationStore : IStaffNotificationStore
    {
        public int Purges { get; private set; }
        public Task<StaffNotification> AddAsync(NewStaffNotification notification, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StaffNotification>> ListAsync(Guid staffId, DateTimeOffset sinceUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> CountUnreadAsync(Guid staffId, DateTimeOffset sinceUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StaffNotification?> MarkReadAsync(Guid staffId, Guid notificationId, DateTimeOffset readAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> MarkAllReadAsync(Guid staffId, DateTimeOffset readAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> PurgeOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken)
        {
            Purges++;
            return Task.FromResult(0);
        }
    }

    private sealed class RecordingThumbnailCandidates : IListDocumentThumbnailCandidates
    {
        public int MaximumItems { get; private set; }

        public Task<IReadOnlyList<DocumentThumbnailCandidate>> ListAsync(
            int maximumItems,
            CancellationToken cancellationToken)
        {
            MaximumItems = maximumItems;
            return Task.FromResult<IReadOnlyList<DocumentThumbnailCandidate>>([]);
        }

        public void Defer(Guid versionId) =>
            throw new InvalidOperationException("Nothing is deferred without a candidate.");
    }

    private sealed class RecordingEstimateCandidates : IEstimateRecognitionCandidates
    {
        public int MaximumItems { get; private set; }

        public Task<IReadOnlyList<EstimateRecognitionCandidate>> ListAsync(
            int maximumItems,
            CancellationToken cancellationToken)
        {
            MaximumItems = maximumItems;
            return Task.FromResult<IReadOnlyList<EstimateRecognitionCandidate>>([]);
        }

        public Task RecordAsync(
            Guid versionId, bool isEstimate, string? provider, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing is recorded without a candidate.");

        public Task RecordProviderAsync(Guid versionId, string provider, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing is recorded without a candidate.");

        public void Defer(Guid versionId) =>
            throw new InvalidOperationException("Nothing is deferred without a candidate.");

        public Task RecordReadingAsync(
            EstimateRecognitionCandidate candidate,
            FiledEstimateReading reading,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Nothing is read without a candidate.");
    }

    private sealed class UnreachableDocumentReads : IReadLogicalDocumentVersion
    {
        public Task<LogicalDocumentContent> OpenAsync(
            ReadLogicalDocumentVersionRequest request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No document is read without a candidate.");
    }

    private sealed class UnreachableDocumentThumbnails : IReadCaseDocumentThumbnail
    {
        public Task<CaseDocumentThumbnail?> OpenAsync(
            CaseDocumentThumbnailRequest request,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No thumbnail is made without a candidate.");
    }

    /// <summary>An upload staging with nothing staged, counting its listings.</summary>
    private sealed class RecordingUploadStaging : IDocumentUploadStaging
    {
        public int Listings { get; private set; }

        public Task<DocumentUploadStagedPage> ListAsync(
            int maximumItems,
            string? continuation,
            CancellationToken cancellationToken)
        {
            Listings++;
            return Task.FromResult(new DocumentUploadStagedPage([], null));
        }

        public Task<bool> CreateManifestAsync(DocumentUploadManifest manifest, CancellationToken cancellationToken) =>
            throw Unreachable();

        public Task<DocumentUploadManifest?> ReadManifestAsync(Guid uploadId, CancellationToken cancellationToken) =>
            throw Unreachable();

        public Task<DocumentUploadPartWrite> CreatePartAsync(
            Guid uploadId,
            int partNumber,
            ReadOnlyMemory<byte> content,
            string sha256,
            CancellationToken cancellationToken) =>
            throw Unreachable();

        public Task<IReadOnlyList<int>> ListPartNumbersAsync(Guid uploadId, CancellationToken cancellationToken) =>
            throw Unreachable();

        public Task<ReadOnlyMemory<byte>?> ReadPartAsync(
            Guid uploadId,
            int partNumber,
            CancellationToken cancellationToken) =>
            throw Unreachable();

        public Task<Stream?> OpenPartAsync(
            Guid uploadId,
            int partNumber,
            CancellationToken cancellationToken) =>
            throw Unreachable();

        public Task DeleteUploadAsync(
            Guid uploadId,
            int partCount,
            CancellationToken cancellationToken) =>
            throw Unreachable();

        public Task<bool> DeleteAsync(
            string name,
            DateTimeOffset createdAtOrBeforeUtc,
            CancellationToken cancellationToken) =>
            throw Unreachable();

        private static InvalidOperationException Unreachable() =>
            new("The timer's sweep of an empty upload staging only lists it.");
    }

    private sealed class EmptyCacheCleanup : IDocumentContentCacheCleanup
    {
        public Task<DocumentContentCacheCleanupResult> ExecuteAsync(
            int maximumItems,
            CancellationToken cancellationToken) =>
            Task.FromResult(new DocumentContentCacheCleanupResult(0, 0, 0, 0));
    }

    private sealed class FailingCacheCleanup(Exception failure) : IDocumentContentCacheCleanup
    {
        public Task<DocumentContentCacheCleanupResult> ExecuteAsync(
            int maximumItems,
            CancellationToken cancellationToken) =>
            Task.FromException<DocumentContentCacheCleanupResult>(failure);
    }

    private sealed class ShutdownCacheCleanup(CancellationTokenSource shutdown) : IDocumentContentCacheCleanup
    {
        public Task<DocumentContentCacheCleanupResult> ExecuteAsync(
            int maximumItems,
            CancellationToken cancellationToken)
        {
            shutdown.Cancel();
            return Task.FromCanceled<DocumentContentCacheCleanupResult>(shutdown.Token);
        }
    }

    private sealed class UnreachableAutomaticVehicleLookupStore : IAutomaticVehicleLookupStore
    {
        public Task<int> EnqueueDueAsync(int maximumItems, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                "The sweep store must not be reached while lookups are unavailable.");
    }

    internal sealed class CountingVehicleLookupStore : IAutomaticVehicleLookupStore
    {
        public int Enqueues { get; private set; }

        public Task<int> EnqueueDueAsync(int maximumItems, CancellationToken cancellationToken)
        {
            Enqueues++;
            return Task.FromResult(0);
        }
    }

    internal sealed class EmptyPrincipalSubmissionStore : IPrincipalSubmissionStore
    {
        public Task<PrincipalSubmissionRecord> GetOrCreateAsync(
            PrincipalSubmissionRecord record,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<PrincipalSubmissionRecord?> GetAsync(
            Guid id,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<Guid?> GetCasePrincipalIdAsync(
            Guid caseId,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public int AcceptRecoveryLists { get; private set; }

        public Task<IReadOnlyList<PrincipalSubmissionAcceptCandidate>> ListAcceptRecoveryCandidatesAsync(
            int maximumItems,
            DateTimeOffset receivedAtOrBeforeUtc,
            CancellationToken cancellationToken)
        {
            AcceptRecoveryLists++;
            return Task.FromResult<IReadOnlyList<PrincipalSubmissionAcceptCandidate>>([]);
        }

        private static InvalidOperationException UnexpectedCall() =>
            new("An empty principal-submission reconciliation batch must not reach a write or unrelated read.");
    }

    private sealed class UnreachableActionHistoryWriter : IActionHistoryWriter
    {
        public Task AppendAsync(
            ActionHistoryEntry entry,
            CancellationToken cancellationToken) =>
            throw Unreachable();

        public Task<bool> TryAppendAsync(
            ActionHistoryEntry entry,
            CancellationToken cancellationToken) =>
            throw Unreachable();

        private static InvalidOperationException Unreachable() =>
            new("An empty principal-submission reconciliation batch must not append history.");
    }

    private sealed class ReconciliationWorkStore(int recoveredLeases, Exception? failure = null) : IIntakeWorkStore
    {
        internal int MaximumItems { get; private set; }

        public Task<int> RecoverInterruptedWorkAsync(
            DateTimeOffset nowUtc,
            DateTimeOffset staleDispatchedBeforeUtc,
            int maximumItems,
            CancellationToken cancellationToken)
        {
            MaximumItems = maximumItems;
            return failure is null
                ? Task.FromResult(recoveredLeases)
                : Task.FromException<int>(failure);
        }

        public Task<IntakeStagedReceipt?> FindBySourceIdentityAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<ReceivedIntake> ReceiveAsync(
            IntakeStagedReceipt receipt,
            string operationKey,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<IntakeWorkItem?> ClaimDispatchAsync(
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<IntakeWorkItem?> ClaimDispatchAsync(
            Guid stagedReceiptId,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task MarkDispatchedAsync(
            Guid workItemId,
            string leaseToken,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task ReleaseDispatchAsync(
            Guid workItemId,
            string leaseToken,
            DateTimeOffset dueAtUtc,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?> ClaimProcessingAsync(
            Guid stagedReceiptId,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task CompleteProcessingAsync(Guid workItemId, string leaseToken, DateTimeOffset completedAtUtc, CancellationToken cancellationToken) => throw UnexpectedCall();

        public Task<IntakeEvaluationRevision> RecordEvaluationAsync(
            Guid workItemId,
            string leaseToken,
            Guid processedReceiptId,
            DateTimeOffset completedAtUtc,
            bool isReevaluation,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<IntakeEvaluationRevision?> GetCompletedEvaluationAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task RetryProcessingAsync(
            Guid workItemId,
            string leaseToken,
            DateTimeOffset dueAtUtc,
            string failureCode,
            bool terminal,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task MarkPoisonedAsync(
            Guid stagedReceiptId,
            DateTimeOffset failedAtUtc,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<Guid?> FindStagedReceiptIdForReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        private static InvalidOperationException UnexpectedCall() =>
            new("The timer's empty reconciliation batch reached an unrelated work-store operation.");
    }

    private sealed class EmptyIntakeReceiptQueries : IIntakeReceiptQueries
    {
        public Task<IntakeReceipt?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                "An empty grouped-image reconciliation page must not fetch a receipt.");
    }

    private sealed class UnreachableGroupStore : IIntakeSubmissionGroupStore
    {
        public Task<IReadOnlyList<Guid>> ListPendingImageGroupReceiptsAsync(int maximumItems, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Guid>>([]);

        public Task<IntakeSubmissionGroup?> GetAsync(
            Guid groupId,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<IntakeSubmissionGroup?> FindAsync(
            IntakeSourceChannel channel,
            string submissionToken,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<IntakeSubmissionGroup> GetOrCreateAsync(
            Guid groupId,
            IntakeSourceChannel channel,
            string submissionToken,
            int expectedMemberCount,
            string actor,
            DateTimeOffset receivedAtUtc,
            Guid? parentReceiptId,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<IntakeSubmissionGroupMember> AddMemberAsync(
            Guid groupId,
            int ordinal,
            ReceivedIntake received,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<IReadOnlyList<IntakeSubmissionGroupMember>> ListMembersAsync(
            Guid groupId,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        private static InvalidOperationException UnexpectedCall() =>
            new("An empty grouped-image reconciliation page must not reach the group store.");
    }

    private sealed class UnreachableProcessQueuedIntake : IProcessQueuedIntake
    {
        public Task<QueuedIntakeProcessingResult> ProcessAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "An empty grouped-image reconciliation page must not re-drive any staged receipt.");
    }

    private sealed class EmptyQueuedIntakeStatuses : IQueuedIntakeStatusQueries
    {
        public Task<QueuedIntakeStatus?> GetAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<QueuedIntakeStatus?>(null);

        public Task<QueuedIntakeStatus?> FindBySourceIdentityAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<QueuedIntakeStatus?>(null);

        public Task<IntakeStagedReceipt?> GetStagedReceiptAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IntakeStagedReceipt?>(null);
    }

    private sealed class UnreachableRegisterUnidentified : IRegisterUnidentified
    {
        public Task<UnidentifiedRegisterResult> ExecuteAsync(
            RegisterUnidentifiedRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "An empty grouped-image reconciliation page must not register anything Unidentified.");
    }

    internal sealed class EmptyUnidentifiedStore : IUnidentifiedStore
    {
        public Task<UnidentifiedRegisterResult> RegisterAsync(
            RegisterUnidentifiedRequest request,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<UnidentifiedResolveResult> ResolveAsync(
            ResolveUnidentifiedRequest request,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<UnidentifiedItem?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<UnidentifiedItem?> GetByReferenceAsync(
            string reference,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<UnidentifiedItem?> GetByOriginAsync(
            UnidentifiedOrigin origin,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public int Lists { get; private set; }

        public Task<IReadOnlyList<UnidentifiedItem>> ListAsync(
            UnidentifiedState? state = UnidentifiedState.Open,
            CancellationToken cancellationToken = default)
        {
            Lists++;
            return Task.FromResult<IReadOnlyList<UnidentifiedItem>>([]);
        }

        public Task<IReadOnlyList<UnidentifiedQueueRow>> ListQueueAsync(
            UnidentifiedMediaKind? mediaKind,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        public Task<int> CountOpenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<UnidentifiedHistoryEntry>> HistoryAsync(
            Guid unidentifiedItemId,
            CancellationToken cancellationToken = default) =>
            throw UnexpectedCall();

        private static InvalidOperationException UnexpectedCall() =>
            new("An empty Unidentified reconciliation page must only list open items.");
    }

    private sealed class UnreachableResolveUnidentified : IResolveUnidentified
    {
        public Task<UnidentifiedResolveResult> ExecuteAsync(
            ResolveUnidentifiedRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "An empty Unidentified reconciliation page must not resolve anything.");
    }

    private sealed class UnreachableTriageQueries : Pegasus.Core.Triage.ITriageQueries
    {
        public Task<IReadOnlyList<Pegasus.Core.Triage.TriageSummary>> ListAsync(
            IReadOnlyCollection<Pegasus.Core.Triage.TriageState>? state,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<int> CountAsync(
            IReadOnlyCollection<Pegasus.Core.Triage.TriageState>? state,
            CancellationToken cancellationToken) => throw UnexpectedCall();

        public Task<Pegasus.Core.Triage.TriageDetail?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<Pegasus.Core.Triage.TriageRecord?> GetRecordAsync(Guid id, CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<Pegasus.Core.Triage.TriageSummary?> GetByOriginReceiptAsync(
            Guid originReceiptId,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        private static InvalidOperationException UnexpectedCall() =>
            new("The timer's empty reconciliation batch reached an unrelated Triage query.");
    }

    private sealed class UnreachableImageIntakeQueries : IImageIntakeQueries
    {
        public Task<IReadOnlyList<ImageIntakeSummary>> ListAsync(
            bool? associated,
            ImageInitiatedCaseState? state,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ImageIntakeImage>>> ListImagesAsync(
            IReadOnlyCollection<Guid> imageIntakeIds,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<ImageIntakeDetail?> GetAsync(Guid id, CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<ImageIntakeDetail?> GetByReferenceAsync(
            string imageIntakeReference,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<ImageIntakeDetail?> GetByOriginReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<ImageIntakeRecord?> GetRecordByOriginReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<IReadOnlyList<ImageIntakeSummary>> ListForCaseAsync(
            Guid caseId,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        public Task<IReadOnlyList<ImageIntakeSummary>> SearchByRegistrationAsync(
            string normalizedVehicleRegistration,
            CancellationToken cancellationToken) =>
            throw UnexpectedCall();

        private static InvalidOperationException UnexpectedCall() =>
            new("An empty Unidentified reconciliation page must not reach image-intake queries.");
    }

    private sealed class RejectingStagedArtifactAuthority : IStagedArtifactAuthority
    {
        public Task<StagedArtifactAuthority?> FindAsync(
            string storageKey,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                "An empty staged-artifact inventory must not query durable authority.");
    }

    private sealed class EmptyStagedArtifactStore : IIntakeArtifactStore
    {
        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                "The reconciliation timer must not store a new artifact.");

        public Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                "The reconciliation timer must not stage a new artifact.");

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException(
                "The reconciliation timer must not download an empty inventory.");
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        internal List<IReadOnlyDictionary<string, object?>> States { get; } = [];

        internal List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, exception));
            States.Add(state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
                : throw new InvalidOperationException(
                    "The staged-artifact reconciliation log must retain structured fields."));
        }
    }
}
