using Pegasus.Core.AiWork;
using Pegasus.Core.Custody;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.WhatsApp;

namespace Pegasus.Core.Operations;

/// <summary>
/// The Service health table. Every row
/// is derived from a fact the system already recorded — a poll cursor, a
/// work item, a job, a switch — and names the time of
/// that evidence. Nothing here probes a dependency, and a service with no
/// composed source has no row rather than a guessed one.
/// </summary>
public enum ServiceHealthArea
{
    Mail,
    Intake,
    Custody,
    Ai,
    Automation,
    WhatsApp
}

public enum ServiceHealthState
{
    /// <summary>The latest evidence is recent and reports no failure.</summary>
    Current,

    /// <summary>The service works but its evidence is stale or some items are backing off.</summary>
    Partial,

    /// <summary>The latest recorded outcome is a failure.</summary>
    Failed,

    /// <summary>Work is queued or in flight and nothing has failed.</summary>
    Running,

    /// <summary>The service is set up (or deliberately switched off) and has no evidence yet.</summary>
    Configured,

    /// <summary>A recorded outcome is waiting for a person's decision.</summary>
    ReviewRequired
}

public enum ServiceHealthDependency
{
    MicrosoftGraph,
    Worker,
    Box,
    AiConnector,
    AutomationClient,
    WhatsAppReader
}

public sealed record ServiceHealthRow(
    ServiceHealthArea Area,
    string Service,
    ServiceHealthState State,
    DateTimeOffset? LatestEvidenceAtUtc,
    ServiceHealthDependency Dependency,
    string? FailureCode = null);

public sealed record ServiceHealthSnapshot(
    DateTimeOffset AsOfUtc,
    IReadOnlyList<ServiceHealthRow> Rows);

/// <summary>
/// What the Sent-items evidence poll has managed for one mailbox: the same
/// four facts the inbound poll records, read from the sent-poll cursor row.
/// </summary>
public sealed record SentEvidencePollStatus(
    string MailboxAddress,
    DateTimeOffset DueAtUtc,
    DateTimeOffset? LastCompletedAtUtc,
    string? LastFailureCode);

/// <summary>
/// The queued-intake dispatcher by state: <see cref="Active"/> is pending,
/// dispatching, dispatched or processing; the other two are the states that
/// carry a recorded failure.
/// </summary>
public sealed record IntakeDispatchHealth(
    int Active,
    int RetryScheduled,
    int Failed,
    DateTimeOffset? LatestCompletedAtUtc);

/// <summary>
/// The two health facts no existing port owns. Everything else the snapshot
/// shows is read through the port that already owns it.
/// </summary>
public interface IServiceHealthQueries
{
    Task<IReadOnlyList<SentEvidencePollStatus>> ListSentEvidencePollStatusAsync(
        CancellationToken cancellationToken);

    Task<IntakeDispatchHealth> GetIntakeDispatchHealthAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Whether the Automation client may currently obtain tokens. The switch
/// itself lives with the token endpoint in the Web host; Core only reads it.
/// </summary>
public interface IAutomationIngressStatusQueries
{
    Task<bool> IsEnabledAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The one owner of how a recorded fact becomes a health state.
/// </summary>
public static class ServiceHealthPolicy
{
    public const string SentEvidenceService = "Sent evidence";
    public const string IntakeDispatchService = "Intake dispatch";
    public const string ExternalWorkService = "External work";
    public const string AiJobsService = "AI jobs";
    public const string AutomationService = "Automation ingress";
    public const string WhatsAppService = "WhatsApp";

    /// <summary>
    /// A poll cursor: a recorded failure code wins, a cursor that has never
    /// completed has no evidence, and a completed poll goes stale at the
    /// same age the Inbox stops calling itself current.
    /// </summary>
    public static ServiceHealthState PollState(
        DateTimeOffset? lastCompletedAtUtc,
        string? lastFailureCode,
        DateTimeOffset nowUtc)
    {
        if (!string.IsNullOrWhiteSpace(lastFailureCode))
        {
            return ServiceHealthState.Failed;
        }
        if (lastCompletedAtUtc is not { } completed)
        {
            return ServiceHealthState.Configured;
        }

        return nowUtc - completed > GetRetainedMailFreshness.StaleAfter
            ? ServiceHealthState.Partial
            : ServiceHealthState.Current;
    }

    public static ServiceHealthState DispatchState(IntakeDispatchHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);
        if (health.Failed > 0)
        {
            return ServiceHealthState.Failed;
        }
        if (health.RetryScheduled > 0)
        {
            return ServiceHealthState.Partial;
        }

        if (health.Active > 0)
        {
            return ServiceHealthState.Running;
        }

