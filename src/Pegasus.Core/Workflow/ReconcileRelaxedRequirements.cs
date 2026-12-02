namespace Pegasus.Core.Workflow;

/// <summary>
/// Moves on the Not ready Cases that a Workflow configuration save left with
/// nothing missing: a requirement that held them is no longer required, and no
/// write to the Case itself re-checks its readiness.
/// </summary>
public interface IRelaxedRequirementStore
{
    /// <summary>The event each moved Case's history records.</summary>
    public const string MovedEventType = "workflow_configuration_updated";

    /// <summary>Re-checks up to a bounded number of Cases, <paramref name="limit"/> at a time, and returns how many moved.</summary>
    Task<int> MoveOnAsync(int limit, CancellationToken cancellationToken);
}

public sealed class ReconcileRelaxedRequirements(IRelaxedRequirementStore store)
{
    private readonly IRelaxedRequirementStore _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<int> ExecuteAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        return _store.MoveOnAsync(limit, cancellationToken);
    }
}
