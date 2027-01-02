using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed class CiFailoverLatchState : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<LatchKey, (DateTimeOffset? ResetsAt, string Level)> _emittedLatches = [with(LatchKeyComparer.Instance)];
    private readonly Dictionary<LatchKey, (DateTimeOffset? ResetsAt, string? Refusal)> _failures = [with(LatchKeyComparer.Instance)];
    private readonly Dictionary<LatchKey, (DateTimeOffset? ResetsAt, bool Succeeded, DateTimeOffset LastAttemptAt)> _rotationAttempts = [with(LatchKeyComparer.Instance)];
    private readonly IDisposable _rosterSubscription;

    public CiFailoverLatchState(RosterFile rosterFile, AppEventBus eventBus)
    {
        ArgumentNullException.ThrowIfNull(rosterFile);
        ArgumentNullException.ThrowIfNull(eventBus);
        rosterFile.AttachEventBus(eventBus);
        _rosterSubscription = rosterFile.SubscribeChanges(OnRosterChanged);
    }

    public bool TryLatchEvent(string account, string window, DateTimeOffset? resetsAt, string level, DateTimeOffset now)
    {
        LatchKey key = new(account, window);
        lock (_lock)
        {
            PruneExpiredLocked(now);
            if (_emittedLatches.TryGetValue(key, out (DateTimeOffset? ResetsAt, string Level) existing)
                && existing.ResetsAt == resetsAt
                && (string.Equals(existing.Level, level, StringComparison.Ordinal)
                    || string.Equals(existing.Level, AppEventTypes.CiExhausted, StringComparison.Ordinal)))
            {
                return false;
            }

            _emittedLatches[key] = (resetsAt, level);
            return true;
        }
    }

    public bool TryLatchFailure(string account, ThresholdBreach breach, string? refusal)
    {
        LatchKey key = new(account, breach.WindowLabel);
        lock (_lock)
        {
            if (_failures.TryGetValue(key, out (DateTimeOffset? ResetsAt, string? Refusal) previous) && previous == (breach.ResetsAt, refusal))
            {
                return false;
            }

            _failures[key] = (breach.ResetsAt, refusal);
            return true;
        }
    }

    public bool TryBeginAutoRotation(string account, string window, DateTimeOffset? resetsAt, DateTimeOffset now)
    {
        LatchKey key = new(account, window);
        lock (_lock)
        {
            PruneExpiredLocked(now);
            if (_rotationAttempts.TryGetValue(key, out (DateTimeOffset? ResetsAt, bool Succeeded, DateTimeOffset LastAttemptAt) existing)
                && existing.ResetsAt == resetsAt
                && (existing.Succeeded || now - existing.LastAttemptAt < CiFailoverRunner.AutoRetryBackoff))
            {
                return false;
            }

            _rotationAttempts[key] = (resetsAt, Succeeded: false, now);
            return true;
        }
    }

    public void RecordAutoRotationOutcome(string account, string window, DateTimeOffset? resetsAt, bool succeeded, DateTimeOffset now)
    {
        LatchKey key = new(account, window);
        lock (_lock)
        {
            _rotationAttempts[key] = (resetsAt, succeeded, now);
            if (succeeded)
            {
                _failures.Remove(key);
            }
        }
    }

    public void ClearAccount(string account)
    {
        lock (_lock)
        {
            ClearAccountLocked(account);
        }
    }

    public void Dispose() => _rosterSubscription.Dispose();

    private void OnRosterChanged(Roster before, Roster after, bool rolesChanged)
    {
        if (!rolesChanged)
        {
            return;
        }

        HashSet<AccountEmail> emails =
        [
            .. before.Entries.Select(static entry => entry.Email),
            .. after.Entries.Select(static entry => entry.Email),
        ];
        List<string> affected =
        [
            .. emails
                .Where(email => RoleHalvesChanged(before.Find(email), after.Find(email)))
                .Select(static email => email.Value),
        ];

        if (affected.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            foreach (string account in affected)
            {
                ClearAccountLocked(account);
            }
        }
    }

    private static bool RoleHalvesChanged(RosterEntry? prior, RosterEntry? current)
    {
        IReadOnlyList<CiRoleAssignment> beforeRoles = prior?.CiRoles ?? [];
        IReadOnlyList<CiRoleAssignment> afterRoles = current?.CiRoles ?? [];
        if (beforeRoles.Count != afterRoles.Count)
        {
            return true;
        }

        foreach (CiRoleAssignment beforeRole in beforeRoles)
        {
            CiRoleAssignment? match = afterRoles.FirstOrDefault(r => r.Role.Equals(beforeRole.Role));
            if (match is null
                || match.HasToken != beforeRole.HasToken
                || match.HasKey != beforeRole.HasKey)
            {
                return true;
            }
        }

        return false;
    }

    private void ClearAccountLocked(string account)
    {
        RemoveWhere(_emittedLatches, pair => string.Equals(pair.Key.Account, account, StringComparison.OrdinalIgnoreCase));
        RemoveWhere(_rotationAttempts, pair => string.Equals(pair.Key.Account, account, StringComparison.OrdinalIgnoreCase));
        RemoveWhere(_failures, pair => string.Equals(pair.Key.Account, account, StringComparison.OrdinalIgnoreCase));
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        RemoveWhere(_emittedLatches, pair => pair.Value.ResetsAt is DateTimeOffset resetsAt && resetsAt < now);
        RemoveWhere(_rotationAttempts, pair => pair.Value.ResetsAt is DateTimeOffset resetsAt && resetsAt < now);
        RemoveWhere(_failures, pair => pair.Value.ResetsAt is DateTimeOffset resetsAt && resetsAt < now);
    }

    private static void RemoveWhere<TValue>(Dictionary<LatchKey, TValue> latches, Func<KeyValuePair<LatchKey, TValue>, bool> matches)
    {
        foreach (LatchKey key in latches.Where(matches).Select(static pair => pair.Key).ToList())
        {
            _ = latches.Remove(key);
        }
    }

    private readonly record struct LatchKey(string Account, string Window);

    private sealed class LatchKeyComparer : IEqualityComparer<LatchKey>
    {
        public static LatchKeyComparer Instance { get; } = new();

        public bool Equals(LatchKey x, LatchKey y) =>
            string.Equals(x.Account, y.Account, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Window, y.Window, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(LatchKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Account),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Window));
    }
}
