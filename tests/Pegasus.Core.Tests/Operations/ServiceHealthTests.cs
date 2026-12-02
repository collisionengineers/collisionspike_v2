using System.Collections.Immutable;
using Pegasus.Core.AiWork;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Tests.Operations;

public sealed class ServiceHealthTests
{
    private static readonly DateTimeOffset FixedUtcNow =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    private const string Mailbox = "instructions@collisionengineers.co.uk";

    [Theory]
    [InlineData(null, null, ServiceHealthState.Configured)]
    [InlineData(-5, null, ServiceHealthState.Current)]
    [InlineData(-15, null, ServiceHealthState.Current)]
    [InlineData(-16, null, ServiceHealthState.Partial)]
    [InlineData(-1, "graph_unavailable", ServiceHealthState.Failed)]
    [InlineData(null, "graph_unavailable", ServiceHealthState.Failed)]
    public void PollStateFollowsTheRecordedCursor(
        int? completedMinutesAgo,
        string? failureCode,
        ServiceHealthState expected)
    {
        DateTimeOffset? completed = completedMinutesAgo is { } minutes
            ? FixedUtcNow.AddMinutes(minutes)
            : null;

        Assert.Equal(expected, ServiceHealthPolicy.PollState(completed, failureCode, FixedUtcNow));
    }

    [Theory]
    [InlineData(0, 0, 0, false, ServiceHealthState.Configured)]
    [InlineData(0, 0, 0, true, ServiceHealthState.Current)]
    [InlineData(3, 0, 0, false, ServiceHealthState.Running)]
    [InlineData(3, 1, 0, true, ServiceHealthState.Partial)]
    [InlineData(3, 1, 1, true, ServiceHealthState.Failed)]
    public void DispatchStateRanksFailureOverBackoffOverActivityAndNeedsEvidenceToBeCurrent(
        int active,
        int retryScheduled,
        int failed,
        bool hasCompleted,
        ServiceHealthState expected)
    {
        Assert.Equal(
            expected,
            ServiceHealthPolicy.DispatchState(
                new(active, retryScheduled, failed, hasCompleted ? FixedUtcNow : null)));
    }

    [Fact]
    public void AiStateTreatsTheSwitchAsConfigurationAndAFailedJobAsReview()
    {
        Assert.Equal(
            ServiceHealthState.Configured,
            ServiceHealthPolicy.AiState(false, new(3, 1), FixedUtcNow));
        Assert.Equal(
            ServiceHealthState.ReviewRequired,
            ServiceHealthPolicy.AiState(true, new(3, 1), FixedUtcNow));
        Assert.Equal(
            ServiceHealthState.Running,
            ServiceHealthPolicy.AiState(true, new(3, 0), FixedUtcNow));
        Assert.Equal(
            ServiceHealthState.Configured,
            ServiceHealthPolicy.AiState(true, new(0, 0), null));
        Assert.Equal(
            ServiceHealthState.Current,
            ServiceHealthPolicy.AiState(true, new(0, 0), FixedUtcNow));
    }

    [Fact]
    public void ExternalWorkRowsNameTheNewestRetryableFailure()
    {
        var failedId = Guid.NewGuid();
        var rows = ServiceHealthPolicy.ExternalWorkRows(
        [
            ExternalWork(Guid.NewGuid(), ExternalWorkKinds.CreateCaseCustody, RequestOperationState.Completed, 1, false, FixedUtcNow.AddMinutes(-30)),
            ExternalWork(failedId, ExternalWorkKinds.CreateCaseCustody, RequestOperationState.Failed, 3, true, FixedUtcNow.AddMinutes(-10))
        ]);

        var row = Assert.Single(rows);
        Assert.Equal(ServiceHealthArea.Custody, row.Area);
        Assert.Equal(ExternalWorkKinds.CreateCaseCustody, row.Service);
        Assert.Equal(ServiceHealthState.Failed, row.State);
        Assert.Equal(FixedUtcNow.AddMinutes(-10), row.LatestEvidenceAtUtc);
        Assert.Equal(ServiceHealthDependency.Box, row.Dependency);
    }

