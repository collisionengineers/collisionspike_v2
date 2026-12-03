using System.Globalization;
using Pegasus.Core.Assessment;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake.Unidentified;
using Pegasus.Core.Notifications;
using Pegasus.Core.Workflow;

namespace Pegasus.Core.AiWork;

/// <summary>
/// Policy for the AI job ledger. Staff and the Automation Actor create any
/// kind, and both cancel and confirm (a job is how an external agent
/// picks up work, so creating one is casework). The Automation Actor is the
/// only actor that takes, progresses, completes, fails or releases. A Taken
/// job whose lease has lapsed reads as
/// Queued regardless of the job's own expiry (taken jobs expire
/// back to Queued), and a Queued job past its own expiry reads as Expired,
/// so no timer is needed for either rule.
/// </summary>
public static class AiJobPolicy
{
    public const int MaximumInstructionLength = 500;
    public const int MaximumReasonLength = 500;
    public const int MaximumProgressNoteLength = 500;
    public const int MaximumResultReferenceLength = 200;
    public const int MaximumResultTextLength = 4000;
    public const int MaximumSubjectReferenceLength = 40;
    public const string QueueSubjectReference = "unidentified-queue";
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan DefaultExpiry = TimeSpan.FromHours(24);

    public static AiJobSubjectKind SubjectKindFor(AiJobKind kind) => kind switch
    {
        AiJobKind.Estimate or AiJobKind.QueryResponse or AiJobKind.MarketResearch =>
            AiJobSubjectKind.Case,
        AiJobKind.UnidentifiedResolution => AiJobSubjectKind.Unidentified,
        AiJobKind.UnidentifiedQueuePass => AiJobSubjectKind.Queue,
        _ => throw new ArgumentException("The AI job kind is not recognized.", nameof(kind))
    };

    public static AiJobResultKind ResultKindFor(AiJobKind kind) => kind switch
    {
        AiJobKind.Estimate => AiJobResultKind.Estimate,
        AiJobKind.UnidentifiedResolution or AiJobKind.UnidentifiedQueuePass =>
            AiJobResultKind.ProposedResolution,
        AiJobKind.QueryResponse => AiJobResultKind.DraftReply,
        AiJobKind.MarketResearch => AiJobResultKind.MarketResearch,
        _ => throw new ArgumentException("The AI job kind is not recognized.", nameof(kind))
    };

    /// <summary>
    /// The state a reader sees: a lapsed lease returns the job to the queue
    /// and an untaken job past its expiry is expired, before any row is
    /// touched.
    /// </summary>
    public static AiJobState EffectiveState(
        AiJobState persisted,
        DateTimeOffset expiresAtUtc,
        DateTimeOffset? leaseExpiresAtUtc,
        DateTimeOffset now) => persisted switch
    {
        AiJobState.Taken when leaseExpiresAtUtc is { } lease && lease <= now => AiJobState.Queued,
        AiJobState.Queued when expiresAtUtc <= now => AiJobState.Expired,
        _ => persisted
    };

    /// <summary>The state a reader sees for <paramref name="job"/> as of <paramref name="now"/>.</summary>
    public static AiJobState EffectiveState(AiJobRecord job, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(job);
        return EffectiveState(job.State, job.ExpiresAtUtc, job.LeaseExpiresAtUtc, now);
    }

    public static bool IsLegalTransition(AiJobState from, AiJobState to) =>
        (from, to) switch
        {
            (AiJobState.Queued, AiJobState.Taken) => true,
            (AiJobState.Queued, AiJobState.Cancelled) => true,
            (AiJobState.Queued, AiJobState.Expired) => true,
            (AiJobState.Taken, AiJobState.Taken) => true,
            (AiJobState.Taken, AiJobState.Queued) => true,
            (AiJobState.Taken, AiJobState.DraftReady) => true,
            (AiJobState.Taken, AiJobState.Failed) => true,
            (AiJobState.Taken, AiJobState.Cancelled) => true,
            (AiJobState.DraftReady, AiJobState.Completed) => true,
            (AiJobState.DraftReady, AiJobState.Cancelled) => true,
            _ => false
        };

