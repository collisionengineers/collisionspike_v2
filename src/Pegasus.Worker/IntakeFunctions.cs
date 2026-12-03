using Pegasus.Core.Vehicle;
using Pegasus.Core.Assessment;
using Pegasus.Core.Intake;
using Pegasus.Core.Lifecycle;
using Pegasus.Core.ImageIntake;
using Pegasus.Core.Triage;
using Pegasus.Core.Custody;
using Pegasus.Core.Documents;
using Pegasus.Core.Identity;
using Pegasus.Core.Notifications;
using Pegasus.Core.PhotoCapture;
using Pegasus.Core.PrincipalApi;
using Pegasus.Core.Reports;
using Pegasus.Core.Tasks;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure.Email;
using Pegasus.Infrastructure.Transport;
using Pegasus.Infrastructure.Custody;
using System.Runtime.ExceptionServices;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace Pegasus.Worker;

/// <summary>
/// Slow reconciliation for publication attempts missed after their durable
/// commit. Ordinary intake is published directly by its committing caller.
/// Every fifth minute the same run also does the two jobs that once had their
/// own five-minute timers, so they use this timer's warm instance instead of
/// starting a cold one: the due-work sweep, then the approved-inbox fallback
/// poll (Graph subscription maintenance first). On every other
/// minute it runs one folded job, the pending-wake poll: each mailbox whose wake
/// found it leased or not yet due is polled then, not at the next fallback poll.
/// Every minute then ends with the sent-report instruction tidy and the
/// sent-mail correspondence tidy, two jobs that were never on
/// their own timers, so the e-mails move within about two minutes of Send.
/// When guided photo capture is on, every minute first runs the photo capture
/// settle, straight after the dispatch, so a Case moves within about a minute
/// of Send.
/// </summary>
/// <remarks>
/// The dispatch runs first and nothing below delays it. Each folded job
/// has its own time budget and its own failure handling, so one failing or
/// slow job never stops the others, and a failing dispatch does not stop them
/// either. A job that passes its budget is cancelled, logged as a warning and
/// counted as a failed step, with a <see cref="TimeoutException"/> naming the
/// job: a hung poll used to run until the function timed out, and that was a
/// failed request. After every step has run, a step that failed fails the
/// invocation, as the retired one-per-job timers did, so the failed request
/// reaches the exception alert on the first failure. The dispatch failure is the one rethrown when
/// there is one. Otherwise a single folded failure is rethrown as it is, and
/// more than one are rethrown together in an <see cref="AggregateException"/>, in
/// job order. Host shutdown during a folded job propagates as cancellation, unless
/// the dispatch had already failed: then the dispatch failure is rethrown. The
/// minute comes from the clock, not from the timer's schedule status: the
/// timer keeps no monitor state.
/// </remarks>
public sealed partial class PendingWorkRecoveryFunction(
    DispatchPendingWork dispatchPendingWork,
    RunDueChasers runDueChasers,
    MaintainMailboxChangeSubscriptions maintainMailboxChangeSubscriptions,
    PollApprovedInbox pollApprovedInbox,
    TidySentReportInstructions tidySentReportInstructions,
    TidySentCaseCorrespondence tidySentCaseCorrespondence,
    TimeProvider timeProvider,
    ILogger<PendingWorkRecoveryFunction> logger,
    PhotoCaptureWorkerGate? photoCaptureGate = null,
    SettlePhotoCaptures? settlePhotoCaptures = null)
{
    /// <summary>The folded jobs run on every minute that divides by this.</summary>
    private const int FoldedJobMinuteInterval = 5;

    private static readonly TimeSpan FoldedJobBudget = TimeSpan.FromSeconds(60);

    private static readonly ActionActor InboxPollActor =
        ActionActor.SystemWorker("approved-inbox-poller");

    private static readonly ActionActor InstructionTidyActor =
        ActionActor.SystemWorker("sent-report-instruction-tidy");

    private static readonly ActionActor CorrespondenceTidyActor =
        ActionActor.SystemWorker("sent-mail-correspondence-tidy");

    [Function(nameof(PendingWorkRecoveryFunction))]
    public async Task RunAsync(
        [TimerTrigger("%PendingWorkRecoverySchedule%", RunOnStartup = false, UseMonitor = false)] TimerInfo timer,
        CancellationToken cancellationToken)
    {
        // Read before the dispatch: a slow dispatch must not push this run into
        // the next minute and skip the folded jobs.
        var runFoldedJobs = timeProvider.GetUtcNow().Minute % FoldedJobMinuteInterval == 0;

        ExceptionDispatchInfo? dispatchFailure = null;
        try
        {
            var dispatched = await dispatchPendingWork.ExecuteAsync(50, cancellationToken);
            LogDispatchedWork(logger, dispatched.IntakeWorkCount, dispatched.ExternalWorkCount);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            dispatchFailure = ExceptionDispatchInfo.Capture(exception);
        }

        var foldedFailures = new List<ExceptionDispatchInfo>();
        try
        {
            if (photoCaptureGate is { Enabled: true } && settlePhotoCaptures is not null)
            {
                // A photo link's capture settles here on every minute:
                // once the sender has pressed Send, or the link ran out or was
                // cancelled with photos, and every photo has filed, the Case
                // moves within about a minute.
                await RunFoldedJobAsync("photo-capture settle", RunPhotoCaptureSettleAsync, foldedFailures, cancellationToken);
            }

            if (runFoldedJobs)
            {
                await RunFoldedJobAsync("due-work sweep", RunDueWorkSweepAsync, foldedFailures, cancellationToken);
                await RunFoldedJobAsync("approved-inbox recovery", RunInboxRecoveryAsync, foldedFailures, cancellationToken);
            }
            else
            {
                await RunFoldedJobAsync("pending-wake poll", RunPendingWakePollAsync, foldedFailures, cancellationToken);
            }

            // The two tidies run on every minute, after the minute's other jobs:
            // a ticked send's e-mails move at the first run after its Sent item
            // is confirmed, not at the next fifth minute. With nothing
            // due each is one read of the send journal and no Graph call.
            await RunFoldedJobAsync("sent-report instruction tidy", RunInstructionTidyAsync, foldedFailures, cancellationToken);
            await RunFoldedJobAsync("sent-mail correspondence tidy", RunCorrespondenceTidyAsync, foldedFailures, cancellationToken);
        }
        catch (Exception) when (dispatchFailure is not null && cancellationToken.IsCancellationRequested)
        {
            dispatchFailure.Throw();
        }

        dispatchFailure?.Throw();
        if (foldedFailures.Count == 1)
        {
            foldedFailures[0].Throw();
        }

        if (foldedFailures.Count > 1)
        {
            throw new AggregateException(
                "More than one job folded into the recovery timer failed.",
                foldedFailures.Select(failure => failure.SourceException));
        }
    }

    private async Task RunDueWorkSweepAsync(CancellationToken cancellationToken)
    {
        var result = await runDueChasers.ExecuteAsync(
            maximumItems: 50,
            cancellationToken);
        LogSweepOutcome(
            logger,
            result.ExaminedCount,
            result.GeneratedCount,
            result.ReplayCount,
            result.SupersededCount);
    }

    private async Task RunPhotoCaptureSettleAsync(CancellationToken cancellationToken)
    {
        // A failed step throws once the run has done all it can, naming each
        // capture; the folded job logs it in full and fails the invocation.
        var result = await settlePhotoCaptures!.ExecuteAsync(maximumItems: 50, cancellationToken);
        if (result.Examined > 0 || result.ReachedCase > 0)
        {
            LogPhotoCaptureSettle(logger, result.Examined, result.Settled, result.ReachedCase);
        }
    }

    private async Task RunInboxRecoveryAsync(CancellationToken cancellationToken)
    {
        await maintainMailboxChangeSubscriptions.ExecuteAsync(cancellationToken);
        var handled = await pollApprovedInbox.ExecuteAsync(
            50,
            InboxPollActor,
            cancellationToken);
        LogApprovedInboxPoll(logger, handled);
    }

    private async Task RunPendingWakePollAsync(CancellationToken cancellationToken)
    {
        var handled = await pollApprovedInbox.ExecutePendingWakesAsync(
            50,
            InboxPollActor,
            cancellationToken);
        // Most minutes have no recorded wake; they write no line.
        if (handled > 0)
        {
            LogApprovedInboxPoll(logger, handled);
        }
    }

    private async Task RunInstructionTidyAsync(CancellationToken cancellationToken)
    {
        var result = await tidySentReportInstructions.ExecuteAsync(
            50,
            InstructionTidyActor,
            cancellationToken);
        // Most minutes have no send due; they write no line.
        if (result.ExaminedCount > 0)
        {
            LogInstructionTidy(
                logger,
                result.MovedCount,
                result.AlreadyMovedCount,
                result.MessageMissingCount,
                result.FailedCount);
        }
    }

    private async Task RunCorrespondenceTidyAsync(CancellationToken cancellationToken)
    {
        // Ten sends a run: each costs two or three Graph calls for every received
        // e-mail of its Case, inside the folded job's budget.
        var result = await tidySentCaseCorrespondence.ExecuteAsync(
            10,
            CorrespondenceTidyActor,
            cancellationToken);
        // Most minutes have no send due; they write no line.
        if (result.ExaminedCount > 0)
        {
            LogCorrespondenceTidy(
                logger,
                result.ExaminedCount,
                result.MovedCount,
                result.AlreadyMovedCount,
                result.MessageMissingCount,
                result.FailedCount);
        }
    }

    private async Task RunFoldedJobAsync(
        string job,
        Func<CancellationToken, Task> run,
        List<ExceptionDispatchInfo> failures,
        CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(FoldedJobBudget, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            budget.Token);
        try
        {
            await run(linked.Token);
        }
        catch (OperationCanceledException)
            when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            LogFoldedJobOverBudget(logger, job, (int)FoldedJobBudget.TotalSeconds);
            failures.Add(ExceptionDispatchInfo.Capture(new TimeoutException(
                $"The {job} job passed its {(int)FoldedJobBudget.TotalSeconds} second budget and was cancelled.")));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogFoldedJobFailed(logger, exception, job);
            failures.Add(ExceptionDispatchInfo.Capture(exception));
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Recovered publication for {IntakeWorkCount} intake and {ExternalWorkCount} external durable work items.")]
    private static partial void LogDispatchedWork(
        ILogger logger,
        int intakeWorkCount,
        int externalWorkCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Examined {ExaminedCount} due-work occurrences and persisted {GeneratedCount} copyable chaser drafts; {ReplayCount} were replays and {SupersededCount} were superseded. No outbound communication was attempted and no sending, receipt, or delivery was claimed.")]
    private static partial void LogSweepOutcome(
        ILogger logger,
        int examinedCount,
        int generatedCount,
        int replayCount,
        int supersededCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Photo capture settle: examined {ExaminedCount}, settled {SettledCount}, {ReachedCaseCount} reached a Case.")]
    private static partial void LogPhotoCaptureSettle(
        ILogger logger,
        int examinedCount,
        int settledCount,
        int reachedCaseCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Handled {ApprovedInboxMessageCount} immutable approved-inbox messages through durable intake or poison recovery.")]
    private static partial void LogApprovedInboxPoll(
        ILogger logger,
        int approvedInboxMessageCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Sent-report instruction tidy: {MovedCount} moved to Deleted Items, {AlreadyMovedCount} already there, {MessageMissingCount} no longer in the mailbox, {FailedCount} failed.")]
    private static partial void LogInstructionTidy(
        ILogger logger,
        int movedCount,
        int alreadyMovedCount,
        int messageMissingCount,
        int failedCount);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Sent-mail correspondence tidy: {SendCount} sends, {MovedCount} e-mails moved to Deleted Items, {AlreadyMovedCount} already there, {MessageMissingCount} no longer in the mailbox, {FailedCount} failed.")]
    private static partial void LogCorrespondenceTidy(
        ILogger logger,
        int sendCount,
        int movedCount,
        int alreadyMovedCount,
        int messageMissingCount,
        int failedCount);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The {Job} job failed; the invocation fails after the other steps have run.")]
    private static partial void LogFoldedJobFailed(
        ILogger logger,
        Exception exception,
        string job);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The {Job} job passed its {BudgetSeconds} second budget and was cancelled; the invocation fails after the other steps have run.")]
    private static partial void LogFoldedJobOverBudget(
        ILogger logger,
        string job,
        int budgetSeconds);
}

public sealed partial class UnifiedWorkFunction(
    IProcessQueuedIntake processQueuedIntake,
    IProcessQueuedExternalWork processQueuedExternalWork,
    PollApprovedInbox pollApprovedInbox,
    PollSentEvidence pollSentEvidence,
    IApprovedMailboxSubscriptionStore mailboxSubscriptions,
    TimeProvider timeProvider,
    ILogger<UnifiedWorkFunction> logger)
{
    private static readonly ActionActor MailboxWakeActor =
        ActionActor.SystemWorker("approved-inbox-notification");

    private static readonly ActionActor SentWakeActor =
        ActionActor.SystemWorker("approved-sent-notification");

    [Function(nameof(UnifiedWorkFunction))]
    public async Task RunAsync(
        [QueueTrigger("intake-work", Connection = "AzureWebJobsStorage")] string message,
        CancellationToken cancellationToken)
    {
        if (UnifiedWorkQueueMessage.TryParseMailbox(
                message,
                out var approvedMailboxId,
                out var subscriptionId,
                out var generation,
                out var wakeKind,
                out var immutableMessageId))
        {
            var subscription = await mailboxSubscriptions.GetActiveAsync(
                subscriptionId.ToString("D"),
                timeProvider.GetUtcNow(),
                cancellationToken)
                ?? throw new InvalidDataException("The mailbox wake subscription is no longer active.");
            if (subscription.ApprovedMailboxId != approvedMailboxId
                || subscription.Generation != generation)
            {
                throw new InvalidDataException("The mailbox wake does not match its subscription.");
            }
            if (wakeKind == MailboxWakeKind.Created && immutableMessageId is not null)
            {
                await pollApprovedInbox.ExecuteNotificationAsync(
                    approvedMailboxId,
                    generation,
                    immutableMessageId,
                    MailboxWakeActor,
                    cancellationToken);
            }
            else
            {
                await pollApprovedInbox.ExecuteMailboxAsync(
                    approvedMailboxId,
                    50,
                    MailboxWakeActor,
                    cancellationToken);
            }
            await PollSentAsync(approvedMailboxId, cancellationToken);
            if (wakeKind != MailboxWakeKind.Created)
            {
                await mailboxSubscriptions.SaveAsync(
                    subscription with { LifecycleState = LifecycleState(wakeKind) },
                    subscription.SubscriptionId,
                    cancellationToken);
            }
            return;
        }

        if (!UnifiedWorkQueueMessage.TryParse(message, out var kind, out var identifier))
        {
            throw new InvalidDataException(
                "The unified work message does not contain one typed canonical durable identifier.");
        }

        switch (kind)
        {
            case UnifiedWorkQueueKind.Intake:
                await processQueuedIntake.ProcessAsync(identifier, cancellationToken);
                return;
            case UnifiedWorkQueueKind.External:
                try
                {
                    await processQueuedExternalWork.ExecuteAsync(identifier, cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The queue's own retry and poison handling is unchanged; the failure
                    // is named here because a store-level throw otherwise leaves only a
                    // poisoned work item and no line saying why.
                    LogExternalWorkFailed(logger, exception, identifier);
                    throw;
                }
                return;
            default:
                throw new InvalidDataException("The unified work message has an unsupported kind.");
        }
    }

    /// <summary>
    /// The subscription covers sent mail too, and a notification does not say
    /// which it names, so a wake also reads an Outgoing mailbox's Sent Items.
    /// A failure is on the mailbox's poll state and the Sent timer reads it
    /// again, so it does not send the whole wake round the queue.
    /// </summary>
    private async Task PollSentAsync(Guid approvedMailboxId, CancellationToken cancellationToken)
    {
        try
        {
            await pollSentEvidence.ExecuteMailboxAsync(
                approvedMailboxId,
                maximumPages: 5,
                maximumItemsPerPage: 50,
                SentWakeActor,
                cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogSentWakeFailed(logger, exception, approvedMailboxId);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The Sent Items read woken for mailbox {MailboxId} failed; the Sent timer reads it again.")]
    private static partial void LogSentWakeFailed(ILogger logger, Exception exception, Guid mailboxId);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "External work item {WorkItemId} failed; the queue retry policy decides the next attempt.")]
    private static partial void LogExternalWorkFailed(ILogger logger, Exception exception, Guid workItemId);

    private static ApprovedMailboxSubscriptionLifecycleState LifecycleState(
        MailboxWakeKind wakeKind) => wakeKind switch
    {
        MailboxWakeKind.Missed => ApprovedMailboxSubscriptionLifecycleState.Missed,
        MailboxWakeKind.SubscriptionRemoved => ApprovedMailboxSubscriptionLifecycleState.Removed,
        MailboxWakeKind.ReauthorizationRequired =>
            ApprovedMailboxSubscriptionLifecycleState.ReauthorizationRequired,
        _ => ApprovedMailboxSubscriptionLifecycleState.Active
    };
}
public sealed class UnifiedWorkPoisonFunction(
    ReconcilePoisonedQueueWork reconcilePoisonedQueueWork,
    IApprovedMailboxSubscriptionStore mailboxSubscriptions,
    TimeProvider timeProvider)
{
    [Function(nameof(UnifiedWorkPoisonFunction))]
    public async Task RunAsync(
        [QueueTrigger("intake-work-poison", Connection = "AzureWebJobsStorage")] string message,
        CancellationToken cancellationToken)
    {
        if (UnifiedWorkQueueMessage.TryParseMailbox(
                message,
                out var approvedMailboxId,
                out var subscriptionId,
                out var generation,
                out _,
                out _))
        {
            try
            {
                await mailboxSubscriptions.RecordMaintenanceFailureAsync(
                    approvedMailboxId,
                    generation,
                    subscriptionId.ToString("D"),
                    "notification_poison",
                    timeProvider.GetUtcNow(),
                    cancellationToken);
            }
            catch (ApprovedMailboxSubscriptionMaintenanceLostException)
            {
                // The poison wake belongs to an older mailbox generation.
            }
            return;
        }

        if (!UnifiedWorkQueueMessage.TryParse(message, out var kind, out var identifier))
        {
            throw new InvalidDataException(
                "The unified poison message does not contain one typed canonical durable identifier.");
        }

        await reconcilePoisonedQueueWork.ExecuteAsync(
            kind == UnifiedWorkQueueKind.Intake
                ? PoisonedQueueWorkKind.Intake
                : PoisonedQueueWorkKind.External,
            identifier,
            cancellationToken);
    }
}

/// <summary>
/// When the staff-notification purge last ran. A singleton, because Functions
/// builds the function class afresh for every tick.
/// </summary>
public sealed class StaffNotificationPurgeSchedule(TimeProvider timeProvider)
    : HourlyStepSchedule(timeProvider);

/// <summary>When the abandoned document-upload sweep last ran, as the purge's gate.</summary>
public sealed class DocumentUploadSweepSchedule(TimeProvider timeProvider)
    : HourlyStepSchedule(timeProvider);

/// <summary>When the WhatsApp retention purge last ran, as its gate.</summary>
public sealed class WhatsAppRetentionPurgeSchedule(TimeProvider timeProvider)
    : HourlyStepSchedule(timeProvider);

/// <summary>When WhatsApp chats were last matched to contacts, as its gate.</summary>
public sealed class WhatsAppLinkSuggestionSchedule(TimeProvider timeProvider)
    : HourlyStepSchedule(timeProvider);

/// <summary>
/// The gate of a sweep step that runs about hourly on the minute timer; each
/// step has its own singleton.
/// </summary>
public abstract class HourlyStepSchedule(TimeProvider timeProvider)
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private readonly object _gate = new();
    private DateTimeOffset? _lastStartedUtc;

    /// <summary>True when the step is due, and records it as started.</summary>
    public bool TryStart()
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_lastStartedUtc is { } last && now - last < Interval)
            {
                return false;
            }

            _lastStartedUtc = now;
            return true;
        }
    }
}

public sealed partial class StagedArtifactReconciliationFunction(
    ReconcileStagedArtifacts reconcileStagedArtifacts,
    IDocumentContentCacheCleanup documentContentCacheCleanup,
    ReconcilePendingArtifactCustody reconcilePendingArtifactCustody,
    ISettleFiledCaseReportArtifacts settleFiledCaseReportArtifacts,
    ReconcileGroupedImageIntake reconcileGroupedImageIntake,
    AssociateThreadSiblings associateThreadSiblings,
    ReplayCaseFilings replayCaseFilings,
    IImageIntakeCasePairing imageIntakeCasePairing,
    ITriageCasePairing triageCasePairing,
    ReconcileUnidentifiedDestinations reconcileUnidentifiedDestinations,
    ReconcileAutomaticVehicleLookups reconcileAutomaticVehicleLookups,
    ReconcilePrincipalSubmissions reconcilePrincipalSubmissions,
    PurgeStaffNotifications purgeStaffNotifications,
    StaffNotificationPurgeSchedule staffNotificationPurgeSchedule,
    SweepAbandonedDocumentUploads sweepAbandonedDocumentUploads,
    DocumentUploadSweepSchedule documentUploadSweepSchedule,
    PurgeExpiredWhatsAppData purgeExpiredWhatsAppData,
    WhatsAppRetentionPurgeSchedule whatsAppRetentionPurgeSchedule,
    SuggestWhatsAppContactLinks suggestWhatsAppContactLinks,
    WhatsAppLinkSuggestionSchedule whatsAppLinkSuggestionSchedule,
    AssociateRetainedWhatsAppWithCase associateRetainedWhatsAppWithCase,
    SettleWhatsAppMediaBursts settleWhatsAppMediaBursts,
    FillCasePartiesFromWhatsApp fillCasePartiesFromWhatsApp,
    PrepareDocumentThumbnails prepareDocumentThumbnails,
    RecogniseFiledEstimates recogniseFiledEstimates,
    RetryDeferredOriginalReportRecognition retryDeferredOriginalReportRecognition,
    ReconcileGarageWaits reconcileGarageWaits,
    ReconcileRelaxedRequirements reconcileRelaxedRequirements,
    ILogger<StagedArtifactReconciliationFunction> logger)
{
    /// <summary>
    /// How many Garage authorisation and invoice Audits one run reads at a
    /// time. The sweep runs every minute and each Case is one short transaction.
    /// </summary>
    private const int GarageWaitsPerRun = 25;

    /// <summary>How many Cases a relaxed requirement held one run reads at a time.</summary>
    private const int RelaxedRequirementsPerRun = 25;

    /// <summary>
    /// How many unlinked WhatsApp messages one run reads for a Case. The sweep
    /// runs every minute and resumes where it stopped.
    /// </summary>
    private const int WhatsAppMessagesPerRun = 50;

    /// <summary>How many quiet WhatsApp image bursts one run files.</summary>
    private const int WhatsAppBurstsPerRun = 5;

    /// <summary>How many Cases one run reads for a party a WhatsApp chat's contact can fill.</summary>
    private const int WhatsAppPartyCasesPerRun = 50;

    /// <summary>
    /// How many plain thumbnails one run makes. The sweep runs every minute,
    /// so this is the rate that keeps up with filing; the budget below ends a
    /// run that Box holds up.
    /// </summary>
    private const int ThumbnailsPerRun = 12;

    /// <summary>
    /// The longest the thumbnail sweep may take in one run. The intake work
    /// above has already run; this keeps the timer from being held by Box.
    /// </summary>
    private static readonly TimeSpan ThumbnailBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// How many filed versions one run reads for whether each is an estimate.
    /// Most are answered from their name and type without a read.
    /// </summary>
    private const int EstimateRecognitionsPerRun = 60;

    /// <summary>The longest estimate recognition may take in one run.</summary>
    private static readonly TimeSpan EstimateRecognitionBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The staged objects one about-hourly upload sweep lists: one listing
    /// page, the most Blob storage returns, since a 10 MiB upload is 215.
    /// </summary>
    private const int UploadSweepPageSize = 5000;

    /// <summary>
    /// A step's result line is written only when one of its counters is not zero.
    /// It stays Information while nothing failed, and becomes a Warning the moment
    /// a failure is counted, so a step that fails on every tick shows up in the
    /// default log level; a tick that found nothing writes no line.
    /// </summary>
    private static LogLevel FailureLevel(int failures) =>
        failures > 0 ? LogLevel.Warning : LogLevel.Information;

    private static bool AnyCounted(params ReadOnlySpan<int> counters)
    {
        foreach (var counter in counters)
        {
            if (counter != 0)
            {
                return true;
            }
        }

        return false;
    }

    [Function(nameof(StagedArtifactReconciliationFunction))]
    public async Task RunAsync(
        [TimerTrigger("%IntakeStagedArtifactReconciliationSchedule%", RunOnStartup = false, UseMonitor = false)] TimerInfo timer,
        CancellationToken cancellationToken)
    {
        // Steps 1 to 3 and 5 to 15 each run under RunStepAsync: a step that throws
        // is logged and the steps after it still run, then the tick fails after
        // the last step so the failed request reaches the exception alert.
        var failures = new List<ExceptionDispatchInfo>();

        await RunStepAsync("staged artifacts", async () =>
        {
            var result = await reconcileStagedArtifacts.ExecuteAsync(50, cancellationToken);
            if (AnyCounted(
                result.RecoveredWorkItems,
                result.Completed,
                result.Expired,
                result.Retained,
                result.Orphans,
                result.Unmatched,
                result.UnmatchedKept,
                result.Failures))
            {
                var stagedLevel = FailureLevel(result.Failures);
                LogStagedArtifactReconciliation(
                    logger,
                    stagedLevel,
                    result.RecoveredWorkItems,
                    result.Completed,
                    result.Expired,
                    result.Retained,
                    result.Orphans,
                    result.Unmatched,
                    result.UnmatchedKept,
                    result.Failures);
            }
        }, failures, cancellationToken);

        await RunStepAsync("document cache cleanup", async () =>
        {
            var cache = await documentContentCacheCleanup.ExecuteAsync(50, cancellationToken);
            if (cache.Failures > 0)
            {
                LogDocumentContentCacheCleanupFailure(
                    logger,
                    cache.Failures,
                    cache.Candidates);
            }
        }, failures, cancellationToken);

        await RunStepAsync("pending custody", async () =>
        {
            var pendingArtifacts = await reconcilePendingArtifactCustody.ExecuteAsync(
                50,
                cancellationToken);
            if (pendingArtifacts.Failures > 0)
            {
                LogPendingArtifactCustodyFailure(
                    logger,
                    pendingArtifacts.Failures,
                    pendingArtifacts.Candidates,
                    pendingArtifacts.FirstFailure);
            }
        }, failures, cancellationToken);

        // A generated report whose file was filed after its request ended
        // is recorded as stored, so nobody has to press Generate report
        // again. Same existing timer trigger deliberately; this is not a new
        // schedule. A report that cannot be settled is named here with its
        // cause and the intake steps below still run.
        try
        {
            var settledReportFiles = await settleFiledCaseReportArtifacts.ExecuteAsync(50, cancellationToken);
            if (settledReportFiles > 0)
            {
                LogFiledReportSettlement(logger, settledReportFiles);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogFiledReportSettlementFailed(logger, exception);
        }

        // Recovers a grouped-image straggler that never got a
        // registered Image intake or an Unidentified reference — re-drives
        // its already-completed work item's safe replay branch, and
        // registers Unidentified directly once it has been pending long
        // enough (the poison-path escape). No manual SQL. Runs on the same
        // existing timer trigger deliberately; this is not a new schedule.
        await RunStepAsync("grouped images", async () =>
        {
            var groupedImageResult = await reconcileGroupedImageIntake.ExecuteAsync(50, cancellationToken);
            if (AnyCounted(
                groupedImageResult.Candidates,
                groupedImageResult.Retried,
                groupedImageResult.Escaped,
                groupedImageResult.Failures))
            {
                var groupedLevel = FailureLevel(groupedImageResult.Failures);
                LogGroupedImageIntakeReconciliation(
                    logger,
                    groupedLevel,
                    groupedImageResult.Candidates,
                    groupedImageResult.Retried,
                    groupedImageResult.Escaped,
                    groupedImageResult.Failures);
            }
        }, failures, cancellationToken);

        // Links a No Case Found e-mail whose own mailbox conversation has come
        // to hold a Case since it was processed, within two hours (#1831). It runs before the Case filings so what it links files in
        // the same pass.
        await RunStepAsync("thread siblings", async () =>
        {
            var siblings = await associateThreadSiblings.ExecuteAsync(50, cancellationToken);
            if (siblings.Candidates > 0)
            {
                var siblingsLevel = FailureLevel(siblings.Failures);
                LogThreadSiblingAssociation(
                    logger,
                    siblingsLevel,
                    siblings.Candidates,
                    siblings.Associated,
                    siblings.Failures);
            }
        }, failures, cancellationToken);

        // Files the evidence of a receipt associated with a Case whose filing
        // waited for an editor or failed, calling the filer directly, within
        // the bounded replay window and attempts. Same
        // existing timer trigger deliberately; this is not a new schedule. A
        // result line is logged only when there were candidates.
        await RunStepAsync("case filings", async () =>
        {
            var caseFilings = await replayCaseFilings.ExecuteAsync(50, cancellationToken);
            if (caseFilings.Candidates > 0)
            {
                var caseFilingsLevel = FailureLevel(caseFilings.Failures);
                LogCaseFilingReplay(
                    logger,
                    caseFilingsLevel,
                    caseFilings.Candidates,
                    caseFilings.Filed,
                    caseFilings.Failures,
                    caseFilings.Exhausted);
            }
        }, failures, cancellationToken);

        // Records an original report recognised while an editor held its
        // Case, once the lease has ended (#1981).
        await RunStepAsync("original report recordings", async () =>
        {
            var deferred = await retryDeferredOriginalReportRecognition.ExecuteAsync(50, cancellationToken);
            if (deferred.Candidates > 0)
            {
                var deferredLevel = FailureLevel(deferred.Failures);
                LogDeferredOriginalReportRecognition(
                    logger,
                    deferredLevel,
                    deferred.Candidates,
                    deferred.Settled,
                    deferred.Waiting,
                    deferred.Failures);
            }
        }, failures, cancellationToken);

        await RunStepAsync("image pairing", async () =>
        {
            var pairing = await imageIntakeCasePairing.ReconcileAsync(50, cancellationToken);
            if (AnyCounted(pairing.Candidates, pairing.Merged, pairing.Failures))
            {
                var pairingLevel = FailureLevel(pairing.Failures);
                LogImageIntakePairing(logger, pairingLevel, pairing.Candidates, pairing.Merged, pairing.Failures, pairing.FirstFailure);
            }
        }, failures, cancellationToken);

        await RunStepAsync("Triage pairing", async () =>
        {
            var triagePairing = await triageCasePairing.ReconcileAsync(50, cancellationToken);
            if (AnyCounted(triagePairing.Candidates, triagePairing.Linked, triagePairing.Failures))
            {
                var triageLevel = FailureLevel(triagePairing.Failures);
                LogTriageCasePairing(logger, triageLevel, triagePairing.Candidates, triagePairing.Linked,
                    triagePairing.Failures, triagePairing.FirstFailure);
            }
        }, failures, cancellationToken);

        // Resolves an open Unidentified item whose origin receipt
        // was promoted outside its own processing pass (a sibling group
        // member's registration, a staff action, or a historic stale row) —
        // the product's own reconciliation, never manual SQL. Same existing
        // timer trigger deliberately; this is not a new schedule.
        await RunStepAsync("Unidentified items", async () =>
        {
            var unidentifiedResult = await reconcileUnidentifiedDestinations.ExecuteAsync(50, cancellationToken);
            if (AnyCounted(
                unidentifiedResult.Candidates,
                unidentifiedResult.Resolved,
                unidentifiedResult.Failures))
            {
                var unidentifiedLevel = FailureLevel(unidentifiedResult.Failures);
                LogUnidentifiedDestinationReconciliation(
                    logger,
                    unidentifiedLevel,
                    unidentifiedResult.Candidates,
                    unidentifiedResult.Resolved,
                    unidentifiedResult.Failures);
            }
        }, failures, cancellationToken);

        // Any active case whose current registration has never been
        // looked up gets one automatic vehicle lookup enqueued; the existing
        // dispatch timer and unified work queue carry it from there. Same
        // existing timer trigger deliberately; this is not a new schedule.
        await RunStepAsync("vehicle lookups", async () =>
        {
            var vehicleLookups = await reconcileAutomaticVehicleLookups.ExecuteAsync(50, cancellationToken);
            if (vehicleLookups > 0)
            {
                LogAutomaticVehicleLookups(logger, vehicleLookups);
            }
        }, failures, cancellationToken);

        // Repairs the staged-receipt back-reference and the missing
        // first Accepted history row after a process loss between the
        // Principal API's separate writes. Same existing timer trigger
        // deliberately; this is not a new schedule.
        await RunStepAsync("Principal submissions", async () =>
        {
            var principalSubmissions = await reconcilePrincipalSubmissions.ExecuteAsync(
                50,
                cancellationToken);
            if (AnyCounted(
                principalSubmissions.Candidates,
                principalSubmissions.Repaired,
                principalSubmissions.Failures))
            {
                var principalLevel = FailureLevel(principalSubmissions.Failures);
                LogPrincipalSubmissionReconciliation(
                    logger,
                    principalLevel,
                    principalSubmissions.Candidates,
                    principalSubmissions.Repaired,
                    principalSubmissions.Failures,
                    principalSubmissions.FirstFailure);
            }
        }, failures, cancellationToken);

        // Work Centre D10: personal notifications past their 30-day retention drop
        // off. Reads already filter on the window, so this is housekeeping on the
        // existing sweep, not a new schedule, and it runs about hourly.
        await RunStepAsync("staff-notification purge", async () =>
        {
            if (staffNotificationPurgeSchedule.TryStart())
            {
                var purgedNotifications = await purgeStaffNotifications.ExecuteAsync(cancellationToken);
                if (purgedNotifications > 0)
                {
                    LogStaffNotificationPurge(logger, purgedNotifications);
                }
            }
        }, failures, cancellationToken);

        // A document staged in parts lives 24 hours; each staged
        // object older than that is deleted, one listing page about hourly.
        // Same existing timer trigger deliberately; this is not a new schedule.
        // An idle run logs nothing.
        await RunStepAsync("abandoned document uploads", async () =>
        {
            if (documentUploadSweepSchedule.TryStart())
            {
                var swept = await sweepAbandonedDocumentUploads.ExecuteAsync(
                    UploadSweepPageSize,
                    cancellationToken);
                if (swept.Deleted > 0 || swept.Failures > 0)
                {
                    var sweepLevel = FailureLevel(swept.Failures);
                    LogAbandonedDocumentUploadSweep(
                        logger,
                        sweepLevel,
                        swept.Deleted,
                        swept.Failures);
                }
            }
        }, failures, cancellationToken);

        // WhatsApp messages past the retention days that no Case link and no
        // Image Intake item names are deleted, up to 500 an hour, with the staged
        // files nothing names any more. Same existing timer trigger
        // deliberately; this is not a new schedule. An idle run logs nothing.
        await RunStepAsync("WhatsApp retention purge", async () =>
        {
            if (whatsAppRetentionPurgeSchedule.TryStart())
            {
                var purged = await purgeExpiredWhatsAppData.ExecuteAsync(cancellationToken);
                if (purged.DeletedMessages > 0 || purged.DeletedFiles > 0)
                {
                    LogWhatsAppRetentionPurge(logger, purged.DeletedMessages, purged.DeletedFiles);
                }
            }
        }, failures, cancellationToken);

        // Chats are matched to the contacts their numbers and names point at and
        // offered to staff as Suggested links, up to 500 an hour. Same existing
        // timer trigger deliberately; this is not a new schedule. An idle run
        // logs nothing.
        await RunStepAsync("WhatsApp contact suggestions", async () =>
        {
            if (whatsAppLinkSuggestionSchedule.TryStart())
            {
                var added = await suggestWhatsAppContactLinks.ExecuteAsync(cancellationToken);
                if (added > 0)
                {
                    LogWhatsAppContactSuggestions(logger, added);
                }
            }
        }, failures, cancellationToken);

        // A few retained WhatsApp messages with no Case link are read for the one
        // Case their text and their neighbours point at, and linked to it. Same
        // existing timer trigger deliberately; this is not a new schedule. An
        // idle run logs nothing.
        await RunStepAsync("WhatsApp case association", async () =>
        {
            var associated = await associateRetainedWhatsAppWithCase.ExecuteAsync(
                WhatsAppMessagesPerRun, cancellationToken);
            if (associated.Linked > 0)
            {
                LogWhatsAppCaseAssociation(logger, associated.Linked, associated.Read);
            }
        }, failures, cancellationToken);

        // Images a chat whose files Pegasus wants sent together are filed as one
        // intake submission once they are quiet. Same existing timer trigger
        // deliberately; this is not a new schedule. An idle run logs nothing.
        await RunStepAsync("WhatsApp image bursts", async () =>
        {
            var settled = await settleWhatsAppMediaBursts.ExecuteAsync(WhatsAppBurstsPerRun, cancellationToken);
            if (settled.Bursts > 0)
            {
                LogWhatsAppBursts(logger, settled.Bursts, settled.Images);
            }

            if (settled.Skipped > 0)
            {
                LogWhatsAppImagesSkipped(logger, settled.Skipped);
            }
        }, failures, cancellationToken);

        // A Case's empty Claim Source or Repairer is filled from the confirmed
        // contact of the chats its WhatsApp messages stand linked from. Same
        // existing timer trigger deliberately; this is not a new schedule. An
        // idle run logs nothing.
        await RunStepAsync("WhatsApp party fill", async () =>
        {
            var filled = await fillCasePartiesFromWhatsApp.ExecuteAsync(WhatsAppPartyCasesPerRun, cancellationToken);
            if (filled.Filled > 0)
            {
                LogWhatsAppPartyFill(logger, filled.Filled, filled.Read);
            }
        }, failures, cancellationToken);

        // Plain gallery thumbnails of newly filed photographs, made before
        // the first view. Same existing timer trigger deliberately; this is
        // not a new schedule. It runs last, inside its own time budget, and
        // its failure or timeout is the thumbnail's alone: it is logged, the
        // first view makes the thumbnail instead, and the run still succeeds.
        using var thumbnailBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        thumbnailBudget.CancelAfter(ThumbnailBudget);
        try
        {
            var thumbnails = await prepareDocumentThumbnails.ExecuteAsync(ThumbnailsPerRun, thumbnailBudget.Token);
            if (thumbnails.Candidates > 0)
            {
                var thumbnailLevel = FailureLevel(thumbnails.Failures);
                LogDocumentThumbnailPreparation(
                    logger,
                    thumbnailLevel,
                    thumbnails.Candidates,
                    thumbnails.Prepared,
                    thumbnails.Unrenderable,
                    thumbnails.Failures,
                    thumbnails.FirstFailure);
            }
        }
        catch (OperationCanceledException) when (thumbnailBudget.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            // The budget ended the run: the rest wait for the next minute.
            LogDocumentThumbnailBudgetEnded(logger, (int)ThumbnailBudget.TotalSeconds);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogDocumentThumbnailPreparationFailed(logger, exception);
        }

        // Each newly filed Case file is read once for whether it is an
        // estimate, so its Files row offers Import as repair spec only when
        // the import would read it. Same existing timer trigger, in its own
        // time budget; a failure is logged and the next run carries on.
        using var recognitionBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        recognitionBudget.CancelAfter(EstimateRecognitionBudget);
        try
        {
            var recognised = await recogniseFiledEstimates.ExecuteAsync(
                EstimateRecognitionsPerRun, recognitionBudget.Token);
            if (recognised.Candidates > 0)
            {
                var recognitionLevel = FailureLevel(recognised.Failures);
                LogEstimateRecognition(
                    logger,
                    recognitionLevel,
                    recognised.Candidates,
                    recognised.Estimates,
                    recognised.NotEstimates,
                    recognised.Failures,
                    recognised.FirstFailure);
            }
        }
        catch (OperationCanceledException) when (recognitionBudget.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            // The budget ended the run: the rest wait for the next minute.
            LogEstimateRecognitionBudgetEnded(logger, (int)EstimateRecognitionBudget.TotalSeconds);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogEstimateRecognitionFailed(logger, exception);
        }

        // A Garage authorisation and invoice Audit moves on once a file has
        // ended its wait: into Review when its External estimate is
        // confirmed, off its automatic hold and back to With Engineer when its
        // Repair invoice is. One owner for every route the file arrives by.
        await RunStepAsync(
            "garage wait reconciliation",
            () => reconcileGarageWaits.ExecuteAsync(GarageWaitsPerRun, cancellationToken),
            failures,
            cancellationToken);

        // A Not ready Case that a Workflow configuration save left with
        // nothing missing moves into Review.
        await RunStepAsync(
            "relaxed requirement reconciliation",
            () => reconcileRelaxedRequirements.ExecuteAsync(RelaxedRequirementsPerRun, cancellationToken),
            failures,
            cancellationToken);

        if (failures.Count == 1)
        {
            failures[0].Throw();
        }

        if (failures.Count > 1)
        {
            throw new AggregateException(
                "More than one step of the staged-artifact reconciliation failed.",
                failures.Select(failure => failure.SourceException));
        }
    }

    /// <summary>
    /// Runs one step so that its failure is logged and kept, and the steps after
    /// it still run. Host shutdown is not a step failure: it propagates.
    /// </summary>
    private async Task RunStepAsync(
        string step,
        Func<Task> work,
        List<ExceptionDispatchInfo> failures,
        CancellationToken cancellationToken)
    {
        try
        {
            await work();
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogReconciliationStepFailed(logger, exception, step);
            failures.Add(ExceptionDispatchInfo.Capture(exception));
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "The {Step} step failed; the invocation fails after the other steps have run.")]
    private static partial void LogReconciliationStepFailed(
        ILogger logger,
        Exception exception,
        string step);

    [LoggerMessage(
        Message = "Recognised filed estimates: {Candidates} candidates, {Estimates} estimates, {NotEstimates} not estimates, {Failures} failures. First failure: {FirstFailure}")]
    private static partial void LogEstimateRecognition(
        ILogger logger, LogLevel level, int candidates, int estimates, int notEstimates, int failures, string? firstFailure);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Recognising filed estimates failed; the next sweep tries again.")]
    private static partial void LogEstimateRecognitionFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Estimate recognition used its {BudgetSeconds} second budget; the next sweep carries on.")]
    private static partial void LogEstimateRecognitionBudgetEnded(ILogger logger, int budgetSeconds);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Document thumbnail preparation used its {BudgetSeconds} second budget; the next sweep carries on.")]
    private static partial void LogDocumentThumbnailBudgetEnded(ILogger logger, int budgetSeconds);

    [LoggerMessage(
        Message = "Prepared document thumbnails: {Candidates} candidates, {Prepared} prepared, {Unrenderable} not renderable, {Failures} failures. First failure: {FirstFailure}")]
    private static partial void LogDocumentThumbnailPreparation(
        ILogger logger, LogLevel level, int candidates, int prepared, int unrenderable, int failures, string? firstFailure);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Preparing document thumbnails failed; the next sweep tries again.")]
    private static partial void LogDocumentThumbnailPreparationFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Enqueued {Enqueued} automatic vehicle lookups.")]
    private static partial void LogAutomaticVehicleLookups(ILogger logger, int enqueued);

    [LoggerMessage(
        Message = "Reconciled registered image pairing: {Candidates} candidates, {Merged} merged, {Failures} failures. First failure: {FirstFailure}")]
    private static partial void LogImageIntakePairing(
        ILogger logger, LogLevel level, int candidates, int merged, int failures, string? firstFailure);

    [LoggerMessage(
        Message = "Reconciled Triage pairing: {Candidates} candidates, {Linked} linked, {Failures} failures. First failure: {FirstFailure}")]
    private static partial void LogTriageCasePairing(
        ILogger logger, LogLevel level, int candidates, int linked, int failures, string? firstFailure);

    [LoggerMessage(
        Message = "Reconciled staged intake artifacts: {RecoveredWorkItems} work items recovered, {Completed} completed and deleted, {Expired} expired and deleted, {Retained} retained, {Orphans} orphaned, {Unmatched} unmatched ({UnmatchedKept} kept), and {Failures} failures.")]
    private static partial void LogStagedArtifactReconciliation(
        ILogger logger,
        LogLevel level,
        int recoveredWorkItems,
        int completed,
        int expired,
        int retained,
        int orphans,
        int unmatched,
        int unmatchedKept,
        int failures);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Document content cache cleanup failed for {FailureCount} of {CandidateCount} candidates.")]
    private static partial void LogDocumentContentCacheCleanupFailure(
        ILogger logger,
        int failureCount,
        int candidateCount);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Pending artifact custody recovery failed for {FailureCount} of {CandidateCount} candidates. First failure: {FirstFailure}")]
    private static partial void LogPendingArtifactCustodyFailure(
        ILogger logger,
        int failureCount,
        int candidateCount,
        string? firstFailure);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Settled {Settled} generated report files filed after their request ended.")]
    private static partial void LogFiledReportSettlement(ILogger logger, int settled);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Settling generated report files failed; the next sweep tries again.")]
    private static partial void LogFiledReportSettlementFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        Message = "Reconciled grouped image intake stragglers: {Candidates} candidates, {Retried} retried, {Escaped} escaped to Unidentified, {Failures} failures.")]
    private static partial void LogGroupedImageIntakeReconciliation(
        ILogger logger,
        LogLevel level,
        int candidates,
        int retried,
        int escaped,
        int failures);

    [LoggerMessage(
        Message = "Thread siblings: {Candidates} candidates, {Associated} associated, {Failures} failures.")]
    private static partial void LogThreadSiblingAssociation(
        ILogger logger,
        LogLevel level,
        int candidates,
        int associated,
        int failures);

    [LoggerMessage(
        Message = "Deferred original report recordings: {Candidates} candidates, {Settled} settled, {Waiting} still waiting for the editor, {Failures} failures.")]
    private static partial void LogDeferredOriginalReportRecognition(
        ILogger logger,
        LogLevel level,
        int candidates,
        int settled,
        int waiting,
        int failures);

    [LoggerMessage(
        Message = "Replayed Case filings: {Candidates} candidates, {Filed} filed, {Failures} failures, {Exhausted} exhausted.")]
    private static partial void LogCaseFilingReplay(
        ILogger logger,
        LogLevel level,
        int candidates,
        int filed,
        int failures,
        int exhausted);

    [LoggerMessage(
        Message = "Reconciled Unidentified destinations: {Candidates} candidates, {Resolved} resolved, {Failures} failures.")]
    private static partial void LogUnidentifiedDestinationReconciliation(
        ILogger logger,
        LogLevel level,
        int candidates,
        int resolved,
        int failures);

    // The cause travels with the count. The sweep swallows every recoverable
    // failure, and a count alone cannot tell a denied permission from a
    // dropped connection -- a distinction no local run can make for us,
    // because tests run full-privilege and the deployed roles do not.
    [LoggerMessage(
        Message = "Reconciled principal submission accepts: {Candidates} candidates, {Repaired} repaired, {Failures} failures. First failure: {FirstFailure}")]
    private static partial void LogPrincipalSubmissionReconciliation(
        ILogger logger,
        LogLevel level,
        int candidates,
        int repaired,
        int failures,
        string? firstFailure);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Purged {Purged} staff notifications past retention.")]
    private static partial void LogStaffNotificationPurge(ILogger logger, int purged);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Purged {Messages} WhatsApp messages and {Files} staged files past retention.")]
    private static partial void LogWhatsAppRetentionPurge(ILogger logger, int messages, int files);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Linked {Linked} of {Read} WhatsApp messages to Cases.")]
    private static partial void LogWhatsAppCaseAssociation(ILogger logger, int linked, int read);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Filed {Bursts} WhatsApp image bursts of {Images} images.")]
    private static partial void LogWhatsAppBursts(ILogger logger, int bursts, int images);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Filled {Filled} Case parties from WhatsApp chat contacts across {Read} Cases.")]
    private static partial void LogWhatsAppPartyFill(ILogger logger, int filled, int read);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Set aside {Images} WhatsApp images that cannot be filed: no readable file, a file too large, or a burst whose earlier submission no longer matches.")]
    private static partial void LogWhatsAppImagesSkipped(ILogger logger, int images);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Suggested {Links} WhatsApp chat links to contacts.")]
    private static partial void LogWhatsAppContactSuggestions(ILogger logger, int links);

    [LoggerMessage(
        Message = "Swept abandoned document uploads: {Deleted} staged objects deleted, {Failures} failures.")]
    private static partial void LogAbandonedDocumentUploadSweep(
        ILogger logger, LogLevel level, int deleted, int failures);
}
