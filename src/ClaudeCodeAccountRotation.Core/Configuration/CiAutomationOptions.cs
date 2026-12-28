namespace ClaudeCodeAccountRotation.Core.Configuration;

public sealed record CiAutomationOptions(
    bool ApiKeyAutoRotationEnabled = false,
    bool OAuthCiAutoRotationEnabled = false,
    int RotateThresholdPercent = CiAutomationOptions.DefaultRotateThresholdPercent,
    bool RequeueLimitFailedRuns = true,
    bool AvoidLocalLiveHolders = true,
    int StaleThresholdMinutes = CiAutomationOptions.DefaultStaleThresholdMinutes,
    int BurnNowWindowHours = CiAutomationOptions.DefaultBurnNowWindowHours,
    string? WebhookEndpoint = null,
    bool AllowMcpSmartRotate = false,
    int? FiveHourThresholdPercent = null,
    int? SevenDayThresholdPercent = null,
    bool AllowOverlapFallback = false,
    int OverlapMaxUsedPercent = CiAutomationOptions.DefaultOverlapMaxUsedPercent,
    bool ActiveRefreshEnabled = false,
    int ActiveRefreshIntervalMinutes = CiAutomationOptions.DefaultActiveRefreshIntervalMinutes)
{
    public const int DefaultRotateThresholdPercent = 95;

    public const int MinRotateThresholdPercent = 70;

    public const int MaxRotateThresholdPercent = 100;

    public const int DefaultFiveHourThresholdPercent = 88;

    public const int DefaultSevenDayThresholdPercent = 94;

    public const int DefaultOverlapMaxUsedPercent = 96;

    public const int MinOverlapMaxUsedPercent = 80;

    public const int MaxOverlapMaxUsedPercent = 99;

    public const int DefaultActiveRefreshIntervalMinutes = 5;

    public const int MinActiveRefreshIntervalMinutes = 2;

    public const int MaxActiveRefreshIntervalMinutes = 60;

    public const int DefaultStaleThresholdMinutes = 30;

    public const int MinStaleThresholdMinutes = 5;

    public const int MaxStaleThresholdMinutes = 1440;

    public const int DefaultBurnNowWindowHours = 36;

    public const int MinBurnNowWindowHours = 1;

    public const int MaxBurnNowWindowHours = 168;

    public const string DefaultCreditStopReason = "key-credit-stop";

    public const string DefaultCreditStopArtifactPrefix = DefaultCreditStopReason + "-";

    public static CiAutomationOptions Default { get; } = new();

    public int EffectiveFiveHourThresholdPercent => FiveHourThresholdPercent ?? RotateThresholdPercent;

    public int EffectiveSevenDayThresholdPercent => SevenDayThresholdPercent ?? RotateThresholdPercent;

    public static string CreditStopMarkerNameFor(string secretName) => DefaultCreditStopArtifactPrefix + secretName;

    public static bool IsCreditStopMarker(string? artifactName) =>
        !string.IsNullOrWhiteSpace(artifactName)
        && artifactName.StartsWith(DefaultCreditStopArtifactPrefix, StringComparison.Ordinal);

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

        if (parsed.Scheme != Uri.UriSchemeHttps
            && !(parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback))
        {
            return false;
        }

        uri = parsed;
        return true;
    }
}
