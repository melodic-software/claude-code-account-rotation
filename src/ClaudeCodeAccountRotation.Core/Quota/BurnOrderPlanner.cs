using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.Core.Quota;

/// <summary>
/// Controls whether CI selection excludes accounts that are currently live on
/// an online machine/side (Desktop Win/WSL, Laptop Win/WSL, or manual tag).
/// </summary>
public enum ConflictPolicy
{
    /// <summary>Strictly exclude any account held live on an online machine/side.</summary>
    AvoidLiveHolders,

    /// <summary>Allow selecting an account even when it is held live on an online machine/side.</summary>
    AllowOverlap,
}

/// <summary>
/// Policy thresholds governing burn-now urgency and burn-order eligibility.
/// </summary>
public sealed record BurnPolicy(
    double BurnNowWindowHours = BurnPolicy.DefaultBurnNowWindowHours,
    double BurnNowMinUnusedPercent = BurnPolicy.DefaultBurnNowMinUnusedPercent,
    double BurnNowPaceGapPercent = BurnPolicy.DefaultBurnNowPaceGapPercent,
    double EligibleFiveHourMaxPercent = 100,
    double EligibleSevenDayMaxPercent = 100)
{
    public const double DefaultBurnNowWindowHours = 36;

    public const double DefaultBurnNowMinUnusedPercent = 25;

    public const double DefaultBurnNowPaceGapPercent = 30;

    public const double WeekHours = 7 * 24;

    public static BurnPolicy Default { get; } = new();
}

/// <summary>
/// One machine/side holding an account live across the fleet (for example
/// Desktop Win, Desktop WSL, Laptop Win, Laptop WSL, or a manual DesktopApp tag).
/// </summary>
public sealed record FleetHolder(
    AccountEmail Account,
    string MachineId,
    string Side,
    bool Online = true,
    bool IsLocal = false);

/// <summary>
/// Pure input view of one account for <see cref="BurnOrderPlanner"/>.
/// </summary>
public sealed record BurnCandidate(
    AccountEmail Email,
    bool IsPaused,
    IReadOnlyList<UsageLimit> Limits,
    bool HasCredentials = true,
    bool IsLive = false,
    bool HeldElsewhere = false,
    bool CliLoggedOut = false,
    bool HasStoredCiToken = false,
    bool HasStoredApiKey = false,
    bool ApiCreditExhausted = false,
    int RosterOrder = 0)
{
    public static BurnCandidate From(
        RosterEntry entry,
        IReadOnlyList<UsageLimit> limits,
        DateTimeOffset now,
        bool hasCredentials = true,
        bool isLive = false,
        bool heldElsewhere = false,
        bool cliLoggedOut = false,
        int rosterOrder = 0)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(limits);
        return new BurnCandidate(
            entry.Email,
            entry.Paused,
            limits,
            HasCredentials: hasCredentials,
            IsLive: isLive,
            HeldElsewhere: heldElsewhere,
            CliLoggedOut: cliLoggedOut,
            HasStoredCiToken: entry.CiTokenStoredOn is not null,
            HasStoredApiKey: entry.ConsoleApiKeySetOn is not null,
            ApiCreditExhausted: ApiCreditPool.IsExhausted(entry, now),
            RosterOrder: rosterOrder);
    }
}

/// <summary>
/// One account ranked by <see cref="BurnOrderPlanner.RankBurnOrder"/> with its
/// derived standing, weekly reset, headroom, burn-now flag, and live-holder state.
/// </summary>
public sealed record BurnRankedAccount(
    BurnCandidate Candidate,
    AvailabilityStanding Standing,
    DateTimeOffset? WeeklyResetsAt,
    DateTimeOffset? NextResetAt,
    double? HeadroomPercent,
    double? WorstUsedPercent,
    bool IsBurnNow,
    bool IsHeldLiveOnOnlineSide);