        // An empty queue that has never completed anything has no evidence
        // to call itself current on.
        return health.LatestCompletedAtUtc is null
            ? ServiceHealthState.Configured
            : ServiceHealthState.Current;
    }

    /// <summary>
    /// A switched-off Send to AI channel is a configured state, not a fault;
    /// a failed job is terminal and waits for a person.
    /// </summary>
    public static ServiceHealthState AiState(
        bool sendToAiEnabled,
        AiJobCounts counts,
        DateTimeOffset? latestEvidenceAtUtc)
    {
        ArgumentNullException.ThrowIfNull(counts);
        if (!sendToAiEnabled)
        {
            return ServiceHealthState.Configured;
        }
        if (counts.Failed > 0)
        {
            return ServiceHealthState.ReviewRequired;
        }
        if (counts.Active > 0)
        {
            return ServiceHealthState.Running;
        }

        return latestEvidenceAtUtc is null
            ? ServiceHealthState.Configured
            : ServiceHealthState.Current;
    }

    public static ServiceHealthState AutomationState(bool enabled) =>
        enabled ? ServiceHealthState.Current : ServiceHealthState.Configured;

    public static ServiceHealthDependency ExternalWorkDependency(string? externalKind) =>
        externalKind switch
        {
            ExternalWorkKinds.CreateCaseCustody
                or ExternalWorkKinds.CreateAuditReferenceCustody
                or ExternalWorkKinds.CreateImageCaseCustody
                or ExternalWorkKinds.MergeImageCaseCustody
                or ExternalWorkKinds.CopyTriageCaseFiles => ServiceHealthDependency.Box,
            _ => ServiceHealthDependency.Worker
        };

