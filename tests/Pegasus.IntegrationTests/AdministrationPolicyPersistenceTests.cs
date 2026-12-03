using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class AdministrationPolicyPersistenceTests
{
    [Fact]
    public async Task WorkflowConfigurationStoresOnlyTheReadOnlyPolicyIdentity()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var query = scope.ServiceProvider.GetRequiredService<GetWorkflowConfiguration>();
        var configuration = await query.ExecuteAsync(actor, default);

        Assert.Equal("case-workflow", configuration.PolicyKey);
        Assert.Equal(1, configuration.PolicyVersion);

        await using var context = await database.CreateContextAsync();
        Assert.Equal(
            0,
            await context.Database.SqlQuery<int>(
                    $"SELECT COUNT(*) AS [Value] FROM [ActionHistory] WHERE [AggregateType] = 'workflow_configuration'")
                .SingleAsync());
    }

    [Fact]
    public async Task WorkflowConfigurationUpdateIsVersionedAuditedAndReplaySafe()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var query = scope.ServiceProvider.GetRequiredService<GetWorkflowConfiguration>();
        var command = scope.ServiceProvider.GetRequiredService<UpdateWorkflowConfiguration>();
        var initial = await query.ExecuteAsync(actor, default);
        var request = new UpdateWorkflowConfigurationRequest(
            initial.PolicyVersion,
            actor,
            "workflow-policy-update-1");

        var updated = await command.ExecuteAsync(request, default);
        var replay = await command.ExecuteAsync(request, default);

        Assert.Equal(initial.PolicyVersion + 1, updated.PolicyVersion);
        Assert.Equal(updated, replay);
        await Assert.ThrowsAsync<WorkflowConfigurationVersionConflictException>(
            () => command.ExecuteAsync(
                request with
                {
                    OperationKey = "workflow-policy-stale-1"
                },
                default));

        await using var context = await database.CreateContextAsync();
        var history = await context.ActionHistory.SingleAsync(
            item => item.AggregateType == "workflow_configuration");
        Assert.Null(history.Reason);
        Assert.NotNull(history.BeforeJson);
        Assert.NotNull(history.AfterJson);
    }

    [Fact]
    public async Task ApprovedMailboxUpdateControlsOnlyItsVersionedReadRoutes()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await using var scope = database.CreateAsyncScope();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var list = scope.ServiceProvider.GetRequiredService<ListApprovedMailboxes>();
        var command = scope.ServiceProvider.GetRequiredService<UpdateApprovedMailbox>();
        var policy = scope.ServiceProvider.GetRequiredService<IApprovedMailboxPolicy>();
        var initial = Assert.Single(await list.ExecuteAsync(actor, default));
        var request = new UpdateApprovedMailboxRequest(
            initial.Id,
            initial.Address,
            [ApprovedMailboxRouteScope.Incoming],
            initial.Version,
            actor,
            "approved-mailbox-update-1",
            // A save requires the exact tenant identities of the mailbox and its folders.
            "instructions-mailbox",
            "instructions-inbox",
            "instructions-sent");

        var updated = await command.ExecuteAsync(request, default);
        var replay = await command.ExecuteAsync(request, default);

        Assert.Equal(initial.Version + 1, updated.Version);
        Assert.Equal(updated.Id, replay.Id);
        Assert.Equal(updated.Address, replay.Address);
        Assert.Equal(updated.Version, replay.Version);
        Assert.Equal(updated.RouteScopes, replay.RouteScopes);
        Assert.Equal("instructions-mailbox", updated.MailboxIdentity);
        Assert.Equal("instructions-inbox", updated.InboxFolderIdentity);
        Assert.Equal("instructions-sent", updated.SentFolderIdentity);
        Assert.True(updated.IdentityIsBound);
        Assert.Equal(updated.MailboxIdentity, replay.MailboxIdentity);
        Assert.True(await policy.IsApprovedAsync(
            initial.Address,
            ApprovedMailboxRouteScope.Incoming,
            default));
        Assert.False(await policy.IsApprovedAsync(
            initial.Address,
            ApprovedMailboxRouteScope.Outgoing,
            default));
        await Assert.ThrowsAsync<ApprovedMailboxUpdateException>(
            () => command.ExecuteAsync(
                request with { OperationKey = "approved-mailbox-stale-1" },
                default));

        var unused = await command.ExecuteAsync(
            request with
            {
                RouteScopes = [],
                ExpectedVersion = updated.Version,
                OperationKey = "approved-mailbox-untick-1"
            },
            default);
        Assert.Empty(unused.RouteScopes);
        Assert.Equal(updated.ActivatedAtUtc, unused.ActivatedAtUtc);
        Assert.False(await policy.IsApprovedAsync(
            initial.Address,
            ApprovedMailboxRouteScope.Incoming,
            default));
        Assert.False(await policy.IsApprovedAsync(
            initial.Address,
            ApprovedMailboxRouteScope.Outgoing,
            default));

        // Unticking preserves the bound identities; rebinding one is refused, because it
        // would orphan or alias this mailbox's cursor row.
        Assert.Equal("instructions-mailbox", unused.MailboxIdentity);
        var rebind = await Assert.ThrowsAsync<ApprovedMailboxUpdateException>(
            async () => await command.ExecuteAsync(
                request with
                {
                    ExpectedVersion = unused.Version,
                    MailboxIdentity = "a-different-mailbox",
                    OperationKey = "approved-mailbox-rebind-1"
                },
                default));
        Assert.Equal(ApprovedMailboxUpdateError.MailboxIdentityImmutable, rebind.Error);
        Assert.Equal(
            "instructions-mailbox",
            Assert.Single(await list.ExecuteAsync(actor, default)).MailboxIdentity);

        var replayConflict = await Assert.ThrowsAsync<ApprovedMailboxUpdateException>(
            () => command.ExecuteAsync(
                request with
                {
                    InboxFolderIdentity = "a-different-inbox"
                },
                default));
        Assert.Equal(ApprovedMailboxUpdateError.OperationConflict, replayConflict.Error);
    }

    /// <summary>
    /// A Used-for edit starts a fresh cycle only for the route it switches on; the
    /// Inbox left switched on keeps its cursor, boundary and activation.
    /// </summary>
    [Fact]
    public async Task SwitchingOutgoingOnAndOffLeavesTheInboxCycleAsItWas()
    {
        var clock = new CaseWorkflowPersistenceTests.MutableTimeProvider(
            new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero));
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services => services.AddSingleton<TimeProvider>(clock));
        await using var scope = database.CreateAsyncScope();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var list = scope.ServiceProvider.GetRequiredService<ListApprovedMailboxes>();
        var command = scope.ServiceProvider.GetRequiredService<UpdateApprovedMailbox>();
        var initial = Assert.Single(await list.ExecuteAsync(actor, default));
        UpdateApprovedMailboxRequest Request(
            IReadOnlyCollection<ApprovedMailboxRouteScope> routeScopes,
            int expectedVersion,
            string operationKey) => new(
            initial.Id,
            initial.Address,
            routeScopes,
            expectedVersion,
            actor,
            operationKey,
            "instructions-mailbox",
            "instructions-inbox",
            "instructions-sent");

        var incoming = await command.ExecuteAsync(
            Request([ApprovedMailboxRouteScope.Incoming], initial.Version, "route-cycle-incoming"),
            default);
        var activatedAtUtc = incoming.ActivatedAtUtc!.Value;
        var lastCompletedAtUtc = activatedAtUtc.AddHours(3);
        await using (var context = await database.CreateContextAsync())
        {
            context.ApprovedInboxPollStates.Add(new()
            {
                ApprovedMailboxId = incoming.Id,
                MailboxAddress = incoming.Address,
                ScopeFingerprint = new string('0', 64),
                Generation = incoming.Generation,
                ActivatedAtUtc = activatedAtUtc,
                StartBoundaryUtc = activatedAtUtc,
                Cursor = "inbox-cursor-1",
                DueAtUtc = lastCompletedAtUtc,
                LastCompletedAtUtc = lastCompletedAtUtc
            });
            await context.SaveChangesAsync();
        }

        clock.Advance(TimeSpan.FromHours(4));
        var switchedOnAtUtc = clock.GetUtcNow();
        var both = await command.ExecuteAsync(
            Request(
                [ApprovedMailboxRouteScope.Incoming, ApprovedMailboxRouteScope.Outgoing],
                incoming.Version,
                "route-cycle-outgoing-on"),
            default);
        clock.Advance(TimeSpan.FromHours(1));
        var incomingAgain = await command.ExecuteAsync(
            Request([ApprovedMailboxRouteScope.Incoming], both.Version, "route-cycle-outgoing-off"),
            default);

        Assert.Equal(incoming.Generation, both.Generation);
        Assert.Equal(incoming.Generation, incomingAgain.Generation);
        Assert.Equal(activatedAtUtc, both.ActivatedAtUtc);
        Assert.Equal(activatedAtUtc, incomingAgain.ActivatedAtUtc);
        await using (var context = await database.CreateContextAsync())
        {
            var inbox = await context.ApprovedInboxPollStates.AsNoTracking()
                .SingleAsync(item => item.ApprovedMailboxId == incoming.Id);
            Assert.Equal(incoming.Generation, inbox.Generation);
            Assert.Equal(activatedAtUtc, inbox.ActivatedAtUtc);
            Assert.Equal(activatedAtUtc, inbox.StartBoundaryUtc);
            Assert.Equal("inbox-cursor-1", inbox.Cursor);
            Assert.Equal(lastCompletedAtUtc, inbox.LastCompletedAtUtc);

            // The Sent route switched on starts its own cycle at the edit.
            var sent = await context.ApprovedSentPollStates.AsNoTracking()
                .SingleAsync(item => item.MailboxId == "instructions-mailbox");
            Assert.Equal(switchedOnAtUtc, sent.StartBoundaryUtc);
            Assert.Null(sent.Cursor);
            Assert.Equal(incoming.Generation, sent.Generation);
        }
    }

    /// <summary>
    /// A mailbox registered with neither box ticked is read from the time
    /// Receiving is ticked: the save binds the poll state it creates, so the
    /// first claim keeps that boundary.
    /// </summary>
    [Fact]
    public async Task ReceivingTickedLaterStartsTheInboxAtTheTimeItWasTicked()
    {
        var clock = new CaseWorkflowPersistenceTests.MutableTimeProvider(
            new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero));
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddScoped<IApprovedInboxPollStore, EfApprovedInboxPollStore>();
            });
        await using var scope = database.CreateAsyncScope();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var list = scope.ServiceProvider.GetRequiredService<ListApprovedMailboxes>();
        var command = scope.ServiceProvider.GetRequiredService<UpdateApprovedMailbox>();
        var initial = Assert.Single(await list.ExecuteAsync(actor, default));
        var unused = await command.ExecuteAsync(
            new(
                initial.Id,
                initial.Address,
                [],
                initial.Version,
                actor,
                "register-unused",
                "instructions-mailbox",
                "instructions-inbox",
                "instructions-sent"),
            default);

        clock.Advance(TimeSpan.FromHours(4));
        var tickedAtUtc = clock.GetUtcNow();
        await command.ExecuteAsync(
            new(
                initial.Id,
                initial.Address,
                [ApprovedMailboxRouteScope.Incoming],
                unused.Version,
                actor,
                "tick-receiving",
                "instructions-mailbox",
                "instructions-inbox",
                "instructions-sent"),
            default);

        var mailboxes = scope.ServiceProvider.GetRequiredService<IApprovedIntakeMailboxes>();
        var pollable = Assert.Single(await mailboxes.ListPollableAsync(default));
        var lease = Assert.IsType<ApprovedInboxPollLease>(
            await scope.ServiceProvider.GetRequiredService<IApprovedInboxPollStore>().ClaimAsync(
                pollable, ApprovedInboxClaimKind.Sweep, clock.GetUtcNow(), TimeSpan.FromMinutes(1), default));

        Assert.Equal(tickedAtUtc, lease.StartBoundaryUtc);
    }

    /// <summary>
    /// An unticked use is doing nothing, not failing: its poll state reads
    /// Configured, holds no lease or waiting wake, keeps its cursor, and the
    /// poll that was running when it was unticked ends without a failure.
    /// </summary>
    [Fact]
    public async Task UntickingBothBoxesLeavesNeitherPollStateReporting()
    {
        var clock = new CaseWorkflowPersistenceTests.MutableTimeProvider(
            new DateTimeOffset(2031, 5, 6, 9, 0, 0, TimeSpan.Zero));
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddScoped<IApprovedInboxPollStore, EfApprovedInboxPollStore>();
                services.AddScoped<ISentEvidencePollStore, EfSentEvidencePollStore>();
            });
        await using var scope = database.CreateAsyncScope();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var list = scope.ServiceProvider.GetRequiredService<ListApprovedMailboxes>();
        var command = scope.ServiceProvider.GetRequiredService<UpdateApprovedMailbox>();
        var initial = Assert.Single(await list.ExecuteAsync(actor, default));
        var ticked = await command.ExecuteAsync(
            new(
                initial.Id,
                initial.Address,
                [ApprovedMailboxRouteScope.Incoming, ApprovedMailboxRouteScope.Outgoing],
                initial.Version,
                actor,
                "tick-both",
                "instructions-mailbox",
                "instructions-inbox",
                "instructions-sent"),
            default);
        var inbox = scope.ServiceProvider.GetRequiredService<IApprovedInboxPollStore>();
        var sent = scope.ServiceProvider.GetRequiredService<ISentEvidencePollStore>();
        var pollable = Assert.Single(await scope.ServiceProvider
            .GetRequiredService<IApprovedIntakeMailboxes>()
            .ListPollableAsync(default));
        var lease = TimeSpan.FromMinutes(5);

        // Each use has completed one poll and is in the middle of the next.
        var firstInbox = Assert.IsType<ApprovedInboxPollLease>(await inbox.ClaimAsync(
            pollable, ApprovedInboxClaimKind.Sweep, clock.GetUtcNow(), lease, default));
        await inbox.CompleteAsync(
            ticked.Id, firstInbox.LeaseToken, "inbox-cursor", clock.GetUtcNow(), default);
        var firstSent = Assert.IsType<ApprovedSentPollLease>(
            await sent.ClaimMailboxAsync(ticked.Id, clock.GetUtcNow(), lease, default));
        await sent.CompleteAsync(
            firstSent.MailboxId, firstSent.LeaseToken, "sent-cursor", clock.GetUtcNow(),
            hasRemainingItems: true, default);
        clock.Advance(TimeSpan.FromMinutes(1));
        var runningInbox = Assert.IsType<ApprovedInboxPollLease>(await inbox.ClaimAsync(
            pollable, ApprovedInboxClaimKind.Sweep, clock.GetUtcNow(), lease, default));
        Assert.Null(await inbox.ClaimAsync(
            pollable, ApprovedInboxClaimKind.MailboxWake, clock.GetUtcNow(), lease, default));
        var runningSent = Assert.IsType<ApprovedSentPollLease>(
            await sent.ClaimMailboxAsync(ticked.Id, clock.GetUtcNow(), lease, default));

        await command.ExecuteAsync(
            new(
                ticked.Id,
                ticked.Address,
                [],
                ticked.Version,
                actor,
                "untick-both",
                "instructions-mailbox",
                "instructions-inbox",
                "instructions-sent"),
            default);
        await inbox.ReleaseAsync(
            ticked.Id, runningInbox.LeaseToken, clock.GetUtcNow(), "mailbox_not_approved", default);
        await sent.ReleaseAsync(
            runningSent.MailboxId, runningSent.LeaseToken, clock.GetUtcNow(),
            "sent_mailbox_not_approved", default);

        await using var context = await database.CreateContextAsync();
        var inboxState = await context.ApprovedInboxPollStates.AsNoTracking().SingleAsync();
        var sentState = await context.ApprovedSentPollStates.AsNoTracking().SingleAsync();
        Assert.Equal(
            ServiceHealthState.Configured,
            ServiceHealthPolicy.PollState(
                inboxState.LastCompletedAtUtc, inboxState.LastFailureCode, clock.GetUtcNow()));
        Assert.Equal(
            ServiceHealthState.Configured,
            ServiceHealthPolicy.PollState(
                sentState.LastCompletedAtUtc, sentState.LastFailureCode, clock.GetUtcNow()));
        Assert.Null(inboxState.LeaseToken);
        Assert.Null(inboxState.PendingWakeAtUtc);
        Assert.Null(sentState.LeaseToken);
        Assert.Equal("inbox-cursor", inboxState.Cursor);
        Assert.Equal("sent-cursor", sentState.Cursor);
    }

    [Fact]
    public async Task ABoundMailboxWithoutASentFolderIdGainsItOnceAndKeepsIt()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await database.ExecuteAsync(
            """
            UPDATE ApprovedMailboxes
            SET MailboxIdentity = 'instructions-mailbox',
                InboxFolderIdentity = 'instructions-inbox',
                ActivatedAtUtc = '2000-01-01T00:00:00+00:00'
            WHERE Address = 'instructions@collisionengineers.co.uk'
            """);
        await using var scope = database.CreateAsyncScope();
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var list = scope.ServiceProvider.GetRequiredService<ListApprovedMailboxes>();
        var command = scope.ServiceProvider.GetRequiredService<UpdateApprovedMailbox>();
        var initial = Assert.Single(await list.ExecuteAsync(actor, default));
        var request = new UpdateApprovedMailboxRequest(
            initial.Id,
            initial.Address,
            [ApprovedMailboxRouteScope.Incoming, ApprovedMailboxRouteScope.Outgoing],
            initial.Version,
            actor,
            "fill-sent-folder",
            "instructions-mailbox",
            "instructions-inbox",
            "instructions-sent");

        var filled = await command.ExecuteAsync(request, default);

        Assert.Equal("instructions-sent", filled.SentFolderIdentity);
        var refused = await Assert.ThrowsAsync<ApprovedMailboxUpdateException>(() =>
            command.ExecuteAsync(
                request with
                {
                    ExpectedVersion = filled.Version,
                    OperationKey = "change-sent-folder",
                    SentFolderIdentity = "another-sent"
                },
                default));
        Assert.Equal(ApprovedMailboxUpdateError.MailboxIdentityImmutable, refused.Error);
    }

    [Fact]
    public async Task AnApprovedMailboxIdentityBelongsToOneMailbox()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();

        foreach (var (column, length) in new[]
                 {
                     ("MailboxIdentity", 100),
                     ("InboxFolderIdentity", 200),
                     ("SentFolderIdentity", 200)
                 })
        {
            Assert.Equal(
                1,
                await database.ScalarAsync<int>(
                    $"""
                    SELECT COUNT(*) FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'ApprovedMailboxes')
                      AND name = N'{column}'
                      AND is_nullable = 1
                      AND max_length = {length * 2}
                    """));
        }

        Assert.Equal(
            1,
            await database.ScalarAsync<int>(
                """
                SELECT COUNT(*) FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'ApprovedMailboxes')
                  AND name = N'IX_ApprovedMailboxes_MailboxIdentity'
                  AND is_unique = 1
                  AND has_filter = 1
                """));

        // The filter is what lets several rows wait for their identities at once while
        // still refusing two rows that claim the same mailbox.
        await database.ExecuteAsync(
            """
            INSERT INTO ApprovedMailboxes
                (Id, Address, AllowIncoming, AllowOutgoing, MailboxGeneration, Version)
            VALUES
                ('8b2b9a1c-4d20-4a0f-9a51-0d5a8e73c910',
                 'second@collisionengineers.co.uk', 1, 0, 0, 1);
            """);
        Assert.Equal(
            2,
            await database.ScalarAsync<int>(
                "SELECT COUNT(*) FROM ApprovedMailboxes WHERE MailboxIdentity IS NULL"));
        await database.ExecuteAsync(
            """
            UPDATE ApprovedMailboxes SET MailboxIdentity = 'bound-mailbox'
            WHERE Address = 'instructions@collisionengineers.co.uk';
            """);
        var duplicate = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
            database.ExecuteAsync(
                """
                UPDATE ApprovedMailboxes SET MailboxIdentity = 'bound-mailbox'
                WHERE Address = 'second@collisionengineers.co.uk';
                """));
        Assert.Contains(
            "IX_ApprovedMailboxes_MailboxIdentity",
            duplicate.Message,
            StringComparison.Ordinal);
    }
}