/// <summary>
/// Pure, deterministic Single Source of Truth for burn-now urgency, burn-order
/// ranking, and conflict-aware CI account selection across the fleet.
/// </summary>
public static class BurnOrderPlanner
{
    /// <summary>
    /// Returns the set of accounts currently held live on any online machine/side.
    /// </summary>
    public static IReadOnlySet<AccountEmail> OnlineLiveHolderAccounts(IEnumerable<FleetHolder>? fleetHolders)
    {
        HashSet<AccountEmail> accounts = [];
        if (fleetHolders is null)
        {
            return accounts;
        }

        foreach (FleetHolder holder in fleetHolders)
        {
            if (holder.Online)
            {
                accounts.Add(holder.Account);
            }
        }

        return accounts;
    }

    /// <summary>
    /// Returns true when <paramref name="account"/> is held live by at least one
    /// online machine/side in <paramref name="fleetHolders"/>.
    /// </summary>
    public static bool IsHeldByOnlineHolder(AccountEmail account, IEnumerable<FleetHolder>? fleetHolders) =>
        fleetHolders is not null && fleetHolders.Any(holder => holder.Online && holder.Account == account);

    /// <summary>
    /// Returns true when <paramref name="snapshot"/> is usable and qualifies as
    /// burn-now under <paramref name="policy"/> at <paramref name="now"/>:
    /// either within <see cref="BurnPolicy.BurnNowWindowHours"/> of weekly reset
    /// with at least <see cref="BurnPolicy.BurnNowMinUnusedPercent"/> unused, or
    /// at least <see cref="BurnPolicy.BurnNowPaceGapPercent"/> behind weekly pace.
    /// </summary>
    public static bool IsBurnNow(UsageSnapshot? snapshot, DateTimeOffset now, BurnPolicy? policy = null) =>
        snapshot is not null && IsBurnNow(snapshot.Limits, now, policy);

    /// <summary>
    /// Returns true when <paramref name="limits"/> represent an unspent weekly
    /// window that qualifies as burn-now under <paramref name="policy"/> at
    /// <paramref name="now"/>.
    /// </summary>
    public static bool IsBurnNow(IReadOnlyList<UsageLimit> limits, DateTimeOffset now, BurnPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(limits);
        BurnPolicy effective = policy ?? BurnPolicy.Default;

        List<UsageLimit> open = [.. OpenLimits(limits, now)];
        UsageLimit? weekly = open.FirstOrDefault(static limit => limit.Kind == LimitKind.WeeklyAll);
        if (weekly?.ResetsAt is not DateTimeOffset resetsAt)
        {
            return false;
        }

        if (IsSpent(open, effective))
        {
            return false;
        }

        TimeSpan remaining = resetsAt - now;
        if (remaining <= TimeSpan.Zero || remaining > TimeSpan.FromHours(BurnPolicy.WeekHours))
        {
            return false;
        }

        double remainingHours = remaining.TotalHours;
        double elapsedPercent = Math.Clamp(
            Math.Round(((BurnPolicy.WeekHours - remainingHours) / BurnPolicy.WeekHours) * 100.0, MidpointRounding.AwayFromZero),
            2.0,
            98.0);
        double unusedPercent = 100.0 - weekly.Percent;
        return (remainingHours <= effective.BurnNowWindowHours && unusedPercent >= effective.BurnNowMinUnusedPercent)
            || (elapsedPercent - weekly.Percent >= effective.BurnNowPaceGapPercent);
    }

    /// <summary>
    /// Ranks every candidate deterministically: usable accounts first (earliest
    /// weekly reset first, then highest remaining headroom, then email), then
    /// model-limited, limited, exhausted, unread, and paused.
    /// </summary>
    public static IReadOnlyList<BurnRankedAccount> RankBurnOrder(
        IReadOnlyList<BurnCandidate> accounts,
        IEnumerable<FleetHolder>? fleetHolders,
        DateTimeOffset now,
        BurnPolicy? policy = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        BurnPolicy effective = policy ?? BurnPolicy.Default;
        IReadOnlySet<AccountEmail> onlineHolders = OnlineLiveHolderAccounts(fleetHolders);

        List<BurnRankedAccount> ranked = [];
        foreach (BurnCandidate candidate in accounts)
        {
            ranked.Add(EvaluateCandidate(candidate, onlineHolders, now, effective));
        }

        ranked.Sort(CompareRanked);
        return ranked;
    }

