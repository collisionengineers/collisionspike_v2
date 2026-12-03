using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Triage;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure.Persistence;
using Pegasus.Web.Authentication;

namespace Pegasus.IntegrationTests;

[Trait("Category", "SqlServer")]
public sealed class SentEvidencePollPersistenceTests
{
    [Fact]
    public async Task LeaseCursorAndOutcomeReplayRemainDurable()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var nowUtc = DateTimeOffset.UtcNow;
        await database.ExecuteAsync(
            $"""
            UPDATE ApprovedMailboxes
            SET AllowOutgoing = 1,
                MailboxIdentity = 'instructions',
                SentFolderIdentity = 'sent-items',
                ActivatedAtUtc = '{nowUtc.AddMinutes(-5):O}'
            WHERE Address = 'instructions@collisionengineers.co.uk'
            """);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPegasusInfrastructure(
            (_, options) => options.UseSqlServer(database.ConnectionString));
        services.AddLocalApprovedSent(_ => new(
            LocalApprovedSentOptions.RequiredRuntimeProfile,
            "instructions",
            "instructions@collisionengineers.co.uk",
            "sent-items",
            Path.GetTempPath()));
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ISentEvidencePollStore>();
        var candidateQueries =
            scope.ServiceProvider.GetRequiredService<ISentEvidencePollOutcomeQueries>();
        var lease = Assert.IsType<ApprovedSentPollLease>(
            await store.ClaimAsync(nowUtc, TimeSpan.FromMinutes(1), default));
        var item = new ApprovedSentItem(
            "ambiguous-occurrence",
            new string('A', 64),
            "ambiguous.sent.json",
            ApprovedSentItemObservationKind.Discovered,
            new(
                "instructions",
                "instructions@collisionengineers.co.uk",
                "sent-items",
                "immutable-item",
                "<response@example.test>",
                "conversation-1",
                "reply-chain-1",
                ["<request@example.test>"],
                [],
                nowUtc.AddMinutes(-1),
                new string('B', 64)),
            MalformedReasonCode: null,
            "durable-cursor");
        var outcome = new SentEvidencePollOutcome(
            Guid.NewGuid(),
            SentEvidencePollOutcomeKind.Ambiguous,
            item,
            RelatedEvidenceId: null,
            FailureCode: null,
            nowUtc,
            "sent-poll:durable-replay");

        await store.RecordOutcomeAsync(lease.MailboxId, lease.LeaseToken, outcome, default);
        // The provider presented the same item again at another position
        // (#1897): the replay is a no-op, and the cursor waits for the page.
        await store.RecordOutcomeAsync(
            lease.MailboxId,
            lease.LeaseToken,
            outcome with
            {
                RecordedAtUtc = nowUtc.AddSeconds(1),
                Item = item with { NextCursor = "durable-cursor-moved" }
            },
            default);
        Assert.Equal(
            1L,
            await database.ScalarAsync<long>(
                "SELECT COUNT_BIG(*) FROM ApprovedSentPollStates WHERE MailboxId = 'instructions' AND [Cursor] IS NULL"));
        var terminalItem = new ApprovedSentItem(
            "changed-occurrence",
            new string('D', 64),
            "changed.sent.json",
            ApprovedSentItemObservationKind.Changed,
            Provenance: null,
            "immutable_sent_source_changed",
            "terminal-cursor",
            new string('C', 64),
            new string('D', 64),
            "changed");
        var terminalOutcome = new SentEvidencePollOutcome(
            Guid.NewGuid(),
            SentEvidencePollOutcomeKind.MalformedQuarantined,
            terminalItem,
            RelatedEvidenceId: null,
            "immutable_sent_source_changed",
            nowUtc.AddSeconds(1),
            "sent-poll:durable-terminal");
        await store.RecordOutcomeAsync(
            lease.MailboxId,
            lease.LeaseToken,
            terminalOutcome,
            default);
        await store.CompleteAsync(
            lease.MailboxId,
            lease.LeaseToken,
            terminalItem.NextCursor,
            nowUtc.AddSeconds(1),
            hasRemainingItems: false,
            default);

