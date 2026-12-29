using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Routing;

public sealed record ThresholdBreach(
    LimitKind Kind,
    string WindowLabel,
    double Percent,
    int ThresholdPercent,
    DateTimeOffset? ResetsAt)
{
    public bool IsExhausted => Percent >= 100.0;
}

public enum RotationSelectionTier
{
    None,
    DisjointBurnOrder,
    OverlapFallback,
}

public sealed record ProactiveSelectionResult(
    AccountEmail? TargetAccount,
    RotationSelectionTier Tier,
    string Reason,
    bool UsedStaleFallback = false)
{
    public bool Found => TargetAccount is not null;

    public bool UsedOverlapFallback => Tier == RotationSelectionTier.OverlapFallback;
}

public sealed record LocalSelectionRequest(
    IReadOnlyList<BurnCandidate> Candidates,
    IEnumerable<FleetHolder>? ActiveHolders,
    DateTimeOffset Now,
    int FiveHourThresholdPercent,
    int SevenDayThresholdPercent,
    IReadOnlySet<AccountEmail>? Excluded = null,
    BurnPolicy? BurnPolicy = null,
    int? AdmitFiveHourMaxPercent = null,
    int? AdmitSevenDayMaxPercent = null,
    TimeSpan? StaleThreshold = null)
{
    public int EffectiveAdmitFiveHourMaxPercent => AdmitFiveHourMaxPercent ?? FiveHourThresholdPercent;

    public int EffectiveAdmitSevenDayMaxPercent => AdmitSevenDayMaxPercent ?? SevenDayThresholdPercent;
}

public sealed record CiSelectionRequest(
    IReadOnlyList<BurnCandidate> Candidates,
    IEnumerable<FleetHolder>? ActiveHolders,
    DateTimeOffset Now,
    int FiveHourThresholdPercent,
    int SevenDayThresholdPercent,
    bool AvoidLiveHolders = true,
    bool AllowOverlapFallback = false,
    int OverlapMaxUsedPercent = 96,
    IReadOnlySet<AccountEmail>? Excluded = null,
    BurnPolicy? BurnPolicy = null,
    CiSecretNeeds Needs = default,
    double? SourceWorstUsedPercent = null);

public static class ProactiveRotationPolicy
{
    private const int MinimumOverlapGainPoints = 5;

    public static ThresholdBreach? EvaluateThreshold(
        IReadOnlyList<UsageLimit> limits,
        DateTimeOffset now,
        int fiveHourThresholdPercent,
        int sevenDayThresholdPercent)
    {
        ArgumentNullException.ThrowIfNull(limits);

        ThresholdBreach? worst = null;
        foreach (UsageLimit limit in limits)
        {
            if (limit.HasResetBy(now))
            {
                continue;
            }

            int? threshold = limit.Kind switch
            {
                LimitKind.Session => fiveHourThresholdPercent,
                LimitKind.WeeklyAll => sevenDayThresholdPercent,
                _ => null,
            };
            if (threshold is not int limitThreshold || limit.Percent < limitThreshold)
            {
                continue;
            }

            ThresholdBreach candidate = new(limit.Kind, limit.Label, limit.Percent, limitThreshold, limit.ResetsAt);
            if (worst is null
                || (candidate.IsExhausted && !worst.IsExhausted)
                || (candidate.IsExhausted == worst.IsExhausted
                    && (candidate.Percent - candidate.ThresholdPercent) > (worst.Percent - worst.ThresholdPercent)))
            {
                worst = candidate;
            }
        }

        return worst;
    }

    public static ProactiveSelectionResult SelectLocalTarget(LocalSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        int admitFiveHour = request.EffectiveAdmitFiveHourMaxPercent;
        int admitSevenDay = request.EffectiveAdmitSevenDayMaxPercent;
        BurnPolicy effective = (request.BurnPolicy ?? BurnPolicy.Default) with
        {
            EligibleFiveHourMaxPercent = admitFiveHour,
            EligibleSevenDayMaxPercent = admitSevenDay,
        };

        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder(
            request.Candidates,
            request.ActiveHolders,
            request.Now,
            effective);
        BurnRankedAccount? staleFallback = null;
        foreach (BurnRankedAccount item in ranked)
        {
            BurnCandidate candidate = item.Candidate;
            if (request.Excluded?.Contains(candidate.Email) == true
                || candidate.IsPaused
                || !candidate.IsSubscriptionActive
                || candidate.HasDisqualifyingRefreshFailure
                || !candidate.HasCredentials
                || candidate.CliLoggedOut
                || item.IsHeldLiveOnOnlineSide
                || item.Standing != AvailabilityStanding.Usable)
            {
                continue;
            }

            if (EvaluateThreshold(candidate.Limits, request.Now, admitFiveHour, admitSevenDay) is not null)
            {
                continue;
            }

            if (request.StaleThreshold is TimeSpan staleThreshold && !IsFresh(candidate.UsageCapturedAt, request.Now, staleThreshold))
            {
                staleFallback ??= item;
                continue;
            }

            return new ProactiveSelectionResult(
                candidate.Email,
                RotationSelectionTier.DisjointBurnOrder,
                "Selected next disjoint burn-order account below split thresholds.");
        }

        if (staleFallback is not null)
        {
            return new ProactiveSelectionResult(
                staleFallback.Candidate.Email,
                RotationSelectionTier.DisjointBurnOrder,
                "Selected next disjoint burn-order stale spare because no fresh spare is available.",
                UsedStaleFallback: true);
        }

        return new ProactiveSelectionResult(
            TargetAccount: null,
            RotationSelectionTier.None,
            "No eligible disjoint local spare account below configured thresholds is available.");
    }

