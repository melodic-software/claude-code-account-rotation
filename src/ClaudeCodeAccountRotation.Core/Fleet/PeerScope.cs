namespace ClaudeCodeAccountRotation.Core.Fleet;

public enum PeerScope
{
    LocalWsl,

    FullOperator,

    SingleSlotLeased,

    ReadOnlyTelemetry,
}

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
