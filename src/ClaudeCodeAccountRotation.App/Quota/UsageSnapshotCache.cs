using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Quota;

/// <summary>
/// Where a successful read's numbers go so they survive a restart and the card
/// can say "via cached" with the original capture time instead of falling back
/// to "unknown".
/// <para>
/// The operator restarts the tool to install a build, and a pass costs the rate
/// window; without this file every card goes back to "unknown" and the window
/// pays for the same ten reads again. A cached figure stays honest without any
/// staleness rule of its own, because the card blanks a row whose reset time has
/// passed since it was captured and names the source on every "as of" line.
/// </para>
/// <para>
/// What is in the file is the security property: percentages, instants, bucket
/// names, and e-mail addresses. No token of any kind, and nothing derived from
/// one. It sits under the same app data as the credential-bearing recovery
/// files, and a reader looking for a second holder of a lineage must be able to
/// rule this out by its shape.
/// </para>
/// </summary>
internal sealed class UsageSnapshotCache : IDisposable
{
    public const string FileName = "usage-cache.json";

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly string _path;
    private readonly PeerSyncTrigger? _syncTrigger;

    public UsageSnapshotCache(SwitchOptions options, PeerSyncTrigger? syncTrigger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _path = Path.Combine(Path.GetFullPath(options.AppDataDirectory), "state", FileName);
        _syncTrigger = syncTrigger;
    }

