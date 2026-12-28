using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class PeerScopePolicyTests
{
    [Fact]
    public void EveryScopeHasAnExplicitAccessPolicy()
    {
        foreach (PeerScope scope in Enum.GetValues<PeerScope>())
        {
            Should.NotThrow(() => PeerScopePolicy.CanMutateControlPlane(scope));
            Should.NotThrow(() => PeerScopePolicy.CanReadRoster(scope));
            Should.NotThrow(() => PeerScopePolicy.CanAccessCiSecrets(scope));
            Should.NotThrow(() => PeerScopePolicy.CanExchangeSingleSlot(scope));
            Should.NotThrow(() => PeerScopePolicy.CanSyncRead(scope));
            Should.NotThrow(() => PeerScopePolicy.CanSyncWrite(scope));
            Should.NotThrow(() => PeerScopePolicy.CanPullParkedFamily(scope));
            Should.NotThrow(() => PeerScopePolicy.CanReportTelemetry(scope));
        }
    }

    [Theory]
    [InlineData(PeerScope.LocalWsl)]
    [InlineData(PeerScope.SingleSlotLeased)]
    public void SingleSlotScopesCanOnlyExchangeSingleSlotAndReportTelemetry(PeerScope scope)
    {
        PeerScopePolicy.CanMutateControlPlane(scope).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(scope).ShouldBeFalse();
        PeerScopePolicy.CanAccessCiSecrets(scope).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(scope).ShouldBeTrue();
        PeerScopePolicy.CanSyncRead(scope).ShouldBeFalse();
        PeerScopePolicy.CanSyncWrite(scope).ShouldBeFalse();
        PeerScopePolicy.CanPullParkedFamily(scope).ShouldBeFalse();
        PeerScopePolicy.CanReportTelemetry(scope).ShouldBeTrue();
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
