namespace ClaudeCodeAccountRotation.Core.Fleet;

public sealed record MachineConfiguration(
    MachineId Id,
    string Label,
    MachineRole Role,
    string? MeshListenAddress = null,
    bool SyncPaused = false)
{
    public static MachineConfiguration Default { get; } = new(MachineId.Local, MachineId.Local.Value, MachineRole.Standalone);
}
