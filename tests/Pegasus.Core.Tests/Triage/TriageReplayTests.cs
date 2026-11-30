using Pegasus.Core.Identity;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Triage;

public sealed class TriageReplayTests
{
    [Theory]
    [InlineData(CaseLifecycleState.Review, false, false, false, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, false, false, false, true)]
    [InlineData(CaseLifecycleState.ReportPreparation, true, false, false, false)]
    [InlineData(CaseLifecycleState.ReportSent, false, false, false, false)]
    [InlineData(CaseLifecycleState.Held, false, true, false, false)]
    [InlineData(CaseLifecycleState.NotReady, false, false, true, false)]
    [InlineData(CaseLifecycleState.PrincipalCancelled, false, false, false, false)]
    public void AutomaticTriageLinkUsesThePreReportRule(
        CaseLifecycleState state, bool reportSent, bool archived, bool leased, bool expected)
    {
        Assert.Equal(expected, TriageCasePairing.CanLinkTarget(state, reportSent, archived,
            leased ? ActorKind.Staff : null, leased ? DateTimeOffset.UnixEpoch.AddMinutes(1) : null,
            DateTimeOffset.UnixEpoch));
    }

    [Theory]
    [InlineData(TriageState.Open, true, TriageState.Completed)]
    [InlineData(TriageState.AwaitingInformation, true, TriageState.Completed)]
    [InlineData(TriageState.FindingRecorded, true, TriageState.Completed)]
    [InlineData(TriageState.Open, false, TriageState.Cancelled)]
    [InlineData(TriageState.AwaitingInformation, false, TriageState.Cancelled)]
    public void LinkingToTheInstructionCaseClosesAnOpenTriage(
        TriageState current, bool hasFinding, TriageState expected)
    {
        var closure = TriageLifecycleRules.ClosureOnInstructionLink(current, hasFinding, "QDOS26119");

        Assert.Equal(expected, closure?.State);
        Assert.Equal(
            hasFinding
                ? "Completed: linked to QDOS26119."
                : "Cancelled: linked to QDOS26119 before a finding was recorded.",
            closure?.Reason);
    }

    [Theory]
    [InlineData(TriageState.Completed)]
    [InlineData(TriageState.Cancelled)]
    public void LinkingLeavesAClosedTriageAsItIs(TriageState current) =>
        Assert.Null(TriageLifecycleRules.ClosureOnInstructionLink(current, hasFinding: true, "QDOS26119"));

    [Fact]
    public async Task CreationReplayAttemptsPairingAndStillReturnsItsHistoricalCreationResult()
    {
        var created = CreateRecord(TriageState.Open, 0);
        var candidate = new TriageCaseLinkCandidate(created.CaseId, 0, Guid.NewGuid(), 0, "fixture-match", 1);
        var store = new ReplayStore { CreationResult = created, PairingCandidates = [candidate], FailFirstPairingWrite = true };
        var images = new RecordingImagePairing();
        var command = new CreateTriageFromIntake(store, new TriageCasePairing(store), images);
        var evidence = new IntakeEvidence(IntakeEvidenceSource.SystemDefault, IntakeEvidenceStrength.Strong,
            IntakeEvidenceFinding.AcceptedTriageMatch, created.NormalizedVehicleRegistration,
            "Accepted creation replay fixture.", "fixture-match", 1);
        var request = new CreateTriageFromIntakeRequest(created.Origin!, created.NormalizedVehicleRegistration,
            evidence, ActionActor.SystemWorker("creation-replay"), "creation-replay");
        Assert.Equal(created, await command.ExecuteAsync(request, CancellationToken.None));
        Assert.Single(store.PairingCandidates);
        Assert.Equal(created, await command.ExecuteAsync(request, CancellationToken.None));
        Assert.Empty(store.PairingCandidates);
        Assert.Equal(2, store.PairingActors.Count);
        // Each creation, replay included, asks for the vehicle images waiting for the Triage Case.
        Assert.Equal([created.CaseId, created.CaseId], images.CaseIds);
    }