    /// <summary>
    /// The Custody/external-work rows from the Operations projection: one row
    /// per retryable failure carrying its retry identity, or a single row for
    /// the queue when nothing has failed.
    /// </summary>
    public static IReadOnlyList<ServiceHealthRow> ExternalWorkRows(
        IReadOnlyList<RequestOperationProjection> operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        var failed = operations
            .Where(item => item.State == RequestOperationState.Failed && item.CanRetry)
            .OrderBy(item => item.LastActivityAtUtc)
            .ToList();
        if (failed.Count > 0)
        {
            return failed
                .Select(item => new ServiceHealthRow(
                    ServiceHealthArea.Custody,
                    item.ExternalKind ?? ExternalWorkService,
                    ServiceHealthState.Failed,
                    item.LastActivityAtUtc,
                    ExternalWorkDependency(item.ExternalKind)))
                .ToList();
        }

        DateTimeOffset? latest = operations.Count == 0
            ? null
            : operations.Max(item => item.LastActivityAtUtc);
        var pending = operations.Any(item => item.State == RequestOperationState.Pending);
        return
        [
            new(
                ServiceHealthArea.Custody,
                ExternalWorkService,
                latest is null
                    ? ServiceHealthState.Configured
                    : pending ? ServiceHealthState.Running : ServiceHealthState.Current,
                latest,
                ServiceHealthDependency.Worker)
        ];
    }
}

public sealed class GetServiceHealth(
    IApprovedMailboxPollStatusQueries mailboxPolls,
    IServiceHealthQueries healthQueries,
    GetRequestOperations requestOperations,
    IAiJobQueries aiJobs,
    ISendToAiControl sendToAiControl,
    IAutomationIngressStatusQueries automationIngress,
    IAutomationActivityQueries automationActivity,
    TimeProvider timeProvider,
    IWhatsAppBridgeStates? whatsAppBridge = null)
{
    private readonly IApprovedMailboxPollStatusQueries mailboxPolls =
        mailboxPolls ?? throw new ArgumentNullException(nameof(mailboxPolls));
    private readonly IServiceHealthQueries healthQueries =
        healthQueries ?? throw new ArgumentNullException(nameof(healthQueries));
    private readonly GetRequestOperations requestOperations =
        requestOperations ?? throw new ArgumentNullException(nameof(requestOperations));
    private readonly IAiJobQueries aiJobs =
        aiJobs ?? throw new ArgumentNullException(nameof(aiJobs));
    private readonly ISendToAiControl sendToAiControl =
        sendToAiControl ?? throw new ArgumentNullException(nameof(sendToAiControl));
    private readonly IAutomationIngressStatusQueries automationIngress =
        automationIngress ?? throw new ArgumentNullException(nameof(automationIngress));
    private readonly IAutomationActivityQueries automationActivity =
        automationActivity ?? throw new ArgumentNullException(nameof(automationActivity));
    private readonly TimeProvider timeProvider =
        timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    // Composed only where the WhatsApp bridge token is configured; without
    // it the table has no WhatsApp row at all.
    private readonly IWhatsAppBridgeStates? whatsAppBridge = whatsAppBridge;

    public async Task<ServiceHealthSnapshot> ExecuteAsync(
        ActionActor actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.PerformCasework);
        var nowUtc = timeProvider.GetUtcNow();

        // Every source below opens its own context, so the reads start
        // together and the rows are appended afterwards in the table's fixed
        // order.
        var mailboxPollRead = mailboxPolls.ListAsync(cancellationToken);
        var sentPollRead = healthQueries.ListSentEvidencePollStatusAsync(cancellationToken);
        var dispatchRead = healthQueries.GetIntakeDispatchHealthAsync(cancellationToken);
        var operationsRead = requestOperations.ExecuteAsync(
            actor,
            asOfUtc: nowUtc,
            cancellationToken: cancellationToken);
        var aiCountsRead = aiJobs.GetCountsAsync(cancellationToken);
        var recentJobsRead = aiJobs.ListRecentAsync(1, cancellationToken);
        var sendToAiRead = sendToAiControl.IsEnabledAsync(cancellationToken);
        // The row exposes only the newest Automation activity time to a
        // PerformCasework reader.
        var newestActivityRead = automationActivity.GetNewestActivityAtUtcAsync(
            cancellationToken);
        var bridgeRead = whatsAppBridge?.GetAsync(cancellationToken);
        await Task.WhenAll(
            mailboxPollRead,
            sentPollRead,
            dispatchRead,
            operationsRead,
            aiCountsRead,
            recentJobsRead,
            sendToAiRead,
            newestActivityRead,
            bridgeRead ?? Task.CompletedTask);

        // The ingress switch reads through the request's own scoped context,
        // which is not safe beside another read, so it runs alone.
        var ingressEnabled = await automationIngress.IsEnabledAsync(cancellationToken);

        var rows = new List<ServiceHealthRow>();
        foreach (var poll in await mailboxPollRead)
        {
            rows.Add(new(
                ServiceHealthArea.Mail,
                poll.MailboxAddress,
                ServiceHealthPolicy.PollState(poll.LastCompletedAtUtc, poll.LastFailureCode, nowUtc),
                poll.LastCompletedAtUtc,
                ServiceHealthDependency.MicrosoftGraph,
                FailureCode: poll.LastFailureCode));
        }

        foreach (var poll in await sentPollRead)
        {
            rows.Add(new(
                ServiceHealthArea.Mail,
                $"{ServiceHealthPolicy.SentEvidenceService} · {poll.MailboxAddress}",
                ServiceHealthPolicy.PollState(poll.LastCompletedAtUtc, poll.LastFailureCode, nowUtc),
                poll.LastCompletedAtUtc,
                ServiceHealthDependency.MicrosoftGraph,
                FailureCode: poll.LastFailureCode));
        }

        var dispatch = await dispatchRead;
        rows.Add(new(
            ServiceHealthArea.Intake,
            ServiceHealthPolicy.IntakeDispatchService,
            ServiceHealthPolicy.DispatchState(dispatch),
            dispatch.LatestCompletedAtUtc,
            ServiceHealthDependency.Worker));

        var operations = await operationsRead;
        rows.AddRange(ServiceHealthPolicy.ExternalWorkRows(operations.Items));

        var recentJobs = await recentJobsRead;
        DateTimeOffset? aiEvidence = recentJobs.Count == 0
            ? null
            : recentJobs[0].ClosedAtUtc is { } closed && closed > recentJobs[0].CreatedAtUtc
                ? closed
                : recentJobs[0].CreatedAtUtc;
        rows.Add(new(
            ServiceHealthArea.Ai,
            ServiceHealthPolicy.AiJobsService,
            ServiceHealthPolicy.AiState(await sendToAiRead, await aiCountsRead, aiEvidence),
            aiEvidence,
            ServiceHealthDependency.AiConnector));

        rows.Add(new(
            ServiceHealthArea.Automation,
            ServiceHealthPolicy.AutomationService,
            ServiceHealthPolicy.AutomationState(ingressEnabled),
            await newestActivityRead,
            ServiceHealthDependency.AutomationClient));

        if (bridgeRead is not null)
        {
            var bridge = await bridgeRead;
            var bridgeState = WhatsAppBridgeHealthPolicy.State(bridge, nowUtc);
            rows.Add(new(
                ServiceHealthArea.WhatsApp,
                ServiceHealthPolicy.WhatsAppService,
                bridgeState,
                bridge?.LastHeartbeatUtc,
                ServiceHealthDependency.WhatsAppReader,
                FailureCode: bridge is not null && bridgeState == ServiceHealthState.Failed
                    ? WhatsAppBridgeHealthPolicy.FailureCode(bridge.Report)
                    : null));
        }

        return new(nowUtc, rows);
    }
}