    /// <summary>
    /// Selects the next account for CI assignment or spare suggestion from
    /// <paramref name="accounts"/>. Strictly excludes paused, unread, spent,
    /// logged-out, explicitly excluded accounts, and any account active on an
    /// online local/remote machine/side unless
    /// <see cref="ConflictPolicy.AllowOverlap"/> is explicitly requested.
    /// </summary>
    public static AccountEmail? SelectNextCiAccount(
        IReadOnlyList<BurnCandidate> accounts,
        IEnumerable<FleetHolder>? activeLocalHolders,
        IReadOnlySet<AccountEmail>? excluded,
        DateTimeOffset now,
        BurnPolicy? policy = null,
        ConflictPolicy conflictPolicy = ConflictPolicy.AvoidLiveHolders,
        bool requireStoredCiToken = false,
        bool requireStoredApiKey = false,
        bool excludeApiCreditExhausted = false)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        BurnPolicy effective = policy ?? BurnPolicy.Default;
        IReadOnlySet<AccountEmail> onlineHolders = OnlineLiveHolderAccounts(activeLocalHolders);

        List<BurnRankedAccount> eligible = [];
        foreach (BurnCandidate candidate in accounts)
        {
            if (candidate.IsPaused || candidate.CliLoggedOut)
            {
                continue;
            }

            if (excluded is not null && excluded.Contains(candidate.Email))
            {
                continue;
            }

            if (requireStoredCiToken && !candidate.HasStoredCiToken)
            {
                continue;
            }

            if (requireStoredApiKey && !candidate.HasStoredApiKey)
            {
                continue;
            }

            if (excludeApiCreditExhausted && candidate.ApiCreditExhausted)
            {
                continue;
            }

            bool heldOnline = candidate.IsLive || candidate.HeldElsewhere || onlineHolders.Contains(candidate.Email);
            if (conflictPolicy == ConflictPolicy.AvoidLiveHolders && heldOnline)
            {
                continue;
            }

            BurnRankedAccount evaluated = EvaluateCandidate(candidate, onlineHolders, now, effective);
            if (evaluated.Standing != AvailabilityStanding.Usable || evaluated.WorstUsedPercent is null)
            {
                continue;
            }

            eligible.Add(evaluated);
        }

        if (eligible.Count == 0)
        {
            return null;
        }

