using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Tests.Quota;

public sealed class UsageLimitTests
{
    [Theory]
    [InlineData("session", LimitKind.Session, null, "5-hour")]
    [InlineData("weekly_all", LimitKind.WeeklyAll, null, "7-day")]
    [InlineData("weekly_scoped", LimitKind.WeeklyScoped, "Fable", "Fable")]
    [InlineData("weekly_scoped", LimitKind.WeeklyScoped, null, "scoped")]
    [InlineData("monthly_something", LimitKind.Unknown, null, "monthly_something")]
    public void ALimitIsLabeledByItsKind(string rawKind, LimitKind kind, string? scopeDisplayName, string expected)
    {
        UsageLimit limit = new(rawKind, kind, Group: null, Percent: 12, Severity: null, ResetsAt: null, scopeDisplayName, IsActive: true);

        limit.Label.ShouldBe(expected);
    }
}
