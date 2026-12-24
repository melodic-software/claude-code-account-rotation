namespace ClaudeCodeAccountRotation.Core.Configuration;

/// <summary>
/// Configurable, conservative-by-default CI failover and burn-order policy
/// persisted in <c>config.json</c>. Both auto-rotation flags default to false.
/// </summary>
public sealed record CiAutomationOptions(
    bool ApiKeyAutoRotationEnabled = false,
    bool OAuthCiAutoRotationEnabled = false,
    int RotateThresholdPercent = CiAutomationOptions.DefaultRotateThresholdPercent,
    bool RequeueLimitFailedRuns = true,
    bool AvoidLocalLiveHolders = true,
    int StaleThresholdMinutes = CiAutomationOptions.DefaultStaleThresholdMinutes,
    int BurnNowWindowHours = CiAutomationOptions.DefaultBurnNowWindowHours,
    string? WebhookEndpoint = null,
    bool AllowMcpSmartRotate = false)
{
    public const int DefaultRotateThresholdPercent = 95;

    public const int MinRotateThresholdPercent = 70;

    public const int MaxRotateThresholdPercent = 100;

    public const int DefaultStaleThresholdMinutes = 30;

    public const int MinStaleThresholdMinutes = 5;

    public const int MaxStaleThresholdMinutes = 1440;

    public const int DefaultBurnNowWindowHours = 36;

    public const int MinBurnNowWindowHours = 1;

    public const int MaxBurnNowWindowHours = 168;

    public static CiAutomationOptions Default { get; } = new();

    public static bool TryParseWebhookUrl(string? raw, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        if (parsed.Scheme == Uri.UriSchemeHttps)
        {
            uri = parsed;
            return true;
        }

        if (parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback)
        {
            uri = parsed;
            return true;
        }

        return false;
    }
}
