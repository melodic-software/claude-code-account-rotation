using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Configuration;

internal static class McpPolicyFields
{
    private static readonly string[] _shared = ["fiveHourThresholdPercent", "sevenDayThresholdPercent", "activeRefreshIntervalMinutes"];

    public static IReadOnlyList<string> Ci { get; } =
        [.. _shared, "rotateThresholdPercent", "overlapMaxUsedPercent", "staleThresholdMinutes", "burnNowWindowHours"];

    public static IReadOnlyList<string> Local { get; } =
        [.. _shared, "admitFiveHourMaxPercent", "admitSevenDayMaxPercent", "cooldownMinutes"];

    public static bool Allows(JsonObject patch) => patch.All(static field => field.Key switch
    {
        "ciAutomation" => field.Value is JsonObject ci && ci.All(static entry => Ci.Contains(entry.Key)),
        "localAutomation" => field.Value is JsonObject local && local.All(static entry => Local.Contains(entry.Key)),
        _ => Ci.Contains(field.Key),
    });
}
