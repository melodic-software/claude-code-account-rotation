namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// Local host identity, human-readable label, fleet role, and optional mesh
/// listener binding.
/// </summary>
public sealed record MachineConfiguration(
    MachineId Id,
    string Label,
    MachineRole Role,
    string? MeshListenAddress = null)
{
    public static MachineConfiguration Default { get; } = new(MachineId.Local, MachineId.Local.Value, MachineRole.Standalone);
}
