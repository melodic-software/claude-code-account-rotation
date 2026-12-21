namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// Local host identity, human-readable label, fleet role, optional mesh
/// listener binding, and sync pause toggle.
/// </summary>
public sealed record MachineConfiguration(
    MachineId Id,
    string Label,
    MachineRole Role,
    string? MeshListenAddress = null,
    bool SyncPaused = false)
{
    public static MachineConfiguration Default { get; } = new(MachineId.Local, MachineId.Local.Value, MachineRole.Standalone);
}
