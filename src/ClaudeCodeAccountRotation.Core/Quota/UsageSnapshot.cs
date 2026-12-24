using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Quota;

public enum QuotaSource
{
    StatuslineSnapshot,
    OnDemandRefresh,
    Cached,
}

public sealed record UsageSnapshot(
    AccountEmail Account,
    DateTimeOffset CapturedAt,
    QuotaSource Source,
    IReadOnlyList<UsageLimit> Limits,
    ExtraUsageState? ExtraUsage)
{
    public static UsageSnapshot FromStatusline(StatuslineSnapshot snapshot, AccountEmail account)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        List<UsageLimit> limits = [];
        if (snapshot.FiveHourPercent is double fiveHour)
        {
            limits.Add(new UsageLimit("session", LimitKind.Session, Group: null, fiveHour, Severity: null, snapshot.FiveHourResetsAt, ScopeDisplayName: null, IsActive: true));
        }

        if (snapshot.SevenDayPercent is double sevenDay)
        {
            limits.Add(new UsageLimit("weekly_all", LimitKind.WeeklyAll, Group: null, sevenDay, Severity: null, snapshot.SevenDayResetsAt, ScopeDisplayName: null, IsActive: true));
        }

        return new UsageSnapshot(account, snapshot.CapturedAt, QuotaSource.StatuslineSnapshot, limits, ExtraUsage: null);
    }
}
