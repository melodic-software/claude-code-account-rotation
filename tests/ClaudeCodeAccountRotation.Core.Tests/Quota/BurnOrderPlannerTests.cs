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

        BurnOrderPlanner.SelectNextCiAccount(all, holders, excluded: null, _now, requirements: new CiAccountRequirements(ConflictPolicy.AllowOverlap))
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
        UsageAlerts.BestSpare(roster, ci, email => limits[email], _now, holders, ConflictPolicy.AllowOverlap).ShouldBe(liveLocal);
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
}
