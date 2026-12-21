using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Quota;

/// <summary>
/// Everything a refresh pass leaves behind, in memory: the newest snapshot per
/// account, how each account's last turn went, the two host lockouts, whether a
/// pass is running, what the last one came to, the usage alerts, and the warnings a restore could
/// not clear. The dashboard reads it on every poll and the routes consult it
/// before starting anything, so the two together never see half a pass's work.
/// <para>
/// A restart forgets all of it by design (the parent plan's T4: the budget
/// window and the lockouts are tracked in memory). The operator restarts the
/// tool to install a build, not to dodge a lockout, and the endpoint enforces
/// its own limit regardless.
/// </para>
/// <para>
/// No member holds a token. The snapshots are percentages and reset times, the
/// outcomes are curated sentences, and the warnings name accounts.
/// </para>
/// </summary>
internal sealed class QuotaState
{
    private const int MaxTrackedFamiliesPerAccount = 16;

    private readonly Lock _mutex = new();
    private readonly Dictionary<AccountEmail, UsageSnapshot> _latest = [];
    private readonly Dictionary<AccountEmail, Dictionary<UsageBucketKey, StampedLimit>> _latestBuckets = [];
    private readonly Dictionary<AccountEmail, DateTimeOffset> _sessionlessReadAt = [];
    private readonly Dictionary<AccountEmail, DateTimeOffset> _extraUsageAt = [];
    private readonly Dictionary<AccountEmail, UsageSnapshot> _observed = [];
    private readonly Dictionary<AccountEmail, RefreshOutcome> _outcomes = [];
    private readonly Dictionary<AccountEmail, Dictionary<RefreshTokenFingerprint, DateTimeOffset?>> _deadLogins = [];
    private readonly Dictionary<AccountEmail, Dictionary<RefreshTokenFingerprint, int>> _badRequests = [];
    private readonly Dictionary<string, string> _recoveryWarnings =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private DateTimeOffset? _usageLockedUntil;
    private DateTimeOffset? _tokenLockedUntil;
    private bool _inProgress;
    private IReadOnlyDictionary<RefreshOutcomeKind, int>? _lastPassSummary;
    private UsageAlertSnapshot? _alerts;
    private TaskCompletionSource? _run;

    /// <summary>Whether a pass or a single-account read is in flight.</summary>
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

    /// <summary>No usage read until this instant, from the usage host's own 429.</summary>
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

    /// <summary>No token refresh until this instant, from the token host's own 429. A separate host, so a separate lockout.</summary>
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

    /// <summary>How many accounts each outcome befell in the last completed pass, or null before the first one.</summary>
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

    /// <summary>
    /// The pass in flight, for a test or a route that must wait for it. Created
    /// by <see cref="TryBeginRun"/> under this lock rather than by the worker
    /// when it picks the request up, which is what closes the race between the
    /// route answering 202 and the worker starting: a caller that awaits this
    /// immediately after a successful start cannot observe the previous pass's
    /// completed task.
    /// </summary>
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

    /// <summary>Every recovery warning still standing, one sentence per folder, for the page's warning list.</summary>
    public IReadOnlyList<string> RecoveryWarnings()
    {
        lock (_mutex)
        {
            return [.. _recoveryWarnings.Values];
        }
    }

    /// <summary>
    /// The instant both hosts are clear again, or null when neither lockout is
    /// still standing at <paramref name="now"/>. One method rather than the same
    /// "later of the two" expression wherever it is asked: the page, the routes
    /// and the pass itself all have to agree on whether this tool is holding off,
    /// and three hand-rolled copies are three chances to drift apart.
    /// </summary>
    public DateTimeOffset? LockedUntil(DateTimeOffset now)
    {
        lock (_mutex)
        {
            DateTimeOffset? later = _usageLockedUntil > _tokenLockedUntil ? _usageLockedUntil : _tokenLockedUntil ?? _usageLockedUntil;
            return later > now ? later : null;
        }
    }

