using Pegasus.Core.Cases;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Vehicle;

namespace Pegasus.Core.Tests.Vehicle;

public sealed class VehicleWorkflowTests
{
    private static readonly DateTimeOffset FixedUtcNow =
        new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor Staff =
        ActionActor.Staff(Guid.Parse("11111111-1111-1111-1111-111111111111"), [StaffRole.User]);

    [Fact]
    public async Task RequestRequiresAnAvailableProfileAndAuthorizedStaffActor()
    {
        var command = RequestCommand();
        var unavailable = new RequestVehicleLookup(
            new RecordingRequestStore(),
            VehicleLookupAvailability.Unavailable,
            new CommittedWorkPublisherDouble());
        await Assert.ThrowsAsync<VehicleLookupUnavailableException>(() =>
            unavailable.ExecuteAsync(command, CancellationToken.None));

        var available = new RequestVehicleLookup(
            new RecordingRequestStore(),
            VehicleLookupAvailability.DevelopmentOfflineReplay,
            new CommittedWorkPublisherDouble());
        await Assert.ThrowsAsync<StaffAuthorizationException>(() =>
            available.ExecuteAsync(
                command with { Actor = ActionActor.SystemWorker("vehicle-test") },
                CancellationToken.None));

        // ProductionLive permits requests; the Web's production profile composes it
        // (the composition itself lives in Program.cs and is not observable from Core).
        Assert.True(VehicleLookupAvailability.ProductionLive.RequestsEnabled);
    }

    [Fact]
    public async Task ExactRequestIsNormalizedAndDelegatedOnce()
    {
        var store = new RecordingRequestStore();
        var publisher = new CommittedWorkPublisherDouble();
        var useCase = new RequestVehicleLookup(
            store,
            VehicleLookupAvailability.DevelopmentOfflineReplay,
            publisher);

        var result = await useCase.ExecuteAsync(RequestCommand(), CancellationToken.None);

        Assert.Equal("AB12CDE", result.Registration);
        var recorded = Assert.Single(store.Commands);
        Assert.Equal("AB12CDE", recorded.Registration);
        Assert.Equal("vehicle-request", recorded.OperationKey);
        Assert.Equal([result.WorkItemId], publisher.ExternalWorkIds);
    }

    [Fact]
    public void AKilometreOdometerIsConvertedToMiles()
    {
        // From DP07EFB's real MOT history: an imported vehicle
        // records in kilometres. The derived Case value is always miles, so
        // consumers that ask for miles stop silently ignoring it.
        // 113,068 km / 1.609344 = 70,257.4 -> 70,257 miles.
        MotTestObservation[] observations =
        [
            new(new DateOnly(2026, 5, 14), "PASSED", null, 113068, VehicleMileageUnit.Kilometres),
            new(new DateOnly(2025, 5, 14), "PASSED", null, 102742, VehicleMileageUnit.Kilometres)
        ];

        var calculation = Assert.IsType<VehicleMileageCalculation>(
            VehicleMileagePolicy.Calculate(observations));

        Assert.Equal(70_257, calculation.Value);
        Assert.Equal(VehicleMileageUnit.Miles, calculation.Unit);
        Assert.Equal(new DateOnly(2026, 5, 14), calculation.ObservedOn);
    }

    [Fact]
    public void TheSameReadingInBothUnitsIsNotAConflict()
    {
        // Comparing before converting made one reading recorded twice, in
        // different units, look like two disagreeing readings and abstain.
        MotTestObservation[] observations =
        [
            new(new DateOnly(2026, 5, 14), "PASSED", null, 100000, VehicleMileageUnit.Kilometres),
            new(new DateOnly(2026, 5, 14), "PASSED", null, 62137, VehicleMileageUnit.Miles)
        ];

        var calculation = Assert.IsType<VehicleMileageCalculation>(
            VehicleMileagePolicy.Calculate(observations));

        Assert.Equal(62_137, calculation.Value);
        Assert.Equal(2, calculation.SupportingObservationCount);
    }

