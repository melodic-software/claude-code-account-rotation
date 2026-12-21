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

    [Fact]
    public void PolicyInboundAndOutboundAuthorizationSplitsDirectionalAclsAndPreservesLegacyBehavior()
    {
        RemotePeerPolicy crossOsPolicy = new(
            PeerScope.FullOperator,
            Sides: [new SideName("macos")],
            RemotePeerPolicy.DefaultCommitBudget,
            InboundSides: [SideName.Windows, SideName.Wsl]);

        crossOsPolicy.IsOutboundSideAuthorized(new SideName("macos"), reportedSides: null).ShouldBeTrue();
        crossOsPolicy.IsOutboundSideAuthorized(SideName.Windows, reportedSides: null).ShouldBeFalse();
        crossOsPolicy.IsInboundSideAuthorized(SideName.Windows, static _ => false).ShouldBeTrue();
        crossOsPolicy.IsInboundSideAuthorized(SideName.Wsl, static _ => false).ShouldBeTrue();
        crossOsPolicy.IsInboundSideAuthorized(new SideName("macos"), static _ => true).ShouldBeFalse();

        RemotePeerPolicy legacyExplicitPolicy = new(
            PeerScope.FullOperator,
            Sides: [SideName.Windows],
            RemotePeerPolicy.DefaultCommitBudget);

        legacyExplicitPolicy.IsInboundSideAuthorized(SideName.Windows, static _ => false).ShouldBeTrue();
        legacyExplicitPolicy.IsInboundSideAuthorized(SideName.Wsl, static _ => true).ShouldBeFalse();

        RemotePeerPolicy legacyDynamicPolicy = new(
            PeerScope.FullOperator,
            Sides: [],
            RemotePeerPolicy.DefaultCommitBudget);

        legacyDynamicPolicy.IsOutboundSideAuthorized(new SideName("macos"), ["macos"]).ShouldBeTrue();
        legacyDynamicPolicy.IsOutboundSideAuthorized(SideName.Wsl, ["macos"]).ShouldBeFalse();
        legacyDynamicPolicy.IsOutboundSideAuthorized(new SideName("macos"), reportedSides: null).ShouldBeFalse();
        legacyDynamicPolicy.IsInboundSideAuthorized(new SideName("linux"), static side => side == new SideName("linux")).ShouldBeFalse();
        legacyDynamicPolicy.IsInboundSideAuthorized(SideName.Wsl, static side => side == new SideName("linux")).ShouldBeFalse();

        RemotePeerPolicy readOnlyDynamicPolicy = new(
            PeerScope.ReadOnlyTelemetry,
            Sides: [],
            RemotePeerPolicy.DefaultCommitBudget);

        readOnlyDynamicPolicy.IsOutboundSideAuthorized(new SideName("macos"), ["macos"]).ShouldBeFalse();

        RemotePeerPolicy denyAllInboundPolicy = new(
            PeerScope.FullOperator,
            Sides: [new SideName("macos")],
            RemotePeerPolicy.DefaultCommitBudget,
            InboundSides: []);

        denyAllInboundPolicy.IsInboundSideAuthorized(SideName.Windows, static _ => true).ShouldBeFalse();
    }

    [Theory]
    [InlineData("windows", true)]
    [InlineData("wsl", true)]
    [InlineData("macos", true)]
    [InlineData("linux", true)]
    [InlineData("linux_box-1", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData(" windows", false)]
    [InlineData("WSL", false)]
    [InlineData("../wsl", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("a:b", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("con", false)]
    public void SideNameIsValidSegmentMatchesTargetIdGrammar(string candidate, bool expected)
    {
        SideName.IsValidSegment(candidate).ShouldBe(expected);
        TargetId.Parse("node-1/" + candidate).IsSuccess.ShouldBe(expected);
    }
}
