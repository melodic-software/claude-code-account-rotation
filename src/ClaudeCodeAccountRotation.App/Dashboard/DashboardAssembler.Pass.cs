using System.Globalization;
using ClaudeCodeAccountRotation.App.Quota;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed partial class DashboardAssembler
{
    /// <summary>
    /// The pass as a whole: running or not, the lockout that is still standing,
    /// and what the last one came to. Cooldown skips on accounts that already
    /// hold fresh usage ("read N s ago") are reported as up to date rather than
    /// inflating budget-refused errors.
    /// </summary>
    private RefreshView Pass(DateTimeOffset capturedAt, IReadOnlyList<AccountCardView> cards)
    {
        DateTimeOffset? lockedUntil = quota.LockedUntil(capturedAt);
        IReadOnlyDictionary<RefreshOutcomeKind, int>? summary = quota.LastPassSummary;
        if (summary is null || summary.Count == 0)
        {
            return new RefreshView(quota.InProgress, lockedUntil, Summary: null);
        }

        int cooldownCount = cards.Count(static card => IsCooldownBudgetSkip(card.Refresh));
        int spentCount = cards.Count(static card =>
            card.Refresh.State == Kebab(RefreshOutcomeKind.BudgetRefused)
            && string.Equals(card.Refresh.Message, RefreshMessages.BudgetSpent, StringComparison.Ordinal));

        List<string> counts = [];
        int upToDateCount = 0;
        foreach (KeyValuePair<RefreshOutcomeKind, int> entry in summary
            .Where(static count => count.Value > 0)
            .OrderBy(static count => count.Key))
        {
            if (entry.Key == RefreshOutcomeKind.BudgetRefused && cooldownCount > 0)
            {
                upToDateCount = Math.Min(entry.Value, cooldownCount);
                int remainingRefused = entry.Value - upToDateCount;
                if (spentCount > 0)
                {
                    remainingRefused = Math.Min(remainingRefused, spentCount);
                }

                if (remainingRefused > 0)
                {
                    counts.Add(remainingRefused.ToString(CultureInfo.InvariantCulture) + " budget refused");
                }

                continue;
            }

            counts.Add(entry.Value.ToString(CultureInfo.InvariantCulture) + " " + Kebab(entry.Key).Replace('-', ' '));
        }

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

    internal static bool IsCooldownBudgetSkip(RefreshStateView refresh) =>
        refresh.State == Kebab(RefreshOutcomeKind.BudgetRefused)
        && RefreshMessages.IsReadRecently(refresh.Message);
}
