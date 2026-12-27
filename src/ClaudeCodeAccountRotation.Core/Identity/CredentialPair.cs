using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.Core.Identity;

public sealed record CredentialPair
{
    private CredentialPair(
        JsonObject raw,
        string accessToken,
        string refreshToken,
        DateTimeOffset accessTokenExpiresAt,
        DateTimeOffset? loginExpiresAt,
        IReadOnlyList<string> scopes)
    {
        Raw = raw;
        AccessToken = accessToken;
        RefreshToken = refreshToken;
        AccessTokenExpiresAt = accessTokenExpiresAt;
        LoginExpiresAt = loginExpiresAt;
        Scopes = scopes;
        Fingerprint = RefreshTokenFingerprint.FromRefreshToken(refreshToken);
    }

    public JsonObject Raw { get; }

    public string AccessToken { get; }

    public string RefreshToken { get; }

    public DateTimeOffset AccessTokenExpiresAt { get; }

    public DateTimeOffset? LoginExpiresAt { get; }

    public RefreshTokenFingerprint Fingerprint { get; }

    public IReadOnlyList<string> Scopes { get; }

    public const string LacksTokensReason = "credential file lacks accessToken or refreshToken";

    public static bool IsTokenAbsence(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Message.Contains(LacksTokensReason, StringComparison.Ordinal);
    }

    public static bool IsLoggedOut(JsonObject raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return raw["claudeAiOauth"] is not JsonObject oauth || oauth["refreshToken"] switch
        {
            null => true,
            JsonValue value when value.TryGetValue(out string? token) => token.Length == 0,
            _ => false,
        };
    }

    public static Result<CredentialPair, string> FromJson(JsonObject raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw["claudeAiOauth"] is not JsonObject oauth)
        {
            return Result<CredentialPair, string>.Failure("credential file has no claudeAiOauth object");
        }

        string? accessToken = oauth["accessToken"]?.GetValue<string>();
        string? refreshToken = oauth["refreshToken"]?.GetValue<string>();
        if (string.IsNullOrEmpty(accessToken) || string.IsNullOrEmpty(refreshToken))
        {
            return Result<CredentialPair, string>.Failure(LacksTokensReason);
        }

        if (oauth["expiresAt"] is not JsonValue expiresAtValue || !expiresAtValue.TryGetValue(out long expiresAtMilliseconds))
        {
            return Result<CredentialPair, string>.Failure("credential file lacks a numeric expiresAt");
        }

        DateTimeOffset? loginExpiresAt = oauth["refreshTokenExpiresAt"] is JsonValue loginValue && loginValue.TryGetValue(out long loginMilliseconds)
            ? DateTimeOffset.FromUnixTimeMilliseconds(loginMilliseconds)
            : null;

        List<string> scopes = [];
        if (oauth["scopes"] is JsonArray scopeArray)
        {
            foreach (JsonNode? scope in scopeArray)
            {
                if (scope is JsonValue scopeValue && scopeValue.TryGetValue(out string? scopeText) && scopeText is not null)
                {
                    scopes.Add(scopeText);
                }
            }
        }

        return Result<CredentialPair, string>.Success(new CredentialPair(
            raw,
            accessToken,
            refreshToken,
            DateTimeOffset.FromUnixTimeMilliseconds(expiresAtMilliseconds),
            loginExpiresAt,
            scopes));
    }

    public override string ToString() => "CredentialPair(" + Fingerprint.Sha256Hex[..12] + ")";
}
