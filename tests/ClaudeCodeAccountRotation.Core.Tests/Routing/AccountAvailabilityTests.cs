using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.Core.Tests.Routing;

public sealed class AccountAvailabilityTests
{
    private static readonly DateTimeOffset _now = new(2026, 9, 13, 0, 30, 0, TimeSpan.Zero);

    private static UsageLimit Session(double percent, DateTimeOffset? resetsAt = null) =>
        new("session", LimitKind.Session, Group: null, percent, Severity: null, resetsAt, ScopeDisplayName: null, IsActive: true);

    private static UsageLimit Weekly(double percent, DateTimeOffset? resetsAt = null) =>
        new("weekly_all", LimitKind.WeeklyAll, Group: null, percent, Severity: null, resetsAt, ScopeDisplayName: null, IsActive: true);

    private static UsageLimit Scoped(string displayName, double percent, DateTimeOffset? resetsAt = null) =>
        new("weekly_scoped", LimitKind.WeeklyScoped, "weekly", percent, "warning", resetsAt, displayName, IsActive: true);

    private static AccountStanding Read(string email, params UsageLimit[] limits)
    {
        AccountEmail account = new(email);
        return new AccountStanding(
            account,
            IsLive: false,
            IsPaused: false,
            HasCredentials: true,
            new UsageSnapshot(account, _now.AddMinutes(-5), QuotaSource.Cached, limits, ExtraUsage: null));
    }

    private static AccountStanding NeverRead(string email) =>
        new(new AccountEmail(email), IsLive: false, IsPaused: false, HasCredentials: true);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AnUnreadAccountInUseReportsUnreadWithInUseFlag(bool live, bool heldElsewhere)
    {
        AccountStanding inUse = NeverRead("a@example.com") with { IsLive = live, HeldElsewhere = heldElsewhere };

        AvailabilityKey key = AccountAvailability.KeyFor(inUse, _now);

        key.Standing.ShouldBe(AvailabilityStanding.Unread);
        key.InUse.ShouldBeTrue();
    }

    [Fact]
    public void AnAccountWhoseOnlyFigureIsScopedIsUnread()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(
            Read("a@example.com", Scoped("Fable", 100, _now.AddDays(2))),
            _now);