    /// <summary>
    /// A Market Research job goes Taken → Completed once its files
    /// are retained, with no Draft ready step. Only a live claim completes.
    /// </summary>
    public static bool IsLegalMarketResearchCompletion(AiJobState effectiveState) =>
        effectiveState == AiJobState.Taken;

    /// <summary>
    /// A submission of market research from Pegasus Desktop completes the
    /// request waiting on its Case, whether a client has taken it or not.
    /// It is the one way a queued job is
    /// completed, and no transition a client asks for reaches it.
    /// </summary>
    public static bool IsAnsweredByMarketResearchSubmission(AiJobKind kind, AiJobState effectiveState) =>
        kind == AiJobKind.MarketResearch
        && effectiveState is AiJobState.Queued or AiJobState.Taken;

    public static void ValidateNew(NewAiJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!Enum.IsDefined(job.Kind))
        {
            throw new ArgumentException("The AI job kind is not recognized.", nameof(job));
        }
        if (job.SubjectKind != SubjectKindFor(job.Kind))
        {
            throw new ArgumentException("The AI job subject does not match its kind.", nameof(job));
        }
        if (job.SubjectKind != AiJobSubjectKind.Queue && (job.SubjectId is null || job.SubjectId == Guid.Empty))
        {
            throw new ArgumentException("A subject identifier is required.", nameof(job));
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(job.SubjectReference);
        if (job.SubjectReference.Length > MaximumSubjectReferenceLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(job),
                $"The subject reference cannot exceed {MaximumSubjectReferenceLength} characters.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(job.Instruction);
        if (job.Instruction.Trim().Length > MaximumInstructionLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(job),
                $"The instruction cannot exceed {MaximumInstructionLength} characters.");
        }
        if (job.Kind == AiJobKind.Estimate)
        {
            if (job.TargetPercentOfEngineerValue is { } target && target is < 0 or > 80)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(job),
                    "The target must be between 0 and 80 percent of the Engineer's Value.");
            }
            if (job.EngineerValueAtSend is not > 0)
            {
                throw new InvalidOperationException(
                    "An estimate job needs an Engineer's Value on the case.");
            }
        }
        if (job.Expiry <= TimeSpan.Zero || job.Expiry > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(
                nameof(job),
                "The job expiry must be between one second and seven days.");
        }
        StaffAuthorization.Require(job.Actor, StaffAccessRight.PerformCasework);
        ValidateOperationKey(job.OperationKey);
    }

    /// <summary>
    /// Whether the actor works AI jobs as a client: the Automation Actor, or a
    /// member of staff through their connector. A member of staff in Pegasus
    /// or Pegasus Desktop does not.
    /// </summary>
    public static bool IsClient(ActionActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return actor.Kind == ActorKind.Automation || actor.ViaConnector;
    }

    public static void ValidateTransition(AiJobTransition transition)
    {
        ArgumentNullException.ThrowIfNull(transition);
        if (transition.JobId == Guid.Empty)
        {
            throw new ArgumentException("A job identifier is required.", nameof(transition));
        }
        if (transition.ExpectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(transition),
                "The expected job version cannot be negative.");
        }
        StaffAuthorization.Require(transition.Actor, StaffAccessRight.PerformCasework);
        ValidateOperationKey(transition.OperationKey);
        if (!Enum.IsDefined(transition.TargetState))
        {
            throw new ArgumentException("The job transition target is invalid.", nameof(transition));
        }
        switch (transition.TargetState)
        {
            case AiJobState.Taken when transition.LeaseExpiresAtUtc is null:
                throw new ArgumentException("A claim carries a lease expiry.", nameof(transition));
            case AiJobState.Taken or AiJobState.Queued or AiJobState.DraftReady or AiJobState.Failed
                when !IsClient(transition.Actor):
                throw new InvalidOperationException(
                    "Only an Automation client takes, releases, progresses, completes or fails an AI job.");
            case AiJobState.Failed or AiJobState.Cancelled
                when IsClient(transition.Actor)
                    && string.IsNullOrWhiteSpace(transition.Reason):
                throw new ArgumentException(
                    $"Marking an AI job {transition.TargetState} requires a reason.",
                    nameof(transition));
            case AiJobState.Taken when transition.ProgressNote is { } note && string.IsNullOrWhiteSpace(note):
                throw new ArgumentException("A progress report carries a note.", nameof(transition));
            case AiJobState.DraftReady when transition.Result is null:
                throw new ArgumentException("A Draft ready job names its result.", nameof(transition));
        }
        if (transition.Reason is { Length: > MaximumReasonLength })
        {
            throw new ArgumentOutOfRangeException(
                nameof(transition),
                $"A job reason cannot exceed {MaximumReasonLength} characters.");
        }
        if (transition.ProgressNote is { Length: > MaximumProgressNoteLength })
        {
            throw new ArgumentOutOfRangeException(
                nameof(transition),
                $"A progress note cannot exceed {MaximumProgressNoteLength} characters.");
        }
        if (transition.Result is { } result)
        {
            ValidateResult(result);
        }
    }

    public static void ValidateResult(AiJobResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!Enum.IsDefined(result.Kind))
        {
            throw new ArgumentException("The job result kind is not recognized.", nameof(result));
        }
        if (string.IsNullOrWhiteSpace(result.Reference) && string.IsNullOrWhiteSpace(result.Text))
        {
            throw new ArgumentException(
                "A job result names a reference, carries text, or both.",
                nameof(result));
        }
        if (result.Reference is { Length: > MaximumResultReferenceLength })
        {
            throw new ArgumentOutOfRangeException(
                nameof(result),
                $"A result reference cannot exceed {MaximumResultReferenceLength} characters.");
        }
        if (result.Text is { Length: > MaximumResultTextLength })
        {
            throw new ArgumentOutOfRangeException(
                nameof(result),
                $"Result text cannot exceed {MaximumResultTextLength} characters.");
        }
    }

    /// <summary>
    /// What one Unidentified-resolution job is asked to do. This
    /// kind takes "the U reference only" as its input, so the direction is fixed
    /// rather than typed: it is the job's payload, never operator copy.
    /// </summary>
    public const string UnidentifiedResolutionInstruction =
        "Propose a destination for this Unidentified item and give the reason.";

    /// <summary>
    /// A Query response job answers a retained post-report query that is
    /// linked to its Case; any other message is not its source.
    /// </summary>
    public static bool IsQueryResponseSource(Intake.RetainedMailDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        return detail.Summary.CaseId is not null
            && detail.Summary.Query is { IsOpen: true };
    }

    /// <summary>
    /// The retained message a Query response job answers: the message id
    /// Pegasus wrote as its instruction when the job was started, which no
    /// client changes. Null for any other kind or when the instruction is not
    /// a message id; what a client names as its result never stands in.
    /// </summary>
    public static Guid? QueryResponseMessageId(AiJobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Kind == AiJobKind.QueryResponse
            && Guid.TryParse(job.Instruction, out var messageId)
            && messageId != Guid.Empty
                ? messageId
                : null;
    }

    /// <summary>
    /// The live Query response job for one retained message among a Case's
    /// jobs: the newest one that is Queued, Taken or Draft ready as of
    /// <paramref name="now"/>. Null when none is live, so the message offers
    /// **Draft reply with AI** again.
    /// </summary>
    public static AiJobRecord? QueryResponseJobFor(
        IEnumerable<AiJobRecord> jobs,
        Guid messageId,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs
            .Where(job => QueryResponseMessageId(job) == messageId)
            .Where(job => EffectiveState(job, now)
                is AiJobState.Queued or AiJobState.Taken or AiJobState.DraftReady)
            .OrderByDescending(job => job.CreatedAtUtc)
            .ThenByDescending(job => job.JobId)
            .FirstOrDefault();
    }

    /// <summary>
    /// Whether <paramref name="job"/> is the Query response job answering
    /// <paramref name="messageId"/> on <paramref name="caseId"/>, whatever its
    /// state.
    /// </summary>
    public static bool IsQueryResponseFor(AiJobRecord job, Guid messageId, Guid caseId)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Kind == AiJobKind.QueryResponse
            && job.SubjectKind == AiJobSubjectKind.Case
            && job.SubjectId == caseId
            && QueryResponseMessageId(job) == messageId;
    }

    /// <summary>
    /// Whether <paramref name="job"/> is, as of <paramref name="now"/>, a
    /// Draft ready reply to <paramref name="messageId"/> on
    /// <paramref name="caseId"/> with text to offer the composer (a
    /// drafted reply is text offered to the composer). A job with no text, on
    /// another Case or for another message prefills nothing.
    /// </summary>
    public static bool IsDraftReplyFor(AiJobRecord job, Guid messageId, Guid caseId, DateTimeOffset now) =>
        IsQueryResponseFor(job, messageId, caseId)
        && EffectiveState(job, now) == AiJobState.DraftReady
        && !string.IsNullOrWhiteSpace(job.ResultText);

    /// <summary>The instruction an Estimate job carries when its caller gives no direction.</summary>
    public static string DefaultEstimateInstruction(string caseReference) =>
        $"Draft an estimate for case {caseReference}.";

    public static bool IsEligibleEstimateCaseState(CaseLifecycleState state) =>
        state is CaseLifecycleState.ReportPreparation or CaseLifecycleState.ReportSent;

    /// <summary>
    /// A Query response needs the Case's report sent: the Case is Report sent.
    /// </summary>
    public static bool IsEligibleQueryResponse(CaseWorkflowRecord workflow) =>
        Lifecycle.CaseLifecycleRules.ReportIsSent(workflow);

    /// <summary>
    /// A Draft ready Query response or queue pass is completed by hand
    /// (Work Centre **Complete job**, or the Automation Actor's confirm); an
    /// Estimate and an Unidentified resolution close through their record's
    /// own act.
    /// </summary>
    public static bool CompletesByHand(AiJobRecord job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.State == AiJobState.DraftReady
            && job.Kind is AiJobKind.QueryResponse or AiJobKind.UnidentifiedQueuePass;
    }

    private static void ValidateOperationKey(string operationKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        if (operationKey.Length > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(operationKey),
                "The operation key cannot exceed 100 characters.");
        }
    }
}

