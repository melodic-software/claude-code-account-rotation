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
        PeerScopePolicy.CanCheckoutTravelReserve(PeerScope.LocalWsl).ShouldBeFalse();
        PeerScopePolicy.CanReportTelemetry(PeerScope.LocalWsl).ShouldBeTrue();
    }

    [Fact]
    public void FullOperatorHasFullCapabilities()
    {
        PeerScopePolicy.CanMutateControlPlane(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanReadRoster(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanAccessCiSecrets(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanCheckoutTravelReserve(PeerScope.FullOperator).ShouldBeTrue();
        PeerScopePolicy.CanReportTelemetry(PeerScope.FullOperator).ShouldBeTrue();
    }

    [Fact]
    public void SingleSlotLeasedCanOnlyExchangeSingleSlotAndReportTelemetry()
    {
        PeerScopePolicy.CanMutateControlPlane(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanAccessCiSecrets(PeerScope.SingleSlotLeased).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.SingleSlotLeased).ShouldBeTrue();
        PeerScopePolicy.CanCheckoutTravelReserve(PeerScope.SingleSlotLeased).ShouldBeTrue();
        PeerScopePolicy.CanReportTelemetry(PeerScope.SingleSlotLeased).ShouldBeTrue();
    }

    [Fact]
    public void ReadOnlyTelemetryCanReadRosterAndReportTelemetryOnly()
    {
        PeerScopePolicy.CanMutateControlPlane(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanReadRoster(PeerScope.ReadOnlyTelemetry).ShouldBeTrue();
        PeerScopePolicy.CanAccessCiSecrets(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanExchangeSingleSlot(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
        PeerScopePolicy.CanCheckoutTravelReserve(PeerScope.ReadOnlyTelemetry).ShouldBeFalse();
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
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanCheckoutTravelReserve(invalid));
        Should.Throw<ArgumentOutOfRangeException>(() => PeerScopePolicy.CanReportTelemetry(invalid));
    }
}
