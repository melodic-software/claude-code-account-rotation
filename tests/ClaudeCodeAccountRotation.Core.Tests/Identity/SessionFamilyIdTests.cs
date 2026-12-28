using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Tests.Identity;

public sealed class SessionFamilyIdTests
{
    [Theory]
    [InlineData("default")]
    [InlineData("s2")]
    [InlineData("s3")]
    [InlineData("wsl-secondary")]
    [InlineData("0")]
    [InlineData("a1234567890123456789012345678901")]
    public void ParseAcceptsValidSlugs(string value)
    {
        Result<SessionFamilyId, string> result = SessionFamilyId.Parse(value);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Value.ShouldBe(value);
        result.Value.ToString().ShouldBe(value);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" s2")]
    [InlineData("s2 ")]
    [InlineData("-s2")]
    [InlineData("S2")]
    [InlineData("s_2")]
    [InlineData("../s2")]
    [InlineData("a\\b")]
    [InlineData("con")]
    [InlineData("nul")]
    [InlineData("a12345678901234567890123456789012")]
    public void ParseRejectsInvalidSlugs(string value)
    {
        Result<SessionFamilyId, string> result = SessionFamilyId.Parse(value);

        result.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("a/b", "separator")]
    [InlineData("s2.json", "dot")]
    [InlineData("a b", "whitespace")]
    [InlineData("a\u0001b", "control")]
    [InlineData("com\u00b9", "hyphens")]
    [InlineData("com1", "reserved")]
    public void ParseExplainsWhyTheSegmentIsInvalid(string value, string expectedReasonFragment) =>
        SessionFamilyId.Parse(value).Error.ShouldContain(expectedReasonFragment);

    [Fact]
    public void DefaultIdentifiesPrimaryFamilyOnly()
    {
        SessionFamilyId.Default.Value.ShouldBe("default");
        SessionFamilyId.Default.IsDefault.ShouldBeTrue();
        SessionFamilyId.Parse("s2").Value.IsDefault.ShouldBeFalse();
    }
}
