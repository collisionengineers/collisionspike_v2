using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The Case a receipt stands linked to. <see cref="IsTriage"/> is read from
/// the Case's own type, so a link to a Triage Case says so whichever route
/// made it.
/// </summary>
internal sealed record CurrentIntakeAssociation(Guid CaseId, string Reference, bool IsTriage);

/// <summary>
/// A receipt's association as it stands now and, just as importantly,
/// whether one once stood and was deliberately taken away. A reversed
/// association is not the same as never having had one: the automatic
/// allocation attempt still names the case it created, so without this
/// distinction an unlinked message goes on reporting the very link the
/// operator just removed.
/// </summary>
internal sealed record IntakeAssociations(
    IReadOnlyDictionary<Guid, CurrentIntakeAssociation> Current,
    IReadOnlySet<Guid> ReversedReceiptIds)
{
    /// <summary>
    /// Whether the automatic allocation's own record of the case it created
    /// may still stand in for a missing association. It may not once that
    /// association has been reversed: the reversal is the operator saying
    /// this message is not that case's.
    /// </summary>
    public bool AllocationMayStandIn(Guid receiptId) =>
        !ReversedReceiptIds.Contains(receiptId);
}

internal static class CurrentIntakeAssociations
{
    /// <summary>
    /// The mailbox receipts of one exact mailbox conversation, the thread
    /// whose associations the mail association evidence and the Triage thread
    /// test read, as a query either can compose into its own statement.
    /// </summary>
    internal static IQueryable<IntakeReceiptEntity> ThreadReceipts(
        PegasusDbContext context,
        Guid? mailboxId,
        string conversationIdentity) =>
        context.IntakeReceipts.Where(receipt => receipt.SourceChannel == "mailbox"
            && context.RetainedMailboxMessages.Any(message => message.MailboxId == mailboxId
                && message.ConversationIdentity == conversationIdentity
                && message.ExternalReceiptToken == receipt.ExternalReceiptToken));

    /// <summary>
    /// The receipts that stand linked to no Case, read in the order the
    /// summaries read the Case in (<c>EfRetainedMailboxMessageStore.MapSummariesAsync</c>): an active
    /// association; else an accepted link when no association row exists; else
    /// the Case the latest allocation created, unless an association was
    /// reversed; else the Triage the receipt opened. A query to compose into
    /// one statement.
    /// </summary>
    internal static IQueryable<IntakeReceiptEntity> ReceiptsHoldingNoCase(PegasusDbContext context) =>
        context.IntakeReceipts.FromSqlInterpolated(
            FormattableStringFactory.Create(ReceiptsHoldingNoCaseSql(hashJoins: false)));

    /// <summary>The same composable receipt set used by the Inbox and other consumers.</summary>
    internal static string ReceiptsHoldingNoCaseSql(bool hashJoins)
    {
        // Local hash joins prevent the measured stale-statistics nested-loop scans (2.2-3.1 s / 457k reads).
        var left = hashJoins ? "LEFT OUTER HASH JOIN" : "LEFT OUTER JOIN";
        return $"""
            SELECT [r].*
            FROM [dbo].[IntakeReceipts] AS [r]
            {left} [dbo].[IntakeManualAssociations] AS [ma]
                ON [ma].[IntakeReceiptId] = [r].[Id]
            {left} [dbo].[CaseIntakeLinks] AS [cil]
                ON [cil].[IntakeReceiptId] = [r].[Id]
            {left} (
                SELECT [IntakeReceiptId], [CaseId]
                FROM (
                    SELECT [IntakeReceiptId], [CaseId],
                        ROW_NUMBER() OVER (PARTITION BY [IntakeReceiptId] ORDER BY [AttemptNumber] DESC) AS [rn]
                    FROM [dbo].[IntakeAllocationAttempts]
                ) AS [aa]
                WHERE [aa].[rn] = 1
            ) AS [la] ON [la].[IntakeReceiptId] = [r].[Id]
            {left} [dbo].[Triage] AS [t] ON [t].[OriginReceiptId] = [r].[Id]
            WHERE ([ma].[IntakeReceiptId] IS NULL OR [ma].[IsActive] = 0)
                AND ([ma].[IntakeReceiptId] IS NOT NULL OR [cil].[IntakeReceiptId] IS NULL)
                AND (([ma].[IntakeReceiptId] IS NOT NULL AND [ma].[IsActive] = 0) OR [la].[CaseId] IS NULL)
                AND [t].[OriginReceiptId] IS NULL
            """;
    }

