using System.Globalization;
using ClaudeCodeAccountRotation.App.Quota.State;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal static class DashboardPassSummary
{
    public static RefreshView Build(QuotaState quota, DateTimeOffset capturedAt, IReadOnlyList<AccountCardView> cards)
    {
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(cards);

        DateTimeOffset? lockedUntil = quota.LockedUntil(capturedAt);
        IReadOnlyDictionary<RefreshOutcomeKind, int>? summary = quota.LastPassSummary;
        if (summary is null || summary.Count == 0)
        {
            return new RefreshView(quota.InProgress, lockedUntil, Summary: null);
        }

        int cooldownCount = cards.Count(static card => IsCooldownBudgetSkip(card.Refresh));
        int spentCount = cards.Count(static card =>
            card.Refresh.State == DashboardAssembler.Kebab(RefreshOutcomeKind.BudgetRefused)
            && string.Equals(card.Refresh.Message, RefreshMessages.BudgetSpent, StringComparison.Ordinal));

        int upToDateCount = Math.Min(summary.GetValueOrDefault(RefreshOutcomeKind.BudgetRefused), cooldownCount);
        List<string> counts =
        [
            .. summary
                .OrderBy(static count => count.Key)
                .Select(count => (count.Key, Shown: count.Key == RefreshOutcomeKind.BudgetRefused
                    ? RefusedForBudget(count.Value, upToDateCount, spentCount)
                    : count.Value))
                .Where(static count => count.Shown > 0)
                .Select(static count => count.Shown.ToString(CultureInfo.InvariantCulture) + " " + DashboardAssembler.Kebab(count.Key).Replace('-', ' ')),
        ];
        if (counts.Count == 0 && upToDateCount > 0)
        {
            return new RefreshView(quota.InProgress, lockedUntil, "all up to date");
        }

        if (upToDateCount > 0)
        {
            counts.Add(upToDateCount.ToString(CultureInfo.InvariantCulture) + " up to date");
        }

        return new RefreshView(
            quota.InProgress,
            lockedUntil,
            counts.Count == 0 ? null : "last pass: " + string.Join(", ", counts));
    }

    public static bool IsCooldownBudgetSkip(RefreshStateView refresh) =>
        refresh.State == DashboardAssembler.Kebab(RefreshOutcomeKind.BudgetRefused)
        && RefreshMessages.IsReadRecently(refresh.Message);

    private static int RefusedForBudget(int refused, int upToDateCount, int spentCount)
    {
        int remaining = refused - upToDateCount;
        return upToDateCount > 0 && spentCount > 0 ? Math.Min(remaining, spentCount) : remaining;
    }
}
