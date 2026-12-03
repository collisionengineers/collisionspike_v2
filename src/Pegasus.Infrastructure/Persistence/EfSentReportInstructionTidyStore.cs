using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Identity;
using Pegasus.Core.Operations;
using Pegasus.Core.Workflow;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The send journal's record of the instruction tidy after a confirmed report
/// send. A row is due while its tidy state is unset and it has had
/// fewer than <see cref="TidySentReportInstructions.MaximumAttempts"/> attempts.
/// </summary>
internal sealed class EfSentReportInstructionTidyStore(
    IDbContextFactory<PegasusDbContext> contextFactory) : ISentReportInstructionTidyStore
{
    private const string Actor = "sent-report-instruction-tidy";

    public async Task<IReadOnlyList<SentReportInstructionCandidate>> ListDueAsync(
        int maximumItems,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumItems, 1);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // A mailbox an Administrator has withdrawn is never written to, nor is one
        // that is not enabled, as a production copy leaves every mailbox on the
        // test instance.
        var approvedState = ApprovedMailboxState.Approved.ToString();
        var rows = await db.Set<StaffMailSendOperationEntity>().AsNoTracking()
            .Where(operation => operation.Purpose == StaffMailPurpose.CaseReport
                && operation.State == StaffMailState.Sent
                && operation.OriginalRetainedMessageId != null
                && operation.InstructionMoveState == null
                && operation.InstructionMoveAttempts < TidySentReportInstructions.MaximumAttempts)
            .Join(
                db.RetainedMailboxMessages.AsNoTracking(),
                operation => operation.OriginalRetainedMessageId!.Value,
                message => message.Id,
                (operation, message) => new { operation, message })
            .Where(pair => pair.message.MailboxId != null)
            .Join(
                db.ApprovedMailboxes.AsNoTracking(),
                pair => pair.message.MailboxId!.Value,
                mailbox => mailbox.Id,
                (pair, mailbox) => new { pair.operation, pair.message, mailbox })
            .Where(trio => trio.mailbox.MailboxIdentity != null
                && trio.mailbox.ActivatedAtUtc != null
                && trio.mailbox.State == approvedState)
            .Join(
                db.Set<CaseReportGenerationEntity>().AsNoTracking(),
                trio => trio.operation.ContextId,
                generation => generation.Id,
                (trio, generation) => new
                {
                    trio.operation.Id,
                    trio.operation.Version,
                    generation.CaseId,
                    RetainedMessageId = trio.message.Id,
                    MailboxIdentity = trio.mailbox.MailboxIdentity!,
                    trio.message.ImmutableMessageId,
                    trio.message.InternetMessageIdentity,
                    trio.mailbox.SentFolderIdentity,
                    trio.operation.InstructionMoveAttempts,
                    trio.operation.ObservedSentAtUtc
                })
            .OrderBy(row => row.ObservedSentAtUtc)
            .ThenBy(row => row.Id)
            .Take(maximumItems)
            .ToArrayAsync(cancellationToken);
        return rows
            .Select(row => new SentReportInstructionCandidate(
                row.Id,
                row.Version,
                row.CaseId,
                row.RetainedMessageId,
                row.MailboxIdentity,
                row.ImmutableMessageId,
                row.InstructionMoveAttempts,
                row.InternetMessageIdentity,
                row.SentFolderIdentity))
            .ToArray();
    }

    public async Task<bool> RecordAsync(
        Guid operationId,
        long expectedVersion,
        SentReportInstructionTidyOutcome outcome,
        string? failureCode,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }
        if (outcome == SentReportInstructionTidyOutcome.Failed
            && string.IsNullOrWhiteSpace(failureCode))
        {
            throw new ArgumentException("A failed tidy needs a failure code.", nameof(failureCode));
        }

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var operation = await db.Set<StaffMailSendOperationEntity>().SingleOrDefaultAsync(
            value => value.Id == operationId && value.Version == expectedVersion,
            cancellationToken);
        if (operation is null
            || operation.InstructionMoveState is not null
            || operation.InstructionMoveAttempts >= TidySentReportInstructions.MaximumAttempts)
        {
            return false;
        }

        operation.InstructionMoveAttempts++;
        operation.Version++;
        // The send's Case, and whether it sent an initial report, which its
        // line names as such.
        var sent = await db.Set<CaseReportGenerationEntity>().AsNoTracking()
            .Where(value => value.Id == operation.ContextId)
            .Select(value => new { value.CaseId, value.IsInitial })
            .SingleOrDefaultAsync(cancellationToken);
        var report = sent is { IsInitial: true } ? "initial report" : "report";
        string? eventType = null;
        string reason = string.Empty;
        if (outcome == SentReportInstructionTidyOutcome.Failed)
        {
            operation.InstructionMoveFailureCode = failureCode!.Trim();
            if (operation.InstructionMoveAttempts >= TidySentReportInstructions.MaximumAttempts)
            {
                operation.InstructionMoveState = nameof(SentReportInstructionTidyOutcome.Failed);
            }
            eventType = SentMailTidyHistory.InstructionMoveFailed;
            reason = $"The answered instruction could not be moved to Deleted Items ({operation.InstructionMoveFailureCode}); attempt {operation.InstructionMoveAttempts} of {TidySentReportInstructions.MaximumAttempts}.";
        }
        else
        {
            operation.InstructionMoveState = outcome.ToString();
            operation.InstructionMoveFailureCode = null;
            if (outcome == SentReportInstructionTidyOutcome.Moved)
            {
                operation.InstructionMovedAtUtc = nowUtc;
            }
            // A message that is gone from the mailbox changed nothing on the Case, so it
            // is recorded on the send row alone.
            if (outcome != SentReportInstructionTidyOutcome.MessageMissing)
            {
                eventType = SentMailTidyHistory.InstructionMoved;
                reason = outcome == SentReportInstructionTidyOutcome.Moved
                    ? $"The answered instruction was moved to Deleted Items after the {report} was sent."
                    : $"The answered instruction was already in Deleted Items after the {report} was sent.";
            }
        }

        if (eventType is not null && sent?.CaseId is { } id)
        {
            await SentMailTidyHistory.AddAsync(
                db,
                id,
                eventType,
                Actor,
                reason,
                $"instruction-tidy:{operation.Id:N}:{operation.InstructionMoveAttempts}",
                nowUtc,
                cancellationToken);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }

        return true;
    }
}
