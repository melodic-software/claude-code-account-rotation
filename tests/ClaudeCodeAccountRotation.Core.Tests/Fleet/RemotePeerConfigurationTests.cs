using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class RemotePeerConfigurationTests
{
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
        crossOsPolicy.IsInboundSideAuthorized(SideName.Windows).ShouldBeTrue();
        crossOsPolicy.IsInboundSideAuthorized(SideName.Wsl).ShouldBeTrue();
        crossOsPolicy.IsInboundSideAuthorized(new SideName("macos")).ShouldBeFalse();

        RemotePeerPolicy legacyExplicitPolicy = new(
            PeerScope.FullOperator,
            Sides: [SideName.Windows],
            RemotePeerPolicy.DefaultCommitBudget);

        legacyExplicitPolicy.IsInboundSideAuthorized(SideName.Windows).ShouldBeTrue();
        legacyExplicitPolicy.IsInboundSideAuthorized(SideName.Wsl).ShouldBeFalse();

        RemotePeerPolicy legacyDynamicPolicy = new(
            PeerScope.FullOperator,
            Sides: [],
            RemotePeerPolicy.DefaultCommitBudget);

        legacyDynamicPolicy.IsOutboundSideAuthorized(new SideName("macos"), ["macos"]).ShouldBeTrue();
        legacyDynamicPolicy.IsOutboundSideAuthorized(SideName.Wsl, ["macos"]).ShouldBeFalse();
        legacyDynamicPolicy.IsOutboundSideAuthorized(new SideName("macos"), reportedSides: null).ShouldBeFalse();
        legacyDynamicPolicy.IsInboundSideAuthorized(new SideName("linux")).ShouldBeFalse();
        legacyDynamicPolicy.IsInboundSideAuthorized(SideName.Wsl).ShouldBeFalse();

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

        denyAllInboundPolicy.IsInboundSideAuthorized(SideName.Windows).ShouldBeFalse();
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
