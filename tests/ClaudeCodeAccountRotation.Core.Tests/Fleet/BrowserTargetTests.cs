using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class BrowserTargetTests
{
    [Theory]
    [InlineData(null, BrowserTarget.Local)]
    [InlineData("", BrowserTarget.Local)]
    [InlineData("   ", BrowserTarget.Local)]
    [InlineData("local", BrowserTarget.Local)]
    [InlineData("LOCAL", BrowserTarget.Local)]
    [InlineData(" local ", BrowserTarget.Local)]
    [InlineData("caller", BrowserTarget.Caller)]
    [InlineData("CALLER", BrowserTarget.Caller)]
    [InlineData(" caller ", BrowserTarget.Caller)]
    public void ParseResolvesValidAndDefaultTargets(string? raw, BrowserTarget expected)
    {
        Result<BrowserTarget, string> result = BrowserTargetParser.Parse(raw);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBe(expected);
    }

    [Theory]
    [InlineData("remote")]
    [InlineData("browser")]
    [InlineData("local/caller")]
    public void ParseRefusesUnknownTargets(string raw)
    {
        Result<BrowserTarget, string> result = BrowserTargetParser.Parse(raw);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("local");
        result.Error.ShouldContain("caller");
    }

    [Fact]
    public void WireValueRoundTripsThroughParse()
    {
        BrowserTargetParser.Parse(BrowserTargetParser.ToWireValue(BrowserTarget.Local)).Value.ShouldBe(BrowserTarget.Local);
        BrowserTargetParser.Parse(BrowserTargetParser.ToWireValue(BrowserTarget.Caller)).Value.ShouldBe(BrowserTarget.Caller);
    }

    [Fact]
    public void ToWireValueRejectsUnknownEnumValue()
    {
        var invalid = (BrowserTarget)99;

        Should.Throw<ArgumentOutOfRangeException>(() => BrowserTargetParser.ToWireValue(invalid));
    }
}