    [Fact]
    public void ExternalWorkWithoutFailuresIsOneRowNamingTheNewestEvidence()
    {
        var rows = ServiceHealthPolicy.ExternalWorkRows(
        [
            ExternalWork(Guid.NewGuid(), ExternalWorkKinds.VehicleLookup, RequestOperationState.Completed, 1, false, FixedUtcNow.AddMinutes(-30)),
            ExternalWork(Guid.NewGuid(), ExternalWorkKinds.VehicleLookup, RequestOperationState.Pending, 0, false, FixedUtcNow.AddMinutes(-2))
        ]);

        var row = Assert.Single(rows);
        Assert.Equal(ServiceHealthPolicy.ExternalWorkService, row.Service);
        Assert.Equal(ServiceHealthState.Running, row.State);
        Assert.Equal(FixedUtcNow.AddMinutes(-2), row.LatestEvidenceAtUtc);

        var empty = Assert.Single(ServiceHealthPolicy.ExternalWorkRows(Array.Empty<RequestOperationProjection>()));
        Assert.Equal(ServiceHealthState.Configured, empty.State);
        Assert.Null(empty.LatestEvidenceAtUtc);
    }

    [Fact]
    public async Task MailboxFailureRetainsItsCodeAndTheSeparatePriorSuccessTime()
    {
        var lastSuccess = FixedUtcNow.AddHours(-1);
        var sources = new Sources
        {
            MailboxPolls = [new(Guid.NewGuid(), Mailbox, FixedUtcNow, lastSuccess, "graph_unavailable")],
            SentPolls = [new(Mailbox, FixedUtcNow, lastSuccess, "graph_throttled")]
        };

        var snapshot = await Build(sources).ExecuteAsync(StaffActor(), CancellationToken.None);
        var rows = snapshot.Rows.Where(row => row.Area == ServiceHealthArea.Mail).ToArray();

        Assert.Equal(2, rows.Length);
        Assert.All(rows, row =>
        {
            Assert.Equal(ServiceHealthState.Failed, row.State);
            Assert.Equal(lastSuccess, row.LatestEvidenceAtUtc);
        });
        Assert.Equal("graph_unavailable", rows[0].FailureCode);
        Assert.Equal("graph_throttled", rows[1].FailureCode);
    }

    [Fact]
    public async Task SnapshotComposesOneRowPerSourceAndNamesEachEvidenceTime()
    {
        var mailboxId = Guid.NewGuid();
        var jobTime = FixedUtcNow.AddMinutes(-3);
        var sources = new Sources
        {
            MailboxPolls = [new(mailboxId, Mailbox, FixedUtcNow.AddMinutes(5), FixedUtcNow.AddMinutes(-4), null)],
            SentPolls = [new(Mailbox, FixedUtcNow.AddMinutes(5), FixedUtcNow.AddMinutes(-20), null)],
            Dispatch = new(1, 0, 0, FixedUtcNow.AddMinutes(-6)),
            Operations = [],
            AiCounts = new(0, 0),
            RecentJobs = [Job(jobTime, closedAtUtc: null)],
            SendToAiEnabled = true,
            IngressEnabled = false,
            LatestAutomationActivityAtUtc = FixedUtcNow.AddMinutes(-40)
        };
        var useCase = Build(sources);

        var snapshot = await useCase.ExecuteAsync(StaffActor(), CancellationToken.None);

        Assert.Equal(FixedUtcNow, snapshot.AsOfUtc);
        Assert.Collection(
            snapshot.Rows,
            row =>
            {
                Assert.Equal((ServiceHealthArea.Mail, Mailbox, ServiceHealthState.Current), (row.Area, row.Service, row.State));
                Assert.Equal(FixedUtcNow.AddMinutes(-4), row.LatestEvidenceAtUtc);
                Assert.Equal(ServiceHealthDependency.MicrosoftGraph, row.Dependency);
            },
            row =>
            {
                Assert.Equal(ServiceHealthArea.Mail, row.Area);
                Assert.Contains(Mailbox, row.Service, StringComparison.Ordinal);
                Assert.Equal(ServiceHealthState.Partial, row.State);
                Assert.Equal(FixedUtcNow.AddMinutes(-20), row.LatestEvidenceAtUtc);
            },
            row =>
            {
                Assert.Equal((ServiceHealthArea.Intake, ServiceHealthState.Running), (row.Area, row.State));
                Assert.Equal(FixedUtcNow.AddMinutes(-6), row.LatestEvidenceAtUtc);
                Assert.Equal(ServiceHealthDependency.Worker, row.Dependency);
            },
            row => Assert.Equal((ServiceHealthArea.Custody, ServiceHealthState.Configured), (row.Area, row.State)),
            row =>
            {
                Assert.Equal((ServiceHealthArea.Ai, ServiceHealthState.Current), (row.Area, row.State));
                Assert.Equal(jobTime, row.LatestEvidenceAtUtc);
                Assert.Equal(ServiceHealthDependency.AiConnector, row.Dependency);
            },
            row =>
            {
                Assert.Equal((ServiceHealthArea.Automation, ServiceHealthState.Configured), (row.Area, row.State));
                Assert.Equal(FixedUtcNow.AddMinutes(-40), row.LatestEvidenceAtUtc);
                Assert.Equal(ServiceHealthDependency.AutomationClient, row.Dependency);
            });
    }

