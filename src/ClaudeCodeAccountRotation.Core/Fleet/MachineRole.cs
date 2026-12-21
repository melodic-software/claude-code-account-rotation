namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>The role a host plays in single-machine or multi-machine rotation.</summary>
public enum MachineRole
{
    Standalone,
    Peer,
    Primary,
    Edge,
}
