namespace Pegasus.Core.Identity;

/// <summary>
/// Shared conventions binding the automation ingress writers to the
/// activity reader: ingress security events carry reason codes with this
/// prefix so denials remain queryable without a parallel store.
/// </summary>
public static class AutomationActivityConventions
{
    public const string SecurityEventReasonPrefix = "automation_";

    /// <summary>
    /// The action-history area of a call a member of staff's connector made,
    /// which is recorded under that person and is Automation client activity.
    /// </summary>
    public const string ConnectorAggregateType = "connector_mcp";
}

/// <summary>
/// Read port over the permanent action-history and security-event stores,
/// restricted to Automation actor attribution and automation ingress denials.
/// </summary>
public interface IAutomationActivityQueries
{
    /// <summary>
    /// When the newest Automation activity record was written, or
    /// <see langword="null"/> when there is none.
    /// </summary>
    Task<DateTimeOffset?> GetNewestActivityAtUtcAsync(CancellationToken cancellationToken);
}
