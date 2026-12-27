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
    string? CreditStopArtifactPrefix = null)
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

    public const string DefaultCreditStopReason = "key-credit-stop";

    public const string DefaultCreditStopArtifactPrefix = DefaultCreditStopReason + "-";

    public static CiAutomationOptions Default { get; } = new();

    public string EffectiveCreditStopArtifactPrefix =>
        string.IsNullOrWhiteSpace(CreditStopArtifactPrefix)
            ? DefaultCreditStopArtifactPrefix
            : CreditStopArtifactPrefix.Trim();

    public string EffectiveCreditStopReason
    {
        get
        {
            string trimmed = EffectiveCreditStopArtifactPrefix.TrimEnd('-');
            return trimmed.Length > 0 ? trimmed : DefaultCreditStopReason;
        }
    }

    public string CreditStopMarkerNameFor(string secretName) => EffectiveCreditStopArtifactPrefix + secretName;

    public bool IsCreditStopMarker(string? artifactName) =>
        !string.IsNullOrWhiteSpace(artifactName)
        && artifactName.StartsWith(EffectiveCreditStopArtifactPrefix, StringComparison.Ordinal);

    public static bool IsValidCreditStopArtifactPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length is < 2 or > 64 || trimmed.TrimEnd('-').Length == 0)
        {
            return false;
        }

        foreach (char ch in trimmed)
        {
            bool allowed = char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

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