/// <summary>
/// Resolves the subject the caller names, checks the kind's precondition
/// against the current record, and queues the job. The Administrator
/// Send to AI switch refuses new jobs immediately.
/// </summary>
public sealed class CreateAiJob(
    IAiJobStore store,
    ISendToAiControl control,
    ICaseWorkflowQueries workflow,
    ICaseAssessmentStore assessment,
    IUnidentifiedStore unidentified) : ICreateAiJob
{
    public async Task<AiJobRecord> ExecuteAsync(
        CreateAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Enum.IsDefined(command.Kind))
        {
            throw new ArgumentException("The AI job kind is not recognized.", nameof(command));
        }
        if (!await control.IsEnabledAsync(cancellationToken))
        {
            throw new InvalidOperationException("AI work is disabled by an Administrator.");
        }

        var job = command.Kind switch
        {
            AiJobKind.Estimate => await ForEstimateAsync(command, cancellationToken),
            AiJobKind.MarketResearch => await ForMarketResearchAsync(command, cancellationToken),
            AiJobKind.QueryResponse => await ForQueryResponseAsync(command, cancellationToken),
            AiJobKind.UnidentifiedResolution => await ForUnidentifiedAsync(command, cancellationToken),
            _ => new NewAiJob(
                AiJobKind.UnidentifiedQueuePass,
                AiJobSubjectKind.Queue,
                null,
                AiJobPolicy.QueueSubjectReference,
                command.Instruction,
                null,
                null,
                command.Actor,
                command.OperationKey,
                AiJobPolicy.DefaultExpiry)
        };
        return await store.CreateAsync(job, cancellationToken);
    }

    private async Task<NewAiJob> ForEstimateAsync(
        CreateAiJobCommand command,
        CancellationToken cancellationToken)
    {
        var record = await RequireCaseAsync(command, cancellationToken);
        if (!AiJobPolicy.IsEligibleEstimateCaseState(record.State))
        {
            throw new InvalidOperationException(
                "An estimate job needs a case that is With Engineer.");
        }

        var projection = await assessment.GetAsync(record.CaseId, Cases.CaseWorkSelector.Current, cancellationToken);
        var engineerValue = projection?.Field(AssessmentVocabulary.ValueEngineer);
        decimal? valueAtSend = engineerValue is not null
            && decimal.TryParse(
                engineerValue.Value,
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var parsed)
            ? parsed
            : null;
        return new(
            AiJobKind.Estimate,
            AiJobSubjectKind.Case,
            record.CaseId,
            record.Identity.Reference,
            string.IsNullOrWhiteSpace(command.Instruction)
                ? AiJobPolicy.DefaultEstimateInstruction(record.Identity.Reference)
                : command.Instruction,
            command.TargetPercentOfEngineerValue,
            valueAtSend,
            command.Actor,
            command.OperationKey,
            AiJobPolicy.DefaultExpiry);
    }

    private async Task<NewAiJob> ForQueryResponseAsync(
        CreateAiJobCommand command,
        CancellationToken cancellationToken)
    {
        var record = await RequireCaseAsync(command, cancellationToken);
        if (!AiJobPolicy.IsEligibleQueryResponse(record))
        {
            throw new InvalidOperationException(
                "A query response job needs a case in post-report work.");
        }

        return new(
            AiJobKind.QueryResponse,
            AiJobSubjectKind.Case,
            record.CaseId,
            record.Identity.Reference,
            command.Instruction,
            null,
            null,
            command.Actor,
            command.OperationKey,
            AiJobPolicy.DefaultExpiry);
    }

    private async Task<NewAiJob> ForMarketResearchAsync(
        CreateAiJobCommand command,
        CancellationToken cancellationToken)
    {
        var record = await RequireCaseAsync(command, cancellationToken);
        if (!AiJobPolicy.IsEligibleEstimateCaseState(record.State))
        {
            throw new InvalidOperationException(
                "A market research job needs a case that is With Engineer.");
        }

        return new(
            AiJobKind.MarketResearch,
            AiJobSubjectKind.Case,
            record.CaseId,
            record.Identity.Reference,
            command.Instruction,
            null,
            null,
            command.Actor,
            command.OperationKey,
            AiJobPolicy.DefaultExpiry);
    }

    private async Task<NewAiJob> ForUnidentifiedAsync(
        CreateAiJobCommand command,
        CancellationToken cancellationToken)
    {
        var item = command.SubjectId is { } id && id != Guid.Empty
            ? await unidentified.GetAsync(id, cancellationToken)
            : !string.IsNullOrWhiteSpace(command.SubjectReference)
                ? await unidentified.GetByReferenceAsync(command.SubjectReference.Trim(), cancellationToken)
                : null;
        if (item is null)
        {
            throw new KeyNotFoundException("The Unidentified item was not found.");
        }
        if (item.State != UnidentifiedState.Open)
        {
            throw new InvalidOperationException(
                "An Unidentified resolution job needs an open Unidentified item.");
        }

        return new(
            AiJobKind.UnidentifiedResolution,
            AiJobSubjectKind.Unidentified,
            item.Id,
            item.Reference,
            command.Instruction,
            null,
            null,
            command.Actor,
            command.OperationKey,
            AiJobPolicy.DefaultExpiry);
    }

    private async Task<CaseWorkflowRecord> RequireCaseAsync(
        CreateAiJobCommand command,
        CancellationToken cancellationToken)
    {
        if (command.SubjectId is not { } caseId || caseId == Guid.Empty)
        {
            throw new ArgumentException("A case identifier is required.", nameof(command));
        }

        return await workflow.GetAsync(caseId, cancellationToken)
            ?? throw new KeyNotFoundException("The case was not found.");
    }
}

