using Pegasus.Core.Actors;
using Pegasus.Core.Identity;

namespace Pegasus.Core.Operations;

/// <summary>
/// The Work Centre's activity figures: what
/// the office took in and sent out today and this week. Each is a count of
/// recorded facts; none is a workflow state.
/// </summary>
/// <param name="NewCases">Cases created, excluding Triage Cases, as the New cases list counts them.</param>
/// <param name="SentToEngineer">Cases first sent to Engineer: each Case counted once, on its first entry into With Engineer.</param>
/// <param name="ReportsSent">Reports first sent, each once (<see cref="Pegasus.Core.Reports.ReportSendPolicy"/>): an Inspection + Audit Case's two reports count two, even when one e-mail carried both, and a re-send is not counted.</param>
/// <param name="EmailsReceived">Mailbox receipts; an upload is also a receipt and is not counted.</param>
public sealed record WorkCentreActivityCounts(
    WorkCentreActivityFigure NewCases,
    WorkCentreActivityFigure SentToEngineer,
    WorkCentreActivityFigure ReportsSent,
    WorkCentreActivityFigure EmailsReceived);

/// <summary>One figure's count today and since Monday.</summary>
public sealed record WorkCentreActivityFigure(int Today, int ThisWeek);

/// <summary>The store's aggregate read; a failed read throws, it never answers zero.</summary>
public interface IWorkCentreActivityQueries
{
    Task<WorkCentreActivityCounts> GetAsync(
        DateTimeOffset dayStartUtc,
        DateTimeOffset weekStartUtc,
        CancellationToken cancellationToken);
}

public interface IGetWorkCentreActivity
{
    Task<WorkCentreActivityCounts> ExecuteAsync(ActionActor actor, DateTimeOffset asOfUtc, CancellationToken cancellationToken);
}

/// <summary>
/// The windows (items D and G): Today runs from midnight Europe/London and
/// This week from Monday 00:00 Europe/London, both to the instant of the read.
/// </summary>
public static class WorkCentreActivityPolicy
{
    public static (DateTimeOffset DayStartUtc, DateTimeOffset WeekStartUtc) WindowsAt(DateTimeOffset asOfUtc)
    {
        var (dayStartUtc, _, weekStartUtc) = LondonCalendar.DayAndWeekBoundariesAt(asOfUtc);
        return (dayStartUtc, weekStartUtc);
    }
}

public sealed class GetWorkCentreActivity(IWorkCentreActivityQueries queries) : IGetWorkCentreActivity
{
    private readonly IWorkCentreActivityQueries queries =
        queries ?? throw new ArgumentNullException(nameof(queries));

    public Task<WorkCentreActivityCounts> ExecuteAsync(
        ActionActor actor,
        DateTimeOffset asOfUtc,
        CancellationToken cancellationToken)
    {
        StaffAuthorization.Require(actor, StaffAccessRight.AccessStaffApplication);
        var (dayStartUtc, weekStartUtc) = WorkCentreActivityPolicy.WindowsAt(asOfUtc);
        return queries.GetAsync(dayStartUtc, weekStartUtc, cancellationToken);
    }
}
