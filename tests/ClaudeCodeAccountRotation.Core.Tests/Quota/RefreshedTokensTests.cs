using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Tests.Quota;

public sealed class RefreshedTokensTests
{
    [Fact]
    public void TheTextOfRefreshedTokensContainsNeitherToken()
    {
        RefreshedTokens tokens = new("access-secret", "refresh-secret", DateTimeOffset.UnixEpoch, LoginExpiresAt: null, Scopes: []);

        string text = $"{tokens}";

        text.ShouldNotContain(tokens.AccessToken);
        text.ShouldNotContain(tokens.RefreshToken);
    }
}
