using Microsoft.Extensions.Logging;
using Pegasus.Core.Intake;

namespace Pegasus.Infrastructure.Email;

/// <summary>
/// A warning because the Worker's Application Insights provider keeps nothing
/// below one.
/// </summary>
internal sealed partial class OwnReplyDropLog(ILogger<OwnReplyDropLog> logger) : IOwnReplyDropLog
{
    public void Dropped(Guid approvedMailboxId, string immutableMessageId) =>
        LogDropped(logger, approvedMailboxId, immutableMessageId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "The Inbox copy {ImmutableMessageId} of approved mailbox {ApprovedMailboxId}'s own e-mail was dropped; its Sent copy is the record.")]
    private static partial void LogDropped(ILogger logger, Guid approvedMailboxId, string immutableMessageId);
}
