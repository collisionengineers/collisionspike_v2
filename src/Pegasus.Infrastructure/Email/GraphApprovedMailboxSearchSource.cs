using System.Text.Json;
using Azure.Identity;
using Pegasus.Core.Identity;
using Pegasus.Core.Intake;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Email;

/// <summary>
/// The approved-mailbox search port over Graph (R561). It asks each pollable
/// approved mailbox, or the one named, in every folder that holds mail
/// (R1416), and reports a mailbox the tenant has not admitted, or one that
/// throttled or failed, as Unavailable rather than empty. The mailboxes are
/// asked at once. Read-only: nothing is marked read, moved or changed.
/// </summary>
internal sealed class GraphApprovedMailboxSearchSource(
    GraphMailClient client,
    IApprovedIntakeMailboxes approvedMailboxes) : IApprovedMailboxSearchSource
{
    public async Task<MailboxSearchResult> SearchAsync(
        Guid? mailboxId,
        string term,
        int maximumItemsPerMailbox,
        CancellationToken cancellationToken)
    {
        var approved = await approvedMailboxes.ListPollableAsync(cancellationToken);
        var selected = (mailboxId is null
                ? approved
                : approved.Where(item => item.ApprovedMailboxId == mailboxId))
            .OrderBy(item => item.Address, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var answers = await Task.WhenAll(selected.Select(async mailbox =>
        {
            try
            {
                var hits = await client.SearchMessagesAsync(
                    mailbox.GraphMailboxId,
                    term,
                    maximumItemsPerMailbox,
                    cancellationToken);
                return (Mailbox: mailbox, Hits: hits, State: OldSystemLookupState.Available);
            }
            catch (Exception exception) when (IsUnavailable(exception, cancellationToken))
            {
                return (Mailbox: mailbox, Hits: (IReadOnlyList<GraphSearchHit>)[], State: OldSystemLookupState.Unavailable);
            }
        }));

        var items = answers
            .SelectMany(answer => answer.Hits.Select(hit => new MailboxSearchItem(
                answer.Mailbox.ApprovedMailboxId,
                answer.Mailbox.Address,
                hit.Id,
                hit.Subject,
                hit.SenderAddress,
                hit.ReceivedAtUtc,
                hit.Preview)))
            .OrderByDescending(item => item.ReceivedAtUtc)
            .ThenBy(item => item.MessageId, StringComparer.Ordinal)
            .ToArray();
        return new(
            items,
            answers
                .Select(answer => new MailboxSearchMailbox(
                    answer.Mailbox.ApprovedMailboxId,
                    answer.Mailbox.Address,
                    answer.State))
                .ToArray(),
            answers.Any(answer => answer.Hits.Count >= maximumItemsPerMailbox));
    }

    private static bool IsUnavailable(Exception exception, CancellationToken cancellationToken) =>
        exception is ApprovedMailboxAccessDeniedException
            or ApprovedSentSourceThrottledException
            or AuthenticationFailedException
            or HttpRequestException
            or InvalidDataException
            or JsonException
            or UnauthorizedAccessException
        || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);
}
