using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Quota.State;

internal static class OpenUsageLimits
{
    public static UsageLimit? Weekly(IEnumerable<UsageLimit> limits, DateTimeOffset at) =>
        limits.FirstOrDefault(limit => limit.Kind == LimitKind.WeeklyAll && !limit.HasResetBy(at));
}
