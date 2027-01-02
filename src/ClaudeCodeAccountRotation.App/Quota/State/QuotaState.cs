using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.App.Quota.State;

internal sealed class QuotaState(AppEventBus? eventBus = null)
{
    private const int MaxTrackedFamiliesPerAccount = 16;

    private readonly Lock _mutex = new();
    private readonly Dictionary<AccountEmail, UsageBucketState> _latest = [];
    private readonly Dictionary<AccountEmail, UsageSnapshot> _observed = [];
    private readonly Dictionary<AccountEmail, RefreshOutcome> _outcomes = [];
    private readonly Dictionary<AccountEmail, RefreshFailureReason> _disqualifyingFailures = [];
    private readonly Dictionary<AccountEmail, Dictionary<RefreshTokenFingerprint, DateTimeOffset?>> _deadLogins = [];
    private readonly Dictionary<AccountEmail, Dictionary<RefreshTokenFingerprint, int>> _badRequests = [];
    private readonly Dictionary<string, string> _recoveryWarnings =
        [with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];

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
        bool advanced;
        lock (_mutex)
        {
            UsageSnapshot? held = _observed.GetValueOrDefault(snapshot.Account);
            bool statusline = snapshot.Source == QuotaSource.StatuslineSnapshot;
            if ((statusline && snapshot.Limits.Count == 0) || snapshot.CapturedAt < held?.CapturedAt)
            {
                return;
            }

            bool exhaustedHeartbeat = held is not null
                && snapshot.CapturedAt > held.CapturedAt
                && snapshot.Limits.Any(static limit => limit.Percent >= 100.0);
            advanced = statusline && (held is null || exhaustedHeartbeat || snapshot.Limits.Any(limit => AdvancesWindow(limit, held)));
            if (held is null || advanced || snapshot.CapturedAt > held.CapturedAt)
            {
                _observed[snapshot.Account] = snapshot;
            }
        }

        if (advanced)
        {
            _ = Volatile.Read(ref _eventBus)?.Publish(AppEventTypes.QuotaUpdated, new JsonObject
            {
                ["account"] = snapshot.Account.Value,
                ["source"] = AppEvent.StatuslineSource,
            });
        }
    }

    private static bool AdvancesWindow(UsageLimit incoming, UsageSnapshot held)
    {
        UsageLimit? previous = held.Limits.FirstOrDefault(limit => limit.Kind == incoming.Kind);
        return previous is null
            || (incoming.ResetsAt == previous.ResetsAt && incoming.Percent > previous.Percent)
            || (incoming.ResetsAt is not null && (previous.ResetsAt is null || incoming.ResetsAt > previous.ResetsAt));
    }

    public RefreshOutcome? OutcomeFor(AccountEmail account)
    {
        lock (_mutex)
        {
            return _outcomes.GetValueOrDefault(account);
        }
    }

    public RefreshFailureReason DisqualifyingFailureFor(AccountEmail account)
    {
        lock (_mutex)
        {
            return _disqualifyingFailures.GetValueOrDefault(account, RefreshFailureReason.None);
        }
    }

    public void RecordOutcome(AccountEmail account, RefreshOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        lock (_mutex)
        {
            _outcomes[account] = outcome;
            if (outcome.Kind == RefreshOutcomeKind.Read)
            {
                _ = _disqualifyingFailures.Remove(account);
            }
            else if (RefreshFailureReasons.DisqualifiesRotation(outcome.EffectiveFailureReason))
            {
                _disqualifyingFailures[account] = outcome.EffectiveFailureReason;
            }
        }
    }

    public void RecordLoginDead(AccountEmail account, RefreshTokenFingerprint fingerprint, DateTimeOffset? until = null)
    {
        lock (_mutex)
        {
            FamiliesWithRoomFor(_deadLogins, account, fingerprint)[fingerprint] = until;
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
            ForgetFamily(_deadLogins, account, fingerprint);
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
            Dictionary<RefreshTokenFingerprint, int> runs = FamiliesWithRoomFor(_badRequests, account, fingerprint);
            int count = runs.GetValueOrDefault(fingerprint) + 1;
            runs[fingerprint] = count;
            return count;
        }
    }

    public void ClearRefreshBadRequests(AccountEmail account, RefreshTokenFingerprint? fingerprint = null)
    {
        lock (_mutex)
        {
            ForgetFamily(_badRequests, account, fingerprint);
        }
    }

    private static Dictionary<RefreshTokenFingerprint, TValue> FamiliesWithRoomFor<TValue>(
        Dictionary<AccountEmail, Dictionary<RefreshTokenFingerprint, TValue>> tracked,
        AccountEmail account,
        RefreshTokenFingerprint fingerprint)
    {
        if (!tracked.TryGetValue(account, out Dictionary<RefreshTokenFingerprint, TValue>? families))
        {
            families = [];
            tracked[account] = families;
        }

        if (families.Count >= MaxTrackedFamiliesPerAccount && !families.ContainsKey(fingerprint))
        {
            families.Remove(families.Keys.First());
        }

        return families;
    }

    private static void ForgetFamily<TValue>(
        Dictionary<AccountEmail, Dictionary<RefreshTokenFingerprint, TValue>> tracked,
        AccountEmail account,
        RefreshTokenFingerprint? fingerprint)
    {
        if (fingerprint is not RefreshTokenFingerprint known
            || (tracked.TryGetValue(account, out Dictionary<RefreshTokenFingerprint, TValue>? families)
                && families.Remove(known)
                && families.Count == 0))
        {
            tracked.Remove(account);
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
