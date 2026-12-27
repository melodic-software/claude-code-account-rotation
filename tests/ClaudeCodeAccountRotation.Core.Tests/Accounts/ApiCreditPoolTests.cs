using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.Core.Tests.Accounts;

public sealed class ApiCreditPoolTests
{
    private static readonly ExtraUsageState _extraOff = new(IsEnabled: false, "disabled_by_user", SpendLimitReached: false);
    private static readonly ExtraUsageState _extraOn = new(IsEnabled: true, null, SpendLimitReached: false);

    private static AccountEmail Email(string address) => AccountEmail.Parse(address).Value;

    private static RosterEntry EligibleEntry(string address, int? resetDay = null, params CiRole[] keyedRoles)
    {
        RosterEntry entry = new(Email(address))
        {
            ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
            CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
            ApiCreditResetDay = resetDay,
        };
        foreach (CiRole role in keyedRoles)
        {
            entry = entry.ClaimingKey(role, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        }

        return entry;
    }

    [Fact]
    public void NextResetAfterUsesBillingDayPlusSettlementBufferInSameMonth()
    {
        DateTimeOffset exhausted = new(2026, 12, 4, 16, 0, 0, TimeSpan.Zero);

        ApiCreditPool.NextResetAfter(exhausted, 14)
            .ShouldBe(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void NextResetAfterAdvancesToNextMonthOnceCurrentCycleBufferPassed()
    {
        DateTimeOffset exhausted = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

        ApiCreditPool.NextResetAfter(exhausted, 14)
            .ShouldBe(new DateTimeOffset(2027, 1, 15, 0, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData(2026, 2, 1, 31, 2026, 3, 1)]
    [InlineData(2028, 2, 1, 31, 2028, 3, 1)]
    [InlineData(2026, 4, 1, 31, 2026, 5, 1)]
    public void NextResetAfterClampsEndOfMonthDaysAcrossShorterMonths(
        int year, int month, int day, int resetDay, int expectedYear, int expectedMonth, int expectedDay)
    {
        DateTimeOffset exhausted = new(year, month, day, 10, 0, 0, TimeSpan.Zero);

        ApiCreditPool.NextResetAfter(exhausted, resetDay)
            .ShouldBe(new DateTimeOffset(expectedYear, expectedMonth, expectedDay, 0, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void NextResetAfterFallsBackTo31DaysWhenUnset()
    {
        DateTimeOffset exhausted = new(2026, 12, 4, 16, 0, 0, TimeSpan.Zero);

        ApiCreditPool.NextResetAfter(exhausted, resetDay: null)
            .ShouldBe(exhausted + TimeSpan.FromDays(31));
    }

    [Fact]
    public void ExhaustionClearsAtExactResetInstant()
    {
        RosterEntry entry = EligibleEntry("a@example.com", resetDay: 10) with
        {
            ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero),
        };
        DateTimeOffset reset = new(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);

        ApiCreditPool.IsExhausted(entry, reset.AddSeconds(-1)).ShouldBeTrue();
        ApiCreditPool.HasReset(entry, reset.AddSeconds(-1)).ShouldBeFalse();
        ApiCreditPool.NextResetIfExhausted(entry, reset.AddSeconds(-1)).ShouldBe(reset);

        ApiCreditPool.IsExhausted(entry, reset).ShouldBeFalse();
        ApiCreditPool.HasReset(entry, reset).ShouldBeTrue();
        ApiCreditPool.NextResetIfExhausted(entry, reset).ShouldBeNull();
    }

    [Fact]
    public void EvaluateFailsClosedOnEveryZeroBillingAndEligibilityGuard()
    {
        DateTimeOffset now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        RosterEntry valid = EligibleEntry("good@example.com", resetDay: 15);

        ApiCreditPool.Evaluate(valid, _extraOff, hasStoredKey: true, now).Eligible.ShouldBeTrue();
        ApiCreditPool.Evaluate(valid with { Paused = true }, _extraOff, hasStoredKey: true, now).Eligible.ShouldBeFalse();
        ApiCreditPool.Evaluate(valid with { ConsoleApiKeySetOn = null }, _extraOff, hasStoredKey: true, now).Eligible.ShouldBeFalse();
        ApiCreditPool.Evaluate(valid, _extraOff, hasStoredKey: false, now).Eligible.ShouldBeFalse();
        ApiCreditPool.Evaluate(valid with { ApiCreditExhaustedAt = now.AddHours(-1) }, _extraOff, hasStoredKey: true, now).Eligible.ShouldBeFalse();
        ApiCreditPool.Evaluate(valid with { CostSettingsConfirmedOn = null }, _extraOff, hasStoredKey: true, now).Eligible.ShouldBeFalse();
        ApiCreditPool.Evaluate(valid, extraUsage: null, hasStoredKey: true, now).Eligible.ShouldBeFalse();
        ApiCreditPool.Evaluate(valid, _extraOn, hasStoredKey: true, now).Eligible.ShouldBeFalse();
    }

    [Fact]
    public void RankEligiblePrefersSoonestExpiringPromoCreditThenFewestKeyedRolesThenEmail()
    {
        DateTimeOffset now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole automations = new("AUTOMATIONS", CiSecretScope.Organization, "octo");

        Roster roster = new([
            EligibleEntry("undated@example.com", resetDay: null),
            EligibleEntry("late@example.com", resetDay: 25),
            EligibleEntry("soon-busy@example.com", resetDay: 10, reviews, automations),
            EligibleEntry("soon-b@example.com", resetDay: 10, reviews),
            EligibleEntry("soon-a@example.com", resetDay: 10, reviews),
            EligibleEntry("earliest@example.com", resetDay: 8, reviews, automations),
            EligibleEntry("extra-on@example.com", resetDay: 7),
        ]);

        IReadOnlyList<RosterEntry> ranked = ApiCreditPool.RankEligible(
            roster,
            email => email.Value == "extra-on@example.com" ? _extraOn : _extraOff,
            static _ => true,
            static _ => true,
            now);

        ranked.Select(static entry => entry.Email.Value).ShouldBe([
            "earliest@example.com",
            "soon-a@example.com",
            "soon-b@example.com",
            "soon-busy@example.com",
            "late@example.com",
            "undated@example.com",
        ]);
    }
}