        eligible.Sort(CompareCiSelection);
        return eligible[0].Candidate.Email;
    }

    private static BurnRankedAccount EvaluateCandidate(
        BurnCandidate candidate,
        IReadOnlySet<AccountEmail> onlineHolders,
        DateTimeOffset now,
        BurnPolicy policy)
    {
        bool heldOnline = candidate.IsLive || candidate.HeldElsewhere || onlineHolders.Contains(candidate.Email);
        List<UsageLimit> open = [.. OpenLimits(candidate.Limits, now)];
        UsageLimit? session = open.FirstOrDefault(static limit => limit.Kind == LimitKind.Session);
        UsageLimit? weekly = open.FirstOrDefault(static limit => limit.Kind == LimitKind.WeeklyAll);

        bool hasTrackedWindow = session is not null || weekly is not null;
        double? worstUsed = hasTrackedWindow ? open.Max(static limit => limit.Percent) : null;
        double? headroom = worstUsed is double used ? Math.Max(0.0, 100.0 - used) : null;

        AccountStanding standing = new(
            candidate.Email,
            candidate.IsLive,
            candidate.IsPaused,
            candidate.HasCredentials,
            candidate.Limits.Count > 0
                ? new UsageSnapshot(candidate.Email, now, QuotaSource.Cached, candidate.Limits, ExtraUsage: null)
                : null,
            LoginExpiresAt: null,
            HeldElsewhere: candidate.HeldElsewhere || heldOnline);

        AvailabilityKey key = AccountAvailability.KeyFor(
            standing,
            now,
            policy.EligibleFiveHourMaxPercent,
            policy.EligibleSevenDayMaxPercent);

        bool burnNow = key.Standing == AvailabilityStanding.Usable
            && candidate.HasCredentials
            && !candidate.CliLoggedOut
            && !heldOnline
            && IsBurnNow(candidate.Limits, now, policy);

        return new BurnRankedAccount(
            candidate,
            key.Standing,
            weekly?.ResetsAt,
            key.NextResetAt,
            headroom,
            worstUsed,
            burnNow,
            heldOnline);
    }

    private static int CompareRanked(BurnRankedAccount left, BurnRankedAccount right)
    {
        int byStanding = StandingRank(left).CompareTo(StandingRank(right));
        if (byStanding != 0)
        {
            return byStanding;
        }

        int byReset = CompareInstants(left.NextResetAt, right.NextResetAt);
        if (byReset != 0)
        {
            return byReset;
        }

        int byHeadroom = CompareHeadroomDescending(left.HeadroomPercent, right.HeadroomPercent);
        if (byHeadroom != 0)
        {
            return byHeadroom;
        }

        return StringComparer.Ordinal.Compare(left.Candidate.Email.Value, right.Candidate.Email.Value);
    }

    private static int CompareCiSelection(BurnRankedAccount left, BurnRankedAccount right)
    {
        int byReset = CompareInstants(left.WeeklyResetsAt, right.WeeklyResetsAt);
        if (byReset != 0)
        {
            return byReset;
        }

        int byHeadroom = CompareHeadroomDescending(left.HeadroomPercent, right.HeadroomPercent);
        if (byHeadroom != 0)
        {
            return byHeadroom;
        }

        int byRosterOrder = left.Candidate.RosterOrder.CompareTo(right.Candidate.RosterOrder);
        if (byRosterOrder != 0)
        {
            return byRosterOrder;
        }

        return StringComparer.Ordinal.Compare(left.Candidate.Email.Value, right.Candidate.Email.Value);
    }

    private static int StandingRank(BurnRankedAccount item) =>
        item.Standing == AvailabilityStanding.Unread && item.IsHeldLiveOnOnlineSide
            ? (2 * (int)AvailabilityStanding.Usable) + 1
            : 2 * (int)item.Standing;

    private static int CompareInstants(DateTimeOffset? left, DateTimeOffset? right)
    {
        if (left is not DateTimeOffset known)
        {
            return right is null ? 0 : 1;
        }

        return right is DateTimeOffset other ? known.CompareTo(other) : -1;
    }

    private static int CompareHeadroomDescending(double? left, double? right)
    {
        if (left is not double l)
        {
            return right is null ? 0 : 1;
        }

        return right is double r ? r.CompareTo(l) : -1;
    }

    private static bool IsSpent(List<UsageLimit> open, BurnPolicy policy) =>
        open.Any(limit => limit.Kind switch
        {
            LimitKind.Session => limit.Percent >= policy.EligibleFiveHourMaxPercent,
            LimitKind.WeeklyAll or LimitKind.WeeklyScoped => limit.Percent >= policy.EligibleSevenDayMaxPercent,
            _ => false,
        });

    private static IEnumerable<UsageLimit> OpenLimits(IReadOnlyList<UsageLimit> limits, DateTimeOffset now) =>
        limits.Where(limit =>
            (limit.Kind is LimitKind.Session or LimitKind.WeeklyAll or LimitKind.WeeklyScoped)
            && !limit.HasResetBy(now));
}
