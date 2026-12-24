using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public enum CostSetting
{
    Unknown,
    Off,
    On,
}

public sealed record CostSettingsAnswer(CostSetting AutoReload, CostSetting ExtraUsage)
{
    public static readonly CostSettingsAnswer None = new(CostSetting.Unknown, CostSetting.Unknown);

    public bool BothOff => AutoReload == CostSetting.Off && ExtraUsage == CostSetting.Off;

    public static CostSetting Setting(string? text) => text?.Trim().ToUpperInvariant() switch
    {
        "OFF" => CostSetting.Off,
        "ON" => CostSetting.On,
        _ => CostSetting.Unknown,
    };
}

public sealed record CostGateRefusal(string Code, string Message);

public static class CostGate
{
    public const string SettingOn = "CostSettingOn";
    public const string Unconfirmed = "CostSettingsUnconfirmed";
    public const string ExtraUsageRead = "ExtraUsageOn";

    public static CostGateRefusal? Check(AccountEmail email, CostSettingsAnswer answer, ExtraUsageState? extraUsageRead)
    {
        ArgumentNullException.ThrowIfNull(answer);
        if (answer.AutoReload == CostSetting.On || answer.ExtraUsage == CostSetting.On)
        {
            string which = (answer.AutoReload, answer.ExtraUsage) switch
            {
                (CostSetting.On, CostSetting.On) => "auto-reload and extra usage are",
                (CostSetting.On, _) => "auto-reload is",
                _ => "extra usage is",
            };
            return new CostGateRefusal(
                SettingOn,
                which + " on for " + email.Value + ", so its key was not sent. Turn it off first: no lane key may run on an account that can charge beyond its credits.");
        }

        if (!answer.BothOff)
        {
            return new CostGateRefusal(
                Unconfirmed,
                "confirm that auto-reload and extra usage are both off for " + email.Value + " before its key is sent. This tool cannot read auto-reload, so it does not send a key without your answer.");
        }

        if (extraUsageRead is { IsEnabled: true })
        {
            return new CostGateRefusal(
                ExtraUsageRead,
                "the last usage read for " + email.Value + " says extra usage is on, so its key was not sent. Turn it off, refresh the account's usage, and try again.");
        }

        return null;
    }
}
