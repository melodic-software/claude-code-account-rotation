using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Routing;

public enum AvailabilityStanding
{
    Usable,
    ModelLimited,
    Limited,
    Exhausted,
    Unread,
    Paused,
}

public sealed record AvailabilityKey(
    AvailabilityStanding Standing,
    DateTimeOffset? NextResetAt,
    AccountEmail Email,
    bool InUse = false,
    string? LimitedModel = null);

public static class AccountAvailability
{
    public static AvailabilityKey KeyFor(
        AccountStanding standing,
        DateTimeOffset now,
        double eligibleFiveHourMaxPercent = 100,
        double eligibleSevenDayMaxPercent = 100)
    {
        ArgumentNullException.ThrowIfNull(standing);
        if (standing.IsPaused || standing.SubscriptionStatus != SubscriptionStatus.Active)
        {
            return new AvailabilityKey(AvailabilityStanding.Paused, NextResetAt: null, standing.Email);
        }

        UsageLimit? session = Bucket(standing, LimitKind.Session);
        UsageLimit? weekly = Bucket(standing, LimitKind.WeeklyAll);
        if (session is null && weekly is null)
        {
            return new AvailabilityKey(AvailabilityStanding.Unread, NextResetAt: null, standing.Email, standing.IsLive || standing.HeldElsewhere);
        }

        session = session?.HasResetBy(now) == true ? null : session;
        weekly = weekly?.HasResetBy(now) == true ? null : weekly;

        bool sessionSpent = (session?.Percent ?? 0) >= eligibleFiveHourMaxPercent;
        bool weeklySpent = (weekly?.Percent ?? 0) >= eligibleSevenDayMaxPercent;
        if (!sessionSpent && !weeklySpent)
        {
            List<UsageLimit> scopedSpent = [.. standing.Latest!.Limits.Where(limit =>
                limit.Kind == LimitKind.WeeklyScoped && !limit.HasResetBy(now) && limit.Percent >= eligibleSevenDayMaxPercent)];
            return scopedSpent.Count == 0
                ? new AvailabilityKey(AvailabilityStanding.Usable, weekly?.ResetsAt, standing.Email)
                : new AvailabilityKey(
                    AvailabilityStanding.ModelLimited,
                    LatestOrUnknown(scopedSpent.Select(static limit => limit.ResetsAt)),
                    standing.Email,
                    LimitedModel: string.Join(", ", scopedSpent.Select(static limit => limit.Label).Distinct(StringComparer.Ordinal)));
        }

        if (!weeklySpent)
        {
            return new AvailabilityKey(AvailabilityStanding.Limited, session?.ResetsAt, standing.Email);
        }

        return new AvailabilityKey(
            AvailabilityStanding.Exhausted,
            LatestOrUnknown(sessionSpent ? [session?.ResetsAt, weekly?.ResetsAt] : [weekly?.ResetsAt]),
            standing.Email);
    }

    private static DateTimeOffset? LatestOrUnknown(IEnumerable<DateTimeOffset?> resets)
    {
        List<DateTimeOffset?> all = [.. resets];
        return all.Contains(null) ? null : all.Max();
    }

    private static UsageLimit? Bucket(AccountStanding standing, LimitKind kind) =>
        standing.Latest?.Limits.FirstOrDefault(limit => limit.Kind == kind);

    internal static int Rank(AvailabilityStanding standing, bool inUse) =>
        standing == AvailabilityStanding.Unread && inUse
            ? (2 * (int)AvailabilityStanding.Usable) + 1
            : 2 * (int)standing;

    internal static int CompareInstants(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is not DateTimeOffset known)
        {
            return right is null ? 0 : 1;
        }

        return right is DateTimeOffset other ? known.CompareTo(other) : -1;
    }
}
