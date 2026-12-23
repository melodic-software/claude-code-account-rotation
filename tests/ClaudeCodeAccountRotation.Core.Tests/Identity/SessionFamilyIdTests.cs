using ClaudeCodeAccountRotation.Core;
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
    [InlineData("s2.json")]
    [InlineData("../s2")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("con")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("a12345678901234567890123456789012")]
    public void ParseRejectsInvalidSlugs(string value)
    {
        Result<SessionFamilyId, string> result = SessionFamilyId.Parse(value);

        result.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("a/b", "a session family id must not contain a path separator")]
    [InlineData("a\\b", "a session family id must not contain a path separator")]
    [InlineData("a.b", "a session family id must not contain a dot")]
    [InlineData("a b", "a session family id must not contain whitespace")]
    [InlineData("a\u0001b", "a session family id must not contain a control character")]
    [InlineData("aB", "a session family id holds only lowercase ASCII letters, digits, and hyphens")]
    [InlineData("com\u00b9", "a session family id holds only lowercase ASCII letters, digits, and hyphens")]
    [InlineData("com1", "a session family id must not be a reserved device name")]
    public void ParseNamesTheExactReasonForEachRefusal(string value, string expected) =>
        SessionFamilyId.Parse(value).Error.ShouldBe(expected);

    [Fact]
    public void DefaultIdentifiesPrimaryFamilyOnly()
    {
        SessionFamilyId.Default.Value.ShouldBe("default");
        SessionFamilyId.Default.IsDefault.ShouldBeTrue();
        SessionFamilyId.Parse("s2").Value.IsDefault.ShouldBeFalse();
    }
}
