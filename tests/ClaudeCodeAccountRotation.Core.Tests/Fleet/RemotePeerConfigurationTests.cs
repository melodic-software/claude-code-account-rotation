using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class RemotePeerConfigurationTests
{
    [Fact]
    public void RemotePeerGroupsEndpointAndPolicyCleanly()
    {
        MachineId machine = MachineId.Parse("laptop-1").Value;
        Uri baseUri = new("https://100.64.0.20:48212");
        RemotePeerEndpoint endpoint = new(PeerTransportKind.DirectMesh, baseUri, "ed25519:abc123");
        RemotePeerPolicy policy = new(PeerScope.SingleSlotLeased, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget);
        RemotePeerConfiguration peer = new(machine, "Laptop", endpoint, policy);

        peer.Machine.ShouldBe(machine);
        peer.Label.ShouldBe("Laptop");
        peer.Endpoint.Transport.ShouldBe(PeerTransportKind.DirectMesh);
        peer.Endpoint.BaseUri.ShouldBe(baseUri);
        peer.Endpoint.PinnedPublicKey.ShouldBe("ed25519:abc123");
        peer.Policy.Scope.ShouldBe(PeerScope.SingleSlotLeased);
        peer.Policy.Sides.ShouldBe([SideName.Windows, SideName.Wsl]);
        peer.Policy.CommitBudget.ShouldBe(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void RecordEqualityComparesValueObjects()
    {
        MachineId machine = MachineId.Parse("edge-1").Value;
        Uri baseUri = new("https://100.64.0.21:48212");
        SideName[] sides = [SideName.Wsl];

        RemotePeerConfiguration first = new(
            machine,
            "Edge",
            new RemotePeerEndpoint(PeerTransportKind.OutboundRelay, baseUri, "ed25519:key1"),
            new RemotePeerPolicy(PeerScope.ReadOnlyTelemetry, sides, TimeSpan.FromSeconds(15)));

        RemotePeerConfiguration second = new(
            machine,
            "Edge",
            new RemotePeerEndpoint(PeerTransportKind.OutboundRelay, baseUri, "ed25519:key1"),
            new RemotePeerPolicy(PeerScope.ReadOnlyTelemetry, sides, TimeSpan.FromSeconds(15)));

        first.ShouldBe(second);
    }
}
