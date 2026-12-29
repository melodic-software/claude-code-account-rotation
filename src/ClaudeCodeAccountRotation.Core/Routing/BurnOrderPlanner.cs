using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Routing;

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
    public const double DefaultBurnNowWindowHours = CiAutomationOptions.DefaultBurnNowWindowHours;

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

public sealed record CiSpareRules(ConflictPolicy Conflict = ConflictPolicy.AvoidLiveHolders, BurnPolicy? Burn = null)
{
    public static CiSpareRules From(CiAutomationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new CiSpareRules(
            options.AvoidLocalLiveHolders ? ConflictPolicy.AvoidLiveHolders : ConflictPolicy.AllowOverlap,
            new BurnPolicy(
                BurnNowWindowHours: options.BurnNowWindowHours,
                EligibleFiveHourMaxPercent: options.EffectiveFiveHourThresholdPercent,
                EligibleSevenDayMaxPercent: options.EffectiveSevenDayThresholdPercent));
    }
}

public readonly record struct CiSecretNeeds(bool CiToken = false, bool ApiKey = false);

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
    int RosterOrder = 0,
    bool InUse = false,
    SubscriptionStatus SubscriptionStatus = SubscriptionStatus.Active,
    RefreshFailureReason RefreshFailure = RefreshFailureReason.None,
    DateTimeOffset? UsageCapturedAt = null)
{
    public bool IsSubscriptionActive => SubscriptionStatus == SubscriptionStatus.Active;

    public bool HasDisqualifyingRefreshFailure => RefreshFailureReasons.DisqualifiesRotation(RefreshFailure);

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
            RosterOrder: rosterOrder,
            SubscriptionStatus: entry.SubscriptionStatus);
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
    bool IsHeldLiveOnOnlineSide,
    string? LimitedModel = null,
    bool IsInUse = false);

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

        List<UsageLimit> open = [.. UsageAlerts.Open(limits, now)];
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
        DateTimeOffset now,
        CiSpareRules? rules = null,
        CiSecretNeeds needs = default)
    {
        ArgumentNullException.ThrowIfNull(accounts);
        CiSpareRules effectiveRules = rules ?? new CiSpareRules();
        BurnPolicy effective = effectiveRules.Burn ?? BurnPolicy.Default;
        IReadOnlySet<AccountEmail> onlineHolders = OnlineLiveHolderAccounts(activeLocalHolders);

        List<BurnRankedAccount> eligible = [];
        foreach (BurnCandidate candidate in accounts)
        {
            if (!CanBackCi(candidate, needs)
                || (effectiveRules.Conflict == ConflictPolicy.AvoidLiveHolders && IsHeldLive(candidate, onlineHolders)))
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

    private static bool CanBackCi(BurnCandidate candidate, CiSecretNeeds needs) =>
        !candidate.IsPaused
        && candidate.IsSubscriptionActive
        && !candidate.HasDisqualifyingRefreshFailure
        && (!needs.CiToken || candidate.HasStoredCiToken)
        && (!needs.ApiKey || (candidate.HasStoredApiKey && !candidate.ApiCreditExhausted));

    private static bool IsHeldLive(BurnCandidate candidate, IReadOnlySet<AccountEmail> onlineHolders) =>
        candidate.IsLive || candidate.HeldElsewhere || onlineHolders.Contains(candidate.Email);

    private static BurnRankedAccount EvaluateCandidate(
        BurnCandidate candidate,
        IReadOnlySet<AccountEmail> onlineHolders,
        DateTimeOffset now,
        BurnPolicy policy)
    {
        bool heldOnline = IsHeldLive(candidate, onlineHolders);
        bool inUse = heldOnline || candidate.InUse;
        List<UsageLimit> open = [.. UsageAlerts.Open(candidate.Limits, now)];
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
            HeldElsewhere: inUse,
            SubscriptionStatus: candidate.SubscriptionStatus);

        AvailabilityKey key = AccountAvailability.KeyFor(
            standing,
            now,
            policy.EligibleFiveHourMaxPercent,
            policy.EligibleSevenDayMaxPercent);

        bool burnNow = key.Standing == AvailabilityStanding.Usable
            && candidate.HasCredentials
            && !candidate.CliLoggedOut
            && !candidate.HasDisqualifyingRefreshFailure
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
            heldOnline,
            key.LimitedModel,
            IsInUse: inUse);
    }

    private static int CompareRanked(BurnRankedAccount left, BurnRankedAccount right)
    {
        int byStanding = AccountAvailability.Rank(left.Standing, left.IsInUse)
            .CompareTo(AccountAvailability.Rank(right.Standing, right.IsInUse));
        if (byStanding != 0)
        {
            return byStanding;
        }

        int byReset = AccountAvailability.CompareInstants(left.NextResetAt, right.NextResetAt);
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
        int byReset = AccountAvailability.CompareInstants(left.WeeklyResetsAt, right.WeeklyResetsAt);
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
}
