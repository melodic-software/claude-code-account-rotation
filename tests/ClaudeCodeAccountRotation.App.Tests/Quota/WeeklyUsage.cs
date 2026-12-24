using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

internal static class WeeklyUsage
{
    public static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("seven_day", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);

    public static UsageSnapshot WeeklySnapshot(
        AccountEmail account,
        DateTimeOffset capturedAt,
        double percent,
        DateTimeOffset resetsAt,
        ExtraUsageState? extraUsage = null) =>
        new(account, capturedAt, QuotaSource.OnDemandRefresh, [Weekly(percent, resetsAt)], extraUsage);
}
