using System.Collections.Concurrent;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.Tests.Workflow;

public sealed class TidySentCaseCorrespondenceTests
{
    private const string Mailbox = "engineers@collisionengineers.example";
    private const string OtherMailbox = "info@collisionengineers.example";

    // A gate that is never opened fails the test after this long instead of hanging CI.
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(30);

    // Long enough for a send the loop wrongly let run beside another to arrive.
    private static readonly TimeSpan OverlapWindow = TimeSpan.FromMilliseconds(50);

    private static readonly DateTimeOffset NowUtc = new(2026, 11, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset PreparedAtUtc = new(2026, 11, 10, 8, 30, 0, TimeSpan.Zero);
    private static readonly ActionActor WorkerActor = ActionActor.SystemWorker("sent-mail-correspondence-tidy");

    [Fact]
    public async Task EveryLinkedMessageOfATickedSendIsMovedToDeletedItems()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"), Message("msg-2"), Message("msg-3"));
        var mover = new FakeMover { Parent = "inbox-id", DeletedItems = "deleted-id" };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal(
            ["msg-1", "msg-2", "msg-3"],
            mover.Moves.Select(move => move.ImmutableMessageId).ToArray());
        Assert.Equal(new RetainedMessageMove(Mailbox, "inbox-id", "msg-1", "deleted-id"), mover.Moves.First());
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(send.OperationId, recorded.OperationId);
        Assert.Equal(send.OperationVersion, recorded.ExpectedVersion);
        Assert.Equal(new SentCaseCorrespondenceCounts(3, 0, 0, 0), recorded.Counts);
        Assert.Null(recorded.FailureCode);
        Assert.Equal(NowUtc, recorded.NowUtc);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 3, 0, 0, 0), result);
    }

    [Fact]
    public async Task AMessageAlreadyInDeletedItemsCountsAsAlreadyMovedAndIsNotMovedAgain()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"), Message("msg-2"));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            ParentOf = new Dictionary<string, string?> { ["msg-1"] = "deleted-id" }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal("msg-2", Assert.Single(mover.Moves).ImmutableMessageId);
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(1, 1, 0, 0), recorded.Counts);
        Assert.Null(recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 1, 1, 0, 0), result);
    }

    [Fact]
    public async Task AMessageNoLongerInTheMailboxCountsAsMissingAndNothingIsMoved()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"));
        var mover = new FakeMover { Parent = null, DeletedItems = "deleted-id" };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Empty(mover.Moves);
        Assert.Equal(0, mover.ResolveCalls);
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 1, 0), recorded.Counts);
        Assert.Null(recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 0, 0, 1, 0), result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMailboxPermissionRefusalIsRecordedWithItsOwnFailureCode(bool refusedByTheMailbox)
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"));
        Exception refusal = refusedByTheMailbox
            ? new ApprovedMailboxAccessDeniedException("403")
            : new UnauthorizedAccessException("401");
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            MoveFailures = new Dictionary<string, Exception> { ["msg-1"] = refusal }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 0, 1), recorded.Counts);
        Assert.Equal("mailbox_not_permitted", recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 0, 0, 0, 1), result);
    }

    [Fact]
    public async Task AnyOtherFailureIsRecordedAsAFailedMove()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            MoveFailures = new Dictionary<string, Exception> { ["msg-1"] = new HttpRequestException("boom") }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 0, 1), recorded.Counts);
        Assert.Equal("move_failed", recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 0, 0, 0, 1), result);
    }

    [Fact]
    public async Task AFailedMessageDoesNotStopTheSendsOtherMessages()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"), Message("msg-2"), Message("msg-3"));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            MoveFailures = new Dictionary<string, Exception> { ["msg-2"] = new HttpRequestException("boom") }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal(["msg-1", "msg-3"], mover.Moves.Select(move => move.ImmutableMessageId).ToArray());
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(2, 0, 0, 1), recorded.Counts);
        Assert.Equal("move_failed", recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 2, 0, 0, 1), result);
    }

    [Fact]
    public async Task APermissionRefusalBesideAnotherFailureIsTheRecordedFailureCode()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"), Message("msg-2", mailbox: OtherMailbox));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            MoveFailures = new Dictionary<string, Exception>
            {
                ["msg-1"] = new HttpRequestException("boom"),
                ["msg-2"] = new ApprovedMailboxAccessDeniedException("403")
            }
        };

        await Use(store, mover).ExecuteAsync(10, WorkerActor);

        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 0, 2), recorded.Counts);
        Assert.Equal("mailbox_not_permitted", recorded.FailureCode);
    }

    [Fact]
    public async Task TwoTickedSendsOnOneCaseRunOneAfterAnother()
    {
        var caseId = Guid.NewGuid();
        var first = Candidate(caseId);
        var second = Candidate(caseId);
        var store = new FakeStore(first, second);
        store.Link(caseId, Message("msg-1"), Message("msg-2"));
        var mover = new FakeMover { Parent = "inbox-id", DeletedItems = "deleted-id" };
        // Each move is held until a third read of a message's folder is made, or the
        // overlap window passes: a loop that ran the two sends together would read the
        // Inbox for both before either moved.
        var thirdRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mover.OnParentRead = _ =>
        {
            if (mover.ParentCalls >= 3)
            {
                thirdRead.TrySetResult();
            }

            return Task.CompletedTask;
        };
        mover.OnMove = _ => Task.WhenAny(thirdRead.Task, Task.Delay(OverlapWindow));

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal(["msg-1", "msg-2"], mover.Moves.Select(move => move.ImmutableMessageId).ToArray());
        Assert.Collection(
            store.Recorded,
            recorded =>
            {
                Assert.Equal(first.OperationId, recorded.OperationId);
                Assert.Equal(new SentCaseCorrespondenceCounts(2, 0, 0, 0), recorded.Counts);
            },
            recorded =>
            {
                Assert.Equal(second.OperationId, recorded.OperationId);
                Assert.Equal(new SentCaseCorrespondenceCounts(0, 2, 0, 0), recorded.Counts);
            });
        Assert.Equal(new SentCaseCorrespondenceTidyResult(2, 2, 2, 0, 0), result);
    }

    [Fact]
    public async Task SendsOnDifferentCasesAreTidiedTwoAtATimeAndNeverMoreThanTwo()
    {
        var sends = Enumerable.Range(1, 5).Select(_ => Candidate()).ToArray();
        var store = new FakeStore(sends);
        for (var index = 0; index < sends.Length; index++)
        {
            store.Link(sends[index].CaseId, Message($"msg-{index + 1}"));
        }

        var mover = new FakeMover { Parent = "inbox-id", DeletedItems = "deleted-id" };
        // No move completes until two are inside the mover together; each is then held
        // for the overlap window so a wider loop would show a third.
        var twoInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mover.OnMove = async _ =>
        {
            if (mover.MovesInFlight >= 2)
            {
                twoInside.TrySetResult();
            }

            await twoInside.Task.WaitAsync(GateTimeout);
            await Task.Delay(OverlapWindow);
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal(2, mover.MaxMovesInFlight);
        Assert.Equal(5, mover.Moves.Count);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(5, 5, 0, 0, 0), result);
    }

    [Fact]
    public async Task DeletedItemsIsResolvedOncePerMailboxInOneRun()
    {
        var first = Candidate();
        var second = Candidate();
        var store = new FakeStore(first, second);
        store.Link(first.CaseId, Message("msg-1"), Message("msg-2"));
        store.Link(second.CaseId, Message("msg-3"), Message("msg-4", mailbox: OtherMailbox));
        var mover = new FakeMover { Parent = "inbox-id", DeletedItems = "deleted-id" };
        // The two sends are held at the first mailbox's lookup until both have read a
        // message's folder, so both are inside it together.
        var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mover.OnParentRead = _ =>
        {
            if (mover.ParentCalls >= 2)
            {
                bothRead.TrySetResult();
            }

            return Task.CompletedTask;
        };
        mover.OnResolve = mailbox => mailbox == Mailbox
            ? bothRead.Task.WaitAsync(GateTimeout)
            : Task.CompletedTask;

        await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal(2, mover.ResolveCalls);
        Assert.Equal(4, mover.Moves.Count);
    }

    /// <summary>
    /// The mailbox asked Pegasus to wait: the throttled send records no attempt,
    /// and no further send is started. The send already under way finishes and
    /// is recorded.
    /// </summary>
    [Fact]
    public async Task AThrottleStopsTheBatchAndRecordsNothingForTheThrottledSend()
    {
        var first = Candidate();
        var throttledCase = Guid.NewGuid();
        var store = new FakeStore(first, Candidate(throttledCase), Candidate(throttledCase));
        store.Link(first.CaseId, Message("msg-1"));
        store.Link(throttledCase, Message("msg-2"));
        var mover = new FakeMover { Parent = "inbox-id", DeletedItems = "deleted-id", ThrottleMessageId = "msg-2" };
        // msg-1 is under way when msg-2 is throttled, and is held until then. The second
        // send on the throttled Case is the one further send that only the throttled run
        // can reach.
        mover.OnParentRead = id => id == "msg-1"
            ? mover.ThrottleRaised.WaitAsync(GateTimeout)
            : Task.CompletedTask;

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(first.OperationId, recorded.OperationId);
        Assert.Equal(new SentCaseCorrespondenceCounts(1, 0, 0, 0), recorded.Counts);
        Assert.Equal("msg-1", Assert.Single(mover.Moves).ImmutableMessageId);
        Assert.Equal(2, mover.ParentCalls);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 1, 0, 0, 0), result);
    }

    [Fact]
    public async Task AThrottlePartWayThroughASendRecordsNothingForIt()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"), Message("msg-2"), Message("msg-3"));
        var mover = new FakeMover { Parent = "inbox-id", DeletedItems = "deleted-id", ThrottleMessageId = "msg-2" };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        // What it had moved is found already moved on the next run.
        Assert.Equal("msg-1", Assert.Single(mover.Moves).ImmutableMessageId);
        Assert.Equal(2, mover.ParentCalls);
        Assert.Empty(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(0, 0, 0, 0, 0), result);
    }

    [Fact]
    public async Task CancellationIsNotRecordedAsAFailure()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            MoveFailures = new Dictionary<string, Exception> { ["msg-1"] = new OperationCanceledException() }
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Use(store, mover).ExecuteAsync(10, WorkerActor));

        Assert.Empty(store.Recorded);
    }

    [Fact]
    public async Task AHostThatCannotReachTheMailboxReadsAndRecordsNothing()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"));

        var result = await Use(store, new UnavailableRetainedMessageMover()).ExecuteAsync(10, WorkerActor);

        Assert.Equal(new SentCaseCorrespondenceTidyResult(0, 0, 0, 0, 0), result);
        Assert.Null(store.RequestedMaximum);
        Assert.Empty(store.MessageRequests);
        Assert.Empty(store.Recorded);
    }

    [Fact]
    public async Task OnlyTheSystemWorkerMayRunIt()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"));
        var mover = new FakeMover { Parent = "inbox-id", DeletedItems = "deleted-id" };
        var staff = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);

        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => Use(store, mover).ExecuteAsync(10, staff));
        await Assert.ThrowsAsync<StaffAuthorizationException>(
            () => Use(store, mover).ExecuteAsync(10, ActionActor.Automation("automation")));

        Assert.Empty(mover.Moves);
        Assert.Null(store.RequestedMaximum);
    }

    [Fact]
    public async Task ACaseWithNoLinkedMailRecordsZeroCountsAndNoFailure()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        var mover = new FakeMover { Parent = "inbox-id", DeletedItems = "deleted-id" };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Empty(mover.Moves);
        Assert.Equal(0, mover.ResolveCalls);
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(send.OperationId, recorded.OperationId);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 0, 0), recorded.Counts);
        Assert.Null(recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 0, 0, 0, 0), result);
    }

    [Fact]
    public async Task TheStoreIsAskedForTheRequestedBatchAndForMailRetainedBeforeEachSendWasPrepared()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        var mover = new FakeMover();

        await Use(store, mover).ExecuteAsync(7, WorkerActor);

        Assert.Equal(7, store.RequestedMaximum);
        var request = Assert.Single(store.MessageRequests);
        Assert.Equal(send.CaseId, request.CaseId);
        Assert.Equal(PreparedAtUtc, request.RetainedAtOrBeforeUtc);
    }

    [Fact]
    public async Task ResultTotalsCountSendsExaminedAndSumMessagesAcrossSends()
    {
        var first = Candidate();
        var second = Candidate();
        var store = new FakeStore(first, second);
        store.Link(first.CaseId, Message("msg-1"), Message("msg-2"), Message("msg-3"));
        store.Link(second.CaseId, Message("msg-4"), Message("msg-5"), Message("msg-6"));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            ParentOf = new Dictionary<string, string?> { ["msg-2"] = "deleted-id", ["msg-5"] = null },
            MoveFailures = new Dictionary<string, Exception> { ["msg-6"] = new HttpRequestException("boom") }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal(new SentCaseCorrespondenceTidyResult(2, 3, 1, 1, 1), result);
        Assert.Equal(
            new SentCaseCorrespondenceCounts(2, 1, 0, 0),
            Assert.Single(store.Recorded, recorded => recorded.OperationId == first.OperationId).Counts);
        Assert.Equal(
            new SentCaseCorrespondenceCounts(1, 0, 1, 1),
            Assert.Single(store.Recorded, recorded => recorded.OperationId == second.OperationId).Counts);
    }

    /// <summary>
    /// A staff forward's original Pegasus holds no copy of goes with the
    /// forward all the same: it is found in the mailbox that forwarded
    /// it by the Message-ID the forward answers, and moved from the folder it
    /// sits in.
    /// </summary>
    [Fact]
    public async Task AForwardsOriginalPegasusNeverRetainedIsFoundInItsMailboxAndMoved()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("forward", Mailbox));
        store.LinkOriginals(send.CaseId, new UnretainedForwardOriginal(OtherMailbox, "sent-id", "original@sender.example"));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            Found = new Dictionary<string, MailboxMessageLocation[]>
            {
                ["original@sender.example"] = [new("original", "filed-id")]
            }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal((OtherMailbox, "original@sender.example"), Assert.Single(mover.Finds));
        Assert.Equal(
            [
                new RetainedMessageMove(Mailbox, "inbox-id", "forward", "deleted-id"),
                new RetainedMessageMove(OtherMailbox, "filed-id", "original", "deleted-id")
            ],
            mover.Moves.ToArray());
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(2, 0, 0, 0), recorded.Counts);
        Assert.Null(recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 2, 0, 0, 0), result);
    }

    /// <summary>
    /// The forwarding mailbox's own Sent Items copy is never touched:
    /// with a received copy beside it only that one moves, and alone it
    /// counts as the original no longer being in the mailbox.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheForwardingMailboxsSentCopyOfAnOriginalIsLeft(bool aReceivedCopyToo)
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.LinkOriginals(send.CaseId, new UnretainedForwardOriginal(OtherMailbox, "sent-id", "original@sender.example"));
        var found = new List<MailboxMessageLocation> { new("sent-copy", "sent-id") };
        if (aReceivedCopyToo)
        {
            found.Add(new("original", "inbox-id"));
        }

        var mover = new FakeMover
        {
            DeletedItems = "deleted-id",
            Found = new Dictionary<string, MailboxMessageLocation[]> { ["original@sender.example"] = found.ToArray() }
        };

        await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.DoesNotContain(mover.Moves, move => move.ImmutableMessageId == "sent-copy");
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(
            aReceivedCopyToo
                ? new SentCaseCorrespondenceCounts(1, 0, 0, 0)
                : new SentCaseCorrespondenceCounts(0, 0, 1, 0),
            recorded.Counts);
        Assert.Null(recorded.FailureCode);
    }

    /// <summary>
    /// An unretained original already in Deleted Items is counted as already
    /// there, and one the mailbox no longer holds as no longer in the mailbox;
    /// neither is moved.
    /// </summary>
    [Fact]
    public async Task AnUnretainedOriginalAlreadyDeletedOrGoneIsCountedAndNotMoved()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.LinkOriginals(
            send.CaseId,
            new UnretainedForwardOriginal(OtherMailbox, "sent-id", "deleted@sender.example"),
            new UnretainedForwardOriginal(OtherMailbox, "sent-id", "gone@sender.example"));
        var mover = new FakeMover
        {
            DeletedItems = "deleted-id",
            Found = new Dictionary<string, MailboxMessageLocation[]>
            {
                ["deleted@sender.example"] = [new("deleted-original", "deleted-id")]
            }
        };

        await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Empty(mover.Moves);
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 1, 1, 0), recorded.Counts);
        Assert.Null(recorded.FailureCode);
    }

    /// <summary>
    /// A forwarding mailbox the Worker may not read refuses the lookup itself:
    /// the original counts as one failed message under the mailbox's own
    /// failure code, and the forward Pegasus holds is still moved.
    /// </summary>
    [Fact]
    public async Task AnUnretainedOriginalInAMailboxTheWorkerMayNotReachIsRecordedAsNotPermitted()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("forward", Mailbox));
        store.LinkOriginals(send.CaseId, new UnretainedForwardOriginal(OtherMailbox, "sent-id", "original@sender.example"));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            FindFailure = new ApprovedMailboxAccessDeniedException("403")
        };

        await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal("forward", Assert.Single(mover.Moves).ImmutableMessageId);
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(1, 0, 0, 1), recorded.Counts);
        Assert.Equal("mailbox_not_permitted", recorded.FailureCode);
    }

    [Fact]
    public void TheAttemptBoundAndFailureCodesMatchTheInstructionTidy()
    {
        Assert.Equal(3, TidySentCaseCorrespondence.MaximumAttempts);
        Assert.Equal("mailbox_not_permitted", TidySentCaseCorrespondence.MailboxNotPermittedFailureCode);
        Assert.Equal("move_failed", TidySentCaseCorrespondence.MoveFailedFailureCode);
    }

    /// <summary>
    /// Exchange failing for one mailbox is not a failed move: the send records no
    /// attempt, the mailbox is left alone for the rest of the run, and the other
    /// mailboxes' sends are tidied and recorded.
    /// </summary>
    [Theory]
    [InlineData(System.Net.HttpStatusCode.InternalServerError)]
    [InlineData(System.Net.HttpStatusCode.BadGateway)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
    [InlineData(System.Net.HttpStatusCode.GatewayTimeout)]
    public async Task AServerErrorFromOneMailboxRecordsNoAttemptAndTheOtherMailboxesCarryOn(
        System.Net.HttpStatusCode status)
    {
        var failingCase = Guid.NewGuid();
        var failingSend = Candidate(failingCase);
        var laterSend = Candidate(failingCase);
        var healthySend = Candidate();
        var store = new FakeStore(failingSend, laterSend, healthySend);
        store.Link(failingCase, Message("msg-1", Mailbox), Message("msg-2", Mailbox));
        store.Link(healthySend.CaseId, Message("msg-3", OtherMailbox));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            MoveFailures = new Dictionary<string, Exception> { ["msg-1"] = GraphServerFault(status) }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(healthySend.OperationId, recorded.OperationId);
        Assert.Equal(new SentCaseCorrespondenceCounts(1, 0, 0, 0), recorded.Counts);
        Assert.Null(recorded.FailureCode);
        Assert.Equal("msg-3", Assert.Single(mover.Moves).ImmutableMessageId);
        // msg-1 once; the failing mailbox's other message and the Case's second send are
        // never tried; then the other mailbox's msg-3.
        Assert.Equal(2, mover.ParentCalls);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 1, 0, 0, 0), result);
    }

    [Fact]
    public async Task AClientErrorFromGraphStillCountsAsAFailedMove()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"));
        var mover = new FakeMover
        {
            Parent = "inbox-id",
            DeletedItems = "deleted-id",
            MoveFailures = new Dictionary<string, Exception>
            {
                ["msg-1"] = GraphServerFault(System.Net.HttpStatusCode.BadRequest)
            }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 0, 1), recorded.Counts);
        Assert.Equal("move_failed", recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 0, 0, 0, 1), result);
    }

    [Fact]
    public async Task AServerErrorLookingAMessageUpByItsMessageIdRecordsNoAttempt()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1", internetMessageId: "<a@sender.example>"));
        var mover = new FakeMover
        {
            Parent = null,
            DeletedItems = "deleted-id",
            FindFailure = GraphServerFault()
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Empty(store.Recorded);
        Assert.Empty(mover.Moves);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(0, 0, 0, 0, 0), result);
    }

    /// <summary>
    /// The answered-instruction tidy moved the message a moment ago, and the id it
    /// was stored under no longer resolves: it is found by its Message-ID in Deleted
    /// Items and recorded as already moved, not as missing.
    /// </summary>
    [Fact]
    public async Task AMessageWhoseStoredIdNoLongerResolvesIsFoundByMessageIdInDeletedItems()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1", internetMessageId: "<a@sender.example>", sentFolderIdentity: "sent-id"));
        var mover = new FakeMover
        {
            Parent = null,
            DeletedItems = "deleted-id",
            Found = new Dictionary<string, MailboxMessageLocation[]>
            {
                ["<a@sender.example>"] = [new("moved-id", "deleted-id")]
            }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal((Mailbox, "<a@sender.example>"), Assert.Single(mover.Finds));
        Assert.Empty(mover.Moves);
        var recorded = Assert.Single(store.Recorded);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 1, 0, 0), recorded.Counts);
        Assert.Null(recorded.FailureCode);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 0, 1, 0, 0), result);
    }

    [Fact]
    public async Task AMessageWhoseStoredIdNoLongerResolvesIsMovedFromWhereverItIsFiled()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1", internetMessageId: "<a@sender.example>", sentFolderIdentity: "sent-id"));
        var mover = new FakeMover
        {
            Parent = null,
            DeletedItems = "deleted-id",
            Found = new Dictionary<string, MailboxMessageLocation[]>
            {
                ["<a@sender.example>"] = [new("filed", "filed-id")]
            }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Equal(
            new RetainedMessageMove(Mailbox, "filed-id", "filed", "deleted-id"),
            Assert.Single(mover.Moves));
        Assert.Equal(new SentCaseCorrespondenceCounts(1, 0, 0, 0), Assert.Single(store.Recorded).Counts);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 1, 0, 0, 0), result);
    }

    [Fact]
    public async Task TheSentCopyOfAMessageIsNeverTouchedAndAMessageFoundNowhereElseIsMissing()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1", internetMessageId: "<a@sender.example>", sentFolderIdentity: "sent-id"));
        var mover = new FakeMover
        {
            Parent = null,
            DeletedItems = "deleted-id",
            Found = new Dictionary<string, MailboxMessageLocation[]>
            {
                ["<a@sender.example>"] = [new("sent-copy", "sent-id")]
            }
        };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Empty(mover.Moves);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 1, 0), Assert.Single(store.Recorded).Counts);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 0, 0, 1, 0), result);
    }

    [Fact]
    public async Task AMessageNotFoundByMessageIdEitherIsMissing()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1", internetMessageId: "<a@sender.example>"));
        var mover = new FakeMover { Parent = null, DeletedItems = "deleted-id" };

        var result = await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Single(mover.Finds);
        Assert.Empty(mover.Moves);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 1, 0), Assert.Single(store.Recorded).Counts);
        Assert.Equal(new SentCaseCorrespondenceTidyResult(1, 0, 0, 1, 0), result);
    }

    [Fact]
    public async Task AMessageRetainedWithoutAMessageIdIsMissingWithoutALookup()
    {
        var send = Candidate();
        var store = new FakeStore(send);
        store.Link(send.CaseId, Message("msg-1"));
        var mover = new FakeMover { Parent = null, DeletedItems = "deleted-id" };

        await Use(store, mover).ExecuteAsync(10, WorkerActor);

        Assert.Empty(mover.Finds);
        Assert.Equal(new SentCaseCorrespondenceCounts(0, 0, 1, 0), Assert.Single(store.Recorded).Counts);
    }

    private static TidySentCaseCorrespondence Use(
        ISentCaseCorrespondenceTidyStore store,
        IRetainedMessageMover mover) =>
        new(store, mover, new FixedClock(NowUtc));

    private static SentCaseCorrespondenceCandidate Candidate(Guid? caseId = null) =>
        new(Guid.NewGuid(), 4, caseId ?? Guid.NewGuid(), PreparedAtUtc, 0);

    private static CaseCorrespondenceMessage Message(
        string immutableMessageId,
        string mailbox = Mailbox,
        string? internetMessageId = null,
        string? sentFolderIdentity = null) =>
        new(Guid.NewGuid(), mailbox, immutableMessageId, internetMessageId, sentFolderIdentity);

    private static HttpRequestException GraphServerFault(System.Net.HttpStatusCode status = System.Net.HttpStatusCode.BadGateway) =>
        new("Microsoft Graph returned a server error.", null, status);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record Recording(
        Guid OperationId,
        long ExpectedVersion,
        SentCaseCorrespondenceCounts Counts,
        string? FailureCode,
        DateTimeOffset NowUtc);

    // The loop calls the fakes from two threads, so every member is safe to call concurrently.
    private sealed class FakeStore(params SentCaseCorrespondenceCandidate[] due) : ISentCaseCorrespondenceTidyStore
    {
        private readonly ConcurrentDictionary<Guid, CaseCorrespondenceMessage[]> messagesByCase = new();
        private readonly ConcurrentDictionary<Guid, UnretainedForwardOriginal[]> originalsByCase = new();

        public int? RequestedMaximum { get; private set; }
        public ConcurrentQueue<(Guid CaseId, DateTimeOffset RetainedAtOrBeforeUtc)> MessageRequests { get; } = new();
        public ConcurrentQueue<Recording> Recorded { get; } = new();

        public void Link(Guid caseId, params CaseCorrespondenceMessage[] messages) =>
            messagesByCase[caseId] = messages;

        public void LinkOriginals(Guid caseId, params UnretainedForwardOriginal[] originals) =>
            originalsByCase[caseId] = originals;

        public Task<IReadOnlyList<SentCaseCorrespondenceCandidate>> ListDueAsync(
            int maximumItems, CancellationToken cancellationToken)
        {
            RequestedMaximum = maximumItems;
            return Task.FromResult<IReadOnlyList<SentCaseCorrespondenceCandidate>>(due);
        }

        public Task<IReadOnlyList<CaseCorrespondenceMessage>> ListMessagesAsync(
            Guid caseId, DateTimeOffset retainedAtOrBeforeUtc, CancellationToken cancellationToken)
        {
            MessageRequests.Enqueue((caseId, retainedAtOrBeforeUtc));
            return Task.FromResult<IReadOnlyList<CaseCorrespondenceMessage>>(
                messagesByCase.TryGetValue(caseId, out var messages) ? messages : []);
        }

        public Task<IReadOnlyList<UnretainedForwardOriginal>> ListUnretainedForwardOriginalsAsync(
            Guid caseId, DateTimeOffset retainedAtOrBeforeUtc, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<UnretainedForwardOriginal>>(
                originalsByCase.TryGetValue(caseId, out var originals) ? originals : []);

        public Task<bool> RecordAsync(
            Guid operationId,
            long expectedVersion,
            SentCaseCorrespondenceCounts counts,
            string? failureCode,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            Recorded.Enqueue(new Recording(operationId, expectedVersion, counts, failureCode, nowUtc));
            return Task.FromResult(true);
        }
    }

    private sealed class FakeMover : IRetainedMessageMover
    {
        private readonly Lock gate = new();
        private readonly ConcurrentDictionary<string, string> movedTo = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource throttleRaised = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int parentCalls;
        private int resolveCalls;
        private int movesInFlight;
        private int maxMovesInFlight;

        public bool IsAvailable => true;

        // Where a message sits until it is moved: its entry in ParentOf (null is gone), else Parent.
        public string? Parent { get; init; }
        public Dictionary<string, string?> ParentOf { get; init; } = new();
        public string DeletedItems { get; init; } = "deleted-id";

        // The messages a mailbox holds under a Message-ID, each in the folder it sits in until it is moved.
        public Dictionary<string, MailboxMessageLocation[]> Found { get; init; } = new();
        public Exception? FindFailure { get; init; }
        public ConcurrentQueue<(string Mailbox, string InternetMessageId)> Finds { get; } = new();

        // The failure each named message's move meets, every time it is tried.
        public Dictionary<string, Exception> MoveFailures { get; init; } = new();
        public string? ThrottleMessageId { get; init; }

        // Awaited inside the matching call, so a test can hold a send there.
        public Func<string, Task>? OnParentRead { get; set; }
        public Func<string, Task>? OnResolve { get; set; }
        public Func<RetainedMessageMove, Task>? OnMove { get; set; }

        public int ParentCalls => Volatile.Read(ref parentCalls);
        public int ResolveCalls => Volatile.Read(ref resolveCalls);
        public int MovesInFlight => Volatile.Read(ref movesInFlight);
        public int MaxMovesInFlight => Volatile.Read(ref maxMovesInFlight);
        public Task ThrottleRaised => throttleRaised.Task;
        public ConcurrentQueue<RetainedMessageMove> Moves { get; } = new();

        public async Task MoveAsync(RetainedMessageMove move, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                movesInFlight++;
                maxMovesInFlight = Math.Max(maxMovesInFlight, movesInFlight);
            }

            try
            {
                if (OnMove is not null)
                {
                    await OnMove(move);
                }

                if (MoveFailures.TryGetValue(move.ImmutableMessageId, out var failure))
                {
                    throw failure;
                }

                movedTo[move.ImmutableMessageId] = move.DestinationFolderId;
                Moves.Enqueue(move);
            }
            finally
            {
                lock (gate)
                {
                    movesInFlight--;
                }
            }
        }

        public async Task<string?> GetParentFolderIdAsync(
            string mailboxIdentity, string immutableMessageId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref parentCalls);
            if (OnParentRead is not null)
            {
                await OnParentRead(immutableMessageId);
            }

            if (immutableMessageId == ThrottleMessageId)
            {
                throttleRaised.TrySetResult();
                throw new ApprovedSentSourceThrottledException(TimeSpan.FromSeconds(30));
            }

            if (movedTo.TryGetValue(immutableMessageId, out var folder))
            {
                return folder;
            }

            return ParentOf.TryGetValue(immutableMessageId, out var parent) ? parent : Parent;
        }

        public async Task<string> ResolveDeletedItemsFolderIdAsync(
            string mailboxIdentity, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref resolveCalls);
            if (OnResolve is not null)
            {
                await OnResolve(mailboxIdentity);
            }

            return DeletedItems;
        }

        public Task<IReadOnlyList<MailboxMessageLocation>> FindMessagesAsync(
            string mailboxIdentity, string internetMessageId, CancellationToken cancellationToken)
        {
            Finds.Enqueue((mailboxIdentity, internetMessageId));
            if (FindFailure is not null)
            {
                throw FindFailure;
            }

            // A message this mover has moved is found in the folder it was moved to.
            var located = Found.TryGetValue(internetMessageId, out var found)
                ? found
                    .Select(message => movedTo.TryGetValue(message.ImmutableMessageId, out var folder)
                        ? message with { ParentFolderId = folder }
                        : message)
                    .ToArray()
                : Array.Empty<MailboxMessageLocation>();
            return Task.FromResult<IReadOnlyList<MailboxMessageLocation>>(located);
        }
    }
}
