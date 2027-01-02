using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class UsageSnapshotCache : IDisposable
{
    public const string FileName = "usage-cache.json";

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly string _path;
    private readonly PeerSyncTrigger? _syncTrigger;
    private readonly ILogger<UsageSnapshotCache> _logger;

    public UsageSnapshotCache(
        SwitchOptions options,
        PeerSyncTrigger? syncTrigger = null,
        ILogger<UsageSnapshotCache>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _path = Path.Combine(Path.GetFullPath(options.AppDataDirectory), "state", FileName);
        _syncTrigger = syncTrigger;
        _logger = logger ?? NullLogger<UsageSnapshotCache>.Instance;
    }

    // Takes no cancellation token, because a cancelled save would leave a read that succeeded without a recorded outcome:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/usage-cards/DEVIATIONS.md?plain=1#L108-L112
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
            LogSaveFailed(account.Value, exception.GetType().Name, exception.Message);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<UsageSnapshot> MergeAsync(UsageSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        IReadOnlyList<UsageSnapshot> merged = await MergeBatchAsync([snapshot], cancellationToken);
        return merged.Count > 0 ? merged[0] : snapshot;
    }

    public async Task<IReadOnlyList<UsageSnapshot>> MergeBatchAsync(
        IReadOnlyList<UsageSnapshot> snapshots,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        if (snapshots.Count == 0)
        {
            return [];
        }

        await _mutex.WaitAsync(cancellationToken);
        try
        {
            JsonObject entries = await ReadForMergeAsync(cancellationToken) ?? [];
            List<UsageSnapshot> mergedSnapshots = [with(snapshots.Count)];
            bool anyChanged = false;

            foreach (UsageSnapshot snapshot in snapshots)
            {
                UsageBucketState? held = entries[snapshot.Account.Value] is JsonObject existing
                    ? ReadPersistedEntry(snapshot.Account, existing)
                    : null;
                UsageSnapshot? priorSnapshot = held?.Current;
                UsageBucketState merged = held is not null
                    ? held.Merge(snapshot)
                    : UsageBucketState.From(snapshot);

                if (SnapshotDiffers(priorSnapshot, merged.Current))
                {
                    entries[snapshot.Account.Value] = Entry(merged.Current, merged);
                    anyChanged = true;
                }

                mergedSnapshots.Add(merged.Current);
            }

            if (anyChanged)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                await AtomicJsonFile.WriteAsync(_path, entries, cancellationToken);
            }

            return mergedSnapshots;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogMergeFailed(snapshots[0].Account.Value, exception.GetType().Name, exception.Message);
            return snapshots;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private static bool SnapshotDiffers(UsageSnapshot? prior, UsageSnapshot current)
    {
        if (prior is null)
        {
            return true;
        }

        bool metadataChanged = current.CapturedAt > prior.CapturedAt
            || current.Source != prior.Source
            || current.ExtraUsage != prior.ExtraUsage;
        return metadataChanged || !prior.Limits.SequenceEqual(current.Limits);
    }

    public async Task<IReadOnlyList<UsageSnapshot>> LoadAsync(CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogLoadIoFailed(exception.GetType().Name, exception.Message);
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                LogLoadMalformed("root element is not a JSON object");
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
        catch (JsonException exception)
        {
            LogLoadMalformed(exception.Message);
            return [];
        }
    }

    public void Dispose() => _mutex.Dispose();

    private static JsonObject Entry(UsageSnapshot snapshot, UsageBucketState? merged = null)
    {
        JsonArray limits = [];
        foreach (UsageLimit limit in snapshot.Limits)
        {
            DateTimeOffset limitCapturedAt = merged?.Buckets.GetValueOrDefault(UsageBucketKey.Of(limit))?.CapturedAt
                ?? limit.CapturedAt
                ?? snapshot.CapturedAt;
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

        DateTimeOffset? effectiveSessionlessAt = merged?.SessionlessReadAt
            ?? (UsageBucketState.IsSessionlessRead(snapshot) ? snapshot.CapturedAt : null);
        DateTimeOffset? effectiveExtraAt = snapshot.ExtraUsage is null
            ? null
            : merged?.ExtraUsageCapturedAt ?? snapshot.CapturedAt;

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

    private UsageBucketState? ReadPersistedEntry(AccountEmail account, JsonObject entryObj)
    {
        try
        {
            using var document = JsonDocument.Parse(entryObj.ToJsonString());
            JsonElement element = document.RootElement;
            if (Snapshot(account, element) is not UsageSnapshot snapshot)
            {
                return null;
            }

            QuotaSource source = Text(element, "source") is string sourceText
                && Enum.TryParse(sourceText, out QuotaSource parsedSource)
                    ? parsedSource
                    : QuotaSource.Cached;
            var state = UsageBucketState.From(snapshot with { Source = source });
            return state with
            {
                SessionlessReadAt = JsonInstant.Read(element, "sessionlessReadAt") ?? state.SessionlessReadAt,
                ExtraUsageCapturedAt = snapshot.ExtraUsage is null
                    ? null
                    : JsonInstant.Read(element, "extraUsageCapturedAt") ?? snapshot.CapturedAt,
            };
        }
        catch (JsonException exception)
        {
            LogEntryParseFailed(account.Value, exception.Message);
            return null;
        }
    }

    private static string? Instant(DateTimeOffset? value) =>
        value?.ToString("o", CultureInfo.InvariantCulture);

    private static UsageSnapshot? Snapshot(string email, JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object
        && AccountEmail.Parse(email).Match(static parsed => (AccountEmail?)parsed, static _ => null) is AccountEmail account
            ? Snapshot(account, entry)
            : null;

    private static UsageSnapshot? Snapshot(AccountEmail account, JsonElement entry)
    {
        if (JsonInstant.Read(entry, "capturedAt") is not DateTimeOffset capturedAt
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
            if (!File.Exists(_path))
            {
                return null;
            }

            return JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken)) as JsonObject;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            LogReadForMergeFailed(exception.GetType().Name, exception.Message);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "usage snapshot cache save for {Account} failed ({ExceptionType}): {Detail}")]
    private partial void LogSaveFailed(string account, string exceptionType, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "usage snapshot cache merge for {Account} failed ({ExceptionType}): {Detail}")]
    private partial void LogMergeFailed(string account, string exceptionType, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "usage snapshot cache could not be read ({ExceptionType}): {Detail}")]
    private partial void LogLoadIoFailed(string exceptionType, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "usage snapshot cache could not be parsed: {Detail}")]
    private partial void LogLoadMalformed(string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "usage snapshot cache entry for {Account} could not be parsed: {Detail}")]
    private partial void LogEntryParseFailed(string account, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "usage snapshot cache could not be read before merge ({ExceptionType}): {Detail}")]
    private partial void LogReadForMergeFailed(string exceptionType, string detail);
}