        key.Standing.ShouldBe(AvailabilityStanding.Unread);
        key.NextResetAt.ShouldBeNull();
    }

    [Fact]
    public void AnAccountExhaustedOnBothBucketsKeysOnTheLaterReset()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(
            Read("a@example.com", Session(100, _now.AddHours(3)), Weekly(100, _now.AddHours(30))),
            _now);

        key.Standing.ShouldBe(AvailabilityStanding.Exhausted);
        key.NextResetAt.ShouldBe(_now.AddHours(30));
    }

    [Fact]
    public void AnExhaustedAccountWhoseResetCannotBeDatedCarriesNoInstant()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(Read("a@example.com", Weekly(100)), _now);

        key.Standing.ShouldBe(AvailabilityStanding.Exhausted);
        key.NextResetAt.ShouldBeNull();
    }

    [Fact]
    public void AnAccountSpentOnBothWindowsWithOneUndatedCarriesNoInstant()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(
            Read("a@example.com", Session(100), Weekly(100, _now.AddDays(1))),
            _now);

        key.Standing.ShouldBe(AvailabilityStanding.Exhausted);
        key.NextResetAt.ShouldBeNull();
    }

    [Fact]
    public void AWindowThatHasResetSinceCaptureCountsAsUsable()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(
            Read("a@example.com", Weekly(100, _now.AddHours(-2))),
            _now);

        key.Standing.ShouldBe(AvailabilityStanding.Usable);
        key.NextResetAt.ShouldBeNull();
    }

    [Fact]
    public void FiveHourAtOneHundredIsLimitedUntilItsResetAndNinetyNineIsUsable()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(
            Read("a@example.com", Session(100, _now.AddHours(3)), Weekly(40, _now.AddDays(4))),
            _now);
        key.Standing.ShouldBe(AvailabilityStanding.Limited);
        key.NextResetAt.ShouldBe(_now.AddHours(3));
        AccountAvailability.KeyFor(Read("a@example.com", Session(99, _now.AddHours(3))), _now)
            .Standing.ShouldBe(AvailabilityStanding.Usable);
    }

    [Fact]
    public void FiveHourAtOneHundredWhoseResetHasPassedIsUsable()
    {
        AccountAvailability.KeyFor(
            Read("a@example.com", Session(100, _now.AddHours(-1)), Weekly(40, _now.AddDays(4))),
            _now).Standing.ShouldBe(AvailabilityStanding.Usable);
    }

    [Fact]
    public void SevenDayExhaustedAtOneHundredAndUsableAtNinetyNine()
    {
        AccountAvailability.KeyFor(Read("a@example.com", Weekly(100, _now.AddDays(2))), _now)
            .Standing.ShouldBe(AvailabilityStanding.Exhausted);
        AccountAvailability.KeyFor(Read("a@example.com", Weekly(99, _now.AddDays(2))), _now)
            .Standing.ShouldBe(AvailabilityStanding.Usable);
    }

    [Fact]
    public void AnAccountAtItsFableWeeklyLimitIsModelLimitedUntilThatWindowResets()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(
            Read(
                "a@example.com",
                Session(10, _now.AddHours(3)),
                Weekly(40, _now.AddDays(5)),
                Scoped("Fable", 100, _now.AddDays(2))),
            _now);

        key.Standing.ShouldBe(AvailabilityStanding.ModelLimited);
        key.NextResetAt.ShouldBe(_now.AddDays(2));
        key.LimitedModel.ShouldBe("Fable");
    }

    [Fact]
    public void AFableWindowUnderItsLimitOrAlreadyResetLeavesTheAccountUsable()
    {
        AvailabilityKey under = AccountAvailability.KeyFor(
            Read("a@example.com", Session(10, _now.AddHours(3)), Weekly(40, _now.AddDays(5)), Scoped("Fable", 99, _now.AddDays(2))),
            _now);
        under.Standing.ShouldBe(AvailabilityStanding.Usable);
        under.NextResetAt.ShouldBe(_now.AddDays(5));
        under.LimitedModel.ShouldBeNull();

        AccountAvailability.KeyFor(
            Read("a@example.com", Session(10, _now.AddHours(3)), Weekly(40, _now.AddDays(5)), Scoped("Fable", 100, _now.AddHours(-1))),
            _now).Standing.ShouldBe(AvailabilityStanding.Usable);
    }

    [Fact]
    public void ASpentSessionOrWeeklyWindowOutranksASpentFableWindow()
    {
        AccountAvailability.KeyFor(
            Read("a@example.com", Session(100, _now.AddHours(3)), Weekly(40, _now.AddDays(5)), Scoped("Fable", 100, _now.AddDays(5))),
            _now).Standing.ShouldBe(AvailabilityStanding.Limited);
        AccountAvailability.KeyFor(
            Read("a@example.com", Session(10, _now.AddHours(3)), Weekly(100, _now.AddDays(5)), Scoped("Fable", 100, _now.AddDays(5))),
            _now).Standing.ShouldBe(AvailabilityStanding.Exhausted);
    }

    [Fact]
    public void TheThresholdsAreParametersSoAPolicyCanMoveThem()
    {
        AccountStanding account = Read("a@example.com", Session(60, _now.AddHours(3)), Weekly(70, _now.AddDays(4)));

        AccountAvailability.KeyFor(account, _now).Standing.ShouldBe(AvailabilityStanding.Usable);
        AccountAvailability.KeyFor(account, _now, eligibleFiveHourMaxPercent: 50).Standing.ShouldBe(AvailabilityStanding.Limited);
        AccountAvailability.KeyFor(account, _now, eligibleSevenDayMaxPercent: 70).Standing.ShouldBe(AvailabilityStanding.Exhausted);
    }
}
