using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Quota;

public sealed class RefreshBudget(
    TimeProvider timeProvider,
    // Usage endpoint lockout: https://github.com/melodic-software/claude-code-account-rotation/issues/52
    int maxReadsPerWindow = 6,
    TimeSpan? window = null,
    TimeSpan? minimumGapSinceLastRead = null)
{
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly int _maxReadsPerWindow = maxReadsPerWindow;
    private readonly TimeSpan _window = window ?? TimeSpan.FromMinutes(5);
    private readonly TimeSpan _minimumGap = minimumGapSinceLastRead ?? TimeSpan.FromSeconds(60);

    private readonly Dictionary<AccountEmail, AccountBudget> _accounts = [];
    private readonly Lock _mutex = new();

    public bool TryReserve(AccountEmail account)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_mutex)
        {
            AccountBudget budget = Budget(account);
            budget.Reads.RemoveAll(read => now - read >= _window);
            budget.Refunded.RemoveAll(read => now - read >= _window);
            if (budget.LockedOutUntil > now
                || budget.Reads.Count + budget.Refunded.Count >= _maxReadsPerWindow
                || (budget.Reads.Count > 0 && now - budget.Reads[^1] < _minimumGap))
            {
                return false;
            }

            budget.Reads.Add(now);
            return true;
        }
    }

    public void RecordUnauthorized(AccountEmail account)
    {
        lock (_mutex)
        {
            if (_accounts.TryGetValue(account, out AccountBudget? budget) && budget.Reads.Count > 0)
            {
                budget.Refunded.Add(budget.Reads[^1]);
                budget.Reads.RemoveAt(budget.Reads.Count - 1);
            }
        }
    }

    public void Release(AccountEmail account)
    {
        lock (_mutex)
        {
            if (_accounts.TryGetValue(account, out AccountBudget? budget) && budget.Reads.Count > 0)
            {
                budget.Reads.RemoveAt(budget.Reads.Count - 1);
            }
        }
    }

    public void RecordLockout(AccountEmail account, TimeSpan retryAfter)
    {
        lock (_mutex)
        {
            Budget(account).LockedOutUntil = _timeProvider.GetUtcNow() + retryAfter;
        }
    }

    public TimeSpan? LockedOutFor(AccountEmail account)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_mutex)
        {
            return _accounts.TryGetValue(account, out AccountBudget? budget) && budget.LockedOutUntil > now
                ? budget.LockedOutUntil.Value - now
                : null;
        }
    }

    public TimeSpan? GapRemaining(AccountEmail account)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_mutex)
        {
            if (!_accounts.TryGetValue(account, out AccountBudget? budget) || budget.Reads.Count == 0)
            {
                return null;
            }

            TimeSpan remaining = _minimumGap - (now - budget.Reads[^1]);
            return remaining > TimeSpan.Zero ? remaining : null;
        }
    }

    private AccountBudget Budget(AccountEmail account)
    {
        if (!_accounts.TryGetValue(account, out AccountBudget? budget))
        {
            budget = new AccountBudget();
            _accounts[account] = budget;
        }

        return budget;
    }

    private sealed class AccountBudget
    {
        public List<DateTimeOffset> Reads { get; } = [];

        public List<DateTimeOffset> Refunded { get; } = [];

        public DateTimeOffset? LockedOutUntil { get; set; }
    }
}
