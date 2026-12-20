using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class ProtocolVersionTests
{
    [Fact]
    public void CurrentAndMinimumCompatibleMatchExpectedVersions()
    {
        ProtocolVersion.Current.Value.ShouldBe(2);
        ProtocolVersion.MinimumCompatible.Value.ShouldBe(2);
        ProtocolVersion.LegacyDefault.Value.ShouldBe(1);
        ProtocolVersion.Current.ToString().ShouldBe("v2");
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(3, false)]
    public void CurrentCompatibilityChecksInclusiveSupportedRange(int peerVersion, bool expectedCompatible)
    {
        ProtocolVersion.Current.IsCompatibleWith(new ProtocolVersion(peerVersion)).ShouldBe(expectedCompatible);
    }

    [Fact]
    public void FromWireTreatsAbsentVersionAsLegacyVersionOneAndRefusesIt()
    {
        var legacy = ProtocolVersion.FromWire(null);

        legacy.ShouldBe(ProtocolVersion.LegacyDefault);
        ProtocolVersion.Current.IsCompatibleWith(legacy).ShouldBeFalse();
    }

    [Fact]
    public void FromWirePreservesExplicitWireVersion()
    {
        ProtocolVersion.FromWire(2).ShouldBe(ProtocolVersion.Current);
        ProtocolVersion.Current.IsCompatibleWith(ProtocolVersion.FromWire(3)).ShouldBeFalse();
        ProtocolVersion.Current.IsCompatibleWith(ProtocolVersion.FromWire(0)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ParseRefusesNonPositiveVersions(int raw)
    {
        ProtocolVersion.Parse(raw).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void ParseAcceptsPositiveVersions()
    {
        Result<ProtocolVersion, string> parsed = ProtocolVersion.Parse(2);

        parsed.IsSuccess.ShouldBeTrue();
        parsed.Value.ShouldBe(ProtocolVersion.Current);
    }

    [Fact]
    public void PeerDashboardDefaultsProtocolVersionToNullAndResolvesLegacyVersionOne()
    {
        PeerDashboard legacy = new(SideName.Wsl, null, null, null, "3.6.0");

        legacy.ProtocolVersion.ShouldBeNull();
        legacy.EffectiveProtocolVersion.ShouldBe(ProtocolVersion.LegacyDefault);

        PeerDashboard current = legacy with { ProtocolVersion = ProtocolVersion.Current.Value };
        current.ProtocolVersion.ShouldBe(2);
        current.EffectiveProtocolVersion.ShouldBe(ProtocolVersion.Current);
    }
}
