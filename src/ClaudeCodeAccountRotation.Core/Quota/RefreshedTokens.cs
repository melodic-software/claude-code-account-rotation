using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Quota;

public sealed record RefreshedTokens(
    string AccessToken,
    string RefreshToken,
    DateTimeOffset AccessTokenExpiresAt,
    DateTimeOffset? LoginExpiresAt,
    IReadOnlyList<string> Scopes)
{
    public RefreshTokenFingerprint Fingerprint { get; } = RefreshTokenFingerprint.FromRefreshToken(RefreshToken);

    // Generated record ToString: https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/builtin-types/record#built-in-formatting-for-display
    public override string ToString() => "RefreshedTokens(" + Fingerprint.Sha256Hex[..12] + ")";
}