    [Fact]
    public async Task SnapshotStartsEveryContextOwningReadTogetherAndReadsTheIngressSwitchAlone()
    {
        // Eight sources open their own context; each one waits here until all
        // eight are in flight, so awaiting them one after another cannot pass.
        var sources = new Sources { ConcurrentReadsExpected = 8 };

        var snapshot = await Build(sources).ExecuteAsync(StaffActor(), CancellationToken.None);

        Assert.Equal(
            new[]
            {
                ServiceHealthArea.Intake,
                ServiceHealthArea.Custody,
                ServiceHealthArea.Ai,
                ServiceHealthArea.Automation
            },
            snapshot.Rows.Select(row => row.Area));
        // The ingress switch uses the request's scoped context, so nothing
        // else is reading while it runs.
        Assert.Equal(0, sources.InFlightWhenIngressRead);
    }

    /// <summary>
    /// A failed source fails the whole snapshot: no partial table is built,
    /// and the ingress switch is never read.
    /// </summary>
    [Fact]
    public async Task SnapshotSurfacesAFailedSourceWholeAndNeverReadsTheIngressSwitch()
    {
        var sources = new Sources { FailSentPolls = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Build(sources).ExecuteAsync(StaffActor(), CancellationToken.None));

        Assert.Equal(-1, sources.InFlightWhenIngressRead);
    }

    [Fact]
    public async Task SnapshotUsesTheClosedTimeOfTheNewestAiJobWhenItIsLater()
    {
        var created = FixedUtcNow.AddMinutes(-30);
        var closed = FixedUtcNow.AddMinutes(-1);
        var useCase = Build(new Sources { RecentJobs = [Job(created, closed)] });

        var snapshot = await useCase.ExecuteAsync(StaffActor(), CancellationToken.None);

        var ai = Assert.Single(snapshot.Rows, row => row.Area == ServiceHealthArea.Ai);
        Assert.Equal(closed, ai.LatestEvidenceAtUtc);
    }

    [Fact]
    public async Task SnapshotRejectsASystemWorkerBeforeReadingAnything()
    {
        var sources = new Sources();
        var useCase = Build(sources);

        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            useCase.ExecuteAsync(ActionActor.SystemWorker("worker"), CancellationToken.None));

