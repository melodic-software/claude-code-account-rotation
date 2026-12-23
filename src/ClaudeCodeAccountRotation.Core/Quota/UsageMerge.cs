namespace ClaudeCodeAccountRotation.Core.Quota;

public sealed record MergedLimit(UsageLimit Limit, UsageSnapshot Source);

public sealed record MergedUsage(
    UsageSnapshot Merged,
    UsageSnapshot Card,
    IReadOnlyList<MergedLimit> Rows,
    UsageSnapshot? SessionlessRead = null);

public static class UsageMerge
{
    public static MergedUsage? Merge(IReadOnlyList<UsageSnapshot> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
        {
            return null;
        }

        List<MergedLimit> rows = [];
        foreach (UsageSnapshot source in sources)
        {
            foreach (UsageLimit limit in source.Limits)
            {
                MergedLimit candidate = new(limit, source);
                int existing = rows.FindIndex(row => SameBucket(row.Limit, limit));
                if (existing < 0)
                {
                    rows.Add(candidate);
                }
                else if (CapturedAt(candidate) > CapturedAt(rows[existing]))
                {
                    rows[existing] = candidate;
                }
            }
        }

        UsageSnapshot? read = sources
            .Where(static source => source.Source == QuotaSource.OnDemandRefresh)
            .MaxBy(static source => source.CapturedAt);
        UsageSnapshot? sessionless = null;
        if (read is not null && !read.Limits.Any(static limit => limit.Kind == LimitKind.Session))
        {
            _ = rows.RemoveAll(row =>
                row.Limit.Kind == LimitKind.Session
                && CapturedAt(row) < read.CapturedAt);
            sessionless = rows.Exists(static row => row.Limit.Kind == LimitKind.Session) ? null : read;
        }

        UsageSnapshot card = rows.Select(row => row.Source).MaxBy(source => source.CapturedAt)
            ?? sources.MaxBy(source => source.CapturedAt)!;

        return new MergedUsage(
            new UsageSnapshot(
                card.Account,
                card.CapturedAt,
                card.Source,
                [.. rows.Select(row => row.Limit)],
                sources.Where(source => source.ExtraUsage is not null).MaxBy(source => source.CapturedAt)?.ExtraUsage),
            card,
            rows,
            sessionless);
    }

    private static DateTimeOffset CapturedAt(MergedLimit row) => row.Limit.CapturedAt ?? row.Source.CapturedAt;

    private static bool SameBucket(UsageLimit left, UsageLimit right) =>
        left.Kind == right.Kind
        && (left.Kind is LimitKind.Session or LimitKind.WeeklyAll
            || (string.Equals(left.RawKind, right.RawKind, StringComparison.Ordinal)
                && string.Equals(left.ScopeDisplayName, right.ScopeDisplayName, StringComparison.Ordinal)));
}
