using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class EdgeConnectionStateTests
{
    [Fact]
    public void EdgeStatusCapturesOnlineProxiedState()
    {
        MachineId primary = MachineId.Parse("desktop-1").Value;
        DateTimeOffset syncedAt = new(2026, 12, 20, 4, 25, 0, TimeSpan.Zero);

        EdgeStatus status = new(EdgeConnectionMode.OnlineProxied, primary, syncedAt, ReserveSlotCount: 2, Detail: "connected to primary");

        status.Mode.ShouldBe(EdgeConnectionMode.OnlineProxied);
        status.PrimaryMachine.ShouldBe(primary);
        status.LastSyncedAt.ShouldBe(syncedAt);
        status.ReserveSlotCount.ShouldBe(2);
        status.Detail.ShouldBe("connected to primary");
    }

    [Fact]
    public void EdgeStatusCapturesOfflineDegradedState()
    {
        EdgeStatus status = new(EdgeConnectionMode.OfflineDegraded, PrimaryMachine: null, LastSyncedAt: null, ReserveSlotCount: 1, Detail: "primary unreachable; serving local reserve");

        status.Mode.ShouldBe(EdgeConnectionMode.OfflineDegraded);
        status.PrimaryMachine.ShouldBeNull();
        status.LastSyncedAt.ShouldBeNull();
        status.ReserveSlotCount.ShouldBe(1);
        status.Detail.ShouldContain("reserve");
    }

    [Fact]
    public void MachineConfigurationDefaultsTravelReserveToNullAndPreservesConfiguredValue()
    {
        MachineConfiguration.Default.TravelReserve.ShouldBeNull();

        MachineId edge = MachineId.Parse("laptop-1").Value;
        TravelReserveConfiguration reserve = TravelReserveConfiguration.Create(3).Value;
        MachineConfiguration configured = new(edge, "Laptop", MachineRole.Edge, "100.64.0.20:48212", reserve);

        configured.TravelReserve.ShouldBe(reserve);
        configured.TravelReserve.ShouldNotBeNull().MaxSlots.ShouldBe(3);
    }
}