    [Fact]
    public void MileageUsesTheLatestExactObservationAndRejectsLatestDateConflicts()
    {
        MotTestObservation[] observations =
        [
            new(new DateOnly(2030, 4, 1), "passed", null, 22000, VehicleMileageUnit.Miles),
            new(new DateOnly(2029, 4, 1), "passed", null, 15000, VehicleMileageUnit.Miles),
            new(new DateOnly(2030, 4, 1), "passed", null, 22000, VehicleMileageUnit.Miles)
        ];

        var calculation = Assert.IsType<VehicleMileageCalculation>(
            VehicleMileagePolicy.Calculate(observations.Reverse().ToArray()));
        Assert.Equal(22000, calculation.Value);
        Assert.Equal(new DateOnly(2030, 4, 1), calculation.ObservedOn);
        Assert.Equal(2, calculation.SupportingObservationCount);
        Assert.Equal(VehicleMileagePolicy.MethodKey, calculation.MethodKey);

        Assert.Null(VehicleMileagePolicy.Calculate(
        [
            observations[0],
            observations[0] with { Mileage = 22001 }
        ]));
    }

    [Theory]
    [MemberData(nameof(QueueOutcomes))]
    public async Task VehicleProcessorPersistsEveryTypedOutcome(
        VehicleLookupResult result,
        int attemptNumber,
        VehicleLookupWorkState expectedState,
        TimeSpan? expectedRetryDelay)
    {
        var workId = Guid.NewGuid();
        var store = new RecordingWorkStore(new(
            workId,
            Guid.NewGuid(),
            "AB12CDE",
            "vehicle-request",
            VehicleLookupWorkState.Processing,
            attemptNumber,
            FixedUtcNow,
            "lease-token",
            FixedUtcNow.AddMinutes(5)));
        var processor = new ProcessQueuedVehicleLookup(
            store,
            new StubLookupAdapter(result),
            new FixedTimeProvider(FixedUtcNow));

        await processor.ExecuteAsync(workId, CancellationToken.None);

        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(expectedState, recorded.State);
        Assert.Equal(result.Outcome, recorded.Outcome.Result.Outcome);
        if (expectedRetryDelay is { } delay)
        {
            Assert.Equal(VehicleLookupWorkState.RetryScheduled, expectedState);

            // The exact instant, named by the row. "Later than now" also passed
            // when the provider's RetryAfter was ignored in favour of the
            // thirty-second first-attempt default, which is the whole of what
            // this row exists to prove.
            Assert.Equal(FixedUtcNow + delay, recorded.DueAtUtc);
        }
        else
        {
            Assert.Null(recorded.DueAtUtc);
        }
    }

    /// <summary>
    /// The processor hands the store the MOT mileage estimate for the day the
    /// answer was retrieved (operator, 16 October 2026) beside the latest
    /// exact reading; an answer with no evidence carries none.
    /// </summary>
    [Fact]
    public async Task ProcessorCarriesTheEstimateForTheRetrievalDate()
    {
        // Invented yearly tests; the answer is retrieved a year after the last.
        MotTestObservation[] history =
        [
            new(new DateOnly(2027, 5, 6), "PASSED", null, 10_000, VehicleMileageUnit.Miles),
            new(new DateOnly(2028, 5, 6), "PASSED", null, 19_000, VehicleMileageUnit.Miles),
            new(new DateOnly(2029, 5, 6), "PASSED", null, 29_000, VehicleMileageUnit.Miles),
            new(new DateOnly(2030, 5, 6), "PASSED", null, 38_500, VehicleMileageUnit.Miles)
        ];
        var retrievedOn = DateOnly.FromDateTime(FixedUtcNow.UtcDateTime);

        var answered = await ProcessAsync(Result(
            VehicleLookupOutcome.Current,
            vehicle: new("Example", "Model", 2020, 1600, "Petrol"),
            motTests: history));
        var notFound = await ProcessAsync(Result(VehicleLookupOutcome.NotFound));

        var estimate = Assert.IsType<MotMileageEstimate>(answered.Estimate);
        Assert.Equal(MotMileageEstimateKind.Estimate, estimate.Kind);
        Assert.Equal(retrievedOn, estimate.AsOf);
        Assert.Equal(MotMileageEstimationPolicy.Estimate(history, retrievedOn).Miles, estimate.Miles);
        Assert.Equal(VehicleMileagePolicy.Calculate(history), answered.Mileage);
        Assert.Null(notFound.Estimate);

        static async Task<VehicleLookupProcessedOutcome> ProcessAsync(VehicleLookupResult result)
        {
            var workId = Guid.NewGuid();
            var store = new RecordingWorkStore(new(
                workId,
                Guid.NewGuid(),
                "AB12CDE",
                "vehicle-request",
                VehicleLookupWorkState.Processing,
                1,
                FixedUtcNow,
                "lease-token",
                FixedUtcNow.AddMinutes(5)));
            await new ProcessQueuedVehicleLookup(
                store,
                new StubLookupAdapter(result),
                new FixedTimeProvider(FixedUtcNow)).ExecuteAsync(workId, CancellationToken.None);
            return Assert.Single(store.Recorded).Outcome;
        }
    }