    /// <summary>
    /// Merges one account's newest numbers into the file. Failure is silent by
    /// design: the snapshot is already in <see cref="QuotaState"/> and is what the
    /// page renders either way, so a file this tool could not write costs a
    /// restart's memory and must not turn a successful read into a failed one on
    /// the card.
    /// <para>
    /// It takes no cancellation token, which is the point rather than an
    /// oversight: the same reasoning the gated write-back runs under. By the time
    /// this is called the read has already been paid for out of the rate window,
    /// and a shutdown arriving between the read and this write would throw that
    /// read away and leave the pass's own outcome unrecorded. Having no parameter
    /// at all is what makes that unarguable at every call site. The section is one
    /// small file written beside its temp, well inside the host's drain.
    /// </para>
    /// </summary>
    public async Task SaveAsync(AccountEmail account, UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await _mutex.WaitAsync(CancellationToken.None);
        try
        {
            JsonObject entries = await ReadForMergeAsync(CancellationToken.None) ?? [];
            entries[account.Value] = Entry(snapshot);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicJsonFile.WriteAsync(_path, entries, CancellationToken.None);
            _syncTrigger?.NotifyLocalMutation();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>
    /// Merges <paramref name="snapshot"/> into the cached entry for its account
    /// per limit bucket by newest capture timestamp, preserving
    /// <see cref="QuotaSource.OnDemandRefresh"/> and Ultra's sessionless semantics.
    /// Returns the resulting merged snapshot.
    /// </summary>
    public async Task<UsageSnapshot> MergeAsync(UsageSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await _mutex.WaitAsync(cancellationToken);
        try
        {
            JsonObject entries = await ReadForMergeAsync(cancellationToken) ?? [];
            PersistedMergeResult merged =
                entries[snapshot.Account.Value] is JsonObject existingObj
                && TryReadPersistedEntry(snapshot.Account, existingObj, out PersistedEntry? existing)
                    ? MergePersisted(existing!, snapshot)
                    : InitialPersisted(snapshot);

            entries[snapshot.Account.Value] = Entry(
                merged.Merged,
                merged.BucketTimes,
                merged.SessionlessReadAt,
                merged.ExtraUsageCapturedAt);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await AtomicJsonFile.WriteAsync(_path, entries, cancellationToken);
            return merged.Merged;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
            return snapshot;
        }
        finally
        {
            _mutex.Release();
        }
    }

    /// <summary>
    /// Every entry the file still holds, as snapshots attributed to
    /// <see cref="QuotaSource.Cached"/> and keeping the instant they were captured
    /// at. Read once at startup.
    /// <para>
    /// Tolerant throughout, the tee reader's posture: a missing file, a torn one,
    /// one that parses as something else, and an entry naming an unparsable
    /// e-mail all load nothing rather than failing. An entry is loaded whole or
    /// not at all, so a card never shows a half-read set of buckets.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<UsageSnapshot>> LoadAsync(CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            List<UsageSnapshot> loaded = [];
            foreach (JsonProperty entry in document.RootElement.EnumerateObject())
            {
                if (Snapshot(entry.Name, entry.Value) is UsageSnapshot snapshot)
                {
                    loaded.Add(snapshot);
                }
            }

            return loaded;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void Dispose() => _mutex.Dispose();

    private static JsonObject Entry(
        UsageSnapshot snapshot,
        Dictionary<QuotaState.UsageBucketKey, DateTimeOffset>? bucketTimes = null,
        DateTimeOffset? sessionlessReadAt = null,
        DateTimeOffset? extraUsageCapturedAt = null)
    {
        JsonArray limits = [];
        foreach (UsageLimit limit in snapshot.Limits)
        {
            DateTimeOffset limitCapturedAt = bucketTimes is not null
                && bucketTimes.TryGetValue(QuotaState.UsageBucketKey.Of(limit), out DateTimeOffset recorded)
                    ? recorded
                    : limit.CapturedAt ?? snapshot.CapturedAt;
            limits.Add(new JsonObject
            {
                ["rawKind"] = limit.RawKind,
                ["kind"] = limit.Kind.ToString(),
                ["group"] = limit.Group,
                ["percent"] = limit.Percent,
                ["severity"] = limit.Severity,
                ["resetsAt"] = Instant(limit.ResetsAt),
                ["scopeDisplayName"] = limit.ScopeDisplayName,
                ["isActive"] = limit.IsActive,
                ["capturedAt"] = Instant(limitCapturedAt),
            });
        }

        DateTimeOffset? effectiveSessionlessAt = sessionlessReadAt
            ?? (snapshot.Source == QuotaSource.OnDemandRefresh
                && !snapshot.Limits.Any(static limit => limit.Kind == LimitKind.Session)
                    ? snapshot.CapturedAt
                    : null);
        DateTimeOffset? effectiveExtraAt = snapshot.ExtraUsage is not null
            ? extraUsageCapturedAt ?? snapshot.CapturedAt
            : null;

        JsonObject entry = new()
        {
            ["capturedAt"] = Instant(snapshot.CapturedAt),
            ["source"] = snapshot.Source.ToString(),
            ["limits"] = limits,
            ["extraUsage"] = snapshot.ExtraUsage is ExtraUsageState credits
                ? new JsonObject
                {
                    ["isEnabled"] = credits.IsEnabled,
                    ["disabledReason"] = credits.DisabledReason,
                    ["spendLimitReached"] = credits.SpendLimitReached,
                }
                : null,
        };
        if (effectiveSessionlessAt is not null)
        {
            entry["sessionlessReadAt"] = Instant(effectiveSessionlessAt);
        }

        if (effectiveExtraAt is not null)
        {
            entry["extraUsageCapturedAt"] = Instant(effectiveExtraAt);
        }

        return entry;
    }

    private static PersistedMergeResult InitialPersisted(UsageSnapshot snapshot)
    {
        bool isSessionless = snapshot.Source == QuotaSource.OnDemandRefresh
            && !snapshot.Limits.Any(static limit => limit.Kind == LimitKind.Session);
        Dictionary<QuotaState.UsageBucketKey, DateTimeOffset> bucketTimes = [];
        List<UsageLimit> stampedLimits = new(snapshot.Limits.Count);
        foreach (UsageLimit limit in snapshot.Limits)
        {
            DateTimeOffset limitCapturedAt = limit.CapturedAt ?? snapshot.CapturedAt;
            bucketTimes[QuotaState.UsageBucketKey.Of(limit)] = limitCapturedAt;
            stampedLimits.Add(limit with { CapturedAt = limitCapturedAt });
        }

        return new PersistedMergeResult(
            snapshot with { Limits = stampedLimits },
            bucketTimes,
            isSessionless ? snapshot.CapturedAt : null,
            snapshot.ExtraUsage is not null ? snapshot.CapturedAt : null);
    }

    private static PersistedMergeResult MergePersisted(
        PersistedEntry existing,
        UsageSnapshot incoming)
    {
        Dictionary<QuotaState.UsageBucketKey, QuotaState.StampedLimit> buckets = new(existing.Buckets);
        DateTimeOffset? sessionlessAt = existing.SessionlessReadAt;
        DateTimeOffset? extraAt = existing.ExtraUsageCapturedAt;

        bool incomingSessionless = incoming.Source == QuotaSource.OnDemandRefresh
            && !incoming.Limits.Any(static limit => limit.Kind == LimitKind.Session);
        if (incomingSessionless && (sessionlessAt is null || incoming.CapturedAt > sessionlessAt.Value))
        {
            sessionlessAt = incoming.CapturedAt;
        }

        if (sessionlessAt is DateTimeOffset cutoff)
        {
            foreach (QuotaState.UsageBucketKey sessionKey in buckets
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

            var key = QuotaState.UsageBucketKey.Of(limit);
            if (!buckets.TryGetValue(key, out QuotaState.StampedLimit current) || limitCapturedAt > current.CapturedAt)
            {
                buckets[key] = new QuotaState.StampedLimit(limit with { CapturedAt = limitCapturedAt }, limitCapturedAt);
            }
        }

        bool hasSessionNow = buckets.Keys.Any(static key => key.Kind == LimitKind.Session);
        if (hasSessionNow)
        {
            sessionlessAt = null;
        }

        ExtraUsageState? mergedExtra = existing.Current.ExtraUsage;
        if (incoming.ExtraUsage is not null && (mergedExtra is null || extraAt is null || incoming.CapturedAt > extraAt.Value))
        {
            mergedExtra = incoming.ExtraUsage;
            extraAt = incoming.CapturedAt;
        }

        DateTimeOffset mergedCapturedAt = incoming.CapturedAt > existing.Current.CapturedAt
            ? incoming.CapturedAt
            : existing.Current.CapturedAt;
        QuotaSource mergedSource = QuotaState.MergeSource(existing.Current, incoming, sessionlessAt is not null && !hasSessionNow);

        List<UsageLimit> mergedLimits = [.. buckets.Values.Select(static item => item.Limit with { CapturedAt = item.CapturedAt })];
        var bucketTimes = buckets.ToDictionary(
            static kv => kv.Key,
            static kv => kv.Value.CapturedAt);
        return new PersistedMergeResult(
            new UsageSnapshot(incoming.Account, mergedCapturedAt, mergedSource, mergedLimits, mergedExtra),
            bucketTimes,
            sessionlessAt,
            extraAt);
    }

    private static bool TryReadPersistedEntry(AccountEmail account, JsonObject entryObj, out PersistedEntry? result)
    {
        result = null;
        try
        {
            using var document = JsonDocument.Parse(entryObj.ToJsonString());
            JsonElement element = document.RootElement;
            if (JsonInstant.Read(element, "capturedAt") is not DateTimeOffset capturedAt
                || !element.TryGetProperty("limits", out JsonElement rows)
                || rows.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            QuotaSource source = Text(element, "source") is string sourceText
                && Enum.TryParse(sourceText, out QuotaSource parsedSource)
                    ? parsedSource
                    : QuotaSource.Cached;

            List<UsageLimit> limits = [];
            Dictionary<QuotaState.UsageBucketKey, QuotaState.StampedLimit> buckets = [];
            foreach (JsonElement row in rows.EnumerateArray())
            {
                if (Limit(row) is not UsageLimit limit)
                {
                    return false;
                }

                DateTimeOffset limitTime = limit.CapturedAt ?? capturedAt;
                UsageLimit stamped = limit with { CapturedAt = limitTime };
                limits.Add(stamped);
                buckets[QuotaState.UsageBucketKey.Of(limit)] = new QuotaState.StampedLimit(stamped, limitTime);
            }

            ExtraUsageState? extraUsage = Credits(element);
            DateTimeOffset? sessionlessReadAt = JsonInstant.Read(element, "sessionlessReadAt")
                ?? (source == QuotaSource.OnDemandRefresh && !limits.Any(static limit => limit.Kind == LimitKind.Session)
                    ? capturedAt
                    : null);
            DateTimeOffset? extraUsageCapturedAt = extraUsage is not null
                ? JsonInstant.Read(element, "extraUsageCapturedAt") ?? capturedAt
                : null;

            result = new PersistedEntry(
                new UsageSnapshot(account, capturedAt, source, limits, extraUsage),
                buckets,
                sessionlessReadAt,
                extraUsageCapturedAt);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private sealed record PersistedEntry(
        UsageSnapshot Current,
        Dictionary<QuotaState.UsageBucketKey, QuotaState.StampedLimit> Buckets,
        DateTimeOffset? SessionlessReadAt,
        DateTimeOffset? ExtraUsageCapturedAt);

    private sealed record PersistedMergeResult(
        UsageSnapshot Merged,
        Dictionary<QuotaState.UsageBucketKey, DateTimeOffset> BucketTimes,
        DateTimeOffset? SessionlessReadAt,
        DateTimeOffset? ExtraUsageCapturedAt);

    /// <summary>Round-trip form, so the instant that comes back is the instant that went in.</summary>
    private static string? Instant(DateTimeOffset? value) =>
        value?.ToString("o", CultureInfo.InvariantCulture);

    private static UsageSnapshot? Snapshot(string email, JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object
            || AccountEmail.Parse(email).Match(static parsed => (AccountEmail?)parsed, static _ => null) is not AccountEmail account
            || JsonInstant.Read(entry, "capturedAt") is not DateTimeOffset capturedAt
            || !entry.TryGetProperty("limits", out JsonElement rows)
            || rows.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<UsageLimit> limits = [];
        foreach (JsonElement row in rows.EnumerateArray())
        {
            if (Limit(row) is not UsageLimit limit)
            {
                return null;
            }

            limits.Add(limit);
        }

        return new UsageSnapshot(account, capturedAt, QuotaSource.Cached, limits, Credits(entry));
    }

    private static UsageLimit? Limit(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object
            || Text(row, "rawKind") is not string rawKind
            || Text(row, "kind") is not string kindName
            || !Enum.TryParse(kindName, out LimitKind kind)
            || !row.TryGetProperty("percent", out JsonElement percent)
            || percent.ValueKind != JsonValueKind.Number
            || !percent.TryGetDouble(out double used)
            || used is < 0 or > 100
            || !row.TryGetProperty("isActive", out JsonElement active)
            || active.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return null;
        }

        return new UsageLimit(
            rawKind,
            kind,
            Text(row, "group"),
            used,
            Text(row, "severity"),
            JsonInstant.Read(row, "resetsAt"),
            Text(row, "scopeDisplayName"),
            active.GetBoolean(),
            JsonInstant.Read(row, "capturedAt"));
    }

    private static ExtraUsageState? Credits(JsonElement entry) =>
        entry.TryGetProperty("extraUsage", out JsonElement credits) && credits.ValueKind == JsonValueKind.Object
            ? new ExtraUsageState(
                Flag(credits, "isEnabled"),
                Text(credits, "disabledReason"),
                Flag(credits, "spendLimitReached"))
            : null;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private async Task<JsonObject?> ReadForMergeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken)) as JsonObject;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