    /// <summary>Claims the right to run one pass, or refuses because one is already running.</summary>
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
            return true;
        }
    }

    /// <summary>Ends the pass and releases everyone waiting on <see cref="CurrentRun"/>. Idempotent, because the worker calls it in <c>finally</c>.</summary>
    public void EndRun()
    {
        TaskCompletionSource? finished;
        lock (_mutex)
        {
            _inProgress = false;
            finished = _run;
        }

        finished?.TrySetResult();
    }

    public UsageSnapshot? LatestFor(AccountEmail account)
    {
        lock (_mutex)
        {
            return _latest.GetValueOrDefault(account);
        }
    }

    /// <summary>All currently held latest usage snapshots across accounts, ordered by email.</summary>
    public IReadOnlyList<UsageSnapshot> AllLatest()
    {
        lock (_mutex)
        {
            return [.. _latest.Values.OrderBy(static snapshot => snapshot.Account.Value, StringComparer.Ordinal)];
        }
    }

    public void RecordSnapshot(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_mutex)
        {
            StoreLatestLocked(snapshot);
        }
    }

    /// <summary>
    /// Merges <paramref name="incoming"/> into this account's latest snapshot per
    /// limit bucket (<c>5-hour</c>, <c>7-day</c>, scoped windows) by newest
    /// <see cref="UsageSnapshot.CapturedAt"/>, while preserving
    /// <see cref="QuotaSource.OnDemandRefresh"/> and Ultra's
    /// <see cref="MergedUsage.SessionlessRead"/> semantics (never downgrading an
    /// <see cref="QuotaSource.OnDemandRefresh"/> snapshot to <see cref="QuotaSource.Cached"/>).
    /// </summary>
    public UsageSnapshot MergeSnapshot(UsageSnapshot incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        lock (_mutex)
        {
            AccountEmail account = incoming.Account;
            if (!_latest.TryGetValue(account, out UsageSnapshot? existing))
            {
                return StoreLatestLocked(incoming);
            }

            Dictionary<UsageBucketKey, StampedLimit> buckets = GetOrCreateBucketsLocked(account, existing);
            DateTimeOffset? sessionlessAt = _sessionlessReadAt.TryGetValue(account, out DateTimeOffset heldSessionless)
                ? heldSessionless
                : null;
            DateTimeOffset? extraAt;
            if (_extraUsageAt.TryGetValue(account, out DateTimeOffset heldExtra))
            {
                extraAt = heldExtra;
            }
            else
            {
                extraAt = existing.ExtraUsage is not null ? existing.CapturedAt : null;
            }

            bool incomingSessionless = incoming.Source == QuotaSource.OnDemandRefresh
                && !incoming.Limits.Any(static limit => limit.Kind == LimitKind.Session);
            if (incomingSessionless && (sessionlessAt is null || incoming.CapturedAt > sessionlessAt.Value))
            {
                sessionlessAt = incoming.CapturedAt;
            }

            if (sessionlessAt is DateTimeOffset cutoff)
            {
                foreach (UsageBucketKey sessionKey in buckets
                    .Where(kv => kv.Key.Kind == LimitKind.Session && kv.Value.CapturedAt < cutoff)
                    .Select(static kv => kv.Key)
                    .ToList())
                {
                    buckets.Remove(sessionKey);
                }
            }

            foreach (UsageLimit limit in incoming.Limits)
            {
                DateTimeOffset limitCapturedAt = limit.CapturedAt ?? incoming.CapturedAt;
                if (limit.Kind == LimitKind.Session
                    && sessionlessAt is DateTimeOffset sl
                    && limitCapturedAt < sl)
                {
                    continue;
                }

                var key = UsageBucketKey.Of(limit);
                if (!buckets.TryGetValue(key, out StampedLimit current) || limitCapturedAt > current.CapturedAt)
                {
                    buckets[key] = new StampedLimit(limit with { CapturedAt = limitCapturedAt }, limitCapturedAt);
                }
            }

            bool hasSessionNow = buckets.Keys.Any(static key => key.Kind == LimitKind.Session);
            if (hasSessionNow)
            {
                _sessionlessReadAt.Remove(account);
                sessionlessAt = null;
            }
            else if (sessionlessAt is DateTimeOffset persistedSessionless)
            {
                _sessionlessReadAt[account] = persistedSessionless;
            }

            ExtraUsageState? mergedExtra = existing.ExtraUsage;
            if (incoming.ExtraUsage is not null && (mergedExtra is null || extraAt is null || incoming.CapturedAt > extraAt.Value))
            {
                mergedExtra = incoming.ExtraUsage;
                _extraUsageAt[account] = incoming.CapturedAt;
            }

            DateTimeOffset mergedCapturedAt = incoming.CapturedAt > existing.CapturedAt
                ? incoming.CapturedAt
                : existing.CapturedAt;
            QuotaSource mergedSource = MergeSource(existing, incoming, sessionlessAt is not null && !hasSessionNow);

            List<UsageLimit> mergedLimits = [.. buckets.Values.Select(static item => item.Limit with { CapturedAt = item.CapturedAt })];
            UsageSnapshot merged = new(account, mergedCapturedAt, mergedSource, mergedLimits, mergedExtra);
            _latest[account] = merged;
            return merged;
        }
    }

    private UsageSnapshot StoreLatestLocked(UsageSnapshot snapshot)
    {
        AccountEmail account = snapshot.Account;
        Dictionary<UsageBucketKey, StampedLimit> buckets = [];
        List<UsageLimit> stampedLimits = new(snapshot.Limits.Count);
        foreach (UsageLimit limit in snapshot.Limits)
        {
            DateTimeOffset limitCapturedAt = limit.CapturedAt ?? snapshot.CapturedAt;
            UsageLimit stamped = limit with { CapturedAt = limitCapturedAt };
            buckets[UsageBucketKey.Of(limit)] = new StampedLimit(stamped, limitCapturedAt);
            stampedLimits.Add(stamped);
        }

        UsageSnapshot normalized = snapshot with { Limits = stampedLimits };
        _latest[account] = normalized;
        _latestBuckets[account] = buckets;

        if (snapshot.Source == QuotaSource.OnDemandRefresh
            && !snapshot.Limits.Any(static limit => limit.Kind == LimitKind.Session))
        {
            _sessionlessReadAt[account] = snapshot.CapturedAt;
        }
        else
        {
            _sessionlessReadAt.Remove(account);
        }

        if (snapshot.ExtraUsage is not null)
        {
            _extraUsageAt[account] = snapshot.CapturedAt;
        }
        else
        {
            _extraUsageAt.Remove(account);
        }

        return normalized;
    }

    private Dictionary<UsageBucketKey, StampedLimit> GetOrCreateBucketsLocked(AccountEmail account, UsageSnapshot existing)
    {
        if (!_latestBuckets.TryGetValue(account, out Dictionary<UsageBucketKey, StampedLimit>? buckets))
        {
            buckets = [];
            foreach (UsageLimit limit in existing.Limits)
            {
                DateTimeOffset limitCapturedAt = limit.CapturedAt ?? existing.CapturedAt;
                buckets[UsageBucketKey.Of(limit)] = new StampedLimit(limit with { CapturedAt = limitCapturedAt }, limitCapturedAt);
            }

            _latestBuckets[account] = buckets;
        }

        return buckets;
    }

    internal static QuotaSource MergeSource(UsageSnapshot existing, UsageSnapshot incoming, bool isSessionless)
    {
        if (existing.Source == QuotaSource.OnDemandRefresh && incoming.Source == QuotaSource.OnDemandRefresh)
        {
            return QuotaSource.OnDemandRefresh;
        }

        if ((existing.Source == QuotaSource.OnDemandRefresh && incoming.Source == QuotaSource.Cached)
            || (incoming.Source == QuotaSource.OnDemandRefresh && existing.Source == QuotaSource.Cached))
        {
            return QuotaSource.OnDemandRefresh;
        }

        if (isSessionless && (existing.Source == QuotaSource.OnDemandRefresh || incoming.Source == QuotaSource.OnDemandRefresh))
        {
            return QuotaSource.OnDemandRefresh;
        }

        return incoming.CapturedAt > existing.CapturedAt ? incoming.Source : existing.Source;
    }

    internal readonly record struct UsageBucketKey(LimitKind Kind, string RawKind, string ScopeDisplayName)
    {
        public static UsageBucketKey Of(UsageLimit limit) =>
            limit.Kind is LimitKind.Session or LimitKind.WeeklyAll
                ? new UsageBucketKey(limit.Kind, string.Empty, string.Empty)
                : new UsageBucketKey(limit.Kind, limit.RawKind, limit.ScopeDisplayName ?? string.Empty);
    }

    internal readonly record struct StampedLimit(UsageLimit Limit, DateTimeOffset CapturedAt);

    /// <summary>
    /// The newest statusline observation the page attributed to this account,
    /// from either side's tee. Kept apart from <see cref="LatestFor"/>: an
    /// observation cost the endpoint nothing, so it must not move the budget's
    /// notion of when an account was last read, and it is never written to the
    /// cache file as if the endpoint had said it.
    /// </summary>
    public UsageSnapshot? ObservedFor(AccountEmail account)
    {
        lock (_mutex)
        {
            return _observed.GetValueOrDefault(account);
        }
    }

    /// <summary>
    /// Every figure known for one account, merged per bucket: its newest
    /// observation, <paramref name="observed"/> when the caller holds a fresher
    /// one, and its newest read. The one merge both a card and the usage alerts
    /// are built from, so the two cannot disagree. A row whose window has reset
    /// stays in, because a card says so; a reader that judges the figure skips
    /// it by <see cref="UsageLimit.HasResetBy"/>.
    /// </summary>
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

    /// <summary>
    /// Keeps <paramref name="snapshot"/> unless an observation captured later is
    /// already held. A tee is last-writer-wins and stops naming an account the
    /// moment a session on another account writes it, so this is what keeps a
    /// parked or switched-away account's newest figures on its card.
    /// </summary>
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

    /// <summary>
    /// Records that the token endpoint refused this account's parked refresh
    /// token. Keyed by the pair's fingerprint, so a new login, which writes a
    /// new pair, ends it without anything having to clear it. With no
    /// <paramref name="until"/> the refusal was <c>invalid_grant</c> or a 401
    /// and the mark stands; with one it came from a run of unexplained 400s and
    /// lapses then, so the pair is tried again. A restart forgets either, and
    /// the next pass's refusal records it again.
    /// </summary>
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

    /// <summary>Whether <paramref name="fingerprint"/> is a parked pair the token endpoint refused for this account, and the mark has not lapsed by <paramref name="now"/>.</summary>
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

    /// <summary>
    /// Drops this account's dead mark (or only <paramref name="fingerprint"/>'s
    /// mark when supplied), and the outcome that reported it: a retried refresh
    /// of the marked pair succeeded, so the card has nothing left to say about
    /// the login.
    /// </summary>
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

    /// <summary>
    /// Whether the token endpoint refused this pair outright, with
    /// <c>invalid_grant</c> or a 401. Only such a pair may be moved out of its
    /// slot: a mark from unexplained 400s may be an endpoint fault.
    /// </summary>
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

    /// <summary>
    /// Counts one more 400 the token endpoint gave this account's parked pair
    /// without saying <c>invalid_grant</c>, and returns the run so far. A
    /// different pair tracks its own count, so a new login or another family
    /// starts cleanly at one.
    /// </summary>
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

    /// <summary>Ends an account's (or single family's) run of unexplained 400s: its refresh succeeded.</summary>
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

    /// <summary>The usage alerts last recorded, and when, or null before any.</summary>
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

    /// <summary>
    /// Records that a folder's recovery file could not be applied. Keyed by
    /// folder rather than queued, so a restore that keeps failing at every start
    /// says the same thing once instead of growing the page's warning list
    /// without bound.
    /// </summary>
    public void WarnRecovery(string folder, string warning)
    {
        lock (_mutex)
        {
            _recoveryWarnings[folder] = warning;
        }
    }

    /// <summary>Drops a folder's warning once its recovery file is applied or moved aside.</summary>
    public void ClearRecoveryWarning(string folder)
    {
        lock (_mutex)
        {
            _recoveryWarnings.Remove(folder);
        }
    }
}

/// <summary>One pass's usage alerts and the instant they were computed.</summary>
internal sealed record UsageAlertSnapshot(IReadOnlyList<UsageAlert> Alerts, DateTimeOffset ComputedAt);
