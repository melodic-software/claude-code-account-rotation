namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>Least-privilege authorization scope granted to a peer in the fleet.</summary>
public enum PeerScope
{
    /// <summary>A same-machine WSL follower sharing the local volume mailbox.</summary>
    LocalWsl,

    /// <summary>A fully trusted operator host permitted full control-plane access.</summary>
    FullOperator,

    /// <summary>A remote host leased at most one credential slot with no roster or CI access.</summary>
    SingleSlotLeased,

    /// <summary>An observer permitted read-only fleet visibility and telemetry reporting only.</summary>
    ReadOnlyTelemetry,
}

/// <summary>Pure capability checks derived from a peer's <see cref="PeerScope"/>.</summary>
public static class PeerScopePolicy
{
    public static bool CanMutateControlPlane(PeerScope scope) => scope switch
    {
        PeerScope.FullOperator => true,
        PeerScope.LocalWsl or PeerScope.SingleSlotLeased or PeerScope.ReadOnlyTelemetry => false,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    public static bool CanReadRoster(PeerScope scope) => scope switch
    {
        PeerScope.FullOperator or PeerScope.ReadOnlyTelemetry => true,
        PeerScope.LocalWsl or PeerScope.SingleSlotLeased => false,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    public static bool CanAccessCiSecrets(PeerScope scope) => scope switch
    {
        PeerScope.FullOperator => true,
        PeerScope.LocalWsl or PeerScope.SingleSlotLeased or PeerScope.ReadOnlyTelemetry => false,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    public static bool CanExchangeSingleSlot(PeerScope scope) => scope switch
    {
        PeerScope.LocalWsl or PeerScope.FullOperator or PeerScope.SingleSlotLeased => true,
        PeerScope.ReadOnlyTelemetry => false,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    public static bool CanSyncRead(PeerScope scope) => scope switch
    {
        PeerScope.FullOperator or PeerScope.ReadOnlyTelemetry => true,
        PeerScope.LocalWsl or PeerScope.SingleSlotLeased => false,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    public static bool CanSyncWrite(PeerScope scope) => scope switch
    {
        PeerScope.FullOperator => true,
        PeerScope.LocalWsl or PeerScope.SingleSlotLeased or PeerScope.ReadOnlyTelemetry => false,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    public static bool CanPullParkedFamily(PeerScope scope) => scope switch
    {
        PeerScope.FullOperator => true,
        PeerScope.LocalWsl or PeerScope.SingleSlotLeased or PeerScope.ReadOnlyTelemetry => false,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };

    public static bool CanReportTelemetry(PeerScope scope) => scope switch
    {
        PeerScope.LocalWsl or PeerScope.FullOperator or PeerScope.SingleSlotLeased or PeerScope.ReadOnlyTelemetry => true,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, null),
    };
}
