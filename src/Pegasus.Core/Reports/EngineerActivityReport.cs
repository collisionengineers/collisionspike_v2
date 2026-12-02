using Pegasus.Core.Actors;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Reports;

/// <summary>
/// The Engineer Report: per recorded
/// sender and period, reports sent, re-sends and queries received. A send is
/// credited to its recorded sender: a staff member by account, and every
/// other kind of sender (Automation) as one row of its own, so the reports
/// sent agree with Reports by Principal. A report counts once, on its first
/// send, and every later send of it is a re-send (<see cref="ReportSendPolicy"/>). A query is credited to the assigned
/// Engineer of its associated case (operator decision D12). Those are separate dimensions. Both are counted
/// by the time the mail was sent or received, in the half-open period
/// <c>[from, to)</c>.
/// </summary>
public sealed record EngineerActivityCounts(
    Guid EngineerId,
    int ReportsSent,
    int QueriesReceived,
    int AuditReportsSent = 0,
    TimeSpan? AverageReceivedToSent = null,
    int Resends = 0)
{
    /// <summary>
    /// The sender's kind. A <see cref="ActorKind.Staff"/> row names its
    /// account in <see cref="EngineerId"/>; any other kind is one row with an
    /// empty <see cref="EngineerId"/> and no queries (item J, 9 October 2026).
    /// </summary>
    public ActorKind SenderKind { get; init; } = ActorKind.Staff;
}

public interface IEngineerActivityQueries
{
    /// <summary>
    /// One entry per staff member, and per other kind of sender, with any
    /// activity in the period; a sender with none is absent. With
    /// <paramref name="engineerId"/>, only that staff member's entry, which is
    /// the same as theirs in the unfiltered read.
    /// </summary>
    Task<IReadOnlyList<EngineerActivityCounts>> GetAsync(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        Guid? engineerId,
        CancellationToken cancellationToken);
}

/// <param name="ReportsSent">Reports first sent, each once (<see cref="ReportSendPolicy"/>).</param>
/// <param name="QueriesReceived">Mail classified as a query; disputes and amendment requests included.</param>
/// <param name="AuditReportsSent">Audit reports sent (<c>CaseWorkPolicy.IsAuditReport</c>: a standalone Audit Case's or an Inspection + Audit Case's Audit); part of <paramref name="ReportsSent"/>.</param>
/// <param name="AverageReceivedToSent">Instruction received to a report's first send, averaged over those with a known origin; an Audit work's report counts from the Audit's creation (<see cref="ReportSendPolicy.TurnaroundStart"/>).</param>
/// <param name="Resends">Later sends of reports already sent, counted on their own.</param>
public sealed record EngineerActivityRow(
    Guid EngineerId,
    string DisplayName,
    int ReportsSent,
    int QueriesReceived,
    int AuditReportsSent = 0,
    TimeSpan? AverageReceivedToSent = null,
    int Resends = 0)
{
    public ActorKind SenderKind { get; init; } = ActorKind.Staff;

    /// <summary>Inspection reports sent: the rest of <see cref="ReportsSent"/>.</summary>
    public int InspectionReportsSent => ReportsSent - AuditReportsSent;
}

public sealed record EngineerActivityReport(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    IReadOnlyList<EngineerActivityRow> Rows)
{
    /// <summary>The staff members with activity in the period: the Person choices (item N).</summary>
    public IEnumerable<EngineerActivityRow> People => Rows.Where(row => row.SenderKind == ActorKind.Staff);

    /// <summary>Person narrows the report to one staff member's row; every other sender leaves.</summary>
    public EngineerActivityReport For(Guid? engineerId) => engineerId is { } id
        ? this with { Rows = [.. People.Where(row => row.EngineerId == id)] }
        : this;
}

public sealed class GetEngineerActivityReport(
    IEngineerActivityQueries queries,
    IStaffAccountQueries staffAccounts)
{
    /// <summary>
    /// The longest period one report may cover. A year is the longest span
    /// the office reasons about; anything longer is several reports.
    /// </summary>
    public static readonly TimeSpan MaximumPeriod = TimeSpan.FromDays(366);

    private readonly IEngineerActivityQueries queries =
        queries ?? throw new ArgumentNullException(nameof(queries));
    private readonly IStaffAccountQueries staffAccounts =
        staffAccounts ?? throw new ArgumentNullException(nameof(staffAccounts));

    public async Task<EngineerActivityReport> ExecuteAsync(
        ActionActor actor,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        Guid? engineerId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actor);
        StaffAuthorization.Require(actor, StaffAccessRight.ViewOperationalReports);
        if (fromUtc >= toUtc)
        {
            throw new ArgumentOutOfRangeException(
                nameof(toUtc),
                "The report period must end after it starts.");
        }
        if (toUtc - fromUtc > MaximumPeriod)
        {
            throw new ArgumentOutOfRangeException(
                nameof(toUtc),
                "The report period cannot exceed 366 days.");
        }

        var counts = await queries.GetAsync(fromUtc, toUtc, engineerId, cancellationToken);
        ArgumentNullException.ThrowIfNull(counts);
        if (counts.Any(item => (item.SenderKind == ActorKind.Staff
                ? item.EngineerId == Guid.Empty
                : item.EngineerId != Guid.Empty || item.QueriesReceived != 0)
            || item.ReportsSent < 0
            || item.QueriesReceived < 0
            || item.AuditReportsSent < 0
            || item.AuditReportsSent > item.ReportsSent
            || item.Resends < 0
            || item.AverageReceivedToSent < TimeSpan.Zero))
        {
            throw new InvalidDataException("The Engineer activity query returned an invalid row.");
        }
        if (counts.Select(item => (item.SenderKind, item.EngineerId)).Distinct().Count() != counts.Count)
        {
            throw new InvalidDataException("The Engineer activity query returned a duplicate sender.");
        }

        var names = await ActorDisplayNames.ResolveStaffNamesAsync(
            staffAccounts,
            counts.Where(item => item.SenderKind == ActorKind.Staff).Select(item => item.EngineerId),
            cancellationToken);
        var rows = counts
            .Select(item => new EngineerActivityRow(
                item.EngineerId,
                ActorDisplayNames.Resolve(item.SenderKind, item.EngineerId.ToString("D"), names),
                item.ReportsSent,
                item.QueriesReceived,
                item.AuditReportsSent,
                item.AverageReceivedToSent,
                item.Resends)
            {
                SenderKind = item.SenderKind
            })
            .OrderBy(row => row.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.EngineerId)
            .ToList();
        return new(fromUtc, toUtc, rows);
    }
}
