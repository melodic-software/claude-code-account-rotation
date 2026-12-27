using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.Core.Tests.Quota;

public sealed class BurnOrderPlannerTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    private static UsageLimit Weekly(double percent, TimeSpan resetsIn) =>
        new("weekly_all", LimitKind.WeeklyAll, "weekly", percent, null, _now + resetsIn, null, IsActive: true);

    private static UsageLimit Session(double percent, TimeSpan? resetsIn = null) =>
        new("session", LimitKind.Session, "session", percent, null, _now + (resetsIn ?? TimeSpan.FromHours(3)), null, IsActive: true);

    private static UsageLimit Scoped(double percent, string model, TimeSpan? resetsIn = null) =>
        new("weekly_scoped", LimitKind.WeeklyScoped, "weekly", percent, null, _now + (resetsIn ?? TimeSpan.FromDays(2)), model, IsActive: true);

    [Fact]
    public void IsBurnNowTriggersInsideUrgencyWindowWithEnoughUnusedQuota()
    {
        BurnOrderPlanner.IsBurnNow([Weekly(75, TimeSpan.FromHours(36))], _now).ShouldBeTrue();
        BurnOrderPlanner.IsBurnNow([Weekly(76, TimeSpan.FromHours(36))], _now).ShouldBeFalse();
        BurnOrderPlanner.IsBurnNow([Weekly(70, TimeSpan.FromHours(37))], _now).ShouldBeFalse();
    }

    [Fact]
    public void IsBurnNowTriggersWhenBehindWeeklyPaceByAtLeastThirtyPoints()
    {
        BurnOrderPlanner.IsBurnNow([Weekly(20, TimeSpan.FromHours(84))], _now).ShouldBeTrue();
        BurnOrderPlanner.IsBurnNow([Weekly(21, TimeSpan.FromHours(84))], _now).ShouldBeFalse();
    }

    [Fact]
    public void IsBurnNowIsFalseForSpentResetOrUndatedWindowsAndHonorsCustomPolicy()
    {
        BurnOrderPlanner.IsBurnNow([Weekly(10, TimeSpan.FromHours(12)), Session(100)], _now).ShouldBeFalse();
        BurnOrderPlanner.IsBurnNow([Weekly(10, TimeSpan.FromHours(12)), Scoped(100, "Fable")], _now).ShouldBeFalse();
        BurnOrderPlanner.IsBurnNow([Weekly(10, TimeSpan.FromHours(-1))], _now).ShouldBeFalse();
        BurnOrderPlanner.IsBurnNow([new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 10, null, null, null, true)], _now).ShouldBeFalse();

        BurnPolicy tight = new(BurnNowWindowHours: 12, BurnNowMinUnusedPercent: 25, BurnNowPaceGapPercent: 50);
        BurnOrderPlanner.IsBurnNow([Weekly(50, TimeSpan.FromHours(24))], _now, tight).ShouldBeFalse();
        BurnOrderPlanner.IsBurnNow([Weekly(50, TimeSpan.FromHours(12))], _now, tight).ShouldBeTrue();
    }

    [Fact]
    public void RankBurnOrderOrdersEarliestWeeklyResetThenRemainingHeadroomAndMarksHolders()
    {
        BurnCandidate soonLessRoom = new(Email("a@example.com"), false, [Weekly(60, TimeSpan.FromDays(1))]);
        BurnCandidate soonMoreRoom = new(Email("b@example.com"), false, [Weekly(20, TimeSpan.FromDays(1))]);
        BurnCandidate laterHighRoom = new(Email("c@example.com"), false, [Weekly(5, TimeSpan.FromDays(5))]);
        BurnCandidate exhausted = new(Email("d@example.com"), false, [Weekly(100, TimeSpan.FromHours(6))]);
        BurnCandidate paused = new(Email("e@example.com"), true, [Weekly(0, TimeSpan.FromHours(2))]);

        FleetHolder[] holders =
        [
            new(Email("b@example.com"), "desktop-01", "windows", Online: true, IsLocal: true),
            new(Email("a@example.com"), "laptop-01", "wsl", Online: false, IsLocal: false),
        ];

        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder(
            [paused, exhausted, laterHighRoom, soonLessRoom, soonMoreRoom],
            holders,
            _now);

        ranked.Select(static item => item.Candidate.Email.Value).ShouldBe([
            "b@example.com",
            "a@example.com",
            "c@example.com",
            "d@example.com",
            "e@example.com",
        ]);

        ranked[0].Standing.ShouldBe(AvailabilityStanding.Usable);
        ranked[0].IsHeldLiveOnOnlineSide.ShouldBeTrue();
        ranked[0].IsBurnNow.ShouldBeFalse("live online holders are already being burned");

        ranked[1].IsHeldLiveOnOnlineSide.ShouldBeFalse("offline remote holders do not count as active");
        ranked[1].IsBurnNow.ShouldBeTrue();

        ranked[3].Standing.ShouldBe(AvailabilityStanding.Exhausted);
        ranked[4].Standing.ShouldBe(AvailabilityStanding.Paused);
    }

    [Fact]
    public void SelectNextCiAccountStrictlyExcludesOnlineLocalAndRemoteHoldersUnlessOverlapAllowed()
    {
        BurnCandidate desktopWin = new(Email("desk-win@example.com"), false, [Weekly(10, TimeSpan.FromHours(10))]);
        BurnCandidate desktopWsl = new(Email("desk-wsl@example.com"), false, [Weekly(10, TimeSpan.FromHours(12))]);
        BurnCandidate laptopWin = new(Email("lap-win@example.com"), false, [Weekly(10, TimeSpan.FromHours(14))]);
        BurnCandidate laptopWsl = new(Email("lap-wsl@example.com"), false, [Weekly(10, TimeSpan.FromHours(16))]);
        BurnCandidate idleSpare = new(Email("idle@example.com"), false, [Weekly(30, TimeSpan.FromHours(24))]);

        FleetHolder[] holders =
        [
            new(desktopWin.Email, "desktop-01", "windows", Online: true, IsLocal: true),
            new(desktopWsl.Email, "desktop-01", "wsl", Online: true, IsLocal: true),
            new(laptopWin.Email, "laptop-01", "windows", Online: true, IsLocal: false),
            new(laptopWsl.Email, "laptop-01", "wsl", Online: true, IsLocal: false),
        ];

        BurnCandidate[] all = [desktopWin, desktopWsl, laptopWin, laptopWsl, idleSpare];

        BurnOrderPlanner.SelectNextCiAccount(all, holders, excluded: null, _now)
            .ShouldBe(idleSpare.Email);

        BurnOrderPlanner.SelectNextCiAccount(all, holders, excluded: new HashSet<AccountEmail> { idleSpare.Email }, _now)
            .ShouldBeNull();

        BurnOrderPlanner.SelectNextCiAccount(all, holders, excluded: null, _now, conflictPolicy: ConflictPolicy.AllowOverlap)
            .ShouldBe(desktopWin.Email);
    }

    [Fact]
    public void UsageAlertsBestSpareExcludesLiveLocalHoldersViaBurnOrderPlanner()
    {
        AccountEmail ci = Email("ci@example.com");
        AccountEmail liveLocal = Email("live@example.com");
        AccountEmail idle = Email("idle@example.com");
        Roster roster = new([new RosterEntry(ci), new RosterEntry(liveLocal), new RosterEntry(idle)]);
        Dictionary<AccountEmail, IReadOnlyList<UsageLimit>> limits = new()
        {
            [ci] = [Weekly(95, TimeSpan.FromDays(2))],
            [liveLocal] = [Weekly(5, TimeSpan.FromDays(2))],
            [idle] = [Weekly(40, TimeSpan.FromDays(2))],
        };
        FleetHolder[] holders = [new(liveLocal, "desktop-01", "windows", Online: true, IsLocal: true)];

        UsageAlerts.BestSpare(roster, ci, email => limits[email], _now, holders).ShouldBe(idle);
        UsageAlerts.BestSpare(roster, ci, email => limits[email], _now, holders, new CiSpareRules(ConflictPolicy.AllowOverlap)).ShouldBe(liveLocal);
    }

    [Fact]
    public void ApiCreditPoolExcludesOnlineLiveHoldersByDefaultAndAllowsOverlapWhenRequested()
    {
        ExtraUsageState extraOff = new(IsEnabled: false, "disabled_by_user", SpendLimitReached: false);
        RosterEntry live = new(Email("live@example.com"))
        {
            ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
            CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
            ApiCreditResetDay = 12,
        };
        RosterEntry idle = new(Email("idle@example.com"))
        {
            ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
            CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
            ApiCreditResetDay = 20,
        };
        Roster roster = new([live, idle]);
        FleetHolder[] holders = [new(live.Email, "desktop-01", "wsl", Online: true, IsLocal: true)];

        ApiCreditPool.Evaluate(live, extraOff, hasStoredKey: true, _now, holders).Eligible.ShouldBeFalse();
        ApiCreditPool.Evaluate(live, extraOff, hasStoredKey: true, _now, holders, ConflictPolicy.AllowOverlap).Eligible.ShouldBeTrue();

        IReadOnlyList<RosterEntry> ranked = ApiCreditPool.RankEligible(
            roster,
            _ => extraOff,
            static _ => true,
            static _ => true,
            _now,
            holders);
        ranked.Select(static entry => entry.Email).ShouldBe([idle.Email]);

        IReadOnlyList<RosterEntry> rankedWithOverlap = ApiCreditPool.RankEligible(
            roster,
            _ => extraOff,
            static _ => true,
            static _ => true,
            _now,
            holders,
            ConflictPolicy.AllowOverlap);
        rankedWithOverlap.Select(static entry => entry.Email).ShouldBe([live.Email, idle.Email]);
    }

    [Fact]
    public void InUseOrderingKeepsUnreadOfflineAndLoggedOutHoldersContiguousWithoutAffectingCiOrBurnNow()
    {
        BurnCandidate usable = new(Email("usable@example.com"), false, [Weekly(30, TimeSpan.FromDays(2))], InUse: true);
        BurnCandidate unreadOfflineHeld = new(Email("mmm-offline@example.com"), false, [], InUse: true);
        BurnCandidate unreadLoggedOutLive = new(Email("zzz-loggedout@example.com"), false, [], CliLoggedOut: true, InUse: true);
        BurnCandidate exhausted = new(Email("exhausted@example.com"), false, [Weekly(100, TimeSpan.FromHours(6))]);
        BurnCandidate unreadIdle = new(Email("aaa-idle@example.com"), false, []);

        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder(
            [unreadIdle, exhausted, unreadLoggedOutLive, unreadOfflineHeld, usable],
            fleetHolders: null,
            _now);

        ranked.Select(static item => item.Candidate.Email.Value).ShouldBe([
            "usable@example.com",
            "mmm-offline@example.com",
            "zzz-loggedout@example.com",
            "exhausted@example.com",
            "aaa-idle@example.com",
        ]);
        ranked[0].IsHeldLiveOnOnlineSide.ShouldBeFalse();
        ranked[0].IsBurnNow.ShouldBeTrue();
        ranked[1].IsInUse.ShouldBeTrue();
        ranked[1].IsHeldLiveOnOnlineSide.ShouldBeFalse();
        ranked[2].IsInUse.ShouldBeTrue();
        ranked[2].IsHeldLiveOnOnlineSide.ShouldBeFalse();
        ranked[4].IsInUse.ShouldBeFalse();

        BurnOrderPlanner.SelectNextCiAccount(
            [usable],
            activeLocalHolders: null,
            excluded: null,
            _now,
            conflictPolicy: ConflictPolicy.AvoidLiveHolders)
            .ShouldBe(usable.Email);
    }

    [Fact]
    public void CliLoggedOutSuppressesInteractiveBurnNowWithoutBlockingStoredCiSecretPicks()
    {
        BurnCandidate loggedOut = new(
            Email("loggedout-ci@example.com"),
            IsPaused: false,
            [Weekly(20, TimeSpan.FromHours(18))],
            HasCredentials: false,
            IsLive: false,
            CliLoggedOut: true,
            HasStoredCiToken: true,
            HasStoredApiKey: true,
            InUse: true);
        FleetHolder[] holders = [new(loggedOut.Email, "desktop-01", "windows", Online: true, IsLocal: true)];

        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder([loggedOut], holders, _now);
        ranked[0].IsBurnNow.ShouldBeFalse();

        BurnOrderPlanner.SelectNextCiAccount(
            [loggedOut],
            holders,
            excluded: null,
            _now,
            conflictPolicy: ConflictPolicy.AvoidLiveHolders,
            needs: new CiSecretNeeds(CiToken: true, ApiKey: true))
            .ShouldBeNull();

        BurnOrderPlanner.SelectNextCiAccount(
            [loggedOut],
            holders,
            excluded: null,
            _now,
            conflictPolicy: ConflictPolicy.AllowOverlap,
            needs: new CiSecretNeeds(CiToken: true, ApiKey: true))
            .ShouldBe(loggedOut.Email);
    }

    [Fact]
    public void RankBurnOrderOrdersStandingsUndatedResetsPausedLiveAndEmailTieBreaks()
    {
        static BurnCandidate Candidate(
            string email,
            IReadOnlyList<UsageLimit>? limits = null,
            bool paused = false,
            bool live = false,
            bool heldElsewhere = false) =>
            new(Email(email), paused, limits ?? [], IsLive: live, HeldElsewhere: heldElsewhere);

        static UsageLimit WeeklyAt(double percent, DateTimeOffset? resetsAt) =>
            new("weekly_all", LimitKind.WeeklyAll, "weekly", percent, null, resetsAt, null, IsActive: true);

        static UsageLimit SessionAt(double percent, DateTimeOffset? resetsAt) =>
            new("session", LimitKind.Session, "session", percent, null, resetsAt, null, IsActive: true);

        static IReadOnlyList<string> Rank(params BurnCandidate[] candidates) =>
            [.. BurnOrderPlanner.RankBurnOrder(candidates, fleetHolders: null, _now).Select(static item => item.Candidate.Email.Value)];

        Rank(
            Candidate("a@example.com", [WeeklyAt(20, null)]),
            Candidate("b@example.com", [WeeklyAt(20, _now.AddDays(5))]))
            .ShouldBe(["b@example.com", "a@example.com"]);

        Rank(
            Candidate("a@example.com", [SessionAt(10, _now.AddHours(2)), WeeklyAt(100, _now.AddHours(12))]),
            Candidate("b@example.com", [SessionAt(100, _now.AddHours(6)), WeeklyAt(50, _now.AddHours(20))]))
            .ShouldBe(["b@example.com", "a@example.com"]);

        Rank(
            Candidate("a@example.com", [WeeklyAt(100, null)]),
            Candidate("b@example.com", [WeeklyAt(100, _now.AddDays(2))]))
            .ShouldBe(["b@example.com", "a@example.com"]);

        Rank(
            Candidate("a@example.com", [SessionAt(100, null), WeeklyAt(100, _now.AddDays(1))]),
            Candidate("b@example.com", [WeeklyAt(100, _now.AddDays(3))]))
            .ShouldBe(["b@example.com", "a@example.com"]);

        Rank(
            Candidate("a@example.com", [WeeklyAt(20, _now.AddDays(1))], paused: true, live: true),
            Candidate("b@example.com", [WeeklyAt(20, _now.AddDays(6))]))
            .ShouldBe(["b@example.com", "a@example.com"]);

        Rank(
            Candidate("a@example.com", [WeeklyAt(20, _now.AddDays(6))], live: true),
            Candidate("b@example.com", [WeeklyAt(20, _now.AddDays(1))]))
            .ShouldBe(["b@example.com", "a@example.com"]);

        Rank(
            Candidate("c@example.com", [SessionAt(100, _now.AddHours(2)), WeeklyAt(10, _now.AddDays(1))]),
            Candidate("b@example.com", [SessionAt(0, null), WeeklyAt(10, _now.AddDays(1)), Scoped(100, "Fable", TimeSpan.FromDays(1))]),
            Candidate("a@example.com", [SessionAt(0, null), WeeklyAt(10, _now.AddDays(6)), Scoped(50, "Fable", TimeSpan.FromDays(6))]))
            .ShouldBe(["a@example.com", "b@example.com", "c@example.com"]);

        Rank(
            Candidate("c@example.com", [WeeklyAt(20, _now.AddDays(1))]),
            Candidate("a@example.com", [WeeklyAt(20, _now.AddDays(1))]),
            Candidate("b@example.com", [WeeklyAt(20, _now.AddDays(1))]))
            .ShouldBe(["a@example.com", "b@example.com", "c@example.com"]);

        Rank(
            Candidate("b@example.com"),
            Candidate("c@example.com", [WeeklyAt(100, _now.AddDays(2))]),
            Candidate("d@example.com", [SessionAt(100, _now.AddHours(3))]),
            Candidate("a@example.com", heldElsewhere: true),
            Candidate("e@example.com", [WeeklyAt(10, _now.AddDays(2))]))
            .ShouldBe(["e@example.com", "a@example.com", "d@example.com", "c@example.com", "b@example.com"]);
    }

    [Fact]
    public void RankBurnOrderMatchesOperatorsRosterShape()
    {
        DateTimeOffset reference = new(2026, 9, 13, 0, 30, 0, TimeSpan.Zero);
        static DateTimeOffset At(int day, int hour, int minute) => new(2026, 9, day, hour, minute, 0, TimeSpan.Zero);
        static UsageLimit SessionAt(double percent, DateTimeOffset? resetsAt = null) =>
            new("session", LimitKind.Session, null, percent, null, resetsAt, null, IsActive: true);
        static UsageLimit WeeklyAt(double percent, DateTimeOffset? resetsAt = null) =>
            new("weekly_all", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);
        static UsageLimit ScopedAt(string model, double percent, DateTimeOffset resetsAt) =>
            new("weekly_scoped", LimitKind.WeeklyScoped, "weekly", percent, "warning", resetsAt, model, IsActive: true);

        BurnCandidate[] roster =
        [
            new(Email("a@example.com"), false, [SessionAt(0), WeeklyAt(42, At(15, 9, 0))]),
            new(Email("b@example.com"), false, [SessionAt(0), WeeklyAt(84, At(16, 0, 0))]),
            new(Email("c@example.com"), false, [SessionAt(23, At(13, 4, 50)), WeeklyAt(65, At(15, 22, 0))], IsLive: true),
            new(Email("d@example.com"), false, [SessionAt(0), WeeklyAt(3, At(16, 3, 0))]),
            new(Email("e@example.com"), false, [SessionAt(4, At(13, 5, 20)), WeeklyAt(31, At(18, 8, 0))]),
            new(Email("f@example.com"), false, [SessionAt(3, At(13, 5, 20)), WeeklyAt(58, At(16, 7, 0))]),
            new(Email("g@example.com"), false, [SessionAt(0), WeeklyAt(0, At(18, 23, 0))]),
            new(Email("h@example.com"), false, [SessionAt(0, At(13, 5, 30)), WeeklyAt(93, At(13, 16, 0)), ScopedAt("Fable", 100, At(13, 16, 0))]),
            new(Email("i@example.com"), false, [SessionAt(0), WeeklyAt(30, At(16, 10, 0))]),
            new(Email("j@example.com"), false, [SessionAt(0), WeeklyAt(38, At(17, 23, 59))]),
        ];

        IReadOnlyList<BurnRankedAccount> ranked = BurnOrderPlanner.RankBurnOrder(roster, fleetHolders: null, reference);

        ranked.Select(static item => item.Candidate.Email.Value).ShouldBe(
        [
            "a@example.com",
            "c@example.com",
            "b@example.com",
            "d@example.com",
            "f@example.com",
            "i@example.com",
            "j@example.com",
            "e@example.com",
            "g@example.com",
            "h@example.com",
        ],
        customMessage: "the operator approved this order; correct the rule that changed it, not this list");

        BurnRankedAccount live = ranked.Single(static item => item.Candidate.IsLive);
        live.Candidate.Email.Value.ShouldBe("c@example.com");
        ranked[0].Candidate.IsLive.ShouldBeFalse();
    }
}