    [Fact]
    public async Task ATimeoutIsRecordedAndRescheduledAndTheCallersCancellationThrows()
    {
        var workId = Guid.NewGuid();
        var store = new RecordingWorkStore(new(
            workId,
            Guid.NewGuid(),
            "AB12CDE",
            "vehicle-request",
            VehicleLookupWorkState.Processing,
            1,
            FixedUtcNow,
            "lease-token",
            FixedUtcNow.AddMinutes(5)));
        var processor = new ProcessQueuedVehicleLookup(
            store,
            new ThrowingLookupAdapter(new TaskCanceledException("timeout", new TimeoutException())),
            new FixedTimeProvider(FixedUtcNow));

        await processor.ExecuteAsync(workId, CancellationToken.None);

        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(VehicleLookupWorkState.RetryScheduled, recorded.State);
        Assert.Equal(FixedUtcNow.AddSeconds(30), recorded.DueAtUtc);

        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            processor.ExecuteAsync(workId, caller.Token));
        Assert.Single(store.Recorded);
    }

    [Fact]
    public async Task TypedDispatcherInvokesExactlyOneHandlerAndDeniesUnknownKinds()
    {
        var workId = Guid.NewGuid();
        var custody = new RecordingCustodyProcessor();
        var vehicle = new RecordingVehicleProcessor();
        var reader = new MutableExternalWorkReader(new(workId, ExternalWorkKinds.VehicleLookup));
        var dispatcher = new ProcessQueuedExternalWork(reader, custody, vehicle);

        await dispatcher.ExecuteAsync(workId, CancellationToken.None);
        Assert.Empty(custody.ProcessedIds);
        Assert.Equal([workId], vehicle.ProcessedIds);

        reader.Work = new(workId, "unknown_work_kind");
        await Assert.ThrowsAsync<UnknownExternalWorkKindException>(() =>
            dispatcher.ExecuteAsync(workId, CancellationToken.None));
        Assert.Empty(custody.ProcessedIds);
        Assert.Equal([workId], vehicle.ProcessedIds);
    }

    public static TheoryData<VehicleLookupResult, int, VehicleLookupWorkState, TimeSpan?> QueueOutcomes()
    {
        return new()
        {
            {
                Result(
                    VehicleLookupOutcome.Current,
                    vehicle: new("Example", "Model", 2020, 1600, "Petrol"),
                    motTests:
                    [
                        new(
                            new DateOnly(2030, 1, 2),
                            "passed",
                            new DateOnly(2031, 1, 1),
                            12000,
                            VehicleMileageUnit.Miles)
                    ]),
                1,
                VehicleLookupWorkState.Completed,
                null
            },
            {
                Result(
                    VehicleLookupOutcome.Stale,
                    vehicle: new("Example", "Model", 2020, 1600, "Petrol")),
                1,
                VehicleLookupWorkState.Completed,
                null
            },
            {
                Result(
                    VehicleLookupOutcome.Partial,
                    vehicle: new("Example", null, null, null, null)),
                1,
                VehicleLookupWorkState.Completed,
                null
            },
            { Result(VehicleLookupOutcome.NotFound), 1, VehicleLookupWorkState.Completed, null },
            {
                Result(
                    VehicleLookupOutcome.Throttled,
                    failure: new("throttled", true, TimeSpan.FromMinutes(3))),
                1,
                VehicleLookupWorkState.RetryScheduled,
                // RetryAfter, which exceeds the thirty-second first-attempt default.
                TimeSpan.FromMinutes(3)
            },
            {
                Result(VehicleLookupOutcome.Failed, failure: new("provider_error", false)),
                1,
                VehicleLookupWorkState.Failed,
                null
            },
            {
                Result(VehicleLookupOutcome.Failed, failure: new("provider_error", true)),
                5,
                VehicleLookupWorkState.Failed,
                null
            },
            {
                Result(VehicleLookupOutcome.Unavailable, failure: new("fixture_unavailable", false)),
                1,
                VehicleLookupWorkState.Completed,
                null
            }
        };
    }

    /// <summary>
    /// The estimate is derived with the answer's first-registration date, so
    /// a single MOT reading is carried forward at the lifetime rate.
    /// </summary>
    [Fact]
    public void DeriveHandsTheFirstRegistrationDateToTheEstimate()
    {
        // Invented: one test, 1,000 days after first registration.
        var retrievedOn = DateOnly.FromDateTime(FixedUtcNow.UtcDateTime);
        var testedOn = retrievedOn.AddDays(-200);
        MotTestObservation[] history = [new(testedOn, "PASSED", null, 30_000, VehicleMileageUnit.Miles)];
        var result = Result(
            VehicleLookupOutcome.Current,
            vehicle: new("Example", "Model", 2020, 1600, "Petrol"),
            motTests: history) with { FirstRegisteredOn = testedOn.AddDays(-1_000) };

        var estimate = Assert.IsType<MotMileageEstimate>(VehicleLookupProcessedOutcome.Derive(result).Estimate);

        Assert.Equal(36_000L, estimate.Miles);
        Assert.Equal(testedOn.AddDays(-1_000), estimate.Evidence.Lifetime?.StartedOn);
    }

    private static VehicleLookupResult Result(
        VehicleLookupOutcome outcome,
        VehicleDetails? vehicle = null,
        MotTestObservation[]? motTests = null,
        VehicleLookupFailure? failure = null) =>
        new(
            "AB12CDE",
            outcome,
            "offline-replay",
            "fixture-v1",
            $"response-{outcome}",
            FixedUtcNow,
            EffectiveAtUtc: null,
            SourceObservedAtUtc: vehicle is null && (motTests is null || motTests.Length == 0)
                ? null
                : FixedUtcNow.AddDays(-1),
            vehicle,
            motTests ?? [],
            failure);

    private static RequestVehicleLookupCommand RequestCommand() =>
        new(
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            3,
            "AB12CDE",
            Staff,
            " vehicle-request ",
            "lease-token");

    private sealed class RecordingRequestStore : IRequestVehicleLookupStore
    {
        public List<RequestVehicleLookupCommand> Commands { get; } = [];

        public Task<RequestedVehicleLookup> RequestAsync(
            RequestVehicleLookupCommand command,
            CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(new RequestedVehicleLookup(
                Guid.NewGuid(),
                command.CaseId,
                command.Registration,
                VehicleLookupWorkState.Pending,
                command.ExpectedCaseVersion + 1,
                false));
        }
    }

    private sealed class StubLookupAdapter(VehicleLookupResult result) : IVehicleLookupAdapter
    {
        public Task<VehicleLookupResult> LookupAsync(
            VehicleLookupRequest request,
            CancellationToken cancellationToken) => Task.FromResult(result);
    }

    private sealed class ThrowingLookupAdapter(Exception exception) : IVehicleLookupAdapter
    {
        public Task<VehicleLookupResult> LookupAsync(
            VehicleLookupRequest request,
            CancellationToken cancellationToken) => Task.FromException<VehicleLookupResult>(exception);
    }

    private sealed class RecordingWorkStore(VehicleLookupWorkItem work) : IVehicleLookupWorkStore
    {
        public List<(
            VehicleLookupProcessedOutcome Outcome,
            VehicleLookupWorkState State,
            DateTimeOffset? DueAtUtc)> Recorded { get; } = [];

        public Task<VehicleLookupWorkItem?> ClaimProcessingAsync(
            Guid workItemId,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) =>
            Task.FromResult<VehicleLookupWorkItem?>(work);

        public Task RecordOutcomeAsync(
            Guid workItemId,
            string leaseToken,
            VehicleLookupProcessedOutcome outcome,
            VehicleLookupWorkState state,
            DateTimeOffset? dueAtUtc,
            DateTimeOffset recordedAtUtc,
            CancellationToken cancellationToken)
        {
            Recorded.Add((outcome, state, dueAtUtc));
            return Task.CompletedTask;
        }
    }

    private sealed class MutableExternalWorkReader(QueuedExternalWork work)
        : IQueuedExternalWorkReader
    {
        public QueuedExternalWork Work { get; set; } = work;

        public Task<QueuedExternalWork?> GetAsync(
            Guid workItemId,
            CancellationToken cancellationToken) =>
            Task.FromResult<QueuedExternalWork?>(Work);
    }

    private sealed class RecordingCustodyProcessor : IProcessQueuedCustody
    {
        public List<Guid> ProcessedIds { get; } = [];

        public Task ExecuteAsync(Guid workId, CancellationToken cancellationToken)
        {
            ProcessedIds.Add(workId);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingVehicleProcessor : IProcessQueuedVehicleLookup
    {
        public List<Guid> ProcessedIds { get; } = [];

        public Task ExecuteAsync(Guid workItemId, CancellationToken cancellationToken)
        {
            ProcessedIds.Add(workItemId);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
