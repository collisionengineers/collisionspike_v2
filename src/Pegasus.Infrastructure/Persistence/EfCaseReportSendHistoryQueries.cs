using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Operations;
using Pegasus.Core.Cases;
using Pegasus.Core.Reports;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What a Case's report has already been sent (v28 P23): the sends that
/// actually left the approved mailbox, counted from the staff-send operations
/// that carried one of this work's generations (either report of a send that
/// carried both), with the report date of the one sent last, when it was
/// observed in the Sent folder and the addresses it went to, To and Cc apart
/// (v41 K5). A
/// prepared-but-unsent delivery is not a send. The accepted count also counts
/// the sends Graph accepted whose Sent item is not yet observed: the Next
/// action follows it rather than waiting for the Sent poll (operator, 12
/// October 2026), while the re-send suffix keeps to observed sends, so a
/// replayed send keeps its name. A send of an initial report is counted in
/// neither: it shows only in the Case's history and correspondence.
/// </summary>
internal sealed class EfCaseReportSendHistoryQueries(
    IDbContextFactory<PegasusDbContext> contextFactory) : ICaseReportSendHistoryQueries
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions RecipientsJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed record SentRecipients(
        IReadOnlyList<StaffMailRecipient> To,
        IReadOnlyList<StaffMailRecipient> Cc);

    public async Task<CaseReportSendHistory> GetAsync(Guid caseId, CaseWorkSelector work, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Only sends of the named work's reports count: an Audit report's
        // re-send suffix never counts the Inspection's sends, nor the other
        // way round (decision X).
        var workId = await CaseWorkScope.ResolveIdAsync(context, caseId, work, cancellationToken)
            .ConfigureAwait(false);
        var accepted =
            from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
            from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
            where (generation.Id == send.ContextId || generation.Id == send.SecondContextId)
                && generation.WorkId == workId
                && !generation.IsInitial
                && send.Purpose == StaffMailPurpose.CaseReport
                && (send.State == StaffMailState.Submitted || send.State == StaffMailState.Sent)
            select new { send.State, send.ObservedSentAtUtc, send.RecipientsJson, generation.SnapshotJson };
        // One statement gives both counts: a work has a handful of sends, so
        // their states are read and counted here.
        var states = await accepted.Select(row => row.State).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (states.Count == 0)
        {
            return CaseReportSendHistory.None;
        }

        var acceptedCount = states.Count;
        var sentCount = states.Count(state => state == StaffMailState.Sent);
        if (sentCount == 0)
        {
            return new(0, null, acceptedCount);
        }

        var sent = accepted.Where(row => row.State == StaffMailState.Sent);

        // Only the newest send is read in full: the counts, its report date,
        // when it was observed and who it went to are all the history carries.
        var newest = await sent
            .OrderByDescending(row => row.ObservedSentAtUtc)
            .Select(row => new { row.SnapshotJson, row.ObservedSentAtUtc, row.RecipientsJson })
            .FirstAsync(cancellationToken)
            .ConfigureAwait(false);
        var latest = JsonSerializer.Deserialize<CaseReportGenerationSnapshot>(
            newest.SnapshotJson, SnapshotJsonOptions);
        var recipients = JsonSerializer.Deserialize<SentRecipients>(newest.RecipientsJson, RecipientsJsonOptions);
        return new(
            sentCount,
            latest?.ReportDate,
            acceptedCount,
            newest.ObservedSentAtUtc,
            [.. (recipients?.To ?? []).Select(recipient => recipient.Address)],
            [.. (recipients?.Cc ?? []).Select(recipient => recipient.Address)]);
    }

    /// <summary>
    /// How many of the work's reports were observed sent, the count the
    /// re-send name follows: a report frozen after one is filed under its
    /// Re-send name. An initial report's sends are not counted, so the
    /// report after it takes its first-send name.
    /// </summary>
    internal static Task<int> SentCountAsync(PegasusDbContext context, Guid workId, CancellationToken cancellationToken) =>
        (from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
         from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
         where (generation.Id == send.ContextId || generation.Id == send.SecondContextId)
             && generation.WorkId == workId
             && !generation.IsInitial
             && send.Purpose == StaffMailPurpose.CaseReport
             && send.State == StaffMailState.Sent
         select send.Id)
            .CountAsync(cancellationToken);

    /// <summary>
    /// Whether a send of one of the Case's initial reports was accepted, as
    /// the accepted count above reads a send: Submitted, or observed Sent.
    /// The garage facts read it (<see cref="CaseGarageFacts.InitialReportSent"/>).
    /// </summary>
    internal static Task<bool> InitialReportSentAsync(
        PegasusDbContext context, Guid caseId, CancellationToken cancellationToken) =>
        (from send in context.Set<StaffMailSendOperationEntity>().AsNoTracking()
         from generation in context.Set<CaseReportGenerationEntity>().AsNoTracking()
         where (generation.Id == send.ContextId || generation.Id == send.SecondContextId)
             && generation.CaseId == caseId
             && generation.IsInitial
             && send.Purpose == StaffMailPurpose.CaseReport
             && (send.State == StaffMailState.Submitted || send.State == StaffMailState.Sent)
         select send.Id)
            .AnyAsync(cancellationToken);
}
