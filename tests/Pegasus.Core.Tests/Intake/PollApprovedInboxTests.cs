using System.Security.Cryptography;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake;

/// <summary>
/// The estate, not deployment configuration, decides which mailboxes a tick reads.
/// These cover that decision and the isolation it promises: one lease and one cursor
/// per mailbox, and one mailbox's failure confined to that mailbox.
/// </summary>
public sealed class PollApprovedInboxTests
{
    private static readonly DateTimeOffset NowUtc = new(2031, 9, 1, 8, 0, 0, TimeSpan.Zero);

    private static readonly ApprovedIntakeMailbox FirstMailbox =
        new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "mailbox-a", "a@collisionengineers.co.uk", "inbox-a", NowUtc.AddDays(-1));

    private static readonly ApprovedIntakeMailbox SecondMailbox =
        new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "mailbox-b", "b@collisionengineers.co.uk", "inbox-b", NowUtc.AddDays(-1));

    private static readonly ApprovedIntakeMailbox ThirdMailbox =
        new(Guid.Parse("33333333-3333-3333-3333-333333333333"), "mailbox-c", "c@collisionengineers.co.uk", "inbox-c", NowUtc.AddDays(-1));

    [Fact]
    public async Task PollRequiresASystemWorkerActor()
    {
        var harness = new Harness(FirstMailbox);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            harness.Poll().ExecuteAsync(
                10,
                ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]),
                CancellationToken.None));

        Assert.Empty(harness.PollStore.ClaimedMailboxIds);
    }

    [Fact]
    public async Task PollRefusesASystemWorkerIdentityLongerThanTheActorColumn()
    {
        var harness = new Harness(FirstMailbox);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Poll().ExecuteAsync(
                10,
                ActionActor.SystemWorker(new string('w', 200)),
                CancellationToken.None));

        Assert.Empty(harness.PollStore.ClaimedMailboxIds);
    }

    [Fact]
    public async Task EveryApprovedInboundMailboxIsPolledUnderItsOwnLeaseAndCursor()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, Message("a-1", "cursor-a1"));
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(2, handled);
        Assert.Equal(
            ["mailbox-a", "mailbox-b"],
            harness.PollStore.ClaimedMailboxIds.Order(StringComparer.Ordinal));
        Assert.Equal("cursor-a1", harness.PollStore.Cursors["mailbox-a"]);
        Assert.Equal("cursor-b1", harness.PollStore.Cursors["mailbox-b"]);
        Assert.Empty(harness.PollStore.Releases);
    }

    [Fact]
    public async Task ExactMailboxWakePollsOnlyTheEnabledStableMailbox()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));

        var handled = await harness.Poll().ExecuteMailboxAsync(
            SecondMailbox.ApprovedMailboxId,
            10,
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Equal(["mailbox-b"], harness.PollStore.ClaimedMailboxIds);
    }

    [Fact]
    public async Task ExactMailboxWakeForUnknownStableIdentityDoesNothing()
    {
        var harness = new Harness(FirstMailbox);

        var handled = await harness.Poll().ExecuteMailboxAsync(
            Guid.NewGuid(),
            10,
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(0, handled);
        Assert.Empty(harness.PollStore.ClaimedMailboxIds);
    }

    [Fact]
    public async Task NotificationBeforeTheMailboxBoundaryIsNotCountedAsHandled()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Notified = Message("historic", "unused") with
        {
            ReceivedAtUtc = FirstMailbox.ActivatedAtUtc.AddMinutes(-1)
        };

        var handled = await harness.Poll().ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "historic",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(0, handled);
        Assert.Empty(harness.Source.Reads);
        Assert.Equal([FirstMailbox.ApprovedMailboxId], harness.PollStore.CompletedNotifications);
    }

    [Fact]
    public async Task NotificationProcessesOnlyItsMessageWithoutScanningOrAdvancingTheRecoveryCursor()
    {
        var harness = new Harness(FirstMailbox);
        harness.PollStore.Cursors[FirstMailbox.GraphMailboxId] = "existing-recovery-cursor";
        harness.Source.Notified = DisplayableMessage("notified", "not-a-scan-cursor");
        harness.Source.Fail(FirstMailbox.GraphMailboxId, new IOException("A recovery scan must not run."));

        var handled = await harness.Poll().ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "notified",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Empty(harness.Source.Reads);
        Assert.Equal("existing-recovery-cursor", harness.PollStore.Cursors[FirstMailbox.GraphMailboxId]);
        Assert.Equal([FirstMailbox.ApprovedMailboxId], harness.PollStore.CompletedNotifications);
        Assert.Empty(harness.PollStore.Releases);
    }

    /// <summary>
    /// A change-notification wake that fetches a message <c>PrepareMessage</c>
    /// rejects (here: missing internet-message identity, the same malformed
    /// metadata <see cref="MissingInternetMessageIdentityIsRefusedAsMalformedMetadata"/>
    /// exercises on the sweep) must reach the sweep's own outcome — quarantined
    /// once, not released for a retry that can only fail the same way again and
    /// eventually dead-letter. Unlike the sweep, the wake must never move the
    /// mailbox's own recovery cursor: only timer/lifecycle recovery does that.
    /// </summary>
    [Fact]
    public async Task RejectedNotifiedMessageIsQuarantinedOnceAndTheNotificationCompletesWithoutRethrowing()
    {
        var harness = new Harness(FirstMailbox);
        harness.PollStore.Cursors[FirstMailbox.GraphMailboxId] = "existing-recovery-cursor";
        harness.Source.Notified = DisplayableMessage(
            "notified-malformed",
            "not-a-scan-cursor",
            Metadata(internetMessageIdentity: null));

        var handled = await harness.Poll().ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "notified-malformed",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Empty(harness.Retained.Retained);
        var quarantine = Assert.Single(harness.PollStore.Quarantines);
        Assert.Equal("mailbox-a", quarantine.MailboxId);
        Assert.Equal("notified-malformed", quarantine.ImmutableMessageId);
        Assert.Equal(
            "existing-recovery-cursor",
            harness.PollStore.Cursors[FirstMailbox.GraphMailboxId]);
        Assert.Equal([FirstMailbox.ApprovedMailboxId], harness.PollStore.CompletedNotifications);
        Assert.Empty(harness.PollStore.Releases);
    }

    /// <summary>
    /// A notified message whose source identity the store already holds with
    /// different content is quarantined as the sweep quarantines it, and the
    /// wake completes: released and rethrown it would be retried into the same
    /// conflict until it reached the poison queue. As for a malformed message,
    /// the wake does not move the mailbox's recovery cursor.
    /// </summary>
    [Fact]
    public async Task ANotifiedMessageWhoseSourceIdentityConflictsIsQuarantinedAndTheNotificationCompletes()
    {
        var harness = new Harness(FirstMailbox);
        harness.PollStore.Cursors[FirstMailbox.GraphMailboxId] = "existing-recovery-cursor";
        var notified = DisplayableMessage("notified-conflict", "not-a-scan-cursor");
        harness.Source.Notified = notified;
        harness.Work.ReceiveFailure = new IntakeSourceIdentityConflictException(
            new string('A', 64),
            Convert.ToHexString(SHA256.HashData(notified.MimeContent.Span)));

        var handled = await harness.Poll().ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "notified-conflict",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Empty(harness.Retained.Retained);
        var quarantine = Assert.Single(harness.PollStore.Quarantines);
        Assert.Equal("mailbox-a", quarantine.MailboxId);
        Assert.Equal("notified-conflict", quarantine.ImmutableMessageId);
        Assert.Equal("source_identity_conflict", quarantine.FailureCode);
        Assert.Equal(
            "existing-recovery-cursor",
            harness.PollStore.Cursors[FirstMailbox.GraphMailboxId]);
        Assert.Equal([FirstMailbox.ApprovedMailboxId], harness.PollStore.CompletedNotifications);
        Assert.Empty(harness.PollStore.Releases);
    }

    /// <summary>
    /// A message the source no longer offers (moved out of the Inbox or gone since
    /// its notification) ends the wake quietly and is left to the sweep: the lease
    /// completes, nothing is released for a retry, nothing is quarantined.
    /// </summary>
    [Fact]
    public async Task ANotifiedMessageNoLongerInTheInboxEndsTheWakeQuietly()
    {
        var harness = new Harness(FirstMailbox);
        harness.PollStore.Cursors[FirstMailbox.GraphMailboxId] = "existing-recovery-cursor";
        harness.Source.Notified = null;

        var handled = await harness.Poll().ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "moved-away",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(0, handled);
        Assert.Empty(harness.PollStore.Quarantines);
        Assert.Empty(harness.Retained.Retained);
        Assert.Empty(harness.PollStore.Releases);
        Assert.Equal([FirstMailbox.ApprovedMailboxId], harness.PollStore.CompletedNotifications);
        Assert.Equal(
            "existing-recovery-cursor",
            harness.PollStore.Cursors[FirstMailbox.GraphMailboxId]);
    }

    [Fact]
    public async Task EachMailboxReadsUnderItsOwnInboxFolderIdentity()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(
            [("mailbox-a", "inbox-a"), ("mailbox-b", "inbox-b")],
            harness.Source.Reads.OrderBy(read => read.MailboxId, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AMailboxTheEstateDoesNotOfferIsNeverClaimed()
    {
        // A Disabled row simply does not appear in the pollable estate.
        var harness = new Harness(FirstMailbox);

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(["mailbox-a"], harness.PollStore.ClaimedMailboxIds);
    }

    [Fact]
    public async Task AMailboxDisabledBetweenListingAndClaimingIsReleasedWithoutBeingRead()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.Policy.Withdraw(SecondMailbox.Address);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, Message("a-1", "cursor-a1"));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Equal(
            ("mailbox-b", "mailbox_not_approved"),
            Assert.Single(harness.PollStore.Releases));
        Assert.DoesNotContain(
            harness.Source.Reads,
            read => read.MailboxId == SecondMailbox.GraphMailboxId);
    }

    [Fact]
    public async Task OneFailingMailboxIsReleasedAndTheOthersStillPoll()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.Source.Fail(FirstMailbox.GraphMailboxId, new InvalidDataException("bad page"));
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));

        // The single-failure path preserves the original exception type, which existing
        // callers and tests depend on.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        Assert.Equal(
            ("mailbox-a", "invalid_mailbox_source"),
            Assert.Single(harness.PollStore.Releases));
        Assert.Equal("cursor-b1", harness.PollStore.Cursors["mailbox-b"]);
    }

    [Fact]
    public async Task ATimeOutNobodyAskedForIsReleasedAsThatMailboxsFailureAndTheOthersStillPoll()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        // HttpClient raises its own time-out as a cancellation nobody asked for.
        harness.Source.Fail(
            FirstMailbox.GraphMailboxId,
            new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        Assert.Equal(
            ("mailbox-a", "mailbox_poll_failure"),
            Assert.Single(harness.PollStore.Releases));
        Assert.Equal("cursor-b1", harness.PollStore.Cursors["mailbox-b"]);
    }

    [Fact]
    public async Task TwoFailingMailboxesAreBothReportedTogether()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.Source.Fail(FirstMailbox.GraphMailboxId, new InvalidDataException("bad page"));
        harness.Source.Fail(SecondMailbox.GraphMailboxId, new IntakeArtifactIntegrityException());

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        Assert.Equal(2, exception.InnerExceptions.Count);
        Assert.Equal(
            [
                ("mailbox-a", "invalid_mailbox_source"),
                ("mailbox-b", "mailbox_poll_failure")
            ],
            harness.PollStore.Releases.OrderBy(release => release.MailboxId, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AMailboxWhoseClaimFailsCostsNeitherTheEarlierFailureNorTheLaterMailbox()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox, ThirdMailbox);
        harness.Source.Fail(FirstMailbox.GraphMailboxId, new InvalidDataException("bad page"));
        harness.PollStore.FailClaim(
            SecondMailbox.GraphMailboxId,
            new IOException("the poll store is unavailable"));
        harness.Source.Enqueue(ThirdMailbox.GraphMailboxId, Message("c-1", "cursor-c1"));

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        // Claiming is inside the per-mailbox boundary, so its failure belongs to
        // that mailbox alone. Outside it, this exception escaped the loop over the
        // estate: every mailbox after it went unpolled and every failure already
        // collected before it was thrown away with the aggregation that never ran.
        Assert.Equal(2, exception.InnerExceptions.Count);
        Assert.IsType<InvalidDataException>(exception.InnerExceptions[0]);
        Assert.IsType<IOException>(exception.InnerExceptions[1]);
        Assert.Equal("cursor-c1", harness.PollStore.Cursors["mailbox-c"]);
        // No lease was ever handed out for mailbox-b, so nothing is released for it.
        Assert.Equal(
            ("mailbox-a", "invalid_mailbox_source"),
            Assert.Single(harness.PollStore.Releases));
    }

    [Fact]
    public async Task AReleaseThatFailsDoesNotReplaceTheFailureThatCausedIt()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.Source.Fail(FirstMailbox.GraphMailboxId, new InvalidDataException("bad page"));
        harness.PollStore.FailRelease(new IOException("the poll store is unavailable"));
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));

        // The lease lapses on its own. What the estate must be told is why the
        // mailbox failed, not that tidying up after it also failed.
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        Assert.Equal("cursor-b1", harness.PollStore.Cursors["mailbox-b"]);
    }

    [Fact]
    public async Task AMailboxThatTheTenantRefusesReportsAccessDenied()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Fail(
            FirstMailbox.GraphMailboxId,
            new ApprovedMailboxAccessDeniedException("Graph refused the mailbox."));

        await Assert.ThrowsAsync<ApprovedMailboxAccessDeniedException>(() =>
            harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        Assert.Equal(
            ("mailbox-a", "mailbox_access_denied"),
            Assert.Single(harness.PollStore.Releases));
    }

    [Fact]
    public async Task AMalformedMailboxIdentityIsRefusedBeforeAnyMailboxIsClaimed()
    {
        var harness = new Harness(
            FirstMailbox,
            new(Guid.NewGuid(), "has space", "c@collisionengineers.co.uk", "inbox-c", NowUtc.AddDays(-1)));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        Assert.Empty(harness.PollStore.ClaimedMailboxIds);
    }

    [Fact]
    public async Task AMailboxThatIsNotDueYieldsNoLeaseAndIsSkippedQuietly()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.PollStore.WithholdLease(FirstMailbox.GraphMailboxId);
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Empty(harness.PollStore.Releases);
        Assert.DoesNotContain(
            harness.Source.Reads,
            read => read.MailboxId == FirstMailbox.GraphMailboxId);
        // A sweep asks as a sweep, so the store records no wake for the mailbox it skipped.
        Assert.Equal(
            [("mailbox-a", ApprovedInboxClaimKind.Sweep), ("mailbox-b", ApprovedInboxClaimKind.Sweep)],
            harness.PollStore.Claims.OrderBy(claim => claim.MailboxId, StringComparer.Ordinal));
    }

    [Fact]
    public async Task ASweepAMailboxWakeAndANotificationEachClaimAsTheirOwnKind()
    {
        var harness = new Harness(FirstMailbox);
        var poll = harness.Poll();

        await poll.ExecuteAsync(10, WorkerActor(), CancellationToken.None);
        await poll.ExecuteMailboxAsync(FirstMailbox.ApprovedMailboxId, 10, WorkerActor(), CancellationToken.None);
        await poll.ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "notified",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(
            [
                ("mailbox-a", ApprovedInboxClaimKind.Sweep),
                ("mailbox-a", ApprovedInboxClaimKind.MailboxWake),
                ("mailbox-a", ApprovedInboxClaimKind.MessageWake)
            ],
            harness.PollStore.Claims);
    }

    [Fact]
    public async Task ANotificationThatFindsTheLeaseHeldHandlesNothingAndAskedAsAMessageWake()
    {
        var harness = new Harness(FirstMailbox);
        harness.PollStore.WithholdLease(FirstMailbox.GraphMailboxId);
        harness.Source.Notified = DisplayableMessage("notified", "not-a-scan-cursor");

        var handled = await harness.Poll().ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "notified",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(0, handled);
        Assert.Equal([("mailbox-a", ApprovedInboxClaimKind.MessageWake)], harness.PollStore.Claims);
        Assert.Empty(harness.PollStore.CompletedNotifications);
        Assert.Empty(harness.Retained.Retained);
    }

    [Fact]
    public async Task WithNoRecordedWakeThePendingWakePollNeverListsTheEstate()
    {
        var harness = new Harness(FirstMailbox);

        var handled = await harness.Poll().ExecutePendingWakesAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(0, handled);
        Assert.Equal(0, harness.Mailboxes.Listings);
        Assert.Empty(harness.PollStore.Claims);
    }

    [Fact]
    public async Task ThePendingWakePollPollsOnlyTheRecordedMailboxesAsMailboxWakes()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox, ThirdMailbox);
        harness.PollStore.PendingWakes.AddRange([ThirdMailbox.ApprovedMailboxId, FirstMailbox.ApprovedMailboxId]);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, Message("a-1", "cursor-a1"));
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));
        harness.Source.Enqueue(ThirdMailbox.GraphMailboxId, Message("c-1", "cursor-c1"));

        var handled = await harness.Poll().ExecutePendingWakesAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(2, handled);
        Assert.Equal(
            [("mailbox-a", ApprovedInboxClaimKind.MailboxWake), ("mailbox-c", ApprovedInboxClaimKind.MailboxWake)],
            harness.PollStore.Claims.OrderBy(claim => claim.MailboxId, StringComparer.Ordinal));
        Assert.False(harness.PollStore.Cursors.ContainsKey("mailbox-b"));
    }

    [Fact]
    public async Task ARecordedMailboxThatFailsDoesNotStopThePendingWakePollOfTheOthers()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.PollStore.PendingWakes.AddRange([FirstMailbox.ApprovedMailboxId, SecondMailbox.ApprovedMailboxId]);
        harness.Source.Fail(FirstMailbox.GraphMailboxId, new InvalidDataException("bad page"));
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            harness.Poll().ExecutePendingWakesAsync(10, WorkerActor(), CancellationToken.None));

        Assert.Equal(
            ("mailbox-a", "invalid_mailbox_source"),
            Assert.Single(harness.PollStore.Releases));
        Assert.Equal("cursor-b1", harness.PollStore.Cursors["mailbox-b"]);
    }

    [Fact]
    public async Task ARecordedMailboxTheEstateNoLongerOffersIsSkipped()
    {
        var harness = new Harness(FirstMailbox);
        harness.PollStore.PendingWakes.AddRange([SecondMailbox.ApprovedMailboxId, FirstMailbox.ApprovedMailboxId]);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, Message("a-1", "cursor-a1"));

        var handled = await harness.Poll().ExecutePendingWakesAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Equal([("mailbox-a", ApprovedInboxClaimKind.MailboxWake)], harness.PollStore.Claims);
    }

    [Fact]
    public async Task AnAcceptedMessageIsRetainedWithTheTokenTheReceiptWasFiledUnder()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, DisplayableMessage("a-1", "cursor-a1"));

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        var retained = Assert.Single(harness.Retained.Retained);
        Assert.Equal(FirstMailbox.ApprovedMailboxId, retained.MailboxId);
        Assert.Equal(FirstMailbox.Address, retained.MailboxAddress);
        Assert.Equal("a-1", retained.ImmutableMessageId);
        // The same token PrepareMessage handed the receipt, which is what joins the
        // retained row to its processing outcome.
        Assert.StartsWith("36:11111111-1111-1111-1111-111111111111rfc:", retained.ExternalReceiptToken, StringComparison.Ordinal);
        Assert.Equal(107, retained.ExternalReceiptToken.Length);
        Assert.Equal("An instruction", retained.Metadata.Subject);
        Assert.Equal(NowUtc, retained.RetainedAtUtc);
    }

    [Fact]
    public async Task ARedeliveredMessageIsOfferedToTheStoreAgainUnchanged()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, DisplayableMessage("a-1", "cursor-a1"));
        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, DisplayableMessage("a-1", "cursor-a1"));

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        // Idempotency is the store's promise, not the poll's: the poll offers the
        // same row twice and the unique index decides.
        Assert.Equal(2, harness.Retained.Retained.Count);
        var first = harness.Retained.Retained[0];
        var second = harness.Retained.Retained[1];
        Assert.Equal(first.MailboxId, second.MailboxId);
        Assert.Equal(first.ImmutableMessageId, second.ImmutableMessageId);
        Assert.Equal(first.ExternalReceiptToken, second.ExternalReceiptToken);
        Assert.Equal(first.SourceSha256, second.SourceSha256);
        Assert.Equal(first.ReceivedAtUtc, second.ReceivedAtUtc);
        Assert.Equal(first.Metadata.Subject, second.Metadata.Subject);
        Assert.Equal(first.Metadata.BodyPlainText, second.Metadata.BodyPlainText);
    }

    /// <summary>
    /// The webhook wake downloads a message and retains it without moving the cursor,
    /// so the delta meets the same message again. The sweep asks the mailbox whether
    /// it holds that item, by its provider id and Internet message id; if it does, the
    /// message is not downloaded and not passed on, and the cursor moves past it.
    /// </summary>
    [Fact]
    public async Task AMessageTheMailboxAlreadyRetainedIsNotPassedOnAndTheCursorMovesPastIt()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.SkipsRetained = true;
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-1", "cursor-a1", Metadata(internetMessageIdentity: "<wake@example.invalid>")));
        Assert.Equal(1, await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        // The same item meets the delta again, its Internet message id spelled
        // differently, beside a message the mailbox has not seen.
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-1", "cursor-a2", Metadata(internetMessageIdentity: "<WAKE@Example.Invalid>")));
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-3", "cursor-a3", Metadata(internetMessageIdentity: "<other@example.invalid>")));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Equal(["a-1"], harness.Source.Skipped);
        Assert.Equal(["a-1", "a-3"], harness.Retained.Retained.Select(item => item.ImmutableMessageId));
        Assert.Equal("cursor-a3", harness.PollStore.Cursors["mailbox-a"]);
        Assert.Empty(harness.PollStore.Releases);
    }

    /// <summary>
    /// The Inbox copy of the mailbox's own reply (staff put the mailbox in To or
    /// Cc of its own answer) is not intake: the Sent copy is the record.
    /// It is neither passed on nor
    /// retained, and the cursor moves past it like a pre-boundary message.
    /// </summary>
    [Fact]
    public async Task TheMailboxesOwnReplyCopyIsNotPassedOnAndTheCursorMovesPastIt()
    {
        var harness = new Harness(FirstMailbox);
        harness.Policy.AllowOutgoing(FirstMailbox.Address);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "a-1",
                "cursor-a1",
                Metadata(
                    subject: "RE: Engineer Triage - Our Claim Reference 50247/1, Vehicle Registration, PN12VRD",
                    toAddresses: ["randerson@qdosassist.co.uk", FirstMailbox.Address],
                    senderAddress: "A@CollisionEngineers.co.uk")));
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-2", "cursor-a2", Metadata(internetMessageIdentity: "<other@example.invalid>")));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(2, handled);
        Assert.Equal(["a-2"], harness.Retained.Retained.Select(item => item.ImmutableMessageId));
        Assert.Equal("cursor-a2", harness.PollStore.Cursors["mailbox-a"]);
        Assert.Empty(harness.PollStore.Quarantines);
        Assert.Empty(harness.PollStore.Releases);
        Assert.Equal([(FirstMailbox.ApprovedMailboxId, "a-1")], harness.Drops.Dropped);
    }

    /// <summary>
    /// Nothing reads the Sent Items of a mailbox that is not Outgoing, so its
    /// own copy is intake like any other message, swept or notified.
    /// </summary>
    [Fact]
    public async Task AnIncomingOnlyMailboxesOwnCopyIsIntake()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "a-1",
                "cursor-a1",
                Metadata(toAddresses: [FirstMailbox.Address], senderAddress: FirstMailbox.Address)));
        harness.Source.Notified = DisplayableMessage(
            "notified",
            "not-a-scan-cursor",
            Metadata(
                toAddresses: [FirstMailbox.Address],
                senderAddress: FirstMailbox.Address,
                internetMessageIdentity: "<notified@example.invalid>"));

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);
        await harness.Poll().ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "notified",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(["a-1", "notified"], harness.Retained.Retained.Select(item => item.ImmutableMessageId));
        Assert.Empty(harness.Drops.Dropped);
    }

    /// <summary>
    /// The rule keys on the receiving mailbox alone: a message one approved
    /// mailbox sends into another, the staff forward, is still intake.
    /// </summary>
    [Fact]
    public async Task AMessageFromOneApprovedMailboxIntoAnotherIsStillIntake()
    {
        var harness = new Harness(SecondMailbox);
        harness.Source.Enqueue(
            SecondMailbox.GraphMailboxId,
            DisplayableMessage(
                "b-1",
                "cursor-b1",
                Metadata(toAddresses: [SecondMailbox.Address], senderAddress: FirstMailbox.Address)));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Equal(["b-1"], harness.Retained.Retained.Select(item => item.ImmutableMessageId));
        Assert.Equal("cursor-b1", harness.PollStore.Cursors["mailbox-b"]);
    }

    [Fact]
    public async Task ANotifiedOwnReplyCopyIsNotPassedOnAndTheNotificationCompletes()
    {
        var harness = new Harness(FirstMailbox);
        harness.Policy.AllowOutgoing(FirstMailbox.Address);
        harness.Source.Notified = DisplayableMessage(
            "notified",
            "not-a-scan-cursor",
            Metadata(toAddresses: [FirstMailbox.Address], senderAddress: FirstMailbox.Address));

        var handled = await harness.Poll().ExecuteNotificationAsync(
            FirstMailbox.ApprovedMailboxId,
            FirstMailbox.Generation,
            "notified",
            WorkerActor(),
            CancellationToken.None);

        Assert.Equal(0, handled);
        Assert.Empty(harness.Retained.Retained);
        Assert.Equal([FirstMailbox.ApprovedMailboxId], harness.PollStore.CompletedNotifications);
        Assert.Empty(harness.PollStore.Quarantines);
        Assert.Empty(harness.PollStore.Releases);
    }

    [Fact]
    public async Task ADeltaPageWhoseEveryMessageIsAlreadyRetainedStillCompletesAtItsCursor()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.SkipsRetained = true;
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-1", "cursor-a1", Metadata(internetMessageIdentity: "<wake@example.invalid>")));
        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-1", "cursor-a2", Metadata(internetMessageIdentity: "<wake@example.invalid>")));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(0, handled);
        Assert.Equal(["a-1"], harness.Source.Skipped);
        Assert.Single(harness.Retained.Retained);
        Assert.Equal("cursor-a2", harness.PollStore.Cursors["mailbox-a"]);
    }

    /// <summary>
    /// A different provider item that reuses a retained Internet message id is not the
    /// message the mailbox holds. It is downloaded and passed on, so intake replays it
    /// or quarantines it as a source identity conflict.
    /// </summary>
    [Fact]
    public async Task AnotherItemThatReusesARetainedInternetMessageIdIsStillPassedOn()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.SkipsRetained = true;
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-1", "cursor-a1", Metadata(internetMessageIdentity: "<wake@example.invalid>")));
        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-2", "cursor-a2", Metadata(internetMessageIdentity: "<wake@example.invalid>")));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Empty(harness.Source.Skipped);
        Assert.Equal(["a-1", "a-2"], harness.Retained.Retained.Select(item => item.ImmutableMessageId));
        Assert.Equal("cursor-a2", harness.PollStore.Cursors["mailbox-a"]);
    }

    /// <summary>
    /// An Internet message id that cannot be canonicalised cannot have been retained,
    /// so the message is read and rejected as it always was.
    /// </summary>
    [Fact]
    public async Task AnInternetMessageIdThatCannotBeCanonicalisedIsStillReadAndRejected()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.SkipsRetained = true;
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage("a-1", "cursor-a1", Metadata(internetMessageIdentity: "   ")));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Empty(harness.Source.Skipped);
        Assert.Equal("invalid_message_metadata", Assert.Single(harness.PollStore.Quarantines).FailureCode);
    }

    [Fact]
    public async Task EquivalentInternetMessageIdentitiesUseOneCanonicalReceiptToken()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "provider-one",
                "cursor-a1",
                Metadata(internetMessageIdentity: " <case@K.example> ")));
        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "provider-two",
                "cursor-a2",
                Metadata(internetMessageIdentity: "<CASE@K.EXAMPLE>")));

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(2, harness.Retained.Retained.Count);
        Assert.Equal(
            harness.Retained.Retained[0].ExternalReceiptToken,
            harness.Retained.Retained[1].ExternalReceiptToken);
    }

    [Fact]
    public async Task CanonicalIdentityExpansionBeyondThePersistenceBoundIsMalformed()
    {
        var harness = new Harness(FirstMailbox);
        var expandingIdentity = $"<{new string('ﬃ', 498)}>";
        Assert.Equal(500, expandingIdentity.Length);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "provider-one",
                "cursor-a1",
                Metadata(internetMessageIdentity: expandingIdentity)));

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Empty(harness.Retained.Retained);
    }

    [Fact]
    public async Task AMessageWithoutDisplayMetadataIsAcceptedButNotRetained()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, Message("a-1", "cursor-a1"));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Empty(harness.Retained.Retained);
    }

    [Fact]
    public async Task MetadataOutsideTheRetainedBoundsQuarantinesRatherThanTruncating()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "a-1",
                "cursor-a1",
                Metadata(subject: new string('s', 1001))));

        var handled = await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Equal(1, handled);
        Assert.Empty(harness.Retained.Retained);
    }

    [Fact]
    public async Task TooManyRecipientsIsRefusedAsMalformedMetadata()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "a-1",
                "cursor-a1",
                Metadata(toAddresses: [.. Enumerable.Range(0, 51).Select(index => $"r{index}@example.invalid")])));

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Empty(harness.Retained.Retained);
    }

    [Fact]
    public async Task TooManyReplyToAddressesIsRefusedAsMalformedMetadata()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "a-1",
                "cursor-a1",
                Metadata(replyToAddresses:
                    [.. Enumerable.Range(0, 51).Select(index => $"reply{index}@example.invalid")])));

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Empty(harness.Retained.Retained);
    }

    [Fact]
    public async Task MissingInternetMessageIdentityIsRefusedAsMalformedMetadata()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(
            FirstMailbox.GraphMailboxId,
            DisplayableMessage(
                "a-1",
                "cursor-a1",
                Metadata(internetMessageIdentity: null)));

        await harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None);

        Assert.Empty(harness.Retained.Retained);
    }

    [Fact]
    public async Task AFailedRetainReleasesTheLeaseAndLeavesTheCursorUnadvanced()
    {
        var harness = new Harness(FirstMailbox);
        harness.Source.Enqueue(FirstMailbox.GraphMailboxId, DisplayableMessage("a-1", "cursor-a1"));
        harness.Retained.Fail(new IOException("the read model is unavailable"));

        await Assert.ThrowsAsync<IOException>(() =>
            harness.Poll().ExecuteAsync(10, WorkerActor(), CancellationToken.None));

        Assert.Equal(
            ("mailbox-a", "mailbox_poll_failure"),
            Assert.Single(harness.PollStore.Releases));
        Assert.False(harness.PollStore.Cursors.ContainsKey("mailbox-a"));
    }

    [Fact]
    public async Task UpToThreeMailboxesArePolledAtOnceAndNoMore()
    {
        var mailboxes = Enumerable.Range(1, 5).Select(NumberedMailbox).ToArray();
        var harness = new Harness(mailboxes);
        harness.Source.ReadProbe.HoldUntil = PollApprovedInbox.MaximumConcurrentMailboxPolls;
        foreach (var mailbox in mailboxes)
        {
            harness.Source.Enqueue(mailbox.GraphMailboxId, Message($"{mailbox.GraphMailboxId}-1", "cursor-1"));
        }

        var handled = await harness.Poll()
            .ExecuteAsync(10, WorkerActor(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(5, handled);
        Assert.Equal(PollApprovedInbox.MaximumConcurrentMailboxPolls, harness.Source.ReadProbe.Peak);
        Assert.Equal(
            mailboxes.Select(mailbox => mailbox.GraphMailboxId),
            harness.PollStore.ClaimedMailboxIds.Order(StringComparer.Ordinal));
        Assert.All(mailboxes, mailbox => Assert.Equal("cursor-1", harness.PollStore.Cursors[mailbox.GraphMailboxId]));
    }

    [Fact]
    public async Task ConcurrentFailuresAreReportedInEstateOrder()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox, ThirdMailbox);
        harness.Source.Fail(FirstMailbox.GraphMailboxId, new InvalidDataException("bad page"));
        harness.Source.Fail(ThirdMailbox.GraphMailboxId, new IOException("the source is unavailable"));
        harness.Source.Enqueue(SecondMailbox.GraphMailboxId, Message("b-1", "cursor-b1"));
        // The third mailbox fails first: the first mailbox's read waits until the
        // third mailbox's lease has been released.
        harness.Source.HoldReadUntil(
            FirstMailbox.GraphMailboxId,
            harness.PollStore.Released(ThirdMailbox.GraphMailboxId));

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            harness.Poll()
                .ExecuteAsync(10, WorkerActor(), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(2, exception.InnerExceptions.Count);
        Assert.IsType<InvalidDataException>(exception.InnerExceptions[0]);
        Assert.IsType<IOException>(exception.InnerExceptions[1]);
        Assert.Equal("cursor-b1", harness.PollStore.Cursors["mailbox-b"]);
    }

    [Fact]
    public async Task CancellingThePollThrowsCancellationAndRecordsEachCutOffPoll()
    {
        var harness = new Harness(FirstMailbox, SecondMailbox);
        harness.Source.ReadProbe.HoldUntil = 2;
        harness.Source.ReadProbe.HoldUntilCancelled = true;
        using var cancellation = new CancellationTokenSource();

        var poll = harness.Poll().ExecuteAsync(10, WorkerActor(), cancellation.Token);
        await harness.Source.ReadProbe.AllHeld.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => poll.WaitAsync(TimeSpan.FromSeconds(30)));
        // Each poll in flight records its failure under a token of its own: the
        // store refuses the caller's cancelled one.
        Assert.Equal(
            [
                ("mailbox-a", "mailbox_poll_failure"),
                ("mailbox-b", "mailbox_poll_failure")
            ],
            harness.PollStore.Releases.OrderBy(release => release.MailboxId, StringComparer.Ordinal));
    }

    private static ApprovedIntakeMailbox NumberedMailbox(int number) =>
        new(
            Guid.NewGuid(),
            $"mailbox-{number}",
            $"m{number}@collisionengineers.co.uk",
            $"inbox-{number}",
            NowUtc.AddDays(-1));

    private static ActionActor WorkerActor() =>
        ActionActor.SystemWorker("approved-inbox-poller");

    private static ApprovedInboxMessage Message(string identity, string nextCursor) =>
        new(
            identity,
            $"{identity}.eml",
            new ReadOnlyMemory<byte>("From: sender@example.invalid\r\n\r\nBody"u8.ToArray()),
            NowUtc,
            nextCursor);

    private static ApprovedInboxMessage DisplayableMessage(
        string identity,
        string nextCursor,
        RetainedMailboxMessageMetadata? metadata = null) =>
        Message(identity, nextCursor) with
        {
            RetainedMetadata = metadata ?? Metadata()
        };

    private static RetainedMailboxMessageMetadata Metadata(
        string? subject = "An instruction",
        IReadOnlyList<string>? toAddresses = null,
        string? internetMessageIdentity = "<message-1@example.invalid>",
        IReadOnlyList<string>? replyToAddresses = null,
        string? senderAddress = "sender@example.invalid") =>
        new(
            "inbox-a",
            "conversation-1",
            internetMessageIdentity,
            [],
            senderAddress,
            "A Sender",
            toAddresses ?? ["intake@collisionengineers.co.uk"],
            [],
            replyToAddresses ?? ["sender@example.invalid"],
            subject,
            "Body",
            [new("estimate.pdf", "application/pdf", 2048)],
            IsRead: false);

    private sealed class Harness
    {
        internal Harness(params ApprovedIntakeMailbox[] mailboxes)
        {
            Mailboxes = new([.. mailboxes]);
            Policy = new([.. mailboxes.Select(mailbox => mailbox.Address)]);
            PollStore = new();
            Source = new();
        }

        internal MailboxEstate Mailboxes { get; }

        internal MailboxPolicy Policy { get; }

        internal PollStore PollStore { get; }

        internal InboxSource Source { get; }

        internal RetainedStore Retained { get; } = new();

        internal DropLog Drops { get; } = new();

        internal WorkStore Work { get; } = new();

        internal PollApprovedInbox Poll()
        {
            var artifacts = new ArtifactStore();
            var timeProvider = new FixedTimeProvider(NowUtc);
            return new(
                Mailboxes,
                Policy,
                PollStore,
                Source,
                artifacts,
                artifacts,
                new ReceiveIntake(
                    artifacts,
                    Work,
                    timeProvider,
                    new CommittedWorkPublisherDouble()),
                Retained,
                Drops,
                timeProvider);
        }
    }

    private sealed class DropLog : IOwnReplyDropLog
    {
        internal List<(Guid MailboxId, string MessageId)> Dropped { get; } = [];

        void IOwnReplyDropLog.Dropped(Guid approvedMailboxId, string immutableMessageId) =>
            Dropped.Add((approvedMailboxId, immutableMessageId));
    }

    private sealed class RetainedStore : IRetainedMailboxMessageStore
    {
        private readonly Lock sync = new();
        private Exception? failure;

        internal List<RetainedMailboxMessage> Retained { get; } = [];

        internal void Fail(Exception exception) => failure = exception;

        public Task RetainAsync(
            RetainedMailboxMessage message,
            CancellationToken cancellationToken)
        {
            if (failure is not null)
            {
                return Task.FromException(failure);
            }

            lock (sync)
            {
                Retained.Add(message);
            }

            return Task.CompletedTask;
        }

        public Task<bool> HasRetainedMessageAsync(
            Guid mailboxId,
            string immutableMessageId,
            string canonicalInternetMessageIdentity,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                return Task.FromResult(Retained.Any(item =>
                    item.MailboxId == mailboxId
                    && string.Equals(item.ImmutableMessageId, immutableMessageId, StringComparison.Ordinal)
                    && item.Metadata.InternetMessageIdentity is { } identity
                    && MailboxMessageIdentity.CanonicalizeInternetMessageIdentity(identity)
                        == canonicalInternetMessageIdentity));
            }
        }
    }

    private sealed class MailboxEstate(List<ApprovedIntakeMailbox> mailboxes) : IApprovedIntakeMailboxes
    {
        internal int Listings { get; private set; }

        public Task<IReadOnlyList<ApprovedIntakeMailbox>> ListPollableAsync(
            CancellationToken cancellationToken)
        {
            Listings++;
            return Task.FromResult<IReadOnlyList<ApprovedIntakeMailbox>>(mailboxes);
        }
    }

    private sealed class MailboxPolicy(HashSet<string> approvedAddresses) : IApprovedMailboxPolicy
    {
        private readonly HashSet<string> outgoing = new(StringComparer.OrdinalIgnoreCase);

        internal void Withdraw(string address) => approvedAddresses.Remove(address);

        internal void AllowOutgoing(string address) => outgoing.Add(address);

        public Task<bool> IsApprovedAsync(
            string mailboxAddress,
            ApprovedMailboxRouteScope routeScope,
            CancellationToken cancellationToken) =>
            Task.FromResult(
                routeScope == ApprovedMailboxRouteScope.Incoming
                    ? approvedAddresses.Contains(mailboxAddress)
                    : outgoing.Contains(mailboxAddress));
    }

    /// <summary>
    /// Safe to call from several mailbox polls at once: every member that touches
    /// the recorded state takes <c>sync</c>.
    /// </summary>
    private sealed class PollStore : IApprovedInboxPollStore
    {
        private readonly Lock sync = new();
        private readonly Dictionary<Guid, string> graphIds = [];
        private readonly HashSet<string> withheld = new(StringComparer.Ordinal);

        private readonly Dictionary<string, Exception> claimFailures = new(StringComparer.Ordinal);

        private readonly Dictionary<string, TaskCompletionSource> releaseSignals =
            new(StringComparer.Ordinal);

        private Exception? releaseFailure;

        internal List<string> ClaimedMailboxIds { get; } = [];

        /// <summary>Every claim asked for, granted or not, with the kind it asked as.</summary>
        internal List<(string MailboxId, ApprovedInboxClaimKind Kind)> Claims { get; } = [];

        /// <summary>The mailboxes the store answers as having a recorded wake, in order.</summary>
        internal List<Guid> PendingWakes { get; } = [];

        internal Dictionary<string, string> Cursors { get; } = new(StringComparer.Ordinal);

        internal List<(string MailboxId, string FailureCode)> Releases { get; } = [];

        internal List<Guid> CompletedNotifications { get; } = [];

        internal List<(string MailboxId, string ImmutableMessageId, string FailureCode)> Quarantines { get; } = [];

        internal void WithholdLease(string mailboxId) => withheld.Add(mailboxId);

        internal void FailClaim(string mailboxId, Exception exception) =>
            claimFailures[mailboxId] = exception;

        internal void FailRelease(Exception exception) => releaseFailure = exception;

        /// <summary>Completes once the mailbox's lease has been released.</summary>
        internal Task Released(string mailboxId)
        {
            lock (sync)
            {
                return ReleaseSignal(mailboxId).Task;
            }
        }

        private TaskCompletionSource ReleaseSignal(string mailboxId)
        {
            if (!releaseSignals.TryGetValue(mailboxId, out var signal))
            {
                signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                releaseSignals[mailboxId] = signal;
            }

            return signal;
        }

        public Task<ApprovedInboxPollLease?> ClaimAsync(
            ApprovedIntakeMailbox mailbox,
            ApprovedInboxClaimKind kind,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                Claims.Add((mailbox.GraphMailboxId, kind));
                if (claimFailures.TryGetValue(mailbox.GraphMailboxId, out var failure))
                {
                    return Task.FromException<ApprovedInboxPollLease?>(failure);
                }

                if (withheld.Contains(mailbox.GraphMailboxId))
                {
                    return Task.FromResult<ApprovedInboxPollLease?>(null);
                }

                graphIds[mailbox.ApprovedMailboxId] = mailbox.GraphMailboxId;
                ClaimedMailboxIds.Add(mailbox.GraphMailboxId);
                Cursors.TryGetValue(mailbox.GraphMailboxId, out var cursor);
                return Task.FromResult<ApprovedInboxPollLease?>(new(
                    mailbox.ApprovedMailboxId,
                    mailbox.GraphMailboxId,
                    mailbox.Address,
                    mailbox.InboxFolderIdentity,
                    mailbox.ActivatedAtUtc,
                    cursor,
                    $"lease-{mailbox.GraphMailboxId}"));
            }
        }

        public Task<IReadOnlyList<Guid>> ListPendingWakeAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Guid>>([.. PendingWakes]);

        public Task AdvanceAsync(
            Guid approvedMailboxId,
            string leaseToken,
            string nextCursor,
            DateTimeOffset advancedAtUtc,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                Cursors[graphIds[approvedMailboxId]] = nextCursor;
            }

            return Task.CompletedTask;
        }

        public Task QuarantineAsync(
            Guid approvedMailboxId,
            string leaseToken,
            ApprovedInboxPoisonMessage message,
            string nextCursor,
            DateTimeOffset quarantinedAtUtc,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                Quarantines.Add((graphIds[approvedMailboxId], message.ImmutableMessageId, message.FailureCode));
                Cursors[graphIds[approvedMailboxId]] = nextCursor;
            }

            return Task.CompletedTask;
        }

        public Task CompleteAsync(
            Guid approvedMailboxId,
            string leaseToken,
            string nextCursor,
            DateTimeOffset completedAtUtc,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                Cursors[graphIds[approvedMailboxId]] = nextCursor;
            }

            return Task.CompletedTask;
        }

        public Task CompleteNotificationAsync(
            Guid approvedMailboxId,
            string leaseToken,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                CompletedNotifications.Add(approvedMailboxId);
            }

            return Task.CompletedTask;
        }

        public Task ReleaseAsync(
            Guid approvedMailboxId,
            string leaseToken,
            DateTimeOffset dueAtUtc,
            string failureCode,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            if (releaseFailure is not null)
            {
                return Task.FromException(releaseFailure);
            }

            lock (sync)
            {
                var mailboxId = graphIds[approvedMailboxId];
                Releases.Add((mailboxId, failureCode));
                ReleaseSignal(mailboxId).TrySetResult();
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Safe to call from several mailbox polls at once: every member that touches
    /// the recorded state takes <c>sync</c>. <see cref="ReadProbe"/> counts the
    /// reads in flight and can hold them until they overlap.
    /// </summary>
    private sealed class InboxSource : IApprovedInboxSource
    {
        private readonly Lock sync = new();

        private readonly Dictionary<string, List<ApprovedInboxMessage>> queued =
            new(StringComparer.Ordinal);

        private readonly Dictionary<string, Exception> failures = new(StringComparer.Ordinal);

        private readonly Dictionary<string, Task> readsAfter = new(StringComparer.Ordinal);

        internal List<(string MailboxId, string InboxFolderIdentity)> Reads { get; } = [];

        internal ConcurrentCallProbe ReadProbe { get; } = new();

        /// <summary>Keep the mailbox's read waiting until <paramref name="until"/> completes.</summary>
        internal void HoldReadUntil(string mailboxId, Task until)
        {
            lock (sync)
            {
                readsAfter[mailboxId] = until;
            }
        }

        internal ApprovedInboxMessage? Notified { get; set; }

        /// <summary>
        /// Behave as a source that asks whether the mailbox already retained each
        /// message before it reads it. Off, the source reads every message as the
        /// three-argument read always did.
        /// </summary>
        internal bool SkipsRetained { get; set; }

        /// <summary>The provider ids the mailbox already retained, so never passed on.</summary>
        internal List<string> Skipped { get; } = [];

        internal void Enqueue(string mailboxId, ApprovedInboxMessage message)
        {
            lock (sync)
            {
                if (!queued.TryGetValue(mailboxId, out var messages))
                {
                    messages = [];
                    queued[mailboxId] = messages;
                }

                messages.Add(message);
            }
        }

        internal void Fail(string mailboxId, Exception exception)
        {
            lock (sync)
            {
                failures[mailboxId] = exception;
            }
        }

        public Task<ApprovedInboxPage> ReadAsync(
            ApprovedInboxPollLease lease,
            int maximumMessages,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                Reads.Add((lease.GraphMailboxId, lease.InboxFolderIdentity));
                if (failures.TryGetValue(lease.GraphMailboxId, out var failure))
                {
                    return Task.FromException<ApprovedInboxPage>(failure);
                }

                if (!queued.TryGetValue(lease.GraphMailboxId, out var messages) || messages.Count == 0)
                {
                    return Task.FromResult(new ApprovedInboxPage([], lease.Cursor ?? "empty"));
                }

                var page = messages.Take(maximumMessages).ToArray();
                messages.RemoveRange(0, page.Length);
                return Task.FromResult(new ApprovedInboxPage(page, page[^1].NextCursor));
            }
        }

        public Task<ApprovedInboxPage> ReadAsync(
            ApprovedInboxPollLease lease,
            int maximumMessages,
            RetainedMessageCheck alreadyRetained,
            CancellationToken cancellationToken) => ReadProbe.RunAsync(
            async () =>
            {
                Task? after;
                lock (sync)
                {
                    readsAfter.TryGetValue(lease.GraphMailboxId, out after);
                }

                if (after is not null)
                {
                    await after.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
                }

                return await ReadSkippingRetainedAsync(
                    lease,
                    maximumMessages,
                    alreadyRetained,
                    cancellationToken);
            },
            cancellationToken);

        private async Task<ApprovedInboxPage> ReadSkippingRetainedAsync(
            ApprovedInboxPollLease lease,
            int maximumMessages,
            RetainedMessageCheck alreadyRetained,
            CancellationToken cancellationToken)
        {
            var page = await ReadAsync(lease, maximumMessages, cancellationToken);
            if (!SkipsRetained || page.Messages.Count == 0)
            {
                return page;
            }

            // As the Graph source does: an item the mailbox holds is left out, and the
            // last message left in carries the cursor after the whole page.
            var kept = new List<ApprovedInboxMessage>();
            foreach (var message in page.Messages)
            {
                if (message.RetainedMetadata?.InternetMessageIdentity is { } identity
                    && await alreadyRetained(message.ImmutableMessageId, identity, cancellationToken))
                {
                    lock (sync)
                    {
                        Skipped.Add(message.ImmutableMessageId);
                    }

                    continue;
                }

                kept.Add(message);
            }

            if (kept.Count > 0)
            {
                kept[^1] = kept[^1] with { NextCursor = page.NextCursor };
            }

            return new(kept, page.NextCursor);
        }

        public Task<ApprovedInboxMessage?> ReadNotifiedAsync(
            ApprovedInboxPollLease lease,
            string immutableMessageId,
            CancellationToken cancellationToken) =>
            Task.FromResult(Notified);
    }

    /// <summary>Safe to call from several mailbox polls at once.</summary>
    private sealed class ArtifactStore : IIntakeArtifactStore, IIntakeQuarantineArtifactStore
    {
        private readonly Lock sync = new();
        private readonly Dictionary<string, byte[]> stored = new(StringComparer.Ordinal);

        public Task<string> StoreAsync(
            string contentHash,
            ReadOnlyMemory<byte> content,
            CancellationToken cancellationToken)
        {
            var key = $"sha256/{contentHash[..2]}/{contentHash}";
            lock (sync)
            {
                stored[key] = content.ToArray();
            }

            return Task.FromResult(key);
        }

        public Task<ReadOnlyMemory<byte>?> ReadByHashAsync(string contentHash, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<ReadOnlyMemory<byte>?> ReadAsync(
            string storageKey,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                return Task.FromResult<ReadOnlyMemory<byte>?>(
                    stored.TryGetValue(storageKey, out var content) ? content : null);
            }
        }

        public async Task<StagedArtifactInventoryItem> StageAsync(
            Guid stagedReceiptId,
            string contentHash,
            Stream content,
            long contentLength,
            DateTimeOffset firstSeenAtUtc,
            CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var storageKey = await StoreAsync(contentHash, buffer.ToArray(), cancellationToken);
            return new(
                storageKey,
                contentHash,
                contentLength,
                firstSeenAtUtc,
                StagedArtifactDisposition.Pending,
                string.Empty);
        }

        public Task<IntakeQuarantineArtifact> StoreStreamAsync(
            Stream content,
            long contentLength,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task VerifyAsync(
            IntakeQuarantineArtifact artifact,
            CancellationToken cancellationToken)
        {
            byte[]? content;
            lock (sync)
            {
                stored.TryGetValue(artifact.StorageKey, out content);
            }

            if (content is null
                || content.LongLength != artifact.ContentLength
                || !string.Equals(
                    Convert.ToHexString(SHA256.HashData(content)),
                    artifact.ContentHash,
                    StringComparison.Ordinal))
            {
                throw new IntakeArtifactIntegrityException();
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Only the two members the poll reaches are implemented; everything else would be a
    /// silent change of what this test exercises, so it refuses instead.
    /// </summary>
    private sealed class WorkStore : IIntakeWorkStore
    {
        private readonly Lock sync = new();
        private readonly Dictionary<string, IntakeStagedReceipt> received =
            new(StringComparer.Ordinal);

        public Task<IntakeStagedReceipt?> FindBySourceIdentityAsync(
            IntakeSourceIdentity sourceIdentity,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                return Task.FromResult(
                    received.TryGetValue(sourceIdentity.ExternalReceiptToken, out var receipt)
                        ? receipt
                        : null);
            }
        }

        /// <summary>Thrown by the next receive, as the store does for a source identity it already holds.</summary>
        internal Exception? ReceiveFailure { get; set; }

        public Task<ReceivedIntake> ReceiveAsync(
            IntakeStagedReceipt receipt,
            string operationKey,
            CancellationToken cancellationToken)
        {
            lock (sync)
            {
                if (ReceiveFailure is { } failure)
                {
                    return Task.FromException<ReceivedIntake>(failure);
                }

                var duplicate = !received.TryAdd(
                    receipt.SourceIdentity.ExternalReceiptToken,
                    receipt);
                return Task.FromResult(new ReceivedIntake(receipt.Id, duplicate));
            }
        }

        public Task<IntakeWorkItem?> ClaimDispatchAsync(
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IntakeWorkItem?> ClaimDispatchAsync(
            Guid stagedReceiptId,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MarkDispatchedAsync(
            Guid workItemId,
            string leaseToken,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReleaseDispatchAsync(
            Guid workItemId,
            string leaseToken,
            DateTimeOffset dueAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<(IntakeWorkItem WorkItem, IntakeStagedReceipt Receipt)?> ClaimProcessingAsync(
            Guid stagedReceiptId,
            DateTimeOffset nowUtc,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CompleteProcessingAsync(Guid workItemId, string leaseToken, DateTimeOffset completedAtUtc, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IntakeEvaluationRevision> RecordEvaluationAsync(
            Guid workItemId,
            string leaseToken,
            Guid processedReceiptId,
            DateTimeOffset completedAtUtc,
            bool isReevaluation,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IntakeEvaluationRevision?> GetCompletedEvaluationAsync(
            Guid stagedReceiptId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RetryProcessingAsync(
            Guid workItemId,
            string leaseToken,
            DateTimeOffset dueAtUtc,
            string failureCode,
            bool terminal,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task MarkPoisonedAsync(
            Guid stagedReceiptId,
            DateTimeOffset failedAtUtc,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<int> RecoverInterruptedWorkAsync(
            DateTimeOffset nowUtc,
            DateTimeOffset staleDispatchedBeforeUtc,
            int maximumItems,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Guid?> FindStagedReceiptIdForReceiptAsync(
            Guid intakeReceiptId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
