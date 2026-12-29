using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.Core.Tests;

public sealed class ProactiveRotationPolicyTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 28, 5, 0, 0, TimeSpan.Zero);

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    private static UsageLimit SessionLimit(double percent, DateTimeOffset? resetsAt = null) =>
        new("five_hour", LimitKind.Session, Group: null, percent, "normal", resetsAt ?? _now.AddHours(3), ScopeDisplayName: null, IsActive: true);

    private static UsageLimit WeeklyLimit(double percent, DateTimeOffset? resetsAt = null) =>
        new("seven_day", LimitKind.WeeklyAll, Group: null, percent, "normal", resetsAt ?? _now.AddDays(2), ScopeDisplayName: null, IsActive: true);

    private static BurnCandidate Candidate(
        string email,
        double? fiveHour,
        double? sevenDay,
        DateTimeOffset? weeklyReset = null,
        int order = 0)
    {
        List<UsageLimit> limits = [];
        if (fiveHour is double f)
        {
            limits.Add(SessionLimit(f));
        }

        if (sevenDay is double s)
        {
            limits.Add(WeeklyLimit(s, weeklyReset));
        }

        return new BurnCandidate(
            Email(email),
            IsPaused: false,
            Limits: limits,
            HasCredentials: true,
            HasStoredCiToken: true,
            RosterOrder: order);
    }

    [Fact]
    public void EvaluateThreshold_TriggersOnSplitFiveHourBeforeSevenDay()
    {
        IReadOnlyList<UsageLimit> limits =
        [
            SessionLimit(89, _now.AddHours(2)),
            WeeklyLimit(45, _now.AddDays(3)),
        ];

        ThresholdBreach? breach = ProactiveRotationPolicy.EvaluateThreshold(limits, _now, 88, 94);

        Assert.NotNull(breach);
        Assert.Equal(LimitKind.Session, breach.Kind);
        Assert.Equal(89, breach.Percent);
        Assert.Equal(88, breach.ThresholdPercent);
        Assert.False(breach.IsExhausted);
    }

    [Fact]
    public void EvaluateThreshold_AllowsSevenDayUpToNinetyThreeWhenFiveHourLow()
    {
        IReadOnlyList<UsageLimit> limits =
        [
            SessionLimit(20, _now.AddHours(2)),
            WeeklyLimit(93, _now.AddDays(1)),
        ];

        ThresholdBreach? breach = ProactiveRotationPolicy.EvaluateThreshold(limits, _now, 88, 94);

        Assert.Null(breach);
    }

    [Fact]
    public void SelectLocalTarget_SkipsAlreadyNearLimitAccountsWithEarliestReset()
    {
        List<BurnCandidate> candidates =
        [
            Candidate("near-limit@example.test", fiveHour: 10, sevenDay: 95, weeklyReset: _now.AddHours(10), order: 0),
            Candidate("live-other@example.test", fiveHour: 10, sevenDay: 20, weeklyReset: _now.AddHours(12), order: 1),
            Candidate("healthy-spare@example.test", fiveHour: 5, sevenDay: 30, weeklyReset: _now.AddHours(24), order: 2),
        ];
        List<FleetHolder> holders = [new(Email("live-other@example.test"), "laptop-01", "wsl", Online: true)];

        ProactiveSelectionResult picked = ProactiveRotationPolicy.SelectLocalTarget(
            new LocalSelectionRequest(
                candidates,
                holders,
                _now,
                FiveHourThresholdPercent: 88,
                SevenDayThresholdPercent: 94));

        Assert.True(picked.Found);
        Assert.Equal(RotationSelectionTier.DisjointBurnOrder, picked.Tier);
        Assert.Equal(Email("healthy-spare@example.test"), picked.TargetAccount);
    }

    [Fact]
    public void SelectCiTarget_FallsBackToOverlapUnderCeilingWhenNoDisjointSpareExists()
    {
        List<BurnCandidate> candidates =
        [
            Candidate("current-ci@example.test", fiveHour: 90, sevenDay: 70, weeklyReset: _now.AddHours(10), order: 0),
            Candidate("near-limit@example.test", fiveHour: 10, sevenDay: 97, weeklyReset: _now.AddHours(12), order: 1),
            Candidate("live-desktop@example.test", fiveHour: 30, sevenDay: 40, weeklyReset: _now.AddHours(20), order: 2),
        ];
        List<FleetHolder> holders = [new(Email("live-desktop@example.test"), "desktop-01", "wsl", Online: true)];

        ProactiveSelectionResult picked = ProactiveRotationPolicy.SelectCiTarget(
            new CiSelectionRequest(
                candidates,
                holders,
                _now,
                FiveHourThresholdPercent: 88,
                SevenDayThresholdPercent: 94,
                AvoidLiveHolders: true,
                AllowOverlapFallback: true,
                OverlapMaxUsedPercent: 96,
                Excluded: new HashSet<AccountEmail> { Email("current-ci@example.test") },
                Needs: new CiSecretNeeds(CiToken: true),
                SourceWorstUsedPercent: 90));

        Assert.True(picked.Found);
        Assert.True(picked.UsedOverlapFallback);
        Assert.Equal(RotationSelectionTier.OverlapFallback, picked.Tier);
        Assert.Equal(Email("live-desktop@example.test"), picked.TargetAccount);
    }

    [Fact]
    public void SelectCiTarget_FailsClosedWhenAllAccountsAtOrAboveOverlapCeiling()
    {
        List<BurnCandidate> candidates =
        [
            Candidate("current-ci@example.test", fiveHour: 100, sevenDay: 80, order: 0),
            Candidate("live-desktop@example.test", fiveHour: 95, sevenDay: 40, order: 1),
        ];
        List<FleetHolder> holders = [new(Email("live-desktop@example.test"), "desktop-01", "wsl", Online: true)];

        ProactiveSelectionResult picked = ProactiveRotationPolicy.SelectCiTarget(
            new CiSelectionRequest(
                candidates,
                holders,
                _now,
                FiveHourThresholdPercent: 88,
                SevenDayThresholdPercent: 94,
                AvoidLiveHolders: true,
                AllowOverlapFallback: true,
                OverlapMaxUsedPercent: 95,
                Excluded: new HashSet<AccountEmail> { Email("current-ci@example.test") },
                Needs: new CiSecretNeeds(CiToken: true),
                SourceWorstUsedPercent: 100));

        Assert.False(picked.Found);
        Assert.Equal(RotationSelectionTier.None, picked.Tier);
    }

    [Fact]
    public void SelectLocalTarget_RespectsHysteresisAdmissionCeilingsBelowExitThresholds()
    {
        List<BurnCandidate> candidates =
        [
            Candidate("near-exit@example.test", fiveHour: 40, sevenDay: 95, weeklyReset: _now.AddHours(6), order: 0),
            Candidate("headroom@example.test", fiveHour: 40, sevenDay: 85, weeklyReset: _now.AddHours(24), order: 1),
        ];

        ProactiveSelectionResult picked = ProactiveRotationPolicy.SelectLocalTarget(
            new LocalSelectionRequest(
                candidates,
                ActiveHolders: [],
                _now,
                FiveHourThresholdPercent: 95,
                SevenDayThresholdPercent: 98,
                AdmitFiveHourMaxPercent: 88,
                AdmitSevenDayMaxPercent: 92));

        Assert.True(picked.Found);
        Assert.Equal(Email("headroom@example.test"), picked.TargetAccount);
    }

    [Fact]
    public void SelectLocalTarget_PrefersFreshSpareOverEarlierResetStaleSpareAndFallsBackWhenOnlyStaleExists()
    {
        List<BurnCandidate> candidates =
        [
            Candidate("stale@example.test", fiveHour: 10, sevenDay: 20, weeklyReset: _now.AddHours(6), order: 0) with
            {
                UsageCapturedAt = _now.AddMinutes(-45),
            },
            Candidate("fresh@example.test", fiveHour: 10, sevenDay: 20, weeklyReset: _now.AddHours(24), order: 1) with
            {
                UsageCapturedAt = _now.AddMinutes(-5),
            },
        ];

        ProactiveSelectionResult freshPick = ProactiveRotationPolicy.SelectLocalTarget(
            new LocalSelectionRequest(
                candidates,
                ActiveHolders: [],
                _now,
                FiveHourThresholdPercent: 95,
                SevenDayThresholdPercent: 98,
                StaleThreshold: TimeSpan.FromMinutes(30)));

        Assert.True(freshPick.Found);
        Assert.False(freshPick.UsedStaleFallback);
        Assert.Equal(Email("fresh@example.test"), freshPick.TargetAccount);

        ProactiveSelectionResult staleOnlyPick = ProactiveRotationPolicy.SelectLocalTarget(
            new LocalSelectionRequest(
                [candidates[0]],
                ActiveHolders: [],
                _now,
                FiveHourThresholdPercent: 95,
                SevenDayThresholdPercent: 98,
                StaleThreshold: TimeSpan.FromMinutes(30)));

        Assert.True(staleOnlyPick.Found);
        Assert.True(staleOnlyPick.UsedStaleFallback);
        Assert.Equal(Email("stale@example.test"), staleOnlyPick.TargetAccount);
    }

    [Fact]
    public void WeeklyScopedLimitBlocksEntryWithoutTriggeringExit()
    {
        UsageLimit scopedFull = new("weekly_scoped", LimitKind.WeeklyScoped, Group: null, 100, "critical", _now.AddDays(2), "Fable", IsActive: true);
        IReadOnlyList<UsageLimit> limits = [SessionLimit(20), WeeklyLimit(30), scopedFull];

        Assert.Null(ProactiveRotationPolicy.EvaluateThreshold(limits, _now, 95, 98));

        BurnCandidate scopedLimited = new(Email("scoped@example.test"), IsPaused: false, limits, HasCredentials: true);
        ProactiveSelectionResult picked = ProactiveRotationPolicy.SelectLocalTarget(
            new LocalSelectionRequest([scopedLimited], ActiveHolders: [], _now, 95, 98));

        Assert.False(picked.Found);
    }

    [Theory]
    [InlineData(RefreshFailureReason.ReadFailed)]
    [InlineData(RefreshFailureReason.LoginDead)]
    [InlineData(RefreshFailureReason.LoginPresumedDead)]
    [InlineData(RefreshFailureReason.Stranded)]
    public void DisqualifyingRefreshFailureExcludesZeroUsageAccountFromLocalCiAndOverlapSelection(RefreshFailureReason failure)
    {
        BurnCandidate broken = Candidate("broken@example.test", fiveHour: 0, sevenDay: 0, weeklyReset: _now.AddHours(2), order: 0) with
        {
            RefreshFailure = failure,
        };
        BurnCandidate healthy = Candidate("healthy@example.test", fiveHour: 40, sevenDay: 50, weeklyReset: _now.AddDays(3), order: 1);

        ProactiveSelectionResult localPick = ProactiveRotationPolicy.SelectLocalTarget(
            new LocalSelectionRequest([broken, healthy], ActiveHolders: [], _now, 88, 94));
        Assert.Equal(Email("healthy@example.test"), localPick.TargetAccount);

        ProactiveSelectionResult localExhausted = ProactiveRotationPolicy.SelectLocalTarget(
            new LocalSelectionRequest([broken], ActiveHolders: [], _now, 88, 94));
        Assert.False(localExhausted.Found);

        ProactiveSelectionResult ciPick = ProactiveRotationPolicy.SelectCiTarget(
            new CiSelectionRequest([broken, healthy], ActiveHolders: [], _now, 88, 94, Needs: new CiSecretNeeds(CiToken: true)));
        Assert.Equal(Email("healthy@example.test"), ciPick.TargetAccount);

        ProactiveSelectionResult overlapExhausted = ProactiveRotationPolicy.SelectCiTarget(
            new CiSelectionRequest(
                [broken],
                ActiveHolders: [new(Email("broken@example.test"), "desk", "wsl", Online: true)],
                _now,
                88,
                94,
                AvoidLiveHolders: true,
                AllowOverlapFallback: true,
                OverlapMaxUsedPercent: 96,
                Needs: new CiSecretNeeds(CiToken: true),
                SourceWorstUsedPercent: 100));
        Assert.False(overlapExhausted.Found);
    }

    [Theory]
    [InlineData(SubscriptionStatus.OnHold)]
    [InlineData(SubscriptionStatus.Canceled)]
    public void NonActiveSubscriptionStatusIsExcludedFromLocalCiAndBurnNow(SubscriptionStatus status)
    {
        BurnCandidate inactive = Candidate("inactive@example.test", fiveHour: 0, sevenDay: 10, weeklyReset: _now.AddHours(2), order: 0) with
        {
            SubscriptionStatus = status,
        };
        BurnCandidate active = Candidate("active@example.test", fiveHour: 20, sevenDay: 30, weeklyReset: _now.AddDays(3), order: 1);

        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder([inactive, active], [], _now);
        Assert.False(ranked.Single(item => item.Candidate.Email == Email("inactive@example.test")).IsBurnNow);
        Assert.Equal(AvailabilityStanding.Paused, ranked.Single(item => item.Candidate.Email == Email("inactive@example.test")).Standing);

        Assert.Equal(
            Email("active@example.test"),
            ProactiveRotationPolicy.SelectLocalTarget(new LocalSelectionRequest([inactive, active], [], _now, 88, 94)).TargetAccount);
        Assert.Equal(
            Email("active@example.test"),
            BurnOrderPlanner.SelectNextCiAccount([inactive, active], [], _now));
    }

    [Theory]
    [InlineData(89.0, 90, false)]
    [InlineData(90.0, 89, false)]
    [InlineData(89.0, 84.1, false)]
    [InlineData(89.0, 84, true)]
    [InlineData(double.NaN, 20, false)]
    [InlineData(null, 20, false)]
    public void OverlapRequiresFivePointsAcrossBothOpenWindows(double? source, double target, bool eligible)
    {
        BurnCandidate candidate = Candidate("live@example.test", fiveHour: 10, sevenDay: target);
        ProactiveSelectionResult selection = ProactiveRotationPolicy.SelectCiTarget(new CiSelectionRequest(
            [candidate], [new FleetHolder(candidate.Email, "desk", "wsl")], _now, 88, 94,
            AllowOverlapFallback: true, OverlapMaxUsedPercent: 96, SourceWorstUsedPercent: source));

        selection.Found.ShouldBe(eligible);
        selection.UsedOverlapFallback.ShouldBe(eligible);
    }
}
