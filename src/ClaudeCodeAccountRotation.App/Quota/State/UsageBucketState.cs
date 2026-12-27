using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Quota.State;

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
            snapshot.ExtraUsage is null ? null : snapshot.CapturedAt);
    }

    public static bool IsSessionlessRead(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Source == QuotaSource.OnDemandRefresh
            && !snapshot.Limits.Any(static limit => limit.Kind == LimitKind.Session);
    }

    public UsageBucketState Merge(UsageSnapshot incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        DateTimeOffset? sessionlessAt = LatestSessionlessRead(incoming);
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

        (ExtraUsageState? extraUsage, DateTimeOffset? extraUsageAt) = LatestExtraUsage(incoming);
        UsageSnapshot merged = new(
            incoming.Account,
            incoming.CapturedAt > Current.CapturedAt ? incoming.CapturedAt : Current.CapturedAt,
            MergeSource(incoming, sessionlessAt is not null),
            [.. Buckets.Values],
            extraUsage);
        return new UsageBucketState(merged, Buckets, sessionlessAt, extraUsageAt);
    }

    private DateTimeOffset? LatestSessionlessRead(UsageSnapshot incoming) =>
        IsSessionlessRead(incoming) && (SessionlessReadAt is null || incoming.CapturedAt > SessionlessReadAt)
            ? incoming.CapturedAt
            : SessionlessReadAt;

    private (ExtraUsageState? State, DateTimeOffset? CapturedAt) LatestExtraUsage(UsageSnapshot incoming) =>
        incoming.ExtraUsage is not null && (ExtraUsageCapturedAt is null || incoming.CapturedAt > ExtraUsageCapturedAt)
            ? (incoming.ExtraUsage, incoming.CapturedAt)
            : (Current.ExtraUsage, ExtraUsageCapturedAt);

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

internal readonly record struct UsageBucketKey(LimitKind Kind, string RawKind, string ScopeDisplayName)
{
    public static UsageBucketKey Of(UsageLimit limit) =>
        limit.Kind is LimitKind.Session or LimitKind.WeeklyAll
            ? new UsageBucketKey(limit.Kind, string.Empty, string.Empty)
            : new UsageBucketKey(limit.Kind, limit.RawKind, limit.ScopeDisplayName ?? string.Empty);
}