/// <summary>
/// The Automation client's lifecycle over one job. Claims and progress are
/// refused while the Administrator switch is off; finishing a job already
/// held (complete, fail, release) stays permitted so held work is never
/// stranded. Every call is optimistic on the version the client last read.
/// </summary>
public sealed class WorkAiJob(
    IAiJobStore store,
    ISendToAiControl control,
    TimeProvider timeProvider,
    ICaseStaffNotifier? caseNotifier = null) : IWorkAiJob
{
    public async Task<AiJobRecord> TakeAsync(
        TakeAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        await RequireEnabledAsync(cancellationToken);
        return await store.TransitionAsync(
            new(
                command.JobId,
                command.ExpectedVersion,
                AiJobState.Taken,
                command.Actor,
                command.OperationKey,
                LeaseExpiresAtUtc: timeProvider.GetUtcNow() + AiJobPolicy.LeaseDuration),
            cancellationToken);
    }

    public Task<AiJobRecord> ReleaseAsync(
        ReleaseAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return store.TransitionAsync(
            new(
                command.JobId,
                command.ExpectedVersion,
                AiJobState.Queued,
                command.Actor,
                command.OperationKey,
                command.Reason),
            cancellationToken);
    }

    public async Task<AiJobRecord> ReportProgressAsync(
        ReportAiJobProgressCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        await RequireEnabledAsync(cancellationToken);
        return await store.TransitionAsync(
            new(
                command.JobId,
                command.ExpectedVersion,
                AiJobState.Taken,
                command.Actor,
                command.OperationKey,
                ProgressNote: command.ProgressNote,
                LeaseExpiresAtUtc: timeProvider.GetUtcNow() + AiJobPolicy.LeaseDuration),
            cancellationToken);
    }

    public async Task<AiJobRecord> CompleteAsync(
        CompleteAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var job = await store.GetAsync(command.JobId, cancellationToken);
        if (job?.Kind == AiJobKind.MarketResearch)
        {
            throw new InvalidOperationException(
                "A MarketResearch job requires the typed market research completion contract.");
        }

        var draftReady = await store.TransitionAsync(
            new(
                command.JobId,
                command.ExpectedVersion,
                AiJobState.DraftReady,
                command.Actor,
                command.OperationKey,
                Result: command.Result),
            cancellationToken);
        // Work Centre D10 cause 1: a draft is ready for a person. The transition is
        // idempotent per operation key, so a replay leaves the job's version where it
        // was and raises nothing twice.
        if (caseNotifier is not null && draftReady.Version == job?.Version + 1)
        {
            await caseNotifier.NotifyAiDraftReadyAsync(draftReady, cancellationToken);
        }

        return draftReady;
    }

    public Task<AiJobRecord> FailAsync(
        FailAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return store.TransitionAsync(
            new(
                command.JobId,
                command.ExpectedVersion,
                AiJobState.Failed,
                command.Actor,
                command.OperationKey,
                command.Reason),
            cancellationToken);
    }

    private async Task RequireEnabledAsync(CancellationToken cancellationToken)
    {
        if (!await control.IsEnabledAsync(cancellationToken))
        {
            throw new InvalidOperationException("AI work is disabled by an Administrator.");
        }
    }
}

