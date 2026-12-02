using Pegasus.Core.Identity;

namespace Pegasus.Core.Cases;

/// <summary>The Case/PO suffix switch as stored.</summary>
/// <param name="Version">The switch's own version; <see cref="NeverSetVersion"/> until it is first set.</param>
public sealed record CaseReferenceSuffixSetting(bool Enabled, int Version)
{
    public const int NeverSetVersion = -1;
}

/// <summary>
/// The Administrator's temporary switch that ends every newly minted Case/PO
/// with <see cref="CaseReferenceFormat.ReferenceSuffix"/>, so a Pegasus
/// reference never collides with an old-system case number. It ships on;
/// switching it off mints without the suffix and leaves every Case that
/// already carries it as it is.
/// </summary>
public interface ICaseReferenceSuffixControl
{
    /// <summary>The switch as stored, with the version a save of it names.</summary>
    Task<CaseReferenceSuffixSetting> ReadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Sets the switch, under the version it was read at. Throws
    /// <see cref="Workflow.WorkflowConfigurationVersionConflictException"/> and writes
    /// nothing when another save has moved it on.
    /// </summary>
    Task<bool> SetEnabledAsync(
        bool enabled,
        int expectedVersion,
        ActionActor actor,
        string operationKey,
        CancellationToken cancellationToken);
}