        Assert.False(sources.Read);
    }

    [Fact]
    public async Task ADeploymentWithoutTheWhatsAppReaderHasNoWhatsAppRow()
    {
        var snapshot = await Build(new Sources()).ExecuteAsync(StaffActor(), CancellationToken.None);

        Assert.DoesNotContain(snapshot.Rows, row => row.Area == ServiceHealthArea.WhatsApp);
    }

    [Fact]
    public async Task TheWhatsAppRowIsLastAndNamesTheReadersLastReport()
    {
        var reported = FixedUtcNow.AddMinutes(-2);
        var bridge = new FakeBridge(new WhatsAppBridgeState(
            new WhatsAppBridgeHealthReport("OFFICE-PC", true, 41, 12, 0, 0, 0, null, false, reported, null),
            reported,
            reported,
            null));

        var snapshot = await Build(new Sources(), bridge).ExecuteAsync(StaffActor(), CancellationToken.None);

        var row = Assert.Single(snapshot.Rows, item => item.Area == ServiceHealthArea.WhatsApp);
        Assert.Same(row, snapshot.Rows[^1]);
        Assert.Equal(ServiceHealthPolicy.WhatsAppService, row.Service);
        Assert.Equal(ServiceHealthState.Current, row.State);
        Assert.Equal(reported, row.LatestEvidenceAtUtc);
        Assert.Equal(ServiceHealthDependency.WhatsAppReader, row.Dependency);
        Assert.Null(row.FailureCode);
    }

    [Fact]
    public async Task TheWhatsAppRowCarriesTheFailureAndHasNoEvidenceBeforeTheFirstReport()
    {
        var reported = FixedUtcNow.AddMinutes(-1);
        var failing = new FakeBridge(new WhatsAppBridgeState(
            new WhatsAppBridgeHealthReport("OFFICE-PC", true, 41, 12, 2, 0, 0, null, false, reported, null),
            reported,
            reported,
            WhatsAppBridgeHealthPolicy.DecryptFailureCode));
        var failed = await Build(new Sources(), failing).ExecuteAsync(StaffActor(), CancellationToken.None);
        var silent = await Build(new Sources(), new FakeBridge(null)).ExecuteAsync(StaffActor(), CancellationToken.None);

        var failedRow = Assert.Single(failed.Rows, item => item.Area == ServiceHealthArea.WhatsApp);
        Assert.Equal(ServiceHealthState.Failed, failedRow.State);
        Assert.Equal(WhatsAppBridgeHealthPolicy.DecryptFailureCode, failedRow.FailureCode);
        var silentRow = Assert.Single(silent.Rows, item => item.Area == ServiceHealthArea.WhatsApp);
        Assert.Equal(ServiceHealthState.Configured, silentRow.State);
        Assert.Null(silentRow.LatestEvidenceAtUtc);
    }

    private sealed class FakeBridge(WhatsAppBridgeState? state) : IWhatsAppBridgeStates
    {
        public Task<WhatsAppBridgeState?> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(state);

        public Task RecordAsync(
            WhatsAppBridgeHealthReport report,
            bool batchAccepted,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The snapshot only reads.");
    }

    private static GetServiceHealth Build(Sources sources, IWhatsAppBridgeStates? whatsAppBridge = null) =>
        new(
            sources,
            sources,
            new GetRequestOperations(sources, new FixedTimeProvider(FixedUtcNow)),
            sources,
            sources,
            sources,
            sources,
            new FixedTimeProvider(FixedUtcNow),
            whatsAppBridge);

    private static ActionActor StaffActor() =>
        ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]);

    private static AiJobRecord Job(DateTimeOffset createdAtUtc, DateTimeOffset? closedAtUtc) =>
        new(
            Guid.NewGuid(),
            AiJobKind.Estimate,
            AiJobSubjectKind.Case,
            Guid.NewGuid(),
            "QDOS31003",
            "Draft an estimate",
            80,
            1000m,
            closedAtUtc is null ? AiJobState.Queued : AiJobState.Completed,
            ActorKind.Staff,
            Guid.NewGuid().ToString("D"),
            createdAtUtc,
            createdAtUtc.AddHours(4),
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            closedAtUtc,
            null,
            1);

    private static RequestOperationProjection ExternalWork(
        Guid id,
        string kind,
        RequestOperationState state,
        int attemptCount,
        bool canRetry,
        DateTimeOffset lastActivityAtUtc) =>
        new(
            id,
            state,
            Guid.NewGuid(),
            "QDOS31003",
            "QDOS",
            lastActivityAtUtc,
            kind,
            attemptCount,
            state == RequestOperationState.Failed ? "box_unavailable" : null,
            null,
            canRetry);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    /// <summary>
    /// Every source the snapshot reads, in one fake, so a test states the
    /// whole estate it is describing in one place.
    /// </summary>
    private sealed class Sources :
        IApprovedMailboxPollStatusQueries,
        IServiceHealthQueries,
        IRequestOperationsProjectionStore,
        IAiJobQueries,
        ISendToAiControl,
        IAutomationIngressStatusQueries,
        IAutomationActivityQueries
    {
        public IReadOnlyList<ApprovedMailboxPollStatus> MailboxPolls { get; init; } = [];
        public IReadOnlyList<SentEvidencePollStatus> SentPolls { get; init; } = [];
        public IntakeDispatchHealth Dispatch { get; init; } = new(0, 0, 0, null);
        public IReadOnlyList<RequestOperationProjection> Operations { get; init; } = [];
        public AiJobCounts AiCounts { get; init; } = new(0, 0);
        public IReadOnlyList<AiJobRecord> RecentJobs { get; init; } = [];
        public bool SendToAiEnabled { get; init; } = true;
        public bool IngressEnabled { get; init; } = true;
        public DateTimeOffset? LatestAutomationActivityAtUtc { get; init; }

        public bool Read { get; private set; }

        /// <summary>
        /// When above zero, each factory-backed read waits until this many
        /// reads are in flight together, so a snapshot that awaits its reads
        /// one at a time times out instead of passing.
        /// </summary>
        public int ConcurrentReadsExpected { get; init; }

        /// <summary>How many reads were in flight when the ingress switch was read.</summary>
        public int InFlightWhenIngressRead { get; private set; } = -1;

        private readonly TaskCompletionSource allInFlight =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int inFlight;

        private async Task<T> Overlapped<T>(T value)
        {
            var current = Interlocked.Increment(ref inFlight);
            try
            {
                if (ConcurrentReadsExpected > 0)
                {
                    if (current >= ConcurrentReadsExpected)
                    {
                        allInFlight.TrySetResult();
                    }

                    await allInFlight.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }

                return value;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        Task<IReadOnlyList<ApprovedMailboxPollStatus>> IApprovedMailboxPollStatusQueries.ListAsync(
            CancellationToken cancellationToken)
        {
            Read = true;
            return Overlapped(MailboxPolls);
        }

        /// <summary>When set, the Sent-items cursor read faults, as a failed SQL read does.</summary>
        public bool FailSentPolls { get; init; }

        public Task<IReadOnlyList<SentEvidencePollStatus>> ListSentEvidencePollStatusAsync(
            CancellationToken cancellationToken) =>
            FailSentPolls
                ? Task.FromException<IReadOnlyList<SentEvidencePollStatus>>(
                    new InvalidOperationException("The Sent-items cursors could not be read."))
                : Overlapped(SentPolls);

        public Task<IntakeDispatchHealth> GetIntakeDispatchHealthAsync(
            CancellationToken cancellationToken) => Overlapped(Dispatch);

        public Task<RequestOperationsProjection> GetAsync(
            int maximumItems,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            Overlapped(new RequestOperationsProjection(Operations.ToImmutableArray(), false));

        public Task<IReadOnlyList<AiJobRecord>> ListOpenAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by the snapshot.");

        public Task<AiJobQueryPage> ListOpenPageAsync(AiJobKind? kind, string grantId, DateTimeOffset? afterCreatedAtUtc, Guid? afterJobId, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by the snapshot.");

        public Task<IReadOnlyList<AiJobRecord>> ListOpenForSubjectAsync(
            Guid subjectId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by the snapshot.");

        public Task<AiJobRecord?> GetPendingMarketResearchAsync(
            Guid subjectId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by the snapshot.");

        public Task<IReadOnlyList<AiJobRecord>> ListRecentAsync(int max, CancellationToken cancellationToken)
        {
            Assert.Equal(1, max);
            return Overlapped(RecentJobs);
        }

        public Task<AiJobCounts> GetCountsAsync(CancellationToken cancellationToken) =>
            Overlapped(AiCounts);

        Task<bool> ISendToAiControl.IsEnabledAsync(CancellationToken cancellationToken) =>
            Overlapped(SendToAiEnabled);

        Task<bool> IAutomationIngressStatusQueries.IsEnabledAsync(CancellationToken cancellationToken)
        {
            InFlightWhenIngressRead = Volatile.Read(ref inFlight);
            return Task.FromResult(IngressEnabled);
        }

        public Task<bool> SetEnabledAsync(
            bool enabled,
            ActionActor actor,
            string? reason,
            string operationKey,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by the snapshot.");

        public Task<DateTimeOffset?> GetNewestActivityAtUtcAsync(
            CancellationToken cancellationToken) =>
            Overlapped(LatestAutomationActivityAtUtc);
    }
}
