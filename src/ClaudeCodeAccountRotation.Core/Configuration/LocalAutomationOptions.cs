namespace ClaudeCodeAccountRotation.Core.Configuration;

public sealed record LocalAutomationOptions(
    bool Enabled = false,
    int FiveHourThresholdPercent = LocalAutomationOptions.DefaultFiveHourThresholdPercent,
    int SevenDayThresholdPercent = LocalAutomationOptions.DefaultSevenDayThresholdPercent,
    int ActiveRefreshIntervalMinutes = LocalAutomationOptions.DefaultActiveRefreshIntervalMinutes,
    int CooldownMinutes = LocalAutomationOptions.DefaultCooldownMinutes,
    bool IncludeRemotePeers = false,
    bool AllowMcpLocalSwitch = false,
    bool AllowMcpPolicyUpdates = false,
    int? AdmitFiveHourMaxPercent = null,
    int? AdmitSevenDayMaxPercent = null)
{
    public const int DefaultFiveHourThresholdPercent = 88;

    public const int DefaultSevenDayThresholdPercent = 94;

    public const int MinThresholdPercent = 70;

    public const int MaxThresholdPercent = 99;

    public const int MinAdmitPercent = 50;

    public const int DefaultActiveRefreshIntervalMinutes = 5;

    public const int MinActiveRefreshIntervalMinutes = 2;

    public const int MaxActiveRefreshIntervalMinutes = 60;

    public const int DefaultCooldownMinutes = 5;

    public const int MinCooldownMinutes = 1;

    public const int MaxCooldownMinutes = 60;

    public int EffectiveAdmitFiveHourMaxPercent => AdmitFiveHourMaxPercent ?? FiveHourThresholdPercent;

    public int EffectiveAdmitSevenDayMaxPercent => AdmitSevenDayMaxPercent ?? SevenDayThresholdPercent;

    public static LocalAutomationOptions Default { get; } = new();
}
