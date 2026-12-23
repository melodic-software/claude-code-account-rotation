using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Quota;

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

    public IReadOnlyList<UsageAlert> Admit(IReadOnlyList<UsageAlert> alerts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(alerts);
        foreach ((AccountEmail Account, string Window) key in _latched.Where(pair => pair.Value.ResetsAt is DateTimeOffset resets && resets < now).Select(static pair => pair.Key).ToList())
        {
            _latched.Remove(key);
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
        }

        return fresh;
    }
}
