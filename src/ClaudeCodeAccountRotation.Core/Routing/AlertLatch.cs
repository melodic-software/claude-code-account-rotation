using ClaudeCodeAccountRotation.Core.Identity;

using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.Core.Routing;

public sealed record LatchedAlert(AccountEmail Account, string Window, AlertLevel Level, DateTimeOffset? ResetsAt);

public sealed class AlertLatch
{
    private readonly Dictionary<(AccountEmail Account, string Window), LatchedAlert> _latched = [];

    public AlertLatch(IEnumerable<LatchedAlert>? entries = null)
    {
        foreach (LatchedAlert entry in entries ?? [])
        {
            _latched[(entry.Account, entry.Window)] = entry;
        }
    }

    public IReadOnlyList<LatchedAlert> Snapshot() => [.. _latched.Values];

    public IReadOnlyList<UsageAlert> Admit(
        IReadOnlyList<UsageAlert> alerts,
        DateTimeOffset now,
        IReadOnlySet<AccountEmail>? activeCiAccounts = null) =>
        Admit(alerts, now, activeCiAccounts, out _);

    public IReadOnlyList<UsageAlert> Admit(
        IReadOnlyList<UsageAlert> alerts,
        DateTimeOffset now,
        IReadOnlySet<AccountEmail>? activeCiAccounts,
        out bool changed)
    {
        ArgumentNullException.ThrowIfNull(alerts);
        changed = false;

        List<(AccountEmail Account, string Window)> staleKeys =
        [
            .. _latched
                .Where(pair => (pair.Value.ResetsAt is DateTimeOffset resets && resets < now)
                    || (activeCiAccounts is not null && !activeCiAccounts.Contains(pair.Key.Account)))
                .Select(static pair => pair.Key),
        ];
        foreach ((AccountEmail Account, string Window) key in staleKeys)
        {
            _latched.Remove(key);
            changed = true;
        }

        List<UsageAlert> fresh = [];
        foreach (UsageAlert alert in alerts)
        {
            if (_latched.TryGetValue((alert.Account, alert.Window), out LatchedAlert? held) && held.Level >= alert.Level)
            {
                continue;
            }

            _latched[(alert.Account, alert.Window)] = new LatchedAlert(alert.Account, alert.Window, alert.Level, alert.ResetsAt);
            fresh.Add(alert);
            changed = true;
        }

        return fresh;
    }
}