    private static ActionActor CreationActor(string key) => key switch
    {
        "staff" => ActionActor.Staff(Guid.NewGuid(), [StaffRole.User]),
        "automation" => ActionActor.Automation("grant-1"),
        "worker" => ActionActor.SystemWorker("intake-processing"),
        _ => throw new ArgumentOutOfRangeException(nameof(key))
    };

    /// <summary>
    /// R1361: Open the Triage by hand is refused for a Principal API
    /// submission; the system worker still opens a declared Triage request's
    /// Case, and staff still open one from any other channel.
    /// </summary>
    [Theory]
    [InlineData(IntakeSourceChannel.PrincipalApi, "staff", true)]
    [InlineData(IntakeSourceChannel.PrincipalApi, "automation", true)]
    [InlineData(IntakeSourceChannel.PrincipalApi, "worker", false)]
    [InlineData(IntakeSourceChannel.Mailbox, "staff", false)]
    [InlineData(IntakeSourceChannel.ManualUpload, "automation", false)]
    public async Task OpeningATriageByHandIsRefusedOnlyForAPrincipalApiSubmission(
        IntakeSourceChannel channel, string actorKey, bool refused)
    {
        var created = CreateRecord(TriageState.Open, 0);
        var store = new ReplayStore { CreationResult = created };
        var images = new RecordingImagePairing();
        var command = new CreateTriageFromIntake(store, new TriageCasePairing(store), images);
        var evidence = new IntakeEvidence(IntakeEvidenceSource.SystemDefault, IntakeEvidenceStrength.Strong,
            IntakeEvidenceFinding.AcceptedTriageMatch, created.NormalizedVehicleRegistration,
            "Accepted Triage fixture.", "fixture-match", 1);
        var request = new CreateTriageFromIntakeRequest(
            created.Origin! with { SourceIdentity = new(channel, "triage-origin-receipt") },
            created.NormalizedVehicleRegistration,
            evidence,
            CreationActor(actorKey),
            "open-triage");

        if (refused)
        {
            await Assert.ThrowsAsync<PrincipalSubmissionNotSortableException>(
                () => command.ExecuteAsync(request, CancellationToken.None));
            Assert.Empty(images.CaseIds);
        }
        else
        {
            Assert.Equal(created, await command.ExecuteAsync(request, CancellationToken.None));
            Assert.Equal([created.CaseId], images.CaseIds);
        }
    }

    private sealed class RecordingImagePairing : IImageIntakeCasePairing
    {
        public List<Guid> CaseIds { get; } = [];

        public Task<ImageIntakePairingResult> PairAcceptedCaseAsync(Guid caseId, CancellationToken cancellationToken)
        {
            CaseIds.Add(caseId);
            return Task.FromResult(new ImageIntakePairingResult(0, 0, 0));
        }

        public Task<ImageIntakePairingResult> PairRegisteredReceiptAsync(
            Guid receiptId, CancellationToken cancellationToken, ImageIntakeDetail? registered = null) =>
            throw new NotSupportedException();