    /// <summary>
    /// The receipts that stand linked to a Case now, read as
    /// <see cref="ReadAsync"/> reads them: an active association row, else an
    /// accepted link where no association row exists. A query to compose
    /// into one statement where only whether a link stands matters.
    /// </summary>
    internal static IQueryable<Guid> LinkedReceiptIds(PegasusDbContext context) =>
        context.IntakeReceipts
            .Where(receipt => context.IntakeManualAssociations.Any(item =>
                    item.IntakeReceiptId == receipt.Id && item.IsActive)
                || (!context.IntakeManualAssociations.Any(item => item.IntakeReceiptId == receipt.Id)
                    && context.CaseIntakeLinks.Any(item => item.IntakeReceiptId == receipt.Id)))
            .Select(receipt => receipt.Id);

    /// <summary>
    /// The receipts that stand linked to one Case now, by the rule
    /// <see cref="LinkedReceiptIds"/> reads: an active association row to that
    /// Case, else an accepted link to it where no association row exists. A
    /// query to compose into one statement.
    /// </summary>
    internal static IQueryable<Guid> ReceiptIdsLinkedTo(PegasusDbContext context, Guid caseId) =>
        context.IntakeReceipts
            .Where(receipt => context.IntakeManualAssociations.Any(item =>
                    item.IntakeReceiptId == receipt.Id && item.IsActive && item.CaseId == caseId)
                || (!context.IntakeManualAssociations.Any(item => item.IntakeReceiptId == receipt.Id)
                    && context.CaseIntakeLinks.Any(item =>
                        item.IntakeReceiptId == receipt.Id && item.CaseId == caseId)))
            .Select(receipt => receipt.Id);

    /// <summary>
    /// The Cases the given receipts hold, as the mail association evidence
    /// reads a thread or the messages a reply answers: the Case each receipt
    /// stands linked to now, and the Triage Case each one opened. A Triage's
    /// origin message is linked by the Triage itself, not by an association
    /// row, so both are read; a reply links to the Triage as a reply links to
    /// a Case.
    /// </summary>
    internal static async Task<Guid[]> HeldCaseIdsAsync(
        PegasusDbContext context,
        IQueryable<IntakeReceiptEntity> receipts,
        CancellationToken cancellationToken)
    {
        var held = await receipts
            .AsNoTracking()
            .Select(receipt => new
            {
                receipt.Id,
                OpenedTriageCaseId = context.Triage
                    .Where(triage => triage.OriginReceiptId == receipt.Id)
                    .Select(triage => (Guid?)triage.CaseId)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        var current = await ReadAsync(
            context,
            held.Select(item => item.Id).ToArray(),
            cancellationToken);
        return current.Current.Values
            .Select(item => item.CaseId)
            .Concat(held
                .Where(item => item.OpenedTriageCaseId is not null)
                .Select(item => item.OpenedTriageCaseId!.Value))
            .Distinct()
            .Order()
            .ToArray();
    }

    internal static async Task<IntakeAssociations> ReadAsync(
        PegasusDbContext context,
        IReadOnlyCollection<Guid> receiptIds,
        CancellationToken cancellationToken)
    {
        if (receiptIds.Count == 0)
        {
            return new(new Dictionary<Guid, CurrentIntakeAssociation>(), new HashSet<Guid>());
        }

        var ids = receiptIds.Distinct().ToArray();
        var manual = await context.IntakeManualAssociations
            .AsNoTracking()
            .Where(item => ids.Contains(item.IntakeReceiptId))
            .Select(item => new
            {
                item.IntakeReceiptId,
                item.IsActive,
                item.CaseId,
                item.Case.Reference,
                IsTriage = item.Case.Type == CaseTypeCodes.Triage
            })
            .ToListAsync(cancellationToken);
        var manualReceiptIds = manual.Select(item => item.IntakeReceiptId).ToHashSet();
        var current = manual
            .Where(item => item.IsActive)
            .ToDictionary(
                item => item.IntakeReceiptId,
                item => new CurrentIntakeAssociation(item.CaseId, item.Reference, item.IsTriage));

        var accepted = await context.CaseIntakeLinks
            .AsNoTracking()
            .Where(item => ids.Contains(item.IntakeReceiptId)
                && !manualReceiptIds.Contains(item.IntakeReceiptId))
            .Select(item => new
            {
                item.IntakeReceiptId,
                item.CaseId,
                item.Case.Reference,
                IsTriage = item.Case.Type == CaseTypeCodes.Triage
            })
            .ToListAsync(cancellationToken);
        foreach (var item in accepted)
        {
            current[item.IntakeReceiptId] = new(item.CaseId, item.Reference, item.IsTriage);
        }

        var reversed = manual
            .Where(item => !item.IsActive)
            .Select(item => item.IntakeReceiptId)
            .Where(receiptId => !current.ContainsKey(receiptId))
            .ToHashSet();
        return new(current, reversed);
    }
}
