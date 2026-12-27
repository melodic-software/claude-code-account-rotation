using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Routing;

public static class ApiCreditPool
{
    public const int MinResetDay = 1;

    public const int MaxResetDay = 31;

    public static readonly TimeSpan ResetSettlementBuffer = TimeSpan.FromDays(1);

    public static readonly TimeSpan FallbackResetWindow = TimeSpan.FromDays(31);

    public static bool IsValidResetDay(int? day) => day is >= MinResetDay and <= MaxResetDay;

    public static DateTimeOffset NextResetAfter(DateTimeOffset exhaustedAt, int? resetDay)
    {
        if (resetDay is not int day || !IsValidResetDay(day))
        {
            return exhaustedAt + FallbackResetWindow;
        }

        DateTime utc = exhaustedAt.UtcDateTime;
        DateTimeOffset candidate = ResetInstantForMonth(utc.Year, utc.Month, day);
        if (candidate > exhaustedAt)
        {
            return candidate;
        }

        DateTime nextMonth = new(utc.Year, utc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        nextMonth = nextMonth.AddMonths(1);
        return ResetInstantForMonth(nextMonth.Year, nextMonth.Month, day);
    }

    public static DateTimeOffset? UpcomingResetAt(DateTimeOffset now, int? resetDay) =>
        IsValidResetDay(resetDay) ? NextResetAfter(now, resetDay) : null;

    public static bool IsExhausted(RosterEntry entry, DateTimeOffset now) => NextResetIfExhausted(entry, now) is not null;

    public static bool HasReset(RosterEntry entry, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.ApiCreditExhaustedAt is DateTimeOffset at && now >= NextResetAfter(at, entry.ApiCreditResetDay);
    }

    public static DateTimeOffset? NextResetIfExhausted(RosterEntry entry, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.ApiCreditExhaustedAt is not DateTimeOffset at)
        {
            return null;
        }

        DateTimeOffset reset = NextResetAfter(at, entry.ApiCreditResetDay);
        return now < reset ? reset : null;
    }

    public static ApiCreditCandidate Evaluate(
        RosterEntry entry,
        ExtraUsageState? extraUsage,
        bool hasStoredKey,
        DateTimeOffset now,
        IEnumerable<FleetHolder>? activeHolders = null,
        ConflictPolicy conflictPolicy = ConflictPolicy.AvoidLiveHolders)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Paused)
        {
            return new ApiCreditCandidate(entry, Eligible: false, "paused");
        }

        if (conflictPolicy == ConflictPolicy.AvoidLiveHolders
            && BurnOrderPlanner.IsHeldByOnlineHolder(entry.Email, activeHolders))
        {
            return new ApiCreditCandidate(entry, Eligible: false, "account is active on an online machine/side");
        }

        if (entry.ConsoleApiKeySetOn is null || !hasStoredKey)
        {
            return new ApiCreditCandidate(entry, Eligible: false, "no stored Console API key");
        }

        if (IsExhausted(entry, now))
        {
            return new ApiCreditCandidate(entry, Eligible: false, "API credit exhausted");
        }

        if (entry.CostSettingsConfirmedOn is null)
        {
            return new ApiCreditCandidate(entry, Eligible: false, "auto-reload and extra usage have not been confirmed off");
        }

        if (extraUsage is null)
        {
            return new ApiCreditCandidate(entry, Eligible: false, "extra usage is unverified (no usage read yet)");
        }

        if (extraUsage.IsEnabled)
        {
            return new ApiCreditCandidate(entry, Eligible: false, "extra usage is enabled");
        }

        return new ApiCreditCandidate(entry, Eligible: true, Reason: null);
    }

    public static IReadOnlyList<RosterEntry> RankEligible(
        Roster roster,
        Func<AccountEmail, ExtraUsageState?> extraUsageOf,
        Func<AccountEmail, bool> hasStoredKey,
        Func<CiRole, bool> isKeyed,
        DateTimeOffset now,
        IEnumerable<FleetHolder>? activeHolders = null,
        ConflictPolicy conflictPolicy = ConflictPolicy.AvoidLiveHolders)
    {
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(extraUsageOf);
        ArgumentNullException.ThrowIfNull(hasStoredKey);
        ArgumentNullException.ThrowIfNull(isKeyed);

        IReadOnlySet<AccountEmail>? onlineHolders = conflictPolicy == ConflictPolicy.AvoidLiveHolders
            ? BurnOrderPlanner.OnlineLiveHolderAccounts(activeHolders)
            : null;

        return
        [
            .. roster.Entries
                .Where(entry =>
                    (onlineHolders is null || !onlineHolders.Contains(entry.Email))
                    && Evaluate(entry, extraUsageOf(entry.Email), hasStoredKey(entry.Email), now, activeHolders, conflictPolicy).Eligible)
                .OrderBy(entry => UpcomingResetAt(now, entry.ApiCreditResetDay) ?? DateTimeOffset.MaxValue)
                .ThenBy(entry => entry.CiRoles.Count(assignment => assignment.HasKey && isKeyed(assignment.Role)))
                .ThenBy(static entry => entry.Email.Value, StringComparer.OrdinalIgnoreCase),
        ];
    }

    private static DateTimeOffset ResetInstantForMonth(int year, int month, int resetDay)
    {
        int clamped = Math.Min(resetDay, DateTime.DaysInMonth(year, month));
        return new DateTimeOffset(year, month, clamped, 0, 0, 0, TimeSpan.Zero) + ResetSettlementBuffer;
    }
}

public sealed record ApiCreditCandidate(RosterEntry Entry, bool Eligible, string? Reason);