public sealed class CancelAiJob(IAiJobStore store)
{
    public Task<AiJobRecord> ExecuteAsync(
        CancelAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return store.TransitionAsync(
            new(
                command.JobId,
                command.ExpectedVersion,
                AiJobState.Cancelled,
                command.Actor,
                command.OperationKey,
                command.Reason),
            cancellationToken);
    }
}

public sealed class ConfirmAiJob(IAiJobStore store) : IConfirmAiJob
{
    public const string NotConfirmedByHand =
        "Only a Draft ready QueryResponse or UnidentifiedQueuePass job is confirmed by hand.";

    /// <summary>
    /// The Work Centre's Complete job and the Automation Actor's Confirm close
    /// only a job that completes by hand; the others complete through their
    /// record's own act.
    /// </summary>
    public async Task<AiJobRecord> ExecuteByHandAsync(
        ConfirmAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var job = await store.GetAsync(command.JobId, cancellationToken);
        if (job is null || !AiJobPolicy.CompletesByHand(job))
        {
            throw new InvalidOperationException(NotConfirmedByHand);
        }

        return await ExecuteAsync(command, cancellationToken);
    }

    public Task<AiJobRecord> ExecuteAsync(
        ConfirmAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return store.TransitionAsync(
            new(
                command.JobId,
                command.ExpectedVersion,
                AiJobState.Completed,
                command.Actor,
                command.OperationKey),
            cancellationToken);
    }
}

