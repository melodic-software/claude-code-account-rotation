using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed class QuotaState(AppEventBus? eventBus = null)
{
    private const int MaxTrackedFamiliesPerAccount = 16;

    private readonly Lock _mutex = new();
    private readonly Dictionary<AccountEmail, UsageBucketState> _latest = [];
    private readonly Dictionary<AccountEmail, UsageSnapshot> _observed = [];
    private readonly Dictionary<AccountEmail, RefreshOutcome> _outcomes = [];
    private readonly Dictionary<AccountEmail, Dictionary<RefreshTokenFingerprint, DateTimeOffset?>> _deadLogins = [];
    private readonly Dictionary<AccountEmail, Dictionary<RefreshTokenFingerprint, int>> _badRequests = [];
    private readonly Dictionary<string, string> _recoveryWarnings =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private AppEventBus? _eventBus = eventBus;
    private DateTimeOffset? _usageLockedUntil;
    private DateTimeOffset? _tokenLockedUntil;
    private bool _inProgress;
    private IReadOnlyDictionary<RefreshOutcomeKind, int>? _lastPassSummary;
    private UsageAlertSnapshot? _alerts;
    private TaskCompletionSource? _run;

    public void AttachEventBus(AppEventBus bus)
    {
        ArgumentNullException.ThrowIfNull(bus);
        Volatile.Write(ref _eventBus, bus);
    }

    public bool InProgress
    {
        get
        {
            lock (_mutex)
            {
                return _inProgress;
            }
        }
    }

    public DateTimeOffset? UsageLockedUntil
    {
        get
        {
            lock (_mutex)
            {
                return _usageLockedUntil;
            }
        }

        set
        {
            lock (_mutex)
            {
                _usageLockedUntil = value;
            }
        }
    }

    public DateTimeOffset? TokenLockedUntil
    {
        get
        {
            lock (_mutex)
            {
                return _tokenLockedUntil;
            }
        }

        set
        {
            lock (_mutex)
            {
                _tokenLockedUntil = value;
            }
        }
    }

    public IReadOnlyDictionary<RefreshOutcomeKind, int>? LastPassSummary
    {
        get
        {
            lock (_mutex)
            {
                return _lastPassSummary;
            }
        }
    }

    public Task CurrentRun
    {
        get
        {
            lock (_mutex)
            {
                return _run?.Task ?? Task.CompletedTask;
            }
        }
    }

    public IReadOnlyList<string> RecoveryWarnings()
    {
        lock (_mutex)
        {
            return [.. _recoveryWarnings.Values];
        }
    }

    public DateTimeOffset? LockedUntil(DateTimeOffset now)
    {
        lock (_mutex)
        {
            DateTimeOffset? later = _usageLockedUntil > _tokenLockedUntil ? _usageLockedUntil : _tokenLockedUntil ?? _usageLockedUntil;
            return later > now ? later : null;
        }
    }

    public bool TryBeginRun()
    {
        lock (_mutex)
        {
            if (_inProgress)
            {
                return false;
            }

            _inProgress = true;
            _run = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Volatile.Read(ref _eventBus)?.Publish(AppEventTypes.RefreshState, new JsonObject
            {
                ["inProgress"] = true,
            });
            return true;
        }
    }

    public void EndRun()
    {
        TaskCompletionSource? finished;
        lock (_mutex)
        {
            _inProgress = false;
            finished = _run;
            _ = Volatile.Read(ref _eventBus)?.Publish(AppEventTypes.RefreshState, new JsonObject
            {
                ["inProgress"] = false,
            });
        }

        finished?.TrySetResult();
    }

    public UsageSnapshot? LatestFor(AccountEmail account)
    {
        lock (_mutex)
        {
            return _latest.GetValueOrDefault(account)?.Current;
        }
    }

    public IReadOnlyList<UsageSnapshot> AllLatest()
    {
        lock (_mutex)
        {
            return [.. _latest.Values.Select(static held => held.Current).OrderBy(static snapshot => snapshot.Account.Value, StringComparer.Ordinal)];
        }
    }

    public void RecordSnapshot(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_mutex)
        {
            _latest[snapshot.Account] = UsageBucketState.From(snapshot);
        }
    }

    public UsageSnapshot MergeSnapshot(UsageSnapshot incoming) =>
        MergeSnapshotWithStatus(incoming).Merged;

    public (UsageSnapshot Merged, bool Updated) MergeSnapshotWithStatus(UsageSnapshot incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        UsageSnapshot mergedSnapshot;
        bool updated;
        lock (_mutex)
        {
            UsageBucketState? prior = _latest.GetValueOrDefault(incoming.Account);
            UsageBucketState merged = prior is not null
                ? prior.Merge(incoming)
                : UsageBucketState.From(incoming);
            _latest[incoming.Account] = merged;
            mergedSnapshot = merged.Current;
            updated = prior is null
                || mergedSnapshot.CapturedAt > prior.Current.CapturedAt
                || mergedSnapshot.Source != prior.Current.Source
                || mergedSnapshot.ExtraUsage != prior.Current.ExtraUsage
                || !prior.Current.Limits.SequenceEqual(mergedSnapshot.Limits);
        }

        if (updated)
        {
            _ = Volatile.Read(ref _eventBus)?.Publish(AppEventTypes.QuotaMerged, new JsonObject
            {
                ["account"] = incoming.Account.Value,
            });
        }

        return (mergedSnapshot, updated);
    }

    public UsageSnapshot? ObservedFor(AccountEmail account)
    {
        lock (_mutex)
        {
            return _observed.GetValueOrDefault(account);
        }
    }

    public MergedUsage? MergedFor(AccountEmail account, UsageSnapshot? observed = null)
    {
        List<UsageSnapshot> sources = [];
        if (observed is not null)
        {
            sources.Add(observed);
        }

        if (ObservedFor(account) is UsageSnapshot seen && !ReferenceEquals(seen, observed))
        {
            sources.Add(seen);
        }

        if (LatestFor(account) is UsageSnapshot read)
        {
            sources.Add(read);
        }

        return UsageMerge.Merge(sources);
    }

    public IReadOnlyList<UsageLimit> MergedLimitsFor(AccountEmail account) =>
        MergedFor(account)?.Rows.Select(static row => row.Limit).ToList() ?? [];

    public void RecordObservation(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_mutex)
        {
            if (_observed.GetValueOrDefault(snapshot.Account) is not { } held || snapshot.CapturedAt > held.CapturedAt)
            {
                _observed[snapshot.Account] = snapshot;
            }
        }
    }

    public RefreshOutcome? OutcomeFor(AccountEmail account)
    {
        lock (_mutex)
        {
            return _outcomes.GetValueOrDefault(account);
        }
    }

    public void RecordOutcome(AccountEmail account, RefreshOutcome outcome)
    {
        lock (_mutex)
        {
            _outcomes[account] = outcome;
        }
    }

    public void RecordLoginDead(AccountEmail account, RefreshTokenFingerprint fingerprint, DateTimeOffset? until = null)
    {
        lock (_mutex)
        {
            if (!_deadLogins.TryGetValue(account, out Dictionary<RefreshTokenFingerprint, DateTimeOffset?>? marks))
            {
                marks = [];
                _deadLogins[account] = marks;
            }

            if (marks.Count >= MaxTrackedFamiliesPerAccount && !marks.ContainsKey(fingerprint))
            {
                marks.Remove(marks.Keys.First());
            }

            marks[fingerprint] = until;
        }
    }

    public bool IsLoginDead(AccountEmail account, RefreshTokenFingerprint? fingerprint, DateTimeOffset now)
    {
        lock (_mutex)
        {
            return fingerprint is RefreshTokenFingerprint fp
                && _deadLogins.TryGetValue(account, out Dictionary<RefreshTokenFingerprint, DateTimeOffset?>? marks)
                && marks.TryGetValue(fp, out DateTimeOffset? until)
                && (until is null || now < until);
        }
    }

    public void ClearLoginDead(AccountEmail account, RefreshTokenFingerprint? fingerprint = null)
    {
        lock (_mutex)
        {
            if (fingerprint is not RefreshTokenFingerprint fp)
            {
                _deadLogins.Remove(account);
            }
            else if (_deadLogins.TryGetValue(account, out Dictionary<RefreshTokenFingerprint, DateTimeOffset?>? marks))
            {
                marks.Remove(fp);
                if (marks.Count == 0)
                {
                    _deadLogins.Remove(account);
                }
            }

            if (_outcomes.GetValueOrDefault(account) is { Kind: RefreshOutcomeKind.LoginDead })
            {
                _outcomes.Remove(account);
            }
        }
    }

    public bool IsLoginRejected(AccountEmail account, RefreshTokenFingerprint? fingerprint)
    {
        lock (_mutex)
        {
            return fingerprint is RefreshTokenFingerprint fp
                && _deadLogins.TryGetValue(account, out Dictionary<RefreshTokenFingerprint, DateTimeOffset?>? marks)
                && marks.TryGetValue(fp, out DateTimeOffset? until)
                && until is null;
        }
    }

    public int RecordRefreshBadRequest(AccountEmail account, RefreshTokenFingerprint fingerprint)
    {
        lock (_mutex)
        {
            if (!_badRequests.TryGetValue(account, out Dictionary<RefreshTokenFingerprint, int>? runs))
            {
                runs = [];
                _badRequests[account] = runs;
            }

            if (runs.Count >= MaxTrackedFamiliesPerAccount && !runs.ContainsKey(fingerprint))
            {
                runs.Remove(runs.Keys.First());
            }

            int count = runs.GetValueOrDefault(fingerprint) + 1;
            runs[fingerprint] = count;
            return count;
        }
    }

    public void ClearRefreshBadRequests(AccountEmail account, RefreshTokenFingerprint? fingerprint = null)
    {
        lock (_mutex)
        {
            if (fingerprint is not RefreshTokenFingerprint fp)
            {
                _badRequests.Remove(account);
                return;
            }

            if (_badRequests.TryGetValue(account, out Dictionary<RefreshTokenFingerprint, int>? runs))
            {
                runs.Remove(fp);
                if (runs.Count == 0)
                {
                    _badRequests.Remove(account);
                }
            }
        }
    }

    public void RecordPassSummary(IReadOnlyDictionary<RefreshOutcomeKind, int> counts)
    {
        lock (_mutex)
        {
            _lastPassSummary = counts;
        }
    }

    public UsageAlertSnapshot? Alerts
    {
        get
        {
            lock (_mutex)
            {
                return _alerts;
            }
        }
    }

    public void RecordAlerts(IReadOnlyList<UsageAlert> alerts, DateTimeOffset computedAt)
    {
        lock (_mutex)
        {
            _alerts = new UsageAlertSnapshot(alerts, computedAt);
        }
    }

    public void WarnRecovery(string folder, string warning)
    {
        lock (_mutex)
        {
            _recoveryWarnings[folder] = warning;
        }
    }

    public void ClearRecoveryWarning(string folder)
    {
        lock (_mutex)
        {
            _recoveryWarnings.Remove(folder);
        }
    }
}

internal sealed record UsageAlertSnapshot(IReadOnlyList<UsageAlert> Alerts, DateTimeOffset ComputedAt);
