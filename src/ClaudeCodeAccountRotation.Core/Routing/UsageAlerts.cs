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

public static class UsageAlerts
{
    public static AlertThresholds FiveHour { get; } = new(50m, 75m);

    public static AlertThresholds Weekly { get; } = new(70m, 90m);

    public static AlertThresholds For(LimitKind kind) => kind == LimitKind.Session ? FiveHour : Weekly;

    public static IReadOnlyList<UsageAlert> Evaluate(Roster roster, Func<AccountEmail, IReadOnlyList<UsageLimit>> limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(limits);
        List<UsageAlert> alerts = [];
        foreach (AccountEmail email in roster.Entries.Where(static entry => entry.BacksCiRole).Select(static entry => entry.Email))
        {
            foreach (UsageLimit limit in Open(limits(email), now))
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
        Roster roster,
        AccountEmail except,
        Func<AccountEmail, IReadOnlyList<UsageLimit>> limits,
        DateTimeOffset now,
        IEnumerable<FleetHolder>? activeLocalHolders = null,
        CiSpareRules? rules = null,
        bool requireStoredCiToken = false)
    {
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(limits);

        List<BurnCandidate> candidates = new(roster.Entries.Count);
        for (int index = 0; index < roster.Entries.Count; index++)
        {
            RosterEntry entry = roster.Entries[index];
            candidates.Add(BurnCandidate.From(entry, limits(entry.Email), now, rosterOrder: index));
        }

        return BurnOrderPlanner.SelectNextCiAccount(
            candidates,
            activeLocalHolders,
            new HashSet<AccountEmail> { except },
            now,
            rules?.Burn,
            rules?.Conflict ?? ConflictPolicy.AvoidLiveHolders,
            new CiSecretNeeds(CiToken: requireStoredCiToken));
    }

    public static IEnumerable<UsageLimit> Open(IReadOnlyList<UsageLimit> limits, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return limits.Where(limit => (limit.Kind is LimitKind.Session or LimitKind.WeeklyAll or LimitKind.WeeklyScoped) && !limit.HasResetBy(now));
    }
}