public sealed class CompleteMarketResearchAiJob(
    IMarketResearchAiJobCompletionStore store) : ICompleteMarketResearchAiJob
{
    public Task<MarketResearchAiJobCompletion> ExecuteAsync(
        CompleteMarketResearchAiJobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.JobId == Guid.Empty || command.CaseId == Guid.Empty)
        {
            throw new ArgumentException("Job and case identifiers are required.", nameof(command));
        }
        if (command.ExpectedJobVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "The expected job version cannot be negative.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(command.OperationKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.FileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.MediaType);
        if (command.Content.IsEmpty)
        {
            throw new ArgumentException("Document content is required.", nameof(command));
        }

        StaffAuthorization.Require(command.Actor, StaffAccessRight.PerformCasework);
        if (!AiJobPolicy.IsClient(command.Actor))
        {
            throw new InvalidOperationException(
                "Only an Automation client completes market research jobs.");
        }
        ValuationPolicy.ValidateMarketResearch(new(
            ValuationSource.AiMarketResearch,
            command.RecordedDate,
            command.RecordedTime,
            command.Mileage,
            command.RetailValue,
            null));
        AiJobPolicy.ValidateTransition(new(
            command.JobId,
            command.ExpectedJobVersion,
            AiJobState.Completed,
            command.Actor,
            command.OperationKey));
        return store.CompleteAsync(command, cancellationToken);
    }
}

