using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class PeerScopePolicyTests
{
    [Fact]
    public void LocalWslCanOnlyExchangeSingleSlotAndReportTelemetry()
    {
        PeerScopePolicy.CanMutateControlPlane(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanAccessCiSecrets(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.LocalWsl).ShouldBeTrue();
        PeerScopePolicy.CanSyncRead(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanSyncWrite(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanPullParkedFamily(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanReportTelemetry(PeerScope.LocalWsl).ShouldBeTrue();
    }

    [Fact]
    public void FullOperatorHasFullCapabilities()
    {
        PeerScopePolicy.CanMutateControlPlane(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanReadRoster(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanAccessCiSecrets(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanSyncRead(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanSyncWrite(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanPullParkedFamily(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanReportTelemetry(PeerScope.FullOperator).ShouldBeTrue();
    }

    [Fact]
    public void SingleSlotLeasedCanOnlyExchangeSingleSlotAndReportTelemetry()
    {
        PeerScopePolicy.CanMutateControlPlane(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanAccessCiSecrets(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.SingleSlotLeased).ShouldBeTrue();
        PeerScopePolicy.CanSyncRead(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanSyncWrite(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanPullParkedFamily(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanReportTelemetry(PeerScope.SingleSlotLeased).ShouldBeTrue();
    }

    [Fact]
    public void ReadOnlyTelemetryCanReadRosterSyncReadAndReportTelemetryButNotSyncWrite()
    {
        PeerScopePolicy.CanMutateControlPlane(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(PeerScope.ReadOnlyTelemetry).ShouldBeTrue();
        PeerScopePolicy.CanAccessCiSecrets(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanSyncRead(PeerScope.ReadOnlyTelemetry).ShouldBeTrue();
        PeerScopePolicy.CanSyncWrite(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanPullParkedFamily(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanReportTelemetry(PeerScope.ReadOnlyTelemetry).ShouldBeTrue();
    }

    [Fact]
    public void UnknownScopeFailsClosedWithArgumentOutOfRange()
    {
        var invalid = (PeerScope)999;

        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanMutateControlPlane(invalid));
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanReadRoster(invalid));
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanAccessCiSecrets(invalid));
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanExchangeSingleSlot(invalid));
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanSyncRead(invalid));
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanSyncWrite(invalid));
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanPullParkedFamily(invalid));
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanReportTelemetry(invalid));
    }
}
