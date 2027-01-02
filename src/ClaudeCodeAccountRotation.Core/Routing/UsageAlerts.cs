using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Routing;

public enum AlertLevel
{
    Warning,
    Critical,
}

public sealed record UsageAlert(AccountEmail Account, AlertLevel Level, decimal Percent, string Window, DateTimeOffset? ResetsAt, LimitKind Kind)
{
    public decimal Threshold => UsageAlerts.For(Kind).At(Level);
}

public sealed record AlertThresholds(decimal WarnAt, decimal CriticalAt)
{
    public decimal At(AlertLevel level) => level == AlertLevel.Critical ? CriticalAt : WarnAt;

    public IReadOnlyList<decimal> Ascending => [WarnAt, CriticalAt];
}

public sealed record RosterUsage(
    Roster Roster,
    Func<AccountEmail, IReadOnlyList<UsageLimit>> LimitsOf,
    DateTimeOffset Now,
    Func<AccountEmail, RefreshFailureReason>? RefreshFailureOf = null);

public static class UsageAlerts
{
    public static AlertThresholds FiveHour { get; } = new(50m, 75m);

    public static AlertThresholds Weekly { get; } = new(70m, 90m);

    public static AlertThresholds For(LimitKind kind) => kind == LimitKind.Session ? FiveHour : Weekly;

    public static IReadOnlyList<UsageAlert> Evaluate(RosterUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        List<UsageAlert> alerts = [];
        foreach (AccountEmail email in usage.Roster.Entries.Where(static entry => entry.BacksCiRole).Select(static entry => entry.Email))
        {
            foreach (UsageLimit limit in Open(usage.LimitsOf(email), usage.Now))
            {
                decimal percent = (decimal)limit.Percent;
                AlertThresholds thresholds = For(limit.Kind);
                if (percent >= thresholds.WarnAt)
                {
                    alerts.Add(new UsageAlert(email, percent >= thresholds.CriticalAt ? AlertLevel.Critical : AlertLevel.Warning, percent, limit.Label, limit.ResetsAt, limit.Kind));
                }
            }
        }

        return [.. alerts.OrderByDescending(static alert => alert.Level)];
    }

    public static AccountEmail? BestSpare(
        RosterUsage usage,
        AccountEmail except,
        IEnumerable<FleetHolder>? activeLocalHolders = null,
        CiSpareRules? rules = null,
        bool requireStoredCiToken = false)
    {
        ArgumentNullException.ThrowIfNull(usage);

        IReadOnlyList<RosterEntry> entries = usage.Roster.Entries;
        List<BurnCandidate> candidates = [with(entries.Count)];
        for (int index = 0; index < entries.Count; index++)
        {
            RosterEntry entry = entries[index];
            if (entry.Email != except)
            {
                candidates.Add(BurnCandidate.From(entry, usage.LimitsOf(entry.Email), usage.Now, rosterOrder: index) with
                {
                    RefreshFailure = usage.RefreshFailureOf?.Invoke(entry.Email) ?? RefreshFailureReason.None,
                });
            }
        }

        return BurnOrderPlanner.SelectNextCiAccount(
            candidates,
            activeLocalHolders,
            usage.Now,
            rules,
            new CiSecretNeeds(CiToken: requireStoredCiToken));
    }

    public static IEnumerable<UsageLimit> Open(IReadOnlyList<UsageLimit> limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return limits.Where(limit => (limit.Kind is LimitKind.Session or LimitKind.WeeklyAll or LimitKind.WeeklyScoped) && !limit.HasResetBy(now));
    }
}