        Assert.Equal(2L, await database.ScalarAsync<long>("SELECT COUNT_BIG(*) FROM ApprovedSentPollOutcomes"));
        Assert.Equal(
            item.NextCursor,
            await database.ScalarAsync<string>(
                "SELECT CursorAfterItem FROM ApprovedSentPollOutcomes WHERE OperationKey = 'sent-poll:durable-replay'"));
        Assert.Equal(
            terminalItem.NextCursor,
            await database.ScalarAsync<string>("SELECT [Cursor] FROM ApprovedSentPollStates WHERE MailboxId = 'instructions'"));
        Assert.Equal(
            new string('C', 64),
            await database.ScalarAsync<string>(
                "SELECT OriginalSourceSha256 FROM ApprovedSentPollOutcomes WHERE EvidenceMarker = 'changed'"));
        Assert.Equal(
            new string('D', 64),
            await database.ScalarAsync<string>(
                "SELECT ObservedSourceSha256 FROM ApprovedSentPollOutcomes WHERE EvidenceMarker = 'changed'"));
        var candidate = Assert.Single(await candidateQueries.ListUnlinkedReplyCandidatesAsync(
            ["<request@example.test>"],
            20,
            default));
        Assert.Equal(outcome.Id, candidate.PollOutcomeId);
        Assert.Equal(item.Provenance!.InternetMessageIdentity, candidate.InternetMessageIdentity);
        Assert.Equal(item.SourceSha256, candidate.SourceSha256);
        Assert.Equal(nowUtc, candidate.DiscoveredAtUtc);
        Assert.Empty(await candidateQueries.ListUnlinkedReplyCandidatesAsync(
            ["<different-request@example.test>"],
            20,
            default));
        // The resumed claim is a real due claim: the completing store
        // schedules the next run a minute out, so the fixture asks past that
        // delay instead of inside it.
        var resumed = Assert.IsType<ApprovedSentPollLease>(
            await store.ClaimAsync(nowUtc.AddMinutes(2), TimeSpan.FromMinutes(1), default));
        Assert.Equal(terminalItem.NextCursor, resumed.Cursor);
    }

    [Fact]
    public async Task TwoApprovedMailboxesReceiveIndependentGenerationFolderCursorsFairly()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await AddTwoDueOutgoingMailboxesAsync(database);
        var services = new ServiceCollection();
        services.AddPegasusInfrastructure((_, options) => options.UseSqlServer(database.ConnectionString));
        services.AddScoped<ISentEvidencePollStore, EfSentEvidencePollStore>();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ISentEvidencePollStore>();
        var now = DateTimeOffset.UtcNow;

        var firstLease = Assert.IsType<ApprovedSentPollLease>(
            await store.ClaimAsync(now, TimeSpan.FromMinutes(1), default));
        await store.CompleteAsync(
            firstLease.MailboxId, firstLease.LeaseToken, "cursor-one", now,
            hasRemainingItems: true, default);
        var secondLease = Assert.IsType<ApprovedSentPollLease>(
            await store.ClaimAsync(now, TimeSpan.FromMinutes(1), default));

        Assert.NotEqual(firstLease.ApprovedMailboxId, secondLease.ApprovedMailboxId);
        var leases = new[] { firstLease, secondLease };
        Assert.Contains(leases, value => value.MailboxId == "instructions"
            && value.SentFolderIdentity == "sent-one" && value.Generation > 0);
        Assert.Contains(leases, value => value.MailboxId == "mailbox-two"
            && value.SentFolderIdentity == "sent-two" && value.Generation == 7);
    }

    /// <summary>
    /// What a batch of concurrent polls makes the store do: claim again while the
    /// first lease is held, then complete both polls at once. It does not race two
    /// claims, which the batch's gate prevents.
    /// </summary>
    [Fact]
    public async Task ASecondClaimWhileTheFirstLeaseIsHeldGetsTheOtherMailboxThenNothing()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        await AddTwoDueOutgoingMailboxesAsync(database);
        var services = new ServiceCollection();
        services.AddPegasusInfrastructure((_, options) => options.UseSqlServer(database.ConnectionString));
        services.AddScoped<ISentEvidencePollStore, EfSentEvidencePollStore>();
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ISentEvidencePollStore>();
        var now = DateTimeOffset.UtcNow;

        var firstLease = Assert.IsType<ApprovedSentPollLease>(
            await store.ClaimAsync(now, TimeSpan.FromMinutes(1), default));
        var secondLease = Assert.IsType<ApprovedSentPollLease>(
            await store.ClaimAsync(now, TimeSpan.FromMinutes(1), default));

        Assert.NotEqual(firstLease.MailboxId, secondLease.MailboxId);
        Assert.Null(await store.ClaimAsync(now, TimeSpan.FromMinutes(1), default));

        await Task.WhenAll(
            store.CompleteAsync(
                firstLease.MailboxId, firstLease.LeaseToken, "cursor-one", now,
                hasRemainingItems: false, default),
            store.CompleteAsync(
                secondLease.MailboxId, secondLease.LeaseToken, "cursor-two", now,
                hasRemainingItems: false, default));

        Assert.Equal(
            0L,
            await database.ScalarAsync<long>(
                "SELECT COUNT_BIG(*) FROM ApprovedSentPollStates WHERE LeaseToken IS NOT NULL"));
        Assert.Equal(
            2L,
            await database.ScalarAsync<long>(
                "SELECT COUNT_BIG(*) FROM ApprovedSentPollStates WHERE LastCompletedAtUtc IS NOT NULL"));
    }

    /// <summary>
    /// A wake claims the one mailbox it names, and nothing while that mailbox is
    /// leased, not yet due or no longer Sending.
    /// </summary>
    [Fact]
    public async Task AWakeClaimsOnlyTheNamedMailboxAndOnlyWhileItIsDueAndSending()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services =>
                services.AddScoped<ISentEvidencePollStore, EfSentEvidencePollStore>());
        await AddTwoDueOutgoingMailboxesAsync(database);
        var namedId = await database.ScalarAsync<Guid>(
            "SELECT Id FROM ApprovedMailboxes WHERE MailboxIdentity = 'mailbox-two'");
        await using var scope = database.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISentEvidencePollStore>();
        var nowUtc = DateTimeOffset.UtcNow;
        var duration = TimeSpan.FromMinutes(1);

        var named = Assert.IsType<ApprovedSentPollLease>(
            await store.ClaimMailboxAsync(namedId, nowUtc, duration, default));

        Assert.Equal("mailbox-two", named.MailboxId);
        Assert.Equal(namedId, named.ApprovedMailboxId);
        Assert.Equal(
            1L,
            await database.ScalarAsync<long>("SELECT COUNT_BIG(*) FROM ApprovedSentPollStates"));
        // Leased.
        Assert.Null(await store.ClaimMailboxAsync(namedId, nowUtc, duration, default));
        // The timer still claims the other one.
        var other = Assert.IsType<ApprovedSentPollLease>(
            await store.ClaimAsync(nowUtc, duration, default));
        Assert.Equal("instructions", other.MailboxId);

        await store.CompleteAsync(
            named.MailboxId, named.LeaseToken, "cursor", nowUtc, hasRemainingItems: false, default);
        // Not yet due.
        Assert.Null(await store.ClaimMailboxAsync(namedId, nowUtc, duration, default));

        await database.ExecuteAsync(
            $"UPDATE ApprovedMailboxes SET AllowOutgoing = 0 WHERE Id = '{namedId:D}'");
        Assert.Null(await store.ClaimMailboxAsync(namedId, nowUtc.AddMinutes(5), duration, default));
    }

    /// <summary>The seeded mailbox and a second one, both Outgoing, approved and due.</summary>
    private static async Task AddTwoDueOutgoingMailboxesAsync(LocalDbTestDatabase database)
    {
        await using var db = await database.CreateContextAsync();
        var first = await db.ApprovedMailboxes.SingleAsync(
            value => value.Address == "instructions@collisionengineers.co.uk");
        first.AllowOutgoing = true;
        first.MailboxIdentity = "instructions";
        first.SentFolderIdentity = "sent-one";
        first.ActivatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
        db.ApprovedMailboxes.Add(new ApprovedMailboxEntity
        {
            Id = Guid.NewGuid(),
            Address = "reports@collisionengineers.co.uk",
            AllowOutgoing = true,
            MailboxIdentity = "mailbox-two",
            InboxFolderIdentity = "inbox-two",
            SentFolderIdentity = "sent-two",
            MailboxGeneration = 7,
            ActivatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            Version = 1
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ExactReplyPollAtomicallyLinksTriageAndReplayAllowsStaffCompletion()
    {
        using var factory = new IntakeWebApplicationFactory(
            "Development",
            true);
        using var client = IntakeWebDriver.CreateClient(factory);
        var email = IntakeTestEvidence.CreateEmail(
            "triage-request.eml",
            "Triage Only Request\r\nClaimant Name: Triage Claimant\r\nClaim Number: TRIAGE-001\r\nVehicle Registration: AB12 CDE");
        var receiptId = await MailboxIntakeTestData.SubmitAndProcessAsync(factory.Services, email);
        var activatedAtUtc = factory.Services.GetRequiredService<TimeProvider>()
            .GetUtcNow()
            .AddMinutes(-10);
        await (await factory.DatabaseAsync).ExecuteAsync(
            $"""
            UPDATE ApprovedMailboxes
            SET AllowOutgoing = 1,
                MailboxIdentity = 'instructions',
                SentFolderIdentity = 'sent-items',
                ActivatedAtUtc = '{activatedAtUtc:O}'
            WHERE Address = 'instructions@collisionengineers.co.uk'
            """);

        var staffActor = ActionActor.Staff(
            DevelopmentOfflineIdentity.AdministratorId,
            [StaffRole.Administrator]);
        var actorCode = DevelopmentOfflineIdentity.AdministratorId.ToString("D");
        Guid triageId;
        await using (var webScope = factory.Services.CreateAsyncScope())
        {
            var triageQueries = webScope.ServiceProvider.GetRequiredService<ITriageQueries>();
            var summary = Assert.Single(await triageQueries.ListAsync(null, default));
            var created = Assert.IsType<TriageDetail>(
                await triageQueries.GetAsync(summary.CaseId, default));
            Assert.Equal(receiptId, created.Record.Origin!.ReceiptId);
            triageId = summary.CaseId;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPegasusInfrastructure(
            (_, options) => options.UseSqlServer(factory.Database.ConnectionString));
        services.AddSingleton(factory.Services.GetRequiredService<TimeProvider>());
        services.AddLocalApprovedSent(_ => new(
            LocalApprovedSentOptions.RequiredRuntimeProfile,
            "instructions",
            "instructions@collisionengineers.co.uk",
            "sent-items",
            Path.GetTempPath()));
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();
        var scopedServices = scope.ServiceProvider;
        var findingLease = await scopedServices.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(
                EditScopeKind.Triage,
                triageId,
                0,
                staffActor,
                "sent-poll-auto-link-finding-edit"),
            default);
        var finding = await scopedServices.GetRequiredService<IRecordTriageFinding>().ExecuteAsync(
            new(
                triageId,
                0,
                staffActor,
                "sent-poll-auto-link-finding",
                "Retained assessment before exact response",
                RoadworthinessFinding.Roadworthy,
                AssessmentFinding.Repairable,
                SupersedesFindingId: null)
            {
                EditLeaseToken = findingLease.Token
            },
            default);
        Assert.Equal(1, finding.Version);

        var sentAtUtc = scopedServices.GetRequiredService<TimeProvider>().GetUtcNow().AddMinutes(-5);
        var sentEvidence = await scopedServices.GetRequiredService<IRecordSentEmailEvidence>().ExecuteAsync(
            new(
                triageId,
                1,
                "<request-auto-link@example.test>",
                "Exact response requested",
                ["recipient@example.test"],
                new string('A', 64),
                sentAtUtc,
                sentAtUtc.AddDays(7),
                actorCode,
                "sent-poll-auto-link-request"),
            default);
        var responseItem = new ApprovedSentItem(
            "auto-link-occurrence",
            new string('B', 64),
            "auto-link.sent.json",
            ApprovedSentItemObservationKind.Discovered,
            new(
                "instructions",
                "instructions@collisionengineers.co.uk",
                "sent-items",
                "auto-link-immutable-item",
                "<response-auto-link@example.test>",
                "auto-link-conversation",
                "auto-link-reply-chain",
                [sentEvidence.MessageIdentity],
                [],
                sentAtUtc.AddMinutes(1),
                new string('C', 64)),
            MalformedReasonCode: null,
            "auto-link-cursor");
        var poll = new PollSentEvidence(
            scopedServices.GetRequiredService<ISentEvidencePollStore>(),
            new RepeatingApprovedSentSource(responseItem),
            scopedServices.GetRequiredService<IApprovedMailboxPolicy>(),
            scopedServices.GetRequiredService<IExactEmailResponseEvidenceQueries>(),
            scopedServices.GetRequiredService<IRecordEmailResponseEvidence>(),
            scopedServices.GetRequiredService<IRetainApprovedMailboxReportSentEvidence>(),
            scopedServices.GetRequiredService<IAutoLinkReportEvidence>(),
            scopedServices.GetRequiredService<TimeProvider>(),
            scopedServices.GetRequiredService<IRetainedMailboxMessageStore>());

        var first = await poll.ExecuteAsync(
            1,
            10,
            ActionActor.SystemWorker("sent-evidence-poll"),
            default);
        // The completing poll schedules the next claim 30 seconds out and the
        // fixture clock is fixed, so make this mailbox due again for the
        // replay: a real due claim, never a weakened idempotency assertion.
        await (await factory.DatabaseAsync).ExecuteAsync(
            "UPDATE ApprovedSentPollStates SET DueAtUtc = DATEADD(minute, -1, DueAtUtc) WHERE MailboxId = 'instructions'");
        var replay = await poll.ExecuteAsync(
            1,
            10,
            ActionActor.SystemWorker("sent-evidence-poll"),
            default);
        Assert.Equal(1, first.TriageResponsesRecorded);
        Assert.Equal(1, replay.TriageResponsesRecorded);
        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM EmailResponseEvidence WHERE SentEvidenceId = '{sentEvidence.Id:D}'"));
        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM TriageResponseEvidenceLinks WHERE TriageCaseId = '{triageId:D}'"));
        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM TriageHistory WHERE TriageCaseId = '{triageId:D}' AND EventType = 'triage_response_linked'"));
        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                "SELECT COUNT(*) FROM ApprovedSentPollOutcomes WHERE OutcomeKind = 'TriageResponseRecorded'"));
        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"""
                SELECT COUNT(*)
                FROM EmailResponseEvidence AS response
                INNER JOIN ApprovedSentPollOutcomes AS outcome
                    ON outcome.Id = response.PollOutcomeId
                WHERE response.SentEvidenceId = '{sentEvidence.Id:D}'
                    AND outcome.RelatedEvidenceId = '{sentEvidence.Id:D}'
                    AND outcome.OutcomeKind = 'TriageResponseRecorded'
                """));

        var detail = Assert.IsType<TriageDetail>(
            await scopedServices.GetRequiredService<IGetTriage>().ExecuteAsync(
                new(triageId, staffActor),
                default));
        Assert.Equal(TriageState.FindingRecorded, detail.Record.State);
        Assert.Equal(2, detail.Record.Version);
        Assert.Equal(sentEvidence.Id, Assert.Single(detail.ResponseEvidence).SentEvidenceId);
        var linkedHistory = Assert.Single(
            detail.History,
            item => item.EventType == "triage_response_linked");
        Assert.Equal("sent-evidence-poll", linkedHistory.Actor);
        Assert.Equal(nameof(ActorKind.SystemWorker), linkedHistory.ActorKind);
        Assert.Equal(1, linkedHistory.BeforeVersion);
        Assert.Equal(2, linkedHistory.AfterVersion);

        var pollOutcomeId = await (await factory.DatabaseAsync).ScalarAsync<Guid>(
            $"SELECT PollOutcomeId FROM EmailResponseEvidence WHERE SentEvidenceId = '{sentEvidence.Id:D}'");
        var unlinkLease = await scopedServices.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(
                EditScopeKind.Triage,
                triageId,
                2,
                staffActor,
                "sent-poll-response-unlink-edit"),
            default);
        var unlinkRequest = new TriageResponseEvidenceUnlinkRequest(
            triageId,
            sentEvidence.Id,
            2,
            staffActor,
            "sent-poll-response-unlink",
            "Temporarily remove the current response association")
        {
            EditLeaseToken = unlinkLease.Token
        };
        var unlinkResponse = scopedServices.GetRequiredService<IUnlinkTriageResponseEvidence>();
        await unlinkResponse.ExecuteAsync(unlinkRequest, default);
        await unlinkResponse.ExecuteAsync(unlinkRequest, default);

        var unlinkedDetail = Assert.IsType<TriageDetail>(
            await scopedServices.GetRequiredService<IGetTriage>().ExecuteAsync(
                new(triageId, staffActor),
                default));
        Assert.Equal(3, unlinkedDetail.Record.Version);
        Assert.Equal(detail.Record.State, unlinkedDetail.Record.State);
        Assert.Equal(detail.Record.LinkedInstructionCaseId, unlinkedDetail.Record.LinkedInstructionCaseId);
        Assert.Equal(detail.Findings, unlinkedDetail.Findings);
        Assert.Empty(unlinkedDetail.ResponseEvidence);
        Assert.Equal(
            pollOutcomeId,
            Assert.Single(unlinkedDetail.ResponseEvidenceCandidates).PollOutcomeId);
        Assert.Equal(
            0,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM TriageResponseEvidenceLinks WHERE TriageCaseId = '{triageId:D}'"));

        var relinkLease = await scopedServices.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(
                EditScopeKind.Triage,
                triageId,
                3,
                staffActor,
                "sent-poll-response-relink-edit"),
            default);
        var relinkRequest = new TriageResponseEvidenceLinkRequest(
            triageId,
            pollOutcomeId,
            sentEvidence.Id,
            3,
            staffActor,
            "sent-poll-response-relink",
            "Restore the retained exact response association")
        {
            EditLeaseToken = relinkLease.Token
        };
        var linkResponse = scopedServices.GetRequiredService<ILinkTriageResponseEvidence>();
        await linkResponse.ExecuteAsync(relinkRequest, default);
        await linkResponse.ExecuteAsync(relinkRequest, default);

        var relinkedDetail = Assert.IsType<TriageDetail>(
            await scopedServices.GetRequiredService<IGetTriage>().ExecuteAsync(
                new(triageId, staffActor),
                default));
        Assert.Equal(4, relinkedDetail.Record.Version);
        Assert.Equal(detail.Record.State, relinkedDetail.Record.State);
        Assert.Equal(detail.Record.LinkedInstructionCaseId, relinkedDetail.Record.LinkedInstructionCaseId);
        Assert.Equal(detail.Findings, relinkedDetail.Findings);
        Assert.Equal(sentEvidence.Id, Assert.Single(relinkedDetail.ResponseEvidence).SentEvidenceId);
        Assert.Empty(relinkedDetail.ResponseEvidenceCandidates);
        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM TriageResponseEvidenceLinks WHERE TriageCaseId = '{triageId:D}'"));
        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM EmailResponseEvidence WHERE SentEvidenceId = '{sentEvidence.Id:D}'"));
        Assert.Equal(
            2,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM TriageHistory WHERE TriageCaseId = '{triageId:D}' AND EventType = 'triage_response_linked'"));
        Assert.Equal(
            1,
            await (await factory.DatabaseAsync).ScalarAsync<int>(
                $"SELECT COUNT(*) FROM TriageHistory WHERE TriageCaseId = '{triageId:D}' AND EventType = 'triage_response_unlinked'"));

        var completionLease = await scopedServices.GetRequiredService<IEditScopeLeases>().ClaimAsync(
            new(EditScopeKind.Triage, triageId, 4, staffActor, "sent-poll-completion-edit"),
            default);
        var completed = await scopedServices.GetRequiredService<ICompleteTriage>().ExecuteAsync(
            new(
                triageId,
                4,
                staffActor,
                "sent-poll-auto-link-complete")
            { EditLeaseToken = completionLease.Token },
            default);
        Assert.Equal(TriageState.Completed, completed.State);
        Assert.Equal(5, completed.Version);
    }

    private sealed class RepeatingApprovedSentSource(ApprovedSentItem item) : IApprovedSentSource
    {
        public Task<ApprovedSentPage> ReadAsync(
            ApprovedSentPollLease lease,
            int maximumItems,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ApprovedSentPage([item], item.NextCursor, HasMore: false));
        }
    }
}
