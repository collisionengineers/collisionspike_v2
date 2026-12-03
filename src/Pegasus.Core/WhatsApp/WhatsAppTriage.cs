using Pegasus.Core.Identity;

namespace Pegasus.Core.WhatsApp;

/// <summary>What a message nobody needs to link to a Case is marked as.</summary>
public enum WhatsAppTriageDecision
{
    /// <summary>Chatter that belongs to no Case ("Morning", "Cheers").</summary>
    NoCaseNeeded,

    /// <summary>About a job that was dealt with before Pegasus held Cases.</summary>
    PrePegasusCase
}

/// <summary>What marking one message did.</summary>
public enum WhatsAppMarkOutcome
{
    /// <summary>The message was undecided and is now marked.</summary>
    Marked,

    /// <summary>The message was already marked the same way; nothing changed.</summary>
    AlreadyMarked,

    /// <summary>The message already carries another decision, which is never overwritten.</summary>
    AlreadyDecided,

    /// <summary>The message stands linked to a Case, so it is not chatter.</summary>
    StandsLinked,

    NotFound
}

public sealed record WhatsAppMarkNoCase(
    ActionActor Actor,
    IReadOnlyList<Guid> MessageIds,
    WhatsAppTriageDecision Decision,
    string? Reason,
    string OperationKey);

public sealed record WhatsAppMarkedMessage(Guid MessageId, WhatsAppMarkOutcome Outcome);

/// <summary>The decision a message of the WhatsApp page carries, kept on the message.</summary>
public interface IWhatsAppTriageStore
{
    /// <summary>
    /// Marks each message that is undecided and has no standing Case link;
    /// every other message is reported as it stands and left alone. The
    /// outcomes are in the order the messages were given.
    /// </summary>
    Task<IReadOnlyList<WhatsAppMarkedMessage>> MarkAsync(
        WhatsAppMarkNoCase request,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);
}

/// <summary>
/// Staff mark undecided WhatsApp messages as needing no Case, or as about a
/// job from before Pegasus. A decision already on a message, and a message
/// linked to a Case, are never changed.
/// </summary>
public sealed class MarkWhatsAppMessagesNoCase(IWhatsAppTriageStore store, TimeProvider timeProvider)
{
    public const int MaximumMessages = 100;
    public const int MaximumOperationKeyLength = 100;

    public async Task<IReadOnlyList<WhatsAppMarkedMessage>> ExecuteAsync(
        WhatsAppMarkNoCase request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        StaffAuthorization.Require(request.Actor, StaffAccessRight.PerformCasework);
        var messageIds = (request.MessageIds ?? []).Distinct().ToList();
        if (messageIds.Count is 0 or > MaximumMessages
            || messageIds.Contains(Guid.Empty)
            || !Enum.IsDefined(request.Decision)
            || string.IsNullOrWhiteSpace(request.OperationKey)
            || request.OperationKey.Trim().Length > MaximumOperationKeyLength)
        {
            throw new ArgumentException("Marking needs 1 to 100 messages, a decision and an operation key of at most 100 characters.");
        }

        return await store.MarkAsync(
            request with
            {
                MessageIds = messageIds,
                Reason = WhatsAppIngestPolicy.Clip(request.Reason?.Trim(), 1000),
                OperationKey = request.OperationKey.Trim()
            },
            timeProvider.GetUtcNow(),
            cancellationToken);
    }
}
