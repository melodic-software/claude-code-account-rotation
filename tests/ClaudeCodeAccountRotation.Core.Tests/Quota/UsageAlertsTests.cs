using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.Core.Tests.Quota;

public sealed class UsageAlertsTests
{
    private static readonly AccountEmail _ci = new("ci@example.com");
    private static readonly AccountEmail _plain = new("plain@example.com");
    private static readonly CiRole _automations = new("AUTOMATIONS", CiSecretScope.Organization, "octo");
    private static readonly DateTimeOffset _now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset _weekEnd = _now.AddDays(3);

    private static Roster Roster() => new(
    [
        new RosterEntry(_ci).ClaimingToken(_automations, new DateOnly(2026, 10, 1), setAt: null),
        new RosterEntry(_plain),
    ]);

    private static UsageLimit Weekly(double percent, DateTimeOffset? resets = null) =>
        new("weekly_all", LimitKind.WeeklyAll, "weekly", percent, null, resets ?? _weekEnd, null, IsActive: true);

    private static UsageLimit Session(double percent) =>
        new("session", LimitKind.Session, "session", percent, null, _now.AddHours(2), null, IsActive: true);

    private static UsageLimit Scoped(double percent, string model) =>
        new("weekly_scoped", LimitKind.WeeklyScoped, "weekly", percent, null, _weekEnd, model, IsActive: true);

    private static IReadOnlyList<UsageAlert> Evaluate(Roster roster, Func<AccountEmail, IReadOnlyList<UsageLimit>> limits) =>
        UsageAlerts.Evaluate(new RosterUsage(roster, limits, _now));

    private static IReadOnlyList<UsageAlert> ForCi(params UsageLimit[] limits) =>
        Evaluate(Roster(), email => email == _ci ? limits : []);

    private static IReadOnlyList<UsageAlert> SevenDay(double ci, double plain) =>
        Evaluate(Roster(), email => email == _ci ? [Weekly(ci)] : [Weekly(plain)]);

    [Fact]
    public void JustUnderSeventyRaisesNothing() => SevenDay(69.9, 0).ShouldBeEmpty();

    [Fact]
    public void SeventyIsAWarningOnTheSevenDayWindow()
    {
        UsageAlert alert = SevenDay(70, 0).Single();

        alert.ShouldBe(new UsageAlert(_ci, AlertLevel.Warning, 70m, "7-day", _weekEnd, LimitKind.WeeklyAll));
        alert.Threshold.ShouldBe(70m);
    }

    [Fact]
    public void NinetyIsOneCriticalAlertNotTwo()
    {
        UsageAlert alert = SevenDay(90, 0).Single();

        alert.Level.ShouldBe(AlertLevel.Critical);
        alert.Threshold.ShouldBe(90m);
    }

    [Fact]
    public void JustUnderNinetyIsStillAWarning() =>
        SevenDay(89.9, 0).Single().Level.ShouldBe(AlertLevel.Warning);

    [Fact]
    public void AnAccountBackingNoCiRoleRaisesNothing() => SevenDay(0, 95).ShouldBeEmpty();

    [Fact]
    public void TheFiveHourWindowAlertsToo() =>
        FiveHour(91).Single()
            .ShouldBe(new UsageAlert(_ci, AlertLevel.Critical, 91m, "5-hour", _now.AddHours(2), LimitKind.Session));

    private static IReadOnlyList<UsageAlert> FiveHour(double percent) =>
        ForCi(Session(percent));

    [Fact]
    public void JustUnderFiftyRaisesNothingOnTheFiveHourWindow() => FiveHour(49.9).ShouldBeEmpty();

    [Fact]
    public void FiftyIsAWarningOnTheFiveHourWindow()
    {
        UsageAlert alert = FiveHour(50).Single();

        alert.Level.ShouldBe(AlertLevel.Warning);
        alert.Threshold.ShouldBe(50m);
    }

    [Fact]
    public void JustUnderSeventyFiveIsStillAWarningOnTheFiveHourWindow() =>
        FiveHour(74.9).Single().Level.ShouldBe(AlertLevel.Warning);

    [Fact]
    public void SeventyFiveIsCriticalOnTheFiveHourWindow()
    {
        UsageAlert alert = FiveHour(75).Single();

        alert.Level.ShouldBe(AlertLevel.Critical);
        alert.Threshold.ShouldBe(75m);
    }

    [Fact]
    public void TheWeeklyWindowsKeepTheirSeventyWarning() =>
        ForCi(Weekly(69.9), Scoped(69.9, "Fable")).ShouldBeEmpty();