        public Task<ImageIntakePairingResult> ReconcileAsync(int maximumItems, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task AutomaticPairingSurfacesAFailedWriteAndRetriesWithoutSkippingOtherWork()
    {
        var first = new TriageCaseLinkCandidate(Guid.NewGuid(), 0, Guid.NewGuid(), 0, "fixture-match", 1);
        var second = new TriageCaseLinkCandidate(Guid.NewGuid(), 0, Guid.NewGuid(), 0, "fixture-match", 1);
        var store = new ReplayStore { PairingCandidates = [first, second], FailFirstPairingWrite = true };
        var pairing = new TriageCasePairing(store);
        Assert.Equal(new TriageCasePairingResult(2, 1, 1, nameof(InvalidOperationException)),
            await pairing.ReconcileAsync(2, CancellationToken.None));
        Assert.Equal(new TriageCasePairingResult(1, 1, 0),
            await pairing.PairTriageAsync(first.CaseId, CancellationToken.None));
        Assert.Equal(new TriageCasePairingResult(0, 0, 0),
            await pairing.PairAcceptedCaseAsync(first.InstructionCaseId, CancellationToken.None));
        Assert.All(store.PairingActors, actor =>
        {
            Assert.Equal(ActorKind.SystemWorker, actor.Kind);
            Assert.Equal(TriageCasePairing.ActorId, actor.SubjectId);
        });
    }

    /// <summary>
    /// The Worker asks for Triage pairing every minute and usually nothing is
    /// waiting. Such a pass reports nothing; a candidate read that fails is
    /// counted as a failure, and a pass with a candidate links it.
    /// </summary>
    [Fact]
    public async Task APairingPassCountsWhatItFoundLinkedAndFailedToRead()
    {
        var store = new ReplayStore();
        var pairing = new TriageCasePairing(store);

        Assert.Equal(new TriageCasePairingResult(0, 0, 0), await pairing.ReconcileAsync(50, CancellationToken.None));

        store.CandidateReadFailure = new InvalidOperationException("Injected candidate read failure.");
        Assert.Equal(new TriageCasePairingResult(0, 0, 1, nameof(InvalidOperationException)),
            await pairing.ReconcileAsync(50, CancellationToken.None));

        store.CandidateReadFailure = null;
        store.PairingCandidates.Add(new TriageCaseLinkCandidate(Guid.NewGuid(), 0, Guid.NewGuid(), 0, "fixture-match", 1));
        Assert.Equal(new TriageCasePairingResult(1, 1, 0), await pairing.ReconcileAsync(50, CancellationToken.None));
    }

    private static readonly Guid TriageCaseId = Guid.NewGuid();
    private static readonly Guid PrincipalId = Guid.NewGuid();
    private static readonly Guid SupersededFindingId = Guid.NewGuid();
    private static readonly ActionActor Actor =
        ActionActor.Automation("triage-replay-test");

    [Theory]
    [InlineData(ReplayCommand.RecordFinding)]
    [InlineData(ReplayCommand.SupersedeFinding)]
    [InlineData(ReplayCommand.AwaitInformation)]
    [InlineData(ReplayCommand.Complete)]
    [InlineData(ReplayCommand.Cancel)]
    [InlineData(ReplayCommand.Reopen)]
    public async Task ExactReplayReturnsCommittedSnapshotBeforeCurrentStateRules(
        ReplayCommand command)
    {
        var expected = CreateRecord(ResultState(command), version: 4);
        var store = new ReplayStore
        {
            Replay = new(expected)
        };

        var actual = await ExecuteAsync(command, store);

        Assert.Equal(expected, actual);
        Assert.Equal(command, store.ProbedCommand);
        Assert.Equal(1, store.ProbeCount);
        Assert.Equal(0, store.QueryCount);
        Assert.Equal(0, store.MutationCount);
    }

    [Theory]
    [InlineData(ReplayCommand.RecordFinding)]
    [InlineData(ReplayCommand.SupersedeFinding)]
    [InlineData(ReplayCommand.AwaitInformation)]
    [InlineData(ReplayCommand.Complete)]
    [InlineData(ReplayCommand.Cancel)]
    [InlineData(ReplayCommand.Reopen)]
    public async Task AlteredReplayConflictIsReturnedBeforeCurrentStateRules(
        ReplayCommand command)
    {
        var conflict = new TriageOperationConflictException(TriageCaseId, OperationKey(command));
        var store = new ReplayStore
        {
            ProbeFailure = conflict
        };

        var actual = await Assert.ThrowsAsync<TriageOperationConflictException>(
            () => ExecuteAsync(command, store));

        Assert.Same(conflict, actual);
        Assert.Equal(command, store.ProbedCommand);
        Assert.Equal(1, store.ProbeCount);
        Assert.Equal(0, store.QueryCount);
        Assert.Equal(0, store.MutationCount);
    }

    [Theory]
    [InlineData(ReplayCommand.RecordFinding)]
    [InlineData(ReplayCommand.SupersedeFinding)]
    [InlineData(ReplayCommand.AwaitInformation)]
    [InlineData(ReplayCommand.Complete)]
    [InlineData(ReplayCommand.Cancel)]
    [InlineData(ReplayCommand.Reopen)]
    public async Task NewOperationStillFailsClosedAgainstCurrentState(
        ReplayCommand command)
    {
        var store = new ReplayStore
        {
            Current = CreateDetail(InvalidCurrentState(command))
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(command, store));

        Assert.Equal(command, store.ProbedCommand);
        Assert.Equal(1, store.ProbeCount);
        Assert.Equal(1, store.QueryCount);
        Assert.Equal(0, store.MutationCount);
    }

    /// <summary>
    /// Complete and Await information ask for no reason: each writes its own
    /// fixed history text into the one state change the store records.
    /// </summary>
    [Theory]
    [InlineData(ReplayCommand.Complete, TriageState.FindingRecorded, CompleteTriage.Reason)]
    [InlineData(ReplayCommand.AwaitInformation, TriageState.Open, AwaitTriageInformation.Reason)]
    [InlineData(ReplayCommand.AwaitInformation, TriageState.FindingRecorded, AwaitTriageInformation.Reason)]
    public async Task AReasonlessTransitionWritesItsFixedHistoryText(
        ReplayCommand command,
        TriageState current,
        string expectedText)
    {
        var store = new ReplayStore
        {
            Current = CreateDetail(current),
            AcceptsStateChange = true
        };

        await ExecuteAsync(command, store);

        var changed = Assert.IsType<TriageMutationRequest>(store.StateChange);
        Assert.Equal(expectedText, changed.Reason);
        Assert.Equal(OperationKey(command), changed.OperationKey);
        Assert.Equal(ResultState(command), store.TargetState);
        Assert.Equal(1, store.MutationCount);
    }

    /// <summary>
    /// A mutation that needs only the Triage's state reads its record, not the
    /// findings, evidence, history and files of its detail; a mutation that
    /// reads the findings still reads the detail.
    /// </summary>
    [Theory]
    [InlineData(ReplayCommand.Complete, 0)]
    [InlineData(ReplayCommand.Cancel, 0)]
    [InlineData(ReplayCommand.RecordFinding, 1)]
    public async Task AMutationReadsTheDetailOnlyWhenItNeedsTheFindings(
        ReplayCommand command,
        int expectedDetailReads)
    {
        var store = new ReplayStore
        {
            Current = CreateDetail(InvalidCurrentState(command))
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteAsync(command, store));

        Assert.Equal(1, store.QueryCount);
        Assert.Equal(expectedDetailReads, store.DetailQueryCount);
    }

    /// <summary>
    /// Unassign asks for no reason either: Core writes its fixed history
    /// text into the one mutation the store records.
    /// </summary>
    [Fact]
    public async Task UnassignWritesItsFixedHistoryText()
    {
        var store = new ReplayStore
        {
            Current = CreateDetail(TriageState.Open),
            AcceptsUnassign = true
        };

        await new UnassignTriage(store).ExecuteAsync(
            new TriageTransitionRequest(TriageCaseId, 3, Actor, "triage-replay-unassign"),
            CancellationToken.None);

        var unassigned = Assert.IsType<TriageMutationRequest>(store.Unassigned);
        Assert.Equal(UnassignTriage.Reason, unassigned.Reason);
        Assert.Equal("triage-replay-unassign", unassigned.OperationKey);
        Assert.Equal(3, unassigned.ExpectedVersion);
        Assert.Equal(1, store.MutationCount);
    }

    [Theory]
    [InlineData(TriageState.Open)]
    [InlineData(TriageState.AwaitingInformation)]
    [InlineData(TriageState.Completed)]
    [InlineData(TriageState.Cancelled)]
    public async Task CompleteIsRefusedInEveryStateButFindingRecorded(TriageState current)
    {
        var store = new ReplayStore
        {
            Current = CreateDetail(current),
            AcceptsStateChange = true
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ExecuteAsync(ReplayCommand.Complete, store));

        Assert.Null(store.StateChange);
        Assert.Equal(0, store.MutationCount);
    }

    [Theory]
    [InlineData(TriageState.AwaitingInformation)]
    [InlineData(TriageState.Completed)]
    [InlineData(TriageState.Cancelled)]
    public async Task AwaitInformationKeepsItsStateRule(TriageState current)
    {
        var store = new ReplayStore
        {
            Current = CreateDetail(current),
            AcceptsStateChange = true
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ExecuteAsync(ReplayCommand.AwaitInformation, store));

        Assert.Null(store.StateChange);
    }

    private static Task<TriageRecord> ExecuteAsync(
        ReplayCommand command,
        ITriageStore store) => command switch
    {
        ReplayCommand.RecordFinding => new RecordTriageFinding(store).ExecuteAsync(
            FindingRequest(command, superseding: false),
            CancellationToken.None),
        ReplayCommand.SupersedeFinding => new SupersedeTriageFinding(store).ExecuteAsync(
            FindingRequest(command, superseding: true),
            CancellationToken.None),
        ReplayCommand.AwaitInformation => new AwaitTriageInformation(store).ExecuteAsync(
            TransitionRequest(command),
            CancellationToken.None),
        ReplayCommand.Complete => new CompleteTriage(store).ExecuteAsync(
            TransitionRequest(command),
            CancellationToken.None),
        ReplayCommand.Cancel => new CancelTriage(store).ExecuteAsync(
            MutationRequest(command),
            CancellationToken.None),
        ReplayCommand.Reopen => new ReopenTriage(store).ExecuteAsync(
            MutationRequest(command),
            CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };

    private static RecordTriageFindingRequest FindingRequest(
        ReplayCommand command,
        bool superseding) => new(
        TriageCaseId,
        3,
        Actor,
        OperationKey(command),
        "Retained triage evidence",
        RoadworthinessFinding.Unroadworthy,
        AssessmentFinding.TotalLoss,
        superseding ? SupersededFindingId : null);

    private static TriageMutationRequest MutationRequest(ReplayCommand command) => new(
        TriageCaseId,
        3,
        Actor,
        OperationKey(command),
        "Required lifecycle transition");

    private static TriageTransitionRequest TransitionRequest(ReplayCommand command) => new(
        TriageCaseId,
        3,
        Actor,
        OperationKey(command));

    private static string OperationKey(ReplayCommand command) =>
        $"triage-replay-{command}";

    private static TriageState ResultState(ReplayCommand command) => command switch
    {
        ReplayCommand.RecordFinding or ReplayCommand.SupersedeFinding =>
            TriageState.FindingRecorded,
        ReplayCommand.AwaitInformation => TriageState.AwaitingInformation,
        ReplayCommand.Complete => TriageState.Completed,
        ReplayCommand.Cancel => TriageState.Cancelled,
        ReplayCommand.Reopen => TriageState.Open,
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };

    private static TriageState InvalidCurrentState(ReplayCommand command) => command switch
    {
        ReplayCommand.RecordFinding => TriageState.Completed,
        ReplayCommand.SupersedeFinding => TriageState.Cancelled,
        ReplayCommand.AwaitInformation => TriageState.AwaitingInformation,
        ReplayCommand.Complete => TriageState.Open,
        ReplayCommand.Cancel => TriageState.Cancelled,
        ReplayCommand.Reopen => TriageState.Open,
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };

    private static TriageDetail CreateDetail(TriageState state) => new(
        CreateRecord(state, version: 3),
        DateTimeOffset.UnixEpoch,
        [],
        [],
        [],
        []);

    private static TriageRecord CreateRecord(TriageState state, long version) => new(
        TriageCaseId,
        new(
            Guid.NewGuid(),
            new(IntakeSourceChannel.ManualUpload, "triage-replay-receipt"),
            new string('b', 64),
            Guid.NewGuid()),
        "AB12CDE",
        state,
        null,
        null,
        version,
        "t.QDOS26001",
        PrincipalId);

    public enum ReplayCommand
    {
        RecordFinding,
        SupersedeFinding,
        AwaitInformation,
        Complete,
        Cancel,
        Reopen
    }

    private sealed class ReplayStore : ITriageStore
    {
        public Task<int> CountAsync(IReadOnlyCollection<TriageState>? state, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public TriageRecord? CreationResult { get; init; }
        public List<TriageCaseLinkCandidate> PairingCandidates { get; init; } = [];
        public List<ActionActor> PairingActors { get; } = [];
        public bool FailFirstPairingWrite { get; set; }
        public Exception? CandidateReadFailure { get; set; }
        public Task<IReadOnlyList<TriageCaseLinkCandidate>> ListAutomaticLinkCandidatesAsync(
            Guid? triageCaseId, Guid? instructionCaseId, int maximumItems, CancellationToken cancellationToken) =>
            CandidateReadFailure is { } failure
                ? Task.FromException<IReadOnlyList<TriageCaseLinkCandidate>>(failure)
                : Task.FromResult<IReadOnlyList<TriageCaseLinkCandidate>>(PairingCandidates
                    .Where(item => (triageCaseId is null || item.CaseId == triageCaseId)
                        && (instructionCaseId is null || item.InstructionCaseId == instructionCaseId)).Take(maximumItems).ToArray());
        public Task<bool> AddSystemNoteAsync(
            Guid triageCaseId, ActionActor actor, string operationKey, string note, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<bool> LinkAutomaticallyAsync(
            TriageCaseLinkCandidate candidate, ActionActor actor, CancellationToken cancellationToken)
        {
            PairingActors.Add(actor);
            if (FailFirstPairingWrite)
            {
                FailFirstPairingWrite = false;
                throw new InvalidOperationException("Injected link transaction failure.");
            }
            return Task.FromResult(PairingCandidates.Remove(candidate));
        }

        public TriageOperationReplay? Replay { get; init; }

        public Exception? ProbeFailure { get; init; }

        public TriageDetail? Current { get; init; }

        public ReplayCommand? ProbedCommand { get; private set; }

        public int ProbeCount { get; private set; }

        public int QueryCount { get; private set; }
        public int DetailQueryCount { get; private set; }

        public int MutationCount { get; private set; }

        /// <summary>A state change is recorded and answered rather than refused.</summary>
        public bool AcceptsStateChange { get; init; }

        public TriageMutationRequest? StateChange { get; private set; }

        /// <summary>An unassignment is recorded and answered rather than refused.</summary>
        public bool AcceptsUnassign { get; init; }

        public TriageMutationRequest? Unassigned { get; private set; }

        public TriageState? TargetState { get; private set; }

        public Task<TriageOperationReplay?> ProbeRecordFindingReplayAsync(
            RecordTriageFindingRequest request,
            CancellationToken cancellationToken) =>
            ProbeAsync(ReplayCommand.RecordFinding, cancellationToken);

        public Task<TriageOperationReplay?> ProbeSupersedeFindingReplayAsync(
            RecordTriageFindingRequest request,
            CancellationToken cancellationToken) =>
            ProbeAsync(ReplayCommand.SupersedeFinding, cancellationToken);

        public Task<TriageOperationReplay?> ProbeStateChangeReplayAsync(
            TriageMutationRequest request,
            TriageState targetState,
            CancellationToken cancellationToken) =>
            ProbeAsync(
                targetState switch
                {
                    TriageState.AwaitingInformation => ReplayCommand.AwaitInformation,
                    TriageState.Completed => ReplayCommand.Complete,
                    TriageState.Cancelled => ReplayCommand.Cancel,
                    TriageState.Open => ReplayCommand.Reopen,
                    _ => throw new ArgumentOutOfRangeException(nameof(targetState))
                },
                cancellationToken);

        public Task<TriageOperationReplay?> ProbeLinkResponseEvidenceReplayAsync(
            TriageResponseEvidenceLinkRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<TriageOperationReplay?>(null);

        public Task<TriageOperationReplay?> ProbeUnlinkResponseEvidenceReplayAsync(
            TriageResponseEvidenceUnlinkRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<TriageOperationReplay?>(null);

        public Task<TriageRecord?> GetRecordAsync(Guid caseId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            QueryCount++;
            return Task.FromResult(Current?.Record);
        }

        public Task<TriageDetail?> GetAsync(Guid caseId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            QueryCount++;
            DetailQueryCount++;
            return Task.FromResult(Current);
        }

        public Task<TriageSummary?> GetByOriginReceiptAsync(
            Guid originReceiptId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("Not used by these tests.");

        public Task<IReadOnlyList<TriageSummary>> ListAsync(
            IReadOnlyCollection<TriageState>? state,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TriageSummary>>([]);

        public Task<IReadOnlyList<TriageSentEvidenceReference>> ListSentEvidenceReferencesAsync(
            Guid caseId,
            int maximumResults,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TriageSentEvidenceReference>>([]);

        public Task<TriageRecord> CreateAsync(
            CreateTriageFromIntakeRequest request,
            CancellationToken cancellationToken) => CreationResult is null
                ? UnexpectedMutation<TriageRecord>() : Task.FromResult(CreationResult);

        public Task<TriageRecord> AssignAsync(
            AssignTriageRequest request,
            CancellationToken cancellationToken) => UnexpectedMutation<TriageRecord>();

        public Task<TriageRecord> UnassignAsync(
            TriageMutationRequest request,
            CancellationToken cancellationToken)
        {
            if (!AcceptsUnassign)
            {
                return UnexpectedMutation<TriageRecord>();
            }

            MutationCount++;
            Unassigned = request;
            return Task.FromResult(CreateRecord(TriageState.Open, request.ExpectedVersion + 1));
        }

        public Task<TriageRecord> RecordFindingAsync(
            RecordTriageFindingRequest request,
            CancellationToken cancellationToken) => UnexpectedMutation<TriageRecord>();

        public Task<TriageRecord> SupersedeFindingAsync(
            RecordTriageFindingRequest request,
            CancellationToken cancellationToken) => UnexpectedMutation<TriageRecord>();

        public Task LinkResponseEvidenceAsync(
            TriageResponseEvidenceLinkRequest request,
            CancellationToken cancellationToken) => UnexpectedMutation();

        public Task UnlinkResponseEvidenceAsync(
            TriageResponseEvidenceUnlinkRequest request,
            CancellationToken cancellationToken) => UnexpectedMutation();

        public Task<TriageRecord> ChangeStateAsync(
            TriageMutationRequest request,
            TriageState targetState,
            CancellationToken cancellationToken)
        {
            if (!AcceptsStateChange)
            {
                return UnexpectedMutation<TriageRecord>();
            }

            MutationCount++;
            StateChange = request;
            TargetState = targetState;
            return Task.FromResult(CreateRecord(targetState, request.ExpectedVersion + 1));
        }

        public Task LinkCaseAsync(
            TriageCaseLinkRequest request,
            CancellationToken cancellationToken) => UnexpectedMutation();

        public Task UnlinkCaseAsync(
            TriageCaseLinkRequest request,
            CancellationToken cancellationToken) => UnexpectedMutation();


        private Task<TriageOperationReplay?> ProbeAsync(
            ReplayCommand command,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ProbeCount++;
            ProbedCommand = command;
            if (ProbeFailure is not null)
            {
                throw ProbeFailure;
            }

            return Task.FromResult(Replay);
        }

        private Task UnexpectedMutation()
        {
            MutationCount++;
            return Task.FromException(new NotSupportedException("Unexpected mutation."));
        }

        private Task<T> UnexpectedMutation<T>()
        {
            MutationCount++;
            return Task.FromException<T>(new NotSupportedException("Unexpected mutation."));
        }
    }
}
