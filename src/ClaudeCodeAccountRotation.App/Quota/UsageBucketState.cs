using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Quota;

/// <summary>
/// One account's usage in the form the per-bucket merge needs. The one set of
/// merge rules behind both <see cref="QuotaState"/> and
/// <see cref="UsageSnapshotCache"/>, so memory and the cache file cannot drift
/// apart. Every limit it holds carries its own capture instant.
/// </summary>
internal sealed record UsageBucketState(
    UsageSnapshot Current,
    Dictionary<UsageBucketKey, UsageLimit> Buckets,
    DateTimeOffset? SessionlessReadAt,
    DateTimeOffset? ExtraUsageCapturedAt)
{
    public static UsageBucketState From(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        List<UsageLimit> limits = [.. snapshot.Limits.Select(limit => Stamp(limit, snapshot.CapturedAt))];
        Dictionary<UsageBucketKey, UsageLimit> buckets = [];
        foreach (UsageLimit limit in limits)
        {
            buckets[UsageBucketKey.Of(limit)] = limit;
        }

        return new UsageBucketState(
            snapshot with { Limits = limits },
            buckets,
            IsSessionlessRead(snapshot) ? snapshot.CapturedAt : null,
            snapshot.ExtraUsage is not null ? snapshot.CapturedAt : null);
    }

    /// <summary>Whether this is an on-demand read that lists no session window, as an Ultra account's does.</summary>
    public static bool IsSessionlessRead(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Source == QuotaSource.OnDemandRefresh
            && !snapshot.Limits.Any(static limit => limit.Kind == LimitKind.Session);
    }

    /// <summary>
    /// Merges <paramref name="incoming"/> in, newest capture per bucket. The
    /// result takes over <see cref="Buckets"/>, so this instance is spent.
    /// </summary>
    public UsageBucketState Merge(UsageSnapshot incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        DateTimeOffset? sessionlessAt = SessionlessReadAt;
        if (IsSessionlessRead(incoming) && (sessionlessAt is null || incoming.CapturedAt > sessionlessAt))
        {
            sessionlessAt = incoming.CapturedAt;
        }

        foreach (UsageBucketKey stale in Buckets
            .Where(bucket => bucket.Key.Kind == LimitKind.Session && bucket.Value.CapturedAt < sessionlessAt)
            .Select(static bucket => bucket.Key)
            .ToList())
        {
            Buckets.Remove(stale);
        }

        foreach (UsageLimit limit in incoming.Limits.Select(limit => Stamp(limit, incoming.CapturedAt)))
        {
            if (limit.Kind == LimitKind.Session && limit.CapturedAt < sessionlessAt)
            {
                continue;
            }

            var key = UsageBucketKey.Of(limit);
            if (!Buckets.TryGetValue(key, out UsageLimit? held) || limit.CapturedAt > held.CapturedAt)
            {
                Buckets[key] = limit;
            }
        }

        if (Buckets.Keys.Any(static key => key.Kind == LimitKind.Session))
        {
            sessionlessAt = null;
        }

        ExtraUsageState? extraUsage = Current.ExtraUsage;
        DateTimeOffset? extraUsageAt = ExtraUsageCapturedAt;
        if (incoming.ExtraUsage is not null && (extraUsageAt is null || incoming.CapturedAt > extraUsageAt))
        {
            extraUsage = incoming.ExtraUsage;
            extraUsageAt = incoming.CapturedAt;
        }

        UsageSnapshot merged = new(
            incoming.Account,
            incoming.CapturedAt > Current.CapturedAt ? incoming.CapturedAt : Current.CapturedAt,
            MergeSource(incoming, sessionlessAt is not null),
            [.. Buckets.Values],
            extraUsage);
        return new UsageBucketState(merged, Buckets, sessionlessAt, extraUsageAt);
    }

    /// <summary>
    /// An on-demand read keeps its source, unless the other side is a statusline
    /// snapshot and a session window stands. Otherwise the newer snapshot names it.
    /// </summary>
    private QuotaSource MergeSource(UsageSnapshot incoming, bool isSessionless)
    {
        bool anyRead = Current.Source == QuotaSource.OnDemandRefresh || incoming.Source == QuotaSource.OnDemandRefresh;
        if (anyRead && (isSessionless || (IsReadOrCached(Current.Source) && IsReadOrCached(incoming.Source))))
        {
            return QuotaSource.OnDemandRefresh;
        }

        return incoming.CapturedAt > Current.CapturedAt ? incoming.Source : Current.Source;
    }

    private static bool IsReadOrCached(QuotaSource source) =>
        source is QuotaSource.OnDemandRefresh or QuotaSource.Cached;

    private static UsageLimit Stamp(UsageLimit limit, DateTimeOffset snapshotCapturedAt) =>
        limit with { CapturedAt = limit.CapturedAt ?? snapshotCapturedAt };
}

/// <summary>What makes two limits the same window: the kind alone for the two account-wide windows, and the raw kind and scope for the rest.</summary>
internal readonly record struct UsageBucketKey(LimitKind Kind, string RawKind, string ScopeDisplayName)
{
    public static UsageBucketKey Of(UsageLimit limit) =>
        limit.Kind is LimitKind.Session or LimitKind.WeeklyAll
            ? new UsageBucketKey(limit.Kind, string.Empty, string.Empty)
            : new UsageBucketKey(limit.Kind, limit.RawKind, limit.ScopeDisplayName ?? string.Empty);
}
