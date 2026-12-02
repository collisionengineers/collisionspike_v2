using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.AiWork;
using Pegasus.Core.Identity;
using Pegasus.Core.Workflow;
using Pegasus.Web.Authentication;
using Pegasus.Web.Mcp;
using static Pegasus.IntegrationTests.AutomationMcpTestSupport;

namespace Pegasus.IntegrationTests;

/// <summary>
/// Caller-equivalent evidence for the AI job ledger: the store
/// on real LocalDB persistence and the <c>automation.jobs</c> tools over
/// real HTTP against the gated /mcp server, with the same attribution
/// assertions as the other Automation Actor tranches.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class AutomationAiJobIngressTests
{
    [Fact]
    public async Task JobCursorPagesConcatenateWithoutDuplicatesAndBindTheFilter()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, JobsScope);
        for (var index = 0; index < 3; index++)
        {
            using var create = await PostMcpAsync(client, token, ToolCallPayload(
                70 + index, "pegasus_ai_job_create", new
                {
                    kind = "UnidentifiedQueuePass",
                    instruction = $"Cursor page pass {index}",
                    operationKey = $"mcp:cursor-job-{index}"
                }));
            _ = await ReadStructuredContentAsync(create);
        }

        string continuation;
        Guid[] firstIds;
        using (var first = await PostMcpAsync(client, token, ToolCallPayload(
            74, "pegasus_ai_job_list", new { kind = "UnidentifiedQueuePass", pageSize = 2 })))
        {
            var result = await ReadStructuredContentAsync(first);
            firstIds = result.GetProperty("jobs").EnumerateArray()
                .Select(item => item.GetProperty("jobId").GetGuid()).ToArray();
            Assert.Equal(2, firstIds.Length);
            continuation = result.GetProperty("continuation").GetString()!;
        }
        using (var second = await PostMcpAsync(client, token, ToolCallPayload(
            75, "pegasus_ai_job_list", new { kind = "UnidentifiedQueuePass", pageSize = 2, continuation })))
        {
            var result = await ReadStructuredContentAsync(second);
            var secondIds = result.GetProperty("jobs").EnumerateArray()
                .Select(item => item.GetProperty("jobId").GetGuid()).ToArray();
            Assert.Single(secondIds);
            Assert.Empty(firstIds.Intersect(secondIds));
        }
        using (var foreignFilter = await PostMcpAsync(client, token, ToolCallPayload(
            76, "pegasus_ai_job_list", new { kind = "Estimate", continuation })))
        {
            using var result = await ReadJsonRpcAsync(foreignFilter);
            Assert.True(result.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Contains("The cursor is invalid or no longer applies to this query.",
                result.RootElement.ToString(), StringComparison.Ordinal);
        }
    }

    private const string JobsScope = "automation.jobs";
    private static readonly ActionActor Staff =
        ActionActor.Staff(DevelopmentOfflineIdentity.AdministratorId, [StaffRole.Administrator]);
    private static readonly ActionActor Client = ActionActor.Automation(ClientId);

    [Fact]
    public async Task TheStoreReplaysCreationGuardsVersionsAndExpiresLeasesWithHistory()
    {
        var clock = new CaseDataCompletenessPersistenceTests.MutableTimeProvider(SeedUtcNow);
        using var factory = new IntakeWebApplicationFactory(clock);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAiJobStore>();
        var queries = scope.ServiceProvider.GetRequiredService<IAiJobQueries>();
        var work = scope.ServiceProvider.GetRequiredService<IWorkAiJob>();

        var job = new NewAiJob(
            AiJobKind.UnidentifiedQueuePass,
            AiJobSubjectKind.Queue,
            null,
            AiJobPolicy.QueueSubjectReference,
            "Pass the queue.",
            null,
            null,
            Staff,
            "create-op",
            AiJobPolicy.DefaultExpiry);
        var created = await store.CreateAsync(job, CancellationToken.None);
        Assert.Equal(AiJobState.Queued, created.State);
        Assert.Equal(0, created.Version);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            work.ReportProgressAsync(new(created.JobId, 0, Client, "progress-without-take", "x"), CancellationToken.None));
        var replayed = await store.CreateAsync(job, CancellationToken.None);
        Assert.Equal(created.JobId, replayed.JobId);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateAsync(job with { Instruction = "Different instruction." }, CancellationToken.None));

        var taken = await work.TakeAsync(new(created.JobId, 0, Client, "take-1"), CancellationToken.None);
        Assert.Equal(AiJobState.Taken, taken.State);
        Assert.Equal(ClientId, taken.TakenBy);
        Assert.Equal(SeedUtcNow + AiJobPolicy.LeaseDuration, taken.LeaseExpiresAtUtc);
        Assert.Equal(1, taken.Version);

        // A stale version is a refused, recorded outcome; the same key replays.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            work.ReportProgressAsync(new(created.JobId, 0, Client, "progress-stale", "x"), CancellationToken.None));
        var replay = await work.TakeAsync(new(created.JobId, 0, Client, "take-1"), CancellationToken.None);
        Assert.Equal(1, replay.Version);

        // A held job is renewed through progress, never taken again.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            work.TakeAsync(new(created.JobId, 1, Client, "take-again"), CancellationToken.None));

        // Another client cannot progress a job this client holds.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            work.ReportProgressAsync(
                new(created.JobId, 1, ActionActor.Automation("other-client"), "progress-other", "x"),
                CancellationToken.None));

        // The lease lapses: the job reads as Queued and may be taken again,
        // and the lapsed claim is recorded rather than erased.
        clock.Advance(AiJobPolicy.LeaseDuration + TimeSpan.FromSeconds(1));
        var lapsed = await store.GetAsync(created.JobId, CancellationToken.None);
        Assert.Equal(AiJobState.Queued, lapsed!.State);
        var open = await queries.ListOpenAsync(CancellationToken.None);
        Assert.Equal(AiJobState.Queued, Assert.Single(open, item => item.JobId == created.JobId).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            work.ReportProgressAsync(new(created.JobId, lapsed.Version, Client, "progress-after-expiry", "x"), CancellationToken.None));
        var expired = await store.GetAsync(created.JobId, CancellationToken.None);
        Assert.Equal(AiJobState.Queued, expired!.State);
        Assert.Equal(lapsed.Version + 1, expired.Version);
        var retaken = await work.TakeAsync(
            new(created.JobId, expired.Version, ActionActor.Automation("other-client"), "take-2"),
            CancellationToken.None);
        Assert.Equal(AiJobState.Taken, retaken.State);
        Assert.Equal("other-client", retaken.TakenBy);

        var counts = await queries.GetCountsAsync(CancellationToken.None);
        Assert.Equal(new AiJobCounts(1, 0), counts);

        var history = await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'ai_job'
              AND AggregateId = N'{created.JobId:D}'
              AND EventKind IN (N'ai_job_created', N'ai_job_taken', N'ai_job_expired')
            """);
        Assert.Equal(4, history);
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'ai_job'
              AND AggregateId = N'{created.JobId:D}'
              AND EventKind = N'ai_job_expired'
              AND Reason LIKE N'%{ClientId}%'
            """));
    }

    /// <summary>
    /// A2-11: the counts are one statement. A live Queued job and a Taken
    /// one are active, a Queued job past its expiry is not, and every Failed job
    /// is counted; the active count is still the policy's, read in memory.
    /// </summary>
    [Fact]
    public async Task TheCountsReadActiveAndFailedJobsInOneStatement()
    {
        var clock = new CaseDataCompletenessPersistenceTests.MutableTimeProvider(SeedUtcNow);
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true, clock, commandInterceptor: counter);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAiJobStore>();
        var queries = scope.ServiceProvider.GetRequiredService<IAiJobQueries>();

        async Task<Guid> QueueAsync(string operationKey, TimeSpan expiry) =>
            (await store.CreateAsync(
                new(
                    AiJobKind.UnidentifiedQueuePass,
                    AiJobSubjectKind.Queue,
                    null,
                    AiJobPolicy.QueueSubjectReference,
                    "Pass the queue.",
                    null,
                    null,
                    Staff,
                    operationKey,
                    expiry),
                CancellationToken.None)).JobId;

        Task TakeAsync(Guid jobId, string operationKey) =>
            store.TransitionAsync(
                new(jobId, 0, AiJobState.Taken, Client, operationKey,
                    LeaseExpiresAtUtc: clock.GetUtcNow() + AiJobPolicy.LeaseDuration),
                CancellationToken.None);

        await QueueAsync("counts-lapsed", TimeSpan.FromMinutes(1));
        clock.Advance(TimeSpan.FromMinutes(2));
        await QueueAsync("counts-live", AiJobPolicy.DefaultExpiry);
        var taken = await QueueAsync("counts-taken", AiJobPolicy.DefaultExpiry);
        await TakeAsync(taken, "counts-taken-take");
        foreach (var name in new[] { "counts-failed-1", "counts-failed-2" })
        {
            var failed = await QueueAsync(name, AiJobPolicy.DefaultExpiry);
            await TakeAsync(failed, $"{name}-take");
            await store.TransitionAsync(
                new(failed, 1, AiJobState.Failed, Client, $"{name}-report", Reason: "The model refused."),
                CancellationToken.None);
        }

        counter.Reset();
        var counts = await queries.GetCountsAsync(CancellationToken.None);

        Assert.Equal(new AiJobCounts(2, 2), counts);
        Assert.Equal(1, counter.Count);
    }

    /// <summary>A2-11: with no open job the one statement still returns the Failed count, and with nothing at all it returns zeros.</summary>
    [Fact]
    public async Task TheCountsOfOnlyFailedJobsAreNoneActiveAndTheFailedCount()
    {
        var counter = new SqlStatementCounter();
        using var factory = new IntakeWebApplicationFactory("Development", true, commandInterceptor: counter);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAiJobStore>();
        var queries = scope.ServiceProvider.GetRequiredService<IAiJobQueries>();

        counter.Reset();
        Assert.Equal(new AiJobCounts(0, 0), await queries.GetCountsAsync(CancellationToken.None));
        Assert.Equal(1, counter.Count);

        for (var index = 0; index < 2; index++)
        {
            var created = await store.CreateAsync(
                new(
                    AiJobKind.UnidentifiedQueuePass,
                    AiJobSubjectKind.Queue,
                    null,
                    AiJobPolicy.QueueSubjectReference,
                    "Pass the queue.",
                    null,
                    null,
                    Staff,
                    $"counts-only-failed-{index}",
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            await store.TransitionAsync(
                new(created.JobId, 0, AiJobState.Taken, Client, $"counts-only-failed-{index}-take",
                    LeaseExpiresAtUtc: SeedUtcNow + AiJobPolicy.LeaseDuration),
                CancellationToken.None);
            await store.TransitionAsync(
                new(created.JobId, 1, AiJobState.Failed, Client, $"counts-only-failed-{index}-report", Reason: "The model refused."),
                CancellationToken.None);
        }

        counter.Reset();
        Assert.Equal(new AiJobCounts(0, 2), await queries.GetCountsAsync(CancellationToken.None));
        Assert.Equal(1, counter.Count);
    }

    /// <summary>
    /// A Case's page draws its drafts, pending research and live Query response
    /// jobs from the jobs that are still open: Queued, Taken or Draft ready,
    /// newest first. A job that completed, failed or was cancelled, and another
    /// subject's job, never come back.
    /// </summary>
    [Fact]
    public async Task ASubjectsOpenJobListHoldsOnlyItsOpenJobsNewestFirst()
    {
        var clock = new CaseDataCompletenessPersistenceTests.MutableTimeProvider(SeedUtcNow);
        using var factory = new IntakeWebApplicationFactory(clock);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAiJobStore>();
        var queries = scope.ServiceProvider.GetRequiredService<IAiJobQueries>();
        var caseId = Guid.NewGuid();

        async Task<Guid> CreateAsync(Guid subjectId, string operationKey)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var created = await store.CreateAsync(
                new(
                    AiJobKind.QueryResponse,
                    AiJobSubjectKind.Case,
                    subjectId,
                    "OPEN14001",
                    Guid.NewGuid().ToString("D"),
                    null,
                    null,
                    Staff,
                    operationKey,
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            return created.JobId;
        }

        Task TakeAsync(Guid jobId, string operationKey) => store.TransitionAsync(
            new(jobId, 0, AiJobState.Taken, Client, operationKey,
                LeaseExpiresAtUtc: clock.GetUtcNow() + AiJobPolicy.LeaseDuration),
            CancellationToken.None);

        var queued = await CreateAsync(caseId, "open-list-queued");
        var draftReady = await CreateAsync(caseId, "open-list-draft");
        await TakeAsync(draftReady, "open-list-draft-take");
        await store.TransitionAsync(
            new(draftReady, 1, AiJobState.DraftReady, Client, "open-list-draft-ready",
                Result: new(AiJobResultKind.DraftReply, null, "A drafted reply.")),
            CancellationToken.None);
        var taken = await CreateAsync(caseId, "open-list-taken");
        await TakeAsync(taken, "open-list-taken-take");
        var cancelled = await CreateAsync(caseId, "open-list-cancelled");
        await store.TransitionAsync(
            new(cancelled, 0, AiJobState.Cancelled, Staff, "open-list-cancel", Reason: "No longer needed."),
            CancellationToken.None);
        var failed = await CreateAsync(caseId, "open-list-failed");
        await TakeAsync(failed, "open-list-failed-take");
        await store.TransitionAsync(
            new(failed, 1, AiJobState.Failed, Client, "open-list-fail", Reason: "The model refused."),
            CancellationToken.None);
        var completed = await CreateAsync(caseId, "open-list-completed");
        await TakeAsync(completed, "open-list-completed-take");
        await store.TransitionAsync(
            new(completed, 1, AiJobState.DraftReady, Client, "open-list-completed-draft",
                Result: new(AiJobResultKind.DraftReply, null, "A drafted reply.")),
            CancellationToken.None);
        await store.TransitionAsync(
            new(completed, 2, AiJobState.Completed, Staff, "open-list-complete"),
            CancellationToken.None);
        await CreateAsync(Guid.NewGuid(), "open-list-other-subject");

        var open = await queries.ListOpenForSubjectAsync(caseId, CancellationToken.None);

        Assert.Equal([taken, draftReady, queued], open.Select(job => job.JobId));
        Assert.Equal(
            [AiJobState.Taken, AiJobState.DraftReady, AiJobState.Queued],
            open.Select(job => job.State));
    }

    /// <summary>
    /// Action logs fold the AI job ledger in, so every state a job can reach has
    /// to leave one permanent, attributable row that names the record it was
    /// about — otherwise a job that failed or was cancelled simply vanishes from
    /// the log an operator reads.
    /// </summary>
    [Fact]
    public async Task EveryJobTransitionWritesOneHistoryRowNamingTheSubjectRecord()
    {
        var clock = new CaseDataCompletenessPersistenceTests.MutableTimeProvider(SeedUtcNow);
        using var factory = new IntakeWebApplicationFactory(clock);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAiJobStore>();

        async Task<Guid> QueueAsync(string operationKey)
        {
            var created = await store.CreateAsync(
                new(
                    AiJobKind.UnidentifiedQueuePass,
                    AiJobSubjectKind.Queue,
                    null,
                    AiJobPolicy.QueueSubjectReference,
                    "Pass the queue.",
                    null,
                    null,
                    Staff,
                    operationKey,
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            return created.JobId;
        }

        var completed = await QueueAsync("transitions-completed");
        await store.TransitionAsync(
            new(completed, 0, AiJobState.Taken, Client, "completed-take",
                LeaseExpiresAtUtc: SeedUtcNow + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        await store.TransitionAsync(
            new(completed, 1, AiJobState.DraftReady, Client, "completed-draft",
                Result: new(AiJobResultKind.ProposedResolution, null, "A proposal.")),
            CancellationToken.None);
        await store.TransitionAsync(
            new(completed, 2, AiJobState.Completed, Staff, "completed-accept"),
            CancellationToken.None);

        var released = await QueueAsync("transitions-released");
        await store.TransitionAsync(
            new(released, 0, AiJobState.Taken, Client, "released-take",
                LeaseExpiresAtUtc: SeedUtcNow + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        await store.TransitionAsync(
            new(released, 1, AiJobState.Taken, Client, "released-progress", ProgressNote: "Halfway.",
                LeaseExpiresAtUtc: SeedUtcNow + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        await store.TransitionAsync(
            new(released, 2, AiJobState.Queued, Client, "released-release"),
            CancellationToken.None);

        var failed = await QueueAsync("transitions-failed");
        await store.TransitionAsync(
            new(failed, 0, AiJobState.Taken, Client, "failed-take",
                LeaseExpiresAtUtc: SeedUtcNow + AiJobPolicy.LeaseDuration),
            CancellationToken.None);
        await store.TransitionAsync(
            new(failed, 1, AiJobState.Failed, Client, "failed-report", Reason: "The model refused."),
            CancellationToken.None);

        var cancelled = await QueueAsync("transitions-cancelled");
        await store.TransitionAsync(
            new(cancelled, 0, AiJobState.Cancelled, Staff, "cancelled-stop", Reason: "No longer needed."),
            CancellationToken.None);

        var expired = await QueueAsync("transitions-expired");
        await store.TransitionAsync(
            new(expired, 0, AiJobState.Expired, Staff, "expired-close"),
            CancellationToken.None);

        foreach (var eventKind in new[]
                 {
                     "ai_job_created", "ai_job_taken", "ai_job_progress", "ai_job_released",
                     "ai_job_draft_ready", "ai_job_completed", "ai_job_failed",
                     "ai_job_cancelled", "ai_job_expired"
                 })
        {
            Assert.True(
                await (await factory.DatabaseAsync).ScalarAsync<int>(
                    $"""
                    SELECT COUNT(*) FROM ActionHistory
                    WHERE AggregateType = N'ai_job' AND EventKind = N'{eventKind}'
                    """) > 0,
                $"No permanent history row was written for {eventKind}.");
        }

        // The row has to lead back to the record, not just to the job id.
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'ai_job'
              AND AggregateId = N'{completed:D}'
              AND (AfterJson IS NULL
                   OR AfterJson NOT LIKE N'%{AiJobPolicy.QueueSubjectReference}%')
            """));
    }

    [Fact]
    public async Task JobToolsEnforceTheJobsScopeAndAppearInTheInventory()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();

        var metadata = await client.GetStringAsync("/.well-known/oauth-protected-resource/mcp");
        Assert.Contains(JobsScope, metadata, StringComparison.Ordinal);

        // The tool refuses a token without automation.jobs before it runs.
        var casesOnlyToken = await RequestTokenAsync(client, "automation.cases");
        using var response = await PostMcpAsync(
            client,
            casesOnlyToken,
            ToolCallPayload(1, "pegasus_ai_job_list", new { }));
        await AssertScopeDeniedAsync(response, JobsScope);
        Assert.Equal(1, await CountScopeDenialsAsync(factory));
    }

    [Fact]
    public async Task MarketResearchCompletionEnforcesTheJobsScope()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var casesOnlyToken = await RequestTokenAsync(client, "automation.cases");

        using var response = await PostMcpAsync(
            client,
            casesOnlyToken,
            MarketResearchCompletionPayload(
                2,
                Guid.NewGuid(),
                0,
                Guid.NewGuid(),
                "mcp:market-research-scope-denied"));
        await AssertScopeDeniedAsync(response, JobsScope);
        Assert.Equal(1, await CountScopeDenialsAsync(factory));
    }

    [Fact]
    public async Task AClientCreatesListsTakesProgressesAndCompletesAQueuePassOverHttp()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, JobsScope);

        // The Actor creates any kind, with the subject the staff
        // action names: an Estimate job names its Case.
        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                1,
                "pegasus_ai_job_create",
                new { kind = "Estimate", instruction = "Draft it.", operationKey = "mcp:create-estimate" })))
        {
            Assert.Contains("needs caseId", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // A subject another kind needs is refused, not ignored.
        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                11,
                "pegasus_ai_job_create",
                new
                {
                    kind = "UnidentifiedQueuePass",
                    instruction = "Pass.",
                    caseId = Guid.NewGuid(),
                    operationKey = "mcp:create-pass-with-case"
                })))
        {
            Assert.Contains("does not take caseId", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        Guid jobId;
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                2,
                "pegasus_ai_job_create",
                new
                {
                    kind = "UnidentifiedQueuePass",
                    instruction = "Propose a destination for every open item.",
                    operationKey = "mcp:create-pass"
                })))
        {
            var created = await ReadStructuredContentAsync(response);
            Assert.Equal("Queued", created.GetProperty("state").GetString());
            Assert.Equal("UnidentifiedQueuePass", created.GetProperty("kind").GetString());
            Assert.Equal(ClientId, created.GetProperty("createdBy").GetString());
            jobId = created.GetProperty("jobId").GetGuid();
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(3, "pegasus_ai_job_list", new { kind = "UnidentifiedQueuePass" })))
        {
            var list = await ReadStructuredContentAsync(response);
            var listed = Assert.Single(
                list.GetProperty("jobs").EnumerateArray(),
                item => item.GetProperty("jobId").GetGuid() == jobId);
            Assert.Equal("Queued", listed.GetProperty("state").GetString());
        }

        long version;
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                4,
                "pegasus_ai_job_transition",
                new { jobId, expectedVersion = 0, action = "Take", operationKey = "mcp:take-1" })))
        {
            var taken = await ReadStructuredContentAsync(response);
            Assert.Equal("Taken", taken.GetProperty("state").GetString());
            Assert.Equal(ClientId, taken.GetProperty("takenBy").GetString());
            Assert.True(taken.GetProperty("leaseExpiresAtUtc").GetDateTimeOffset() > DateTimeOffset.UtcNow);
            version = taken.GetProperty("version").GetInt64();
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                5,
                "pegasus_ai_job_transition",
                new { jobId, expectedVersion = version, action = "Progress", progressNote = "Two of five examined.", operationKey = "mcp:progress-1" })))
        {
            var progressed = await ReadStructuredContentAsync(response);
            Assert.Equal("Two of five examined.", progressed.GetProperty("progressNote").GetString());
            version = progressed.GetProperty("version").GetInt64();
        }

        // An action outside the seven is refused by name, before any Core call.
        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                9,
                "pegasus_ai_job_transition",
                new { jobId, expectedVersion = version, action = "Finish", operationKey = "mcp:bad-action" })))
        {
            Assert.Contains("Take, Progress, Complete, Fail, Release, Cancel or Confirm", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // Complete without its result kind is refused by name.
        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                10,
                "pegasus_ai_job_transition",
                new { jobId, expectedVersion = version, action = "Complete", operationKey = "mcp:complete-no-kind" })))
        {
            Assert.Contains("resultKind", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        // A result of the wrong kind for the job is refused.
        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                6,
                "pegasus_ai_job_transition",
                new
                {
                    jobId,
                    expectedVersion = version,
                    action = "Complete",
                    resultKind = "DraftReply",
                    resultText = "Wrong kind.",
                    operationKey = "mcp:complete-wrong"
                })))
        {
            using var document = await ReadJsonRpcAsync(refused);
            Assert.Contains("ProposedResolution", document.RootElement.ToString(), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                7,
                "pegasus_ai_job_transition",
                new
                {
                    jobId,
                    expectedVersion = version,
                    action = "Complete",
                    resultKind = "ProposedResolution",
                    resultText = "U17: add to CE-QDOS-31-00001 (registration match).",
                    operationKey = "mcp:complete-1"
                })))
        {
            var ready = await ReadStructuredContentAsync(response);
            Assert.Equal("DraftReady", ready.GetProperty("state").GetString());
            Assert.Equal("ProposedResolution", ready.GetProperty("resultKind").GetString());
            version = ready.GetProperty("version").GetInt64();
        }

        // Draft ready waits for staff: the client can no longer release it.
        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                8,
                "pegasus_ai_job_transition",
                new { jobId, expectedVersion = version, action = "Release", operationKey = "mcp:release-1" })))
        {
            using var document = await ReadJsonRpcAsync(refused);
            Assert.Contains("cannot move from DraftReady", document.RootElement.ToString(), StringComparison.Ordinal);
        }

        // A Draft ready queue pass is completed by hand, as the Work Centre's
        // Complete job does; the Actor confirms it as staff would.
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                12,
                "pegasus_ai_job_transition",
                new { jobId, expectedVersion = version, action = "Confirm", operationKey = "mcp:confirm-1" })))
        {
            var completed = await ReadStructuredContentAsync(response);
            Assert.Equal("Completed", completed.GetProperty("state").GetString());
        }

        // Nothing was applied to any record: the ledger row is the only
        // business effect, and every step is attributed Automation history.
        Assert.Equal(5, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'ai_job'
              AND AggregateId = N'{jobId:D}'
              AND ActorKind = N'Automation'
              AND ActorSubjectId = N'{ClientId}'
              AND EventKind IN (N'ai_job_created', N'ai_job_taken', N'ai_job_progress', N'ai_job_draft_ready', N'ai_job_completed')
            """));
        Assert.Equal(3, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND AggregateId = N'{jobId:D}'
              AND Outcome = N'Succeeded'
              AND EventKind = N'pegasus_ai_job_transition'
            """));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND EventKind = N'pegasus_ai_job_create'
              AND Outcome = N'Succeeded'
            """));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>("SELECT COUNT(*) FROM UnidentifiedItems"));
    }

    /// <summary>
    /// Cancel is the staff act on a job: the Actor cancels any
    /// queued, taken or Draft ready job with a reason, and a Confirm is refused
    /// for a job that is not a Draft ready queue pass or query response.
    /// </summary>
    [Fact]
    public async Task TheActorCancelsAJobWithAReasonAndConfirmsOnlyWhatCompletesByHand()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, JobsScope);

        Guid jobId;
        long version;
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                1,
                "pegasus_ai_job_create",
                new { kind = "UnidentifiedQueuePass", instruction = "Pass.", operationKey = "mcp:cancel-create" })))
        {
            var created = await ReadStructuredContentAsync(response);
            jobId = created.GetProperty("jobId").GetGuid();
            version = created.GetProperty("version").GetInt64();
        }

        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                2,
                "pegasus_ai_job_transition",
                new { jobId, expectedVersion = version, action = "Confirm", operationKey = "mcp:confirm-queued" })))
        {
            Assert.Contains("confirmed by hand", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                3,
                "pegasus_ai_job_transition",
                new { jobId, expectedVersion = version, action = "Cancel", operationKey = "mcp:cancel-no-reason" })))
        {
            Assert.Contains("Cancel needs reason", await ReadErrorTextAsync(refused), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                4,
                "pegasus_ai_job_transition",
                new
                {
                    jobId,
                    expectedVersion = version,
                    action = "Cancel",
                    reason = "Queued twice.",
                    operationKey = "mcp:cancel-1"
                })))
        {
            var cancelled = await ReadStructuredContentAsync(response);
            Assert.Equal("Cancelled", cancelled.GetProperty("state").GetString());
            Assert.Equal("Queued twice.", cancelled.GetProperty("closureReason").GetString());
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'ai_job'
              AND AggregateId = N'{jobId:D}'
              AND ActorKind = N'Automation'
              AND EventKind = N'ai_job_cancelled'
            """));
    }

    [Fact]
    public async Task TheAdministratorSwitchRefusesClaimsAndProgressButNotFinishing()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, JobsScope);

        Guid queued;
        Guid held;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var create = scope.ServiceProvider.GetRequiredService<ICreateAiJob>();
            queued = (await create.ExecuteAsync(
                new(AiJobKind.UnidentifiedQueuePass, null, null, "Pass one.", null, Staff, "seed-1"),
                CancellationToken.None)).JobId;
            held = (await create.ExecuteAsync(
                new(AiJobKind.UnidentifiedQueuePass, null, null, "Pass two.", null, Staff, "seed-2"),
                CancellationToken.None)).JobId;
            await scope.ServiceProvider.GetRequiredService<IWorkAiJob>()
                .TakeAsync(new(held, 0, Client, "seed-take"), CancellationToken.None);
            await scope.ServiceProvider.GetRequiredService<ISendToAiControl>()
                .SetEnabledAsync(false, Staff, "Integration-test stop", "seed-stop", CancellationToken.None);
        }

        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(1, "pegasus_ai_job_transition", new { jobId = queued, expectedVersion = 0, action = "Take", operationKey = "mcp:take-off" })))
        {
            using var document = await ReadJsonRpcAsync(refused);
            Assert.Contains("disabled by an Administrator", document.RootElement.ToString(), StringComparison.Ordinal);
        }

        using (var refused = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                2,
                "pegasus_ai_job_transition",
                new { jobId = held, expectedVersion = 1, action = "Progress", progressNote = "Still going.", operationKey = "mcp:progress-off" })))
        {
            using var document = await ReadJsonRpcAsync(refused);
            Assert.Contains("disabled by an Administrator", document.RootElement.ToString(), StringComparison.Ordinal);
        }

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(
                3,
                "pegasus_ai_job_transition",
                new { jobId = held, expectedVersion = 1, action = "Fail", reason = "Stopped by the Administrator.", operationKey = "mcp:fail-off" })))
        {
            var failed = await ReadStructuredContentAsync(response);
            Assert.Equal("Failed", failed.GetProperty("state").GetString());
        }

        // Every refused claim is recorded against the Automation actor and
        // the queued job is untouched.
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"""
            SELECT COUNT(*) FROM ActionHistory
            WHERE AggregateType = N'automation_mcp'
              AND EventKind = N'pegasus_ai_job_transition'
              AND AggregateId = N'{queued:D}'
              AND Outcome = N'Failed'
            """));
        Assert.Equal("Queued", await (await factory.DatabaseAsync).ScalarAsync<string>(
            $"SELECT State FROM AiJobs WHERE JobId = '{queued:D}'"));
    }

    [Fact]
    public async Task MarketResearchCompletesOverHttpWithDocumentValuationAndActorHistoryAndNoCaseLease()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        AiJobRecord taken;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var created = await services.GetRequiredService<IAiJobStore>().CreateAsync(
                new(
                    AiJobKind.MarketResearch,
                    AiJobSubjectKind.Case,
                    caseId,
                    "fixture-reference",
                    "Research comparable vehicles.",
                    null,
                    null,
                    Staff,
                    "market-research-seed",
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            taken = await services.GetRequiredService<IWorkAiJob>().TakeAsync(
                new(created.JobId, created.Version, Client, "market-research-take"),
                CancellationToken.None);
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, JobsScope);
        var arguments = new
        {
            jobId = taken.JobId,
            expectedJobVersion = taken.Version,
            caseId,
            operationKey = "mcp:market-research-complete",
            fileName = "market-research.pdf",
            mediaType = "application/pdf",
            contentBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }),
            recordedDate = "2031-05-06",
            recordedTime = "10:30",
            mileage = 42000,
            retailValue = 12000m
        };

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(21, "pegasus_ai_job_complete_market_research", arguments)))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal("Completed", result.GetProperty("job").GetProperty("state").GetString());
            Assert.False(result.GetProperty("isReplay").GetBoolean());
        }
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(22, "pegasus_ai_job_complete_market_research", arguments)))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.True(result.GetProperty("isReplay").GetBoolean());
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM DocumentOccurrences WHERE CaseId = '{caseId:D}' AND Source = N'Automation'"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseValuations WHERE WorkId = '{caseId:D}' AND Source = N'AiMarketResearch' AND RetailValue = 12000 AND TradeValue IS NULL"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM ActionHistory WHERE AggregateType = N'ai_job' AND AggregateId = N'{taken.JobId:D}' AND EventKind = N'ai_job_completed' AND ActorKind = N'Automation' AND ActorSubjectId = N'{ClientId}'"));
    }

    /// <summary>
    /// A findings document too large for one argument is staged in
    /// parts and completes the job by its uploadId; the replay returns the
    /// original completion.
    /// </summary>
    [Fact]
    public async Task MarketResearchCompletesFromAStagedUploadAndReplays()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        AiJobRecord taken;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var created = await services.GetRequiredService<IAiJobStore>().CreateAsync(
                new(
                    AiJobKind.MarketResearch,
                    AiJobSubjectKind.Case,
                    caseId,
                    "fixture-reference",
                    "Research comparable vehicles.",
                    null,
                    null,
                    Staff,
                    "market-research-staged-seed",
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            taken = await services.GetRequiredService<IWorkAiJob>().TakeAsync(
                new(created.JobId, created.Version, Client, "market-research-staged-take"),
                CancellationToken.None);
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, $"{AutomationMcp.DocumentsScope} {JobsScope}");
        var findings = new byte[Pegasus.Core.Documents.DocumentUploadLimits.PartBytes * 3 + 17];
        new Random(findings.Length).NextBytes(findings);
        var uploadId = await StageUploadAsync(client, token, findings, "mcp:market-research-staged-upload");
        var arguments = new
        {
            jobId = taken.JobId,
            expectedJobVersion = taken.Version,
            caseId,
            operationKey = "mcp:market-research-staged",
            fileName = "market-research.pdf",
            mediaType = "application/pdf",
            uploadId,
            recordedDate = "2031-05-06",
            recordedTime = "10:30",
            mileage = 42000,
            retailValue = 12000m,
            tradeValue = 10000m
        };

        Guid versionId;
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(23, "pegasus_ai_job_complete_market_research", arguments)))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal("Completed", result.GetProperty("job").GetProperty("state").GetString());
            Assert.False(result.GetProperty("isReplay").GetBoolean());
            versionId = result.GetProperty("documentVersionId").GetGuid();
        }
        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(24, "pegasus_ai_job_complete_market_research", arguments)))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.True(result.GetProperty("isReplay").GetBoolean());
            Assert.Equal(versionId, result.GetProperty("documentVersionId").GetGuid());
        }

        Assert.Equal(Sha256Hex(findings), await (await factory.DatabaseAsync).ScalarAsync<string>(
            $"SELECT UPPER(Sha256) FROM DocumentVersions WHERE Id = '{versionId:D}'"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM DocumentOccurrences WHERE CaseId = '{caseId:D}' AND Source = N'Automation'"));
    }

    [Fact]
    public async Task MarketResearchCompletionSucceedsWhileAutomationIsSwitchedOff()
    {
        // Finishing a claimed job is never blocked by the Administrator
        // switch (only new claims and progress are), matching
        // TheAdministratorSwitchRefusesClaimsAndProgressButNotFinishing.
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        AiJobRecord taken;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var created = await services.GetRequiredService<IAiJobStore>().CreateAsync(
                new(
                    AiJobKind.MarketResearch,
                    AiJobSubjectKind.Case,
                    caseId,
                    "fixture-reference",
                    "Research comparable vehicles.",
                    null,
                    null,
                    Staff,
                    "market-research-switch-off-seed",
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            taken = await services.GetRequiredService<IWorkAiJob>().TakeAsync(
                new(created.JobId, created.Version, Client, "market-research-switch-off-take"),
                CancellationToken.None);
            await services.GetRequiredService<ISendToAiControl>().SetEnabledAsync(
                false, Staff, "Integration-test stop", "market-research-switch-off-stop", CancellationToken.None);
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, JobsScope);
        var arguments = new
        {
            jobId = taken.JobId,
            expectedJobVersion = taken.Version,
            caseId,
            operationKey = "mcp:market-research-switch-off-complete",
            fileName = "market-research.pdf",
            mediaType = "application/pdf",
            contentBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }),
            recordedDate = "2031-05-06",
            recordedTime = "10:30",
            mileage = 42000,
            retailValue = 12000m
        };

        using (var response = await PostMcpAsync(
            client,
            token,
            ToolCallPayload(27, "pegasus_ai_job_complete_market_research", arguments)))
        {
            var result = await ReadStructuredContentAsync(response);
            Assert.Equal("Completed", result.GetProperty("job").GetProperty("state").GetString());
            Assert.False(result.GetProperty("isReplay").GetBoolean());
        }

        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM DocumentOccurrences WHERE CaseId = '{caseId:D}' AND Source = N'Automation'"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseValuations WHERE WorkId = '{caseId:D}' AND Source = N'AiMarketResearch'"));
    }

    /// <summary>
    /// The Engineer who asked for the research stays in their edit session:
    /// the result is filed without any Case lease, does not take or
    /// end theirs, and does not move the Case version their Save is checked
    /// against.
    /// </summary>
    [Fact]
    public async Task MarketResearchCompletionDoesNotWaitForOrEndAStaffEditSession()
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        AiJobRecord taken;
        CaseEditLease staffLease;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var created = await services.GetRequiredService<IAiJobStore>().CreateAsync(
                new(
                    AiJobKind.MarketResearch,
                    AiJobSubjectKind.Case,
                    caseId,
                    "fixture-reference",
                    "Research comparable vehicles.",
                    null,
                    null,
                    Staff,
                    "market-research-staff-editing-seed",
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            taken = await services.GetRequiredService<IWorkAiJob>().TakeAsync(
                new(created.JobId, created.Version, Client, "market-research-staff-editing-take"),
                CancellationToken.None);
            staffLease = await services.GetRequiredService<CaseEditLeases>().ClaimAsync(
                new(caseId, 0, Staff, "market-research-staff-editing-lease"),
                CancellationToken.None);
        }

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, JobsScope);
        using var response = await PostMcpAsync(
            client,
            token,
            MarketResearchCompletionPayload(
                23,
                taken.JobId,
                taken.Version,
                caseId,
                "mcp:market-research-staff-editing-complete"));
        var result = await ReadStructuredContentAsync(response);

        Assert.Equal("Completed", result.GetProperty("job").GetProperty("state").GetString());
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM DocumentOccurrences WHERE CaseId = '{caseId:D}' AND Source = N'Automation'"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseValuations WHERE WorkId = '{caseId:D}' AND Source = N'AiMarketResearch'"));
        // The staff member's session and the Case version are as they were.
        Assert.Equal(Staff.SubjectId, await (await factory.DatabaseAsync).ScalarAsync<string>(
            $"SELECT EditLeaseHolder FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(staffLease.Version, await (await factory.DatabaseAsync).ScalarAsync<long>(
            $"SELECT Version FROM CaseWorkflows WHERE CaseId = '{caseId:D}'"));
        Assert.Equal(1, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = N'market_research_attached'"));
    }

    /// <summary>
    /// Filing without the Case edit lease leaves one Case-state guard: the Case
    /// must be open. An archived Case and one in a terminal state refuse the
    /// result and nothing is written.
    /// </summary>
    [Theory]
    [InlineData("archived")]
    [InlineData("terminal")]
    public async Task MarketResearchCompletionIsRefusedForAnArchivedOrTerminalCaseAndWritesNothing(string closure)
    {
        using var factory = new IntakeWebApplicationFactory(TimeProvider.System);
        using var mcpFactory = WithAutomationMcp(factory);
        var caseId = await SeedAcceptedCaseAsync(mcpFactory);
        AiJobRecord taken;
        await using (var scope = mcpFactory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var created = await services.GetRequiredService<IAiJobStore>().CreateAsync(
                new(
                    AiJobKind.MarketResearch,
                    AiJobSubjectKind.Case,
                    caseId,
                    "fixture-reference",
                    "Research comparable vehicles.",
                    null,
                    null,
                    Staff,
                    $"market-research-{closure}-seed",
                    AiJobPolicy.DefaultExpiry),
                CancellationToken.None);
            taken = await services.GetRequiredService<IWorkAiJob>().TakeAsync(
                new(created.JobId, created.Version, Client, $"market-research-{closure}-take"),
                CancellationToken.None);
        }

        await (await factory.DatabaseAsync).ExecuteAsync(closure == "archived"
            ? $"UPDATE CaseWorkflows SET ArchivedAtUtc = SYSDATETIMEOFFSET(), ArchivedByKind = N'Staff', ArchivedBySubjectId = N'staff', ArchivedByRolesJson = N'[]', ArchiveReason = N'Test archive' WHERE CaseId = '{caseId:D}'"
            : $"UPDATE CaseWorkflows SET State = '{nameof(Pegasus.Core.Workflow.CaseLifecycleState.PrincipalCancelled)}' WHERE CaseId = '{caseId:D}'");

        using var client = mcpFactory.CreateClient();
        var token = await RequestTokenAsync(client, JobsScope);
        using var response = await PostMcpAsync(
            client,
            token,
            MarketResearchCompletionPayload(
                31,
                taken.JobId,
                taken.Version,
                caseId,
                $"mcp:market-research-{closure}-complete"));

        Assert.Equal("Taken", await (await factory.DatabaseAsync).ScalarAsync<string>(
            $"SELECT State FROM AiJobs WHERE JobId = '{taken.JobId:D}'"));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM DocumentOccurrences WHERE CaseId = '{caseId:D}' AND Source = N'Automation'"));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseValuations WHERE WorkId = '{caseId:D}' AND Source = N'AiMarketResearch'"));
        Assert.Equal(0, await (await factory.DatabaseAsync).ScalarAsync<int>(
            $"SELECT COUNT(*) FROM CaseWorkflowEvents WHERE CaseId = '{caseId:D}' AND EventType = N'market_research_attached'"));
    }

    private static string MarketResearchCompletionPayload(
        int id,
        Guid jobId,
        long expectedJobVersion,
        Guid caseId,
        string operationKey) =>
        ToolCallPayload(
            id,
            "pegasus_ai_job_complete_market_research",
            new
            {
                jobId,
                expectedJobVersion,
                caseId,
                operationKey,
                fileName = "market-research.pdf",
                mediaType = "application/pdf",
                contentBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3 }),
                recordedDate = "2031-05-06",
                recordedTime = "10:30",
                mileage = 42000,
                retailValue = 12000m
            });
}
