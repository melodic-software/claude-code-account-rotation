using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.Core.Tests.Routing;

/// <summary>
/// Pins the order accounts are listed in: the ones usable now first, by the
/// window closest to turning over, so the subscription nearest its boundary is
/// spent before it resets unused. The rules below are each one assertion, and
/// the last fact is the judgment the rules cannot make for themselves — a real
/// roster shape whose sequence an operator approved, which a rule change can
/// break while every per-rule fact stays green.
/// </summary>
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

    private static IReadOnlyList<string> Order(params AccountStanding[] standings) =>
        [.. AccountAvailability.Arrange(standings, _now).Select(arranged => arranged.Key.Email.Value)];

    [Fact]
    public void AUsableAccountComesBeforeAnExhaustedOne()
    {
        Order(
            Read("a@example.com", Session(100, _now.AddHours(3))),
            Read("b@example.com", Session(10, _now.AddHours(3))))
            .ShouldBe(["b@example.com", "a@example.com"]);
    }

    [Fact]
    public void APausedAccountSortsLast()
    {
        Order(
            Read("a@example.com", Weekly(50, _now.AddDays(2))) with { IsPaused = true },
            NeverRead("b@example.com"))
            .ShouldBe(["b@example.com", "a@example.com"]);
    }

    [Fact]
    public void AnAccountNeverReadIsGroupedAfterTheExhaustedOnes()
    {
        Order(
            NeverRead("a@example.com"),
            Read("b@example.com", Session(100, _now.AddHours(3))))
            .ShouldBe(["b@example.com", "a@example.com"]);
    }

    /// <summary>
    /// The account someone just switched to, here or on another side, has no
    /// figures only because nothing has reported on it yet. It is listed right
    /// after the usable accounts instead of below every limited and exhausted
    /// one (#184), and it is still not offered as usable.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AnUnreadAccountInUseIsListedRightAfterTheUsableOnes(bool live, bool heldElsewhere)
    {
        AccountStanding inUse = NeverRead("a@example.com") with { IsLive = live, HeldElsewhere = heldElsewhere };

        Order(
            NeverRead("b@example.com"),
            Read("c@example.com", Weekly(100, _now.AddDays(2))),
            Read("d@example.com", Session(100, _now.AddHours(3))),
            inUse,
            Read("e@example.com", Weekly(10, _now.AddDays(2))))
            .ShouldBe(["e@example.com", "a@example.com", "d@example.com", "c@example.com", "b@example.com"]);
        AccountAvailability.KeyFor(inUse, _now).Standing.ShouldBe(AvailabilityStanding.Unread);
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
    public void OrdersByEarliestWeeklyResetAmongUsableAccounts()
    {
        Order(
            Read("a@example.com", Weekly(20, _now.AddDays(5))),
            Read("b@example.com", Weekly(20, _now.AddDays(1))))
            .ShouldBe(["b@example.com", "a@example.com"]);
    }

    [Fact]
    public void AUsableAccountWithNoResetTimeSortsAfterTheOnesThatHaveOne()
    {
        Order(
            Read("a@example.com", Weekly(20)),
            Read("b@example.com", Weekly(20, _now.AddDays(5))))
            .ShouldBe(["b@example.com", "a@example.com"]);
    }

    [Fact]
    public void ExhaustedAccountsAreOrderedByTheResetThatActuallyFreesThem()
    {
        Order(
            Read("a@example.com", Session(10, _now.AddHours(2)), Weekly(100, _now.AddHours(12))),
            Read("b@example.com", Session(100, _now.AddHours(6)), Weekly(50, _now.AddHours(20))))
            .ShouldBe(["b@example.com", "a@example.com"]);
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
    public void AnExhaustedAccountWhoseResetCannotBeDatedSortsAfterTheOnesThatCan()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(Read("a@example.com", Weekly(100)), _now);

        key.Standing.ShouldBe(AvailabilityStanding.Exhausted);
        key.NextResetAt.ShouldBeNull();

        Order(
            Read("a@example.com", Weekly(100)),
            Read("b@example.com", Weekly(100, _now.AddDays(2))))
            .ShouldBe(["b@example.com", "a@example.com"]);
    }

    [Fact]
    public void AnAccountSpentOnBothWindowsWithOneUndatedCarriesNoInstant()
    {
        AvailabilityKey key = AccountAvailability.KeyFor(
            Read("a@example.com", Session(100), Weekly(100, _now.AddDays(1))),
            _now);

        key.Standing.ShouldBe(AvailabilityStanding.Exhausted);
        key.NextResetAt.ShouldBeNull();

        Order(
            Read("a@example.com", Session(100), Weekly(100, _now.AddDays(1))),
            Read("b@example.com", Weekly(100, _now.AddDays(3))))
            .ShouldBe(["b@example.com", "a@example.com"]);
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
    public void APausedAccountSortsLastEvenWithHeadroom()
    {
        Order(
            Read("a@example.com", Session(0), Weekly(0, _now.AddDays(6))) with { IsPaused = true },
            Read("b@example.com", Session(100, _now.AddHours(3))))
            .ShouldBe(["b@example.com", "a@example.com"]);
    }

    [Fact]
    public void APausedAccountThatIsAlsoLiveStillSortsLast()
    {
        Order(
            Read("a@example.com", Weekly(20, _now.AddDays(1))) with { IsLive = true, IsPaused = true },
            Read("b@example.com", Weekly(20, _now.AddDays(6))))
            .ShouldBe(["b@example.com", "a@example.com"]);
    }

    [Fact]
    public void TheLiveAccountIsNotPinnedToTheTop()
    {
        Order(
            Read("a@example.com", Weekly(20, _now.AddDays(6))) with { IsLive = true },
            Read("b@example.com", Weekly(20, _now.AddDays(1))))
            .ShouldBe(["b@example.com", "a@example.com"]);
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
    public void ALimitedAccountSortsAfterTheUsableOnesAndBeforeTheExhaustedOnes()
    {
        Order(
            Read("a@example.com", Weekly(100, _now.AddHours(1))),
            Read("b@example.com", Session(100, _now.AddHours(3))),
            Read("c@example.com", Weekly(20, _now.AddDays(6))))
            .ShouldBe(["c@example.com", "b@example.com", "a@example.com"]);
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
    public void AnAccountWithFableHeadroomIsListedAheadOfOneWithoutAndAModelLimitedOneAheadOfALimitedOne()
    {
        Order(
            Read("c@example.com", Session(100, _now.AddHours(2)), Weekly(10, _now.AddDays(1))),
            Read("b@example.com", Session(0), Weekly(10, _now.AddDays(1)), Scoped("Fable", 100, _now.AddDays(1))),
            Read("a@example.com", Session(0), Weekly(10, _now.AddDays(6)), Scoped("Fable", 50, _now.AddDays(6))))
            .ShouldBe(["a@example.com", "b@example.com", "c@example.com"]);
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
    public void AccountsWithTheSameKeyInstantAreOrderedByEmail()
    {
        Order(
            Read("c@example.com", Weekly(20, _now.AddDays(1))),
            Read("a@example.com", Weekly(20, _now.AddDays(1))),
            Read("b@example.com", Weekly(20, _now.AddDays(1))))
            .ShouldBe(["a@example.com", "b@example.com", "c@example.com"]);
    }

    [Fact]
    public void TheThresholdsAreParametersSoAPolicyCanMoveThem()
    {
        AccountStanding account = Read("a@example.com", Session(60, _now.AddHours(3)), Weekly(70, _now.AddDays(4)));

        AccountAvailability.KeyFor(account, _now).Standing.ShouldBe(AvailabilityStanding.Usable);
        AccountAvailability.KeyFor(account, _now, eligibleFiveHourMaxPercent: 50).Standing.ShouldBe(AvailabilityStanding.Limited);
        AccountAvailability.KeyFor(account, _now, eligibleSevenDayMaxPercent: 70).Standing.ShouldBe(AvailabilityStanding.Exhausted);
    }

    [Fact]
    public void TheOperatorsRosterShapeOrdersAsPresented()
    {
        IReadOnlyList<AccountStanding> roster =
        [
            Read("a@example.com", Session(0), Weekly(42, At(15, 9, 0))),
            Read("b@example.com", Session(0), Weekly(84, At(16, 0, 0))),
            Read("c@example.com", Session(23, At(13, 4, 50)), Weekly(65, At(15, 22, 0))) with { IsLive = true },
            Read("d@example.com", Session(0), Weekly(3, At(16, 3, 0))),
            Read("e@example.com", Session(4, At(13, 5, 20)), Weekly(31, At(18, 8, 0))),
            Read("f@example.com", Session(3, At(13, 5, 20)), Weekly(58, At(16, 7, 0))),
            Read("g@example.com", Session(0), Weekly(0, At(18, 23, 0))),
            // The one scoped window in the fixture, at a hundred per cent: h frees
            // up next on its weekly window but is out of Fable quota, so it is
            // listed after every account with Fable headroom.
            Read("h@example.com", Session(0, At(13, 5, 30)), Weekly(93, At(13, 16, 0)), Scoped("Fable", 100, At(13, 16, 0))),
            Read("i@example.com", Session(0), Weekly(30, At(16, 10, 0))),
            Read("j@example.com", Session(0), Weekly(38, At(17, 23, 59))),
        ];

        IReadOnlyList<ArrangedAccount> arranged = AccountAvailability.Arrange(roster, _now);

        arranged.Select(account => account.Key.Email.Value).ShouldBe(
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
        ]);

        ArrangedAccount live = arranged.Single(account => account.Standing.IsLive);
        live.Key.Email.Value.ShouldBe("c@example.com");
        arranged[0].Standing.IsLive.ShouldBeFalse();
    }

    /// <summary>A reset instant in the fixture's own week, read as day, hour, minute.</summary>
    private static DateTimeOffset At(int day, int hour, int minute) =>
        new(2026, 9, day, hour, minute, 0, TimeSpan.Zero);
}
