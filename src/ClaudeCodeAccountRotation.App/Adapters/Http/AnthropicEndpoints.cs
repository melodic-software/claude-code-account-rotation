using System.Globalization;
using System.Net;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Adapters.Http;

internal static class AnthropicEndpoints
{
    public const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";

    public const string TokenUrl = "https://platform.claude.com/v1/oauth/token";

    public const string OAuthBeta = "oauth-2025-04-20";

    public const string AdminApiKeysUrl = "https://api.anthropic.com/v1/organizations/api_keys";

    public const string ApiVersion = "2023-06-01";

    // A refresh token is bound to the client it was issued to, so a refresh must name Claude Code's own id:
    // https://datatracker.ietf.org/doc/html/rfc6749#section-6
    public const string ClaudeCodeClientId = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";

    public const string HomeUrl = "https://github.com/melodic-software/claude-code-account-rotation";

    public static readonly IReadOnlyDictionary<string, Uri> AccountPages = new Dictionary<string, Uri>(StringComparer.Ordinal)
    {
        ["claude-ai"] = new("https://claude.ai/"),
        ["keys"] = new("https://platform.claude.com/settings/keys"),
        ["admin-keys"] = new("https://platform.claude.com/settings/admin-keys"),
    };

    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    public static string UserAgent(string productToken, string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(productToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        int suffix = version.IndexOf('+', StringComparison.Ordinal);
        string product = suffix < 0 ? version : version[..suffix];
        return productToken + "/" + product + " (+" + HomeUrl + ")";
    }

    public static UsageReadFailure Failure(HttpResponseMessage response, TimeProvider timeProvider) =>
        response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => new UsageReadFailure(UsageReadFailureKind.Unauthorized, "the access token was rejected (401)"),
            HttpStatusCode.TooManyRequests => new UsageReadFailure(
                UsageReadFailureKind.RateLimited,
                "the endpoint is rate limiting this token (429)",
                RetryAfter(response, timeProvider)),
            _ => new UsageReadFailure(
                UsageReadFailureKind.Transport,
                "the endpoint answered " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)),
        };

    public static readonly TimeSpan MaximumRetryAfter = TimeSpan.FromHours(1);

    private static TimeSpan? RetryAfter(HttpResponseMessage response, TimeProvider timeProvider)
    {
        System.Net.Http.Headers.RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header?.Delta is TimeSpan delta)
        {
            return Clamp(delta);
        }

        if (header?.Date is DateTimeOffset date)
        {
            return Clamp(date - timeProvider.GetUtcNow());
        }

        return null;
    }

    private static TimeSpan Clamp(TimeSpan wait)
    {
        if (wait < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return wait > MaximumRetryAfter ? MaximumRetryAfter : wait;
    }
}