    [Fact]
    public void EachModelsWeeklyWindowAlertsUnderItsOwnName()
    {
        IReadOnlyList<UsageAlert> alerts = ForCi(Scoped(75, "Fable"), Scoped(10, "Other"));

        alerts.Single().Window.ShouldBe("Fable");
    }

    [Fact]
    public void AWindowThatHasResetRaisesNothing() =>
        ForCi(Weekly(95, _now.AddMinutes(-1))).ShouldBeEmpty();

    [Fact]
    public void AHandSetTokenDateWithNoRoleIsNotACiRole()
    {
        Roster roster = new([new RosterEntry(_plain, CiTokenGeneratedOn: new DateOnly(2026, 10, 1))]);

        Evaluate(roster, static _ => [Weekly(95)]).ShouldBeEmpty();
    }

    [Fact]
    public void CriticalAlertsComeBeforeWarnings()
    {
        Roster roster = new(
        [
            new RosterEntry(_ci).ClaimingToken(_automations, new DateOnly(2026, 10, 1), setAt: null),
            new RosterEntry(new AccountEmail("z@example.com")).ClaimingToken(
                new CiRole("REVIEWS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 10, 1), setAt: null),
        ]);

        IReadOnlyList<UsageAlert> alerts = Evaluate(roster, email => email == _ci ? [Weekly(75)] : [Weekly(95)]);

        alerts.Select(static alert => alert.Account.Value).ShouldBe(["z@example.com", "ci@example.com"]);
    }

    [Fact]
    public void TheBestSpareIsTheOtherAccountWithTheMostHeadroom()
    {
        AccountEmail low = new("low@example.com");
        AccountEmail high = new("high@example.com");
        Roster roster = new([new RosterEntry(_ci), new RosterEntry(low), new RosterEntry(high)]);
        Dictionary<AccountEmail, IReadOnlyList<UsageLimit>> limits = new()
        {
            [_ci] = [Weekly(5)],
            [low] = [Weekly(60), Session(10)],
            [high] = [Weekly(20), Session(30)],
        };

        UsageAlerts.BestSpare(new RosterUsage(roster, email => limits[email], _now), _ci).ShouldBe(high);
    }

    [Fact]
    public void ASpareIsNeverPausedSpentOrUnread()
    {
        AccountEmail paused = new("paused@example.com");
        AccountEmail fableSpent = new("fable@example.com");
        AccountEmail unread = new("unread@example.com");
        AccountEmail busy = new("busy@example.com");
        Roster roster = new(
        [
            new RosterEntry(_ci),
            new RosterEntry(paused, Paused: true),
            new RosterEntry(fableSpent),
            new RosterEntry(unread),
            new RosterEntry(busy),
        ]);
        Dictionary<AccountEmail, IReadOnlyList<UsageLimit>> limits = new()
        {
            [_ci] = [Weekly(95)],
            [paused] = [Weekly(0)],
            [fableSpent] = [Weekly(0), Scoped(100, "Fable")],
            [unread] = [],
            [busy] = [Weekly(80)],
        };

        UsageAlerts.BestSpare(new RosterUsage(roster, email => limits[email], _now), _ci).ShouldBe(busy);
    }

    [Fact]
    public void NoSpareWhenNoOtherAccountQualifies() =>
        UsageAlerts.BestSpare(new RosterUsage(Roster(), static _ => [], _now), _ci).ShouldBeNull();

    [Fact]
    public void BestSpareCanRequireStoredCiToken()
    {
        AccountEmail noToken = new("notoken@example.com");
        AccountEmail withToken = new("withtoken@example.com");
        Roster roster = new(
        [
            new RosterEntry(_ci),
            new RosterEntry(noToken),
            new RosterEntry(withToken) { CiTokenStoredOn = new DateOnly(2026, 10, 1) },
        ]);
        Dictionary<AccountEmail, IReadOnlyList<UsageLimit>> limits = new()
        {
            [_ci] = [Weekly(95)],
            [noToken] = [Weekly(5)],
            [withToken] = [Weekly(35)],
        };

        UsageAlerts.BestSpare(new RosterUsage(roster, email => limits[email], _now), _ci, requireStoredCiToken: false).ShouldBe(noToken);
        UsageAlerts.BestSpare(new RosterUsage(roster, email => limits[email], _now), _ci, requireStoredCiToken: true).ShouldBe(withToken);
    }
}
