using ClaudeCodeAccountRotation.Core.Providers;

namespace ClaudeCodeAccountRotation.Core.Tests.Providers;

public sealed class ProviderIdTests
{
    [Fact]
    public void ClaudeCodeConstantUsesCanonicalSlug()
    {
        ProviderId.ClaudeCode.Value.ShouldBe("claude-code");
        ProviderId.ClaudeCode.ToString().ShouldBe("claude-code");
    }

    [Theory]
    [InlineData("claude-code")]
    [InlineData("codex")]
    [InlineData("gemini-cli-2")]
    [InlineData("a")]
    [InlineData("0")]
    public void ParseAcceptsValidLowercaseSlugs(string value)
    {
        Result<ProviderId, string> result = ProviderId.Parse(value);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Value.ShouldBe(value);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("   ", "whitespace")]
    [InlineData(" claude-code", "whitespace")]
    [InlineData("claude-code ", "whitespace")]
    [InlineData("Claude-Code", "lowercase")]
    [InlineData("claude_code", "lowercase")]
    [InlineData("claude/code", "lowercase")]
    [InlineData("claude..code", "lowercase")]
    [InlineData("-claude", "begin or end")]
    [InlineData("claude-", "begin or end")]
    public void ParseRefusesInvalidSlugs(string value, string expectedReasonFragment)
    {
        Result<ProviderId, string> result = ProviderId.Parse(value);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain(expectedReasonFragment);
    }

    [Fact]
    public void ParseRefusesSlugsLongerThanMaximumLength()
    {
        string tooLong = new('a', ProviderId.MaximumLength + 1);

        ProviderId.Parse(tooLong).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void EqualityComparesSlugOrdinally()
    {
        ProviderId first = ProviderId.Parse("claude-code").Value;

        first.ShouldBe(ProviderId.ClaudeCode);
        first.ShouldNotBe(ProviderId.Parse("codex").Value);
    }
}
