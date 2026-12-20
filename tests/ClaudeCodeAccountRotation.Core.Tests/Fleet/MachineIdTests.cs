using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class MachineIdTests
{
    [Fact]
    public void LocalConstantUsesCanonicalValue()
    {
        MachineId.Local.Value.ShouldBe("local");
        MachineId.Local.ToString().ShouldBe("local");
    }

    [Theory]
    [InlineData("local")]
    [InlineData("workstation-1")]
    [InlineData("build_box_02")]
    [InlineData("a")]
    [InlineData("9")]
    public void ParseAcceptsSafeSingleSegmentIdentifiers(string value)
    {
        Result<MachineId, string> result = MachineId.Parse(value);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Value.ShouldBe(value);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("   ", "whitespace")]
    [InlineData(" local", "whitespace")]
    [InlineData("local ", "whitespace")]
    [InlineData("Workstation", "lowercase")]
    [InlineData("a/b", "path separator")]
    [InlineData("a\\b", "path separator")]
    [InlineData("..", "dot")]
    [InlineData(".", "dot")]
    [InlineData("host.local", "dot")]
    [InlineData("-host", "begin or end")]
    [InlineData("host-", "begin or end")]
    [InlineData("_host", "begin or end")]
    [InlineData("host_", "begin or end")]
    [InlineData("con", "reserved")]
    [InlineData("nul", "reserved")]
    [InlineData("com1", "reserved")]
    [InlineData("lpt9", "reserved")]
    public void ParseRefusesUnsafeOrMalformedValues(string value, string expectedReasonFragment)
    {
        Result<MachineId, string> result = MachineId.Parse(value);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain(expectedReasonFragment);
    }

    [Fact]
    public void ParseRefusesValuesLongerThanMaximumLength()
    {
        string tooLong = new('a', MachineId.MaximumLength + 1);

        MachineId.Parse(tooLong).IsFailure.ShouldBeTrue();
    }
}