    private static bool IsFresh(DateTimeOffset? capturedAt, DateTimeOffset now, TimeSpan staleThreshold) =>
        capturedAt is DateTimeOffset instant && now - instant <= staleThreshold;

    public static ProactiveSelectionResult SelectCiTarget(CiSelectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        BurnPolicy tier1Policy = (request.BurnPolicy ?? BurnPolicy.Default) with
        {
            EligibleFiveHourMaxPercent = request.FiveHourThresholdPercent,
            EligibleSevenDayMaxPercent = request.SevenDayThresholdPercent,
        };

        AccountEmail? tier1 = BurnOrderPlanner.SelectNextCiAccount(
            [.. request.Candidates.Where(candidate => request.Excluded?.Contains(candidate.Email) != true)],
            request.ActiveHolders,
            request.Now,
            new CiSpareRules(request.AvoidLiveHolders ? ConflictPolicy.AvoidLiveHolders : ConflictPolicy.AllowOverlap, tier1Policy),
            request.Needs);
        if (tier1 is AccountEmail primary)
        {
            return new ProactiveSelectionResult(
                primary,
                RotationSelectionTier.DisjointBurnOrder,
                "Selected next eligible burn-order CI account below split thresholds.");
        }

        if (!request.AllowOverlapFallback || request.SourceWorstUsedPercent is not double sourceWorst || !double.IsFinite(sourceWorst))
        {
            return new ProactiveSelectionResult(
                TargetAccount: null,
                RotationSelectionTier.None,
                "No eligible disjoint CI account below configured thresholds is available.");
        }

        BurnPolicy tier2Policy = (request.BurnPolicy ?? BurnPolicy.Default) with
        {
            EligibleFiveHourMaxPercent = request.OverlapMaxUsedPercent,
            EligibleSevenDayMaxPercent = request.OverlapMaxUsedPercent,
        };
        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder(
            request.Candidates,
            request.ActiveHolders,
            request.Now,
            tier2Policy);
        BurnRankedAccount? bestOverlap = null;
        foreach (BurnRankedAccount item in ranked)
        {
            BurnCandidate candidate = item.Candidate;
            if (request.Excluded?.Contains(candidate.Email) == true
                || candidate.IsPaused
                || !candidate.IsSubscriptionActive
                || candidate.HasDisqualifyingRefreshFailure
                || (request.Needs.CiToken && !candidate.HasStoredCiToken)
                || (request.Needs.ApiKey && (!candidate.HasStoredApiKey || candidate.ApiCreditExhausted))
                || item.Standing != AvailabilityStanding.Usable
                || item.WorstUsedPercent is not double worstUsed
                || worstUsed >= request.OverlapMaxUsedPercent
                || !double.IsFinite(worstUsed)
                || sourceWorst - worstUsed < MinimumOverlapGainPoints)
            {
                continue;
            }

            if (bestOverlap is null || worstUsed < bestOverlap.WorstUsedPercent)
            {
                bestOverlap = item;
            }
        }

        if (bestOverlap is not null)
        {
            return new ProactiveSelectionResult(
                bestOverlap.Candidate.Email,
                RotationSelectionTier.OverlapFallback,
                $"Fell back to highest-headroom account below {request.OverlapMaxUsedPercent}% with CI/local overlap.");
        }

        return new ProactiveSelectionResult(
            TargetAccount: null,
            RotationSelectionTier.None,
            $"No eligible CI account below {request.OverlapMaxUsedPercent}% offers at least {MinimumOverlapGainPoints} points of headroom gain.");
    }
}