/// <summary>
/// A page of the Automation client's AI job ledger: every queued job and the
/// jobs <see cref="GrantId"/> holds. <see cref="Cursor"/> null starts from the
/// first page; <see cref="Limit"/> null takes <see cref="CursorPaging.DefaultLimit"/>.
/// </summary>
public sealed record ListOpenAiJobsByCursorQuery(
    ActionActor Actor,
    string GrantId,
    AiJobKind? Kind,
    string? Cursor = null,
    int? Limit = null);

/// <summary>
/// The keyset-paged open AI job list, oldest first. The scope binds a cursor
/// to the actor, the kind filter and the order; its query name is the MCP
/// tool's, which issued the cursors before this class did, so a cursor issued
/// earlier still decodes.
/// </summary>
public sealed class ListOpenAiJobsByCursor(IAiJobQueries queries, ICursorProtector protector)
{
    private const string QueryName = "pegasus_ai_job_list";
    private const string Order = "created-id-asc";

    private readonly IAiJobQueries queries =
        queries ?? throw new ArgumentNullException(nameof(queries));

    private readonly ICursorProtector protector =
        protector ?? throw new ArgumentNullException(nameof(protector));

    public async Task<CursorPage<AiJobRecord>> ExecuteAsync(
        ListOpenAiJobsByCursorQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = CursorPaging.NormalizeLimit(query.Limit);
        var scope = CursorPaging.CreateScope(
            QueryName, query.Actor, query.Kind?.ToString() ?? string.Empty, Order);
        DateTimeOffset? afterCreated = null;
        Guid? afterId = null;
        if (!string.IsNullOrWhiteSpace(query.Cursor))
        {
            var position = protector.Unprotect(query.Cursor, scope);
            afterCreated = CursorPaging.DecodeUtcTimestamp(position.SortKey);
            afterId = position.Id;
        }

        var page = await queries.ListOpenPageAsync(
            query.Kind, query.GrantId, afterCreated, afterId, limit, cancellationToken);
        var next = page.HasMore && page.Jobs.Count > 0
            ? protector.Protect(
                scope,
                CursorPaging.EncodeUtcTimestamp(page.Jobs[^1].CreatedAtUtc),
                page.Jobs[^1].JobId)
            : null;
        return new(page.Jobs, next);
    }
}
