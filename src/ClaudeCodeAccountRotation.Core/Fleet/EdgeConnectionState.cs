namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>Current connectivity mode of an edge rotation host.</summary>
public enum EdgeConnectionMode
{
    OnlineProxied,
    OfflineDegraded,
}

/// <summary>Snapshot of an edge host's connectivity to its primary leader and local reserve count.</summary>
public sealed record EdgeStatus(
    EdgeConnectionMode Mode,
    MachineId? PrimaryMachine,
    DateTimeOffset? LastSyncedAt,
    int ReserveSlotCount,
    string Detail);
