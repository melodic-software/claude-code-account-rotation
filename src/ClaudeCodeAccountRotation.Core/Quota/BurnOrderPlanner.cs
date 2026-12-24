using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.Core.Quota;

public enum ConflictPolicy
{
    AvoidLiveHolders,

    AllowOverlap,
}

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

public sealed record FleetHolder(
    AccountEmail Account,
    string MachineId,
    string Side,
    bool Online = true,
    bool IsLocal = false);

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
        int rosterOrder = 0)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(limits);
        return new BurnCandidate(
            entry.Email,
            entry.Paused,
            limits,
            HasStoredCiToken: entry.CiTokenStoredOn is not null,
            HasStoredApiKey: entry.ConsoleApiKeySetOn is not null,
            ApiCreditExhausted: ApiCreditPool.IsExhausted(entry, now),
            RosterOrder: rosterOrder);
    }
}

public sealed record CiAccountRequirements(
    ConflictPolicy ConflictPolicy = ConflictPolicy.AvoidLiveHolders,
    bool StoredCiToken = false,
    bool StoredApiKey = false,
    bool UnspentApiCredit = false)
{
    public static CiAccountRequirements Default { get; } = new();

    public bool AreMetBy(BurnCandidate candidate, bool heldOnline)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (StoredCiToken && !candidate.HasStoredCiToken)
        {
            return false;
        }

        if (StoredApiKey && !candidate.HasStoredApiKey)
        {
            return false;
        }

        if (UnspentApiCredit && candidate.ApiCreditExhausted)
        {
            return false;
        }

        return ConflictPolicy != ConflictPolicy.AvoidLiveHolders || !heldOnline;
    }
}

public sealed record BurnRankedAccount(
    BurnCandidate Candidate,
    AvailabilityStanding Standing,
    DateTimeOffset? WeeklyResetsAt,
    DateTimeOffset? NextResetAt,
    double? HeadroomPercent,
    double? WorstUsedPercent,
    bool IsBurnNow,
    bool IsHeldLiveOnOnlineSide);

public static class BurnOrderPlanner
{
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

    public static bool IsHeldByOnlineHolder(AccountEmail account, IEnumerable<FleetHolder>? fleetHolders) =>
        fleetHolders is not null && fleetHolders.Any(holder => holder.Online && holder.Account == account);

    public static bool IsBurnNow(UsageSnapshot? snapshot, DateTimeOffset now, BurnPolicy? policy = null) =>
        snapshot is not null && IsBurnNow(snapshot.Limits, now, policy);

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

    public static AccountEmail? SelectNextCiAccount(
        IReadOnlyList<BurnCandidate> accounts,
        IEnumerable<FleetHolder>? activeLocalHolders,
        IReadOnlySet<AccountEmail>? excluded,
        DateTimeOffset now,
        BurnPolicy? policy = null,
        CiAccountRequirements? requirements = null)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        BurnPolicy effective = policy ?? BurnPolicy.Default;
        IReadOnlySet<AccountEmail> onlineHolders = OnlineLiveHolderAccounts(activeLocalHolders);

        CiAccountRequirements required = requirements ?? CiAccountRequirements.Default;

        List<BurnRankedAccount> eligible = [];
        foreach (BurnCandidate candidate in accounts)
        {
            if (candidate.IsPaused || candidate.CliLoggedOut || excluded?.Contains(candidate.Email) == true)
            {
                continue;
            }

            if (!required.AreMetBy(candidate, IsHeldOnline(candidate, onlineHolders)))
            {
                continue;
            }

            BurnRankedAccount evaluated = EvaluateCandidate(candidate, onlineHolders, now, effective);
            if (evaluated is { Standing: AvailabilityStanding.Usable, WorstUsedPercent: not null })
            {
                eligible.Add(evaluated);
            }
        }

        if (eligible.Count == 0)
        {
            return null;
        }

        eligible.Sort(CompareCiSelection);
        return eligible[0].Candidate.Email;
    }

    private static bool IsHeldOnline(BurnCandidate candidate, IReadOnlySet<AccountEmail> onlineHolders) =>
        candidate.IsLive || candidate.HeldElsewhere || onlineHolders.Contains(candidate.Email);

    private static BurnRankedAccount EvaluateCandidate(
        BurnCandidate candidate,
        IReadOnlySet<AccountEmail> onlineHolders,
        DateTimeOffset now,
        BurnPolicy policy)
    {
        bool heldOnline = IsHeldOnline(candidate, onlineHolders);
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
