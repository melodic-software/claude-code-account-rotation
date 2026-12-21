using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

/// <summary>Outcome of syncing with one configured remote peer.</summary>
internal sealed record PeerSyncOutcome(
    MachineId Machine,
    string Label,
    bool Synced,
    bool Skipped,
    int PagesExchanged,
    long DurationMs,
    string? Error = null);

/// <summary>Outcome of a live reachability and P-256 authentication probe against one remote peer.</summary>
internal sealed record PeerProbeOutcome(
    MachineId Machine,
    string Label,
    bool Reachable,
    int? StatusCode,
    long LatencyMs,
    string? AppVersion,
    bool VersionDrift,
    string? Error = null);

/// <summary>Per-peer composite watermark cursors for incremental <c>lane-history.jsonl</c> sync.</summary>
internal sealed record PeerSyncCursor(
    DateTimeOffset? OutboundCursor = null,
    string? OutboundAfterKey = null,
    DateTimeOffset? InboundCursor = null,
    string? InboundAfterKey = null)
{
    public static PeerSyncCursor Empty { get; } = new();
}

/// <summary>
/// Persists per-peer composite <c>(Cursor, AfterKey)</c> watermarks at
/// <c>&lt;appDataDirectory&gt;/state/peer-sync-cursors.json</c> so restarts do not
/// re-stream full lane history.
/// </summary>
internal sealed class PeerSyncCursorStore : IDisposable
{
    public const string FileName = "peer-sync-cursors.json";

    private readonly Lock _memoryLock = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<MachineId, PeerSyncCursor> _cursors = [];
    private readonly string _path;
    private bool _loaded;

    public PeerSyncCursorStore(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), "state", FileName);
    }

    public async Task<PeerSyncCursor> GetAsync(MachineId machine, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        lock (_memoryLock)
        {
            return _cursors.TryGetValue(machine, out PeerSyncCursor? cursor) ? cursor : PeerSyncCursor.Empty;
        }
    }

    public async Task UpdateAsync(MachineId machine, Func<PeerSyncCursor, PeerSyncCursor> update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        await EnsureLoadedAsync(cancellationToken);
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            PeerSyncCursor updated;
            lock (_memoryLock)
            {
                PeerSyncCursor current = _cursors.TryGetValue(machine, out PeerSyncCursor? held) ? held : PeerSyncCursor.Empty;
                updated = update(current);
                if (updated == current)
                {
                    return;
                }

                _cursors[machine] = updated;
            }

            await PersistUnguardedAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task RemoveAsync(MachineId machine, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            bool removed;
            lock (_memoryLock)
            {
                removed = _cursors.Remove(machine);
            }

            if (removed)
            {
                await PersistUnguardedAsync(cancellationToken);
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose() => _writeGate.Dispose();

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        lock (_memoryLock)
        {
            if (_loaded)
            {
                return;
            }
        }

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            lock (_memoryLock)
            {
                if (_loaded)
                {
                    return;
                }
            }

            Dictionary<MachineId, PeerSyncCursor> loaded = [];
            if (File.Exists(_path))
            {
                try
                {
                    byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
                    if (JsonNode.Parse(bytes) is JsonObject root && root["peers"] is JsonObject peersObj)
                    {
                        foreach ((string idText, JsonNode? node) in peersObj)
                        {
                            if (MachineId.Parse(idText) is { IsSuccess: true } machine && node is JsonObject obj)
                            {
                                loaded[machine.Value] = new PeerSyncCursor(
                                    PeerSyncJson.ParseInstant(PeerSyncJson.Text(obj, "outboundCursor")),
                                    PeerSyncJson.Text(obj, "outboundAfterKey"),
                                    PeerSyncJson.ParseInstant(PeerSyncJson.Text(obj, "inboundCursor")),
                                    PeerSyncJson.Text(obj, "inboundAfterKey"));
                            }
                        }
                    }
                }
                catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
                {
                    _ = exception;
                }
            }

            lock (_memoryLock)
            {
                _cursors.Clear();
                foreach ((MachineId id, PeerSyncCursor cursor) in loaded)
                {
                    _cursors[id] = cursor;
                }

                _loaded = true;
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task PersistUnguardedAsync(CancellationToken cancellationToken)
    {
        JsonObject peers = [];
        lock (_memoryLock)
        {
            foreach ((MachineId id, PeerSyncCursor cursor) in _cursors.OrderBy(static kv => kv.Key.Value, StringComparer.Ordinal))
            {
                peers[id.Value] = new JsonObject
                {
                    ["outboundCursor"] = PeerSyncJson.FormatInstant(cursor.OutboundCursor),
                    ["outboundAfterKey"] = cursor.OutboundAfterKey,
                    ["inboundCursor"] = PeerSyncJson.FormatInstant(cursor.InboundCursor),
                    ["inboundAfterKey"] = cursor.InboundAfterKey,
                };
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await AtomicJsonFile.WriteAsync(_path, new JsonObject { ["peers"] = peers }, cancellationToken);
    }
}

/// <summary>Wire JSON serialization/deserialization helpers for <c>/api/peer/v2/sync</c> and <c>/api/peer/v2/telemetry</c>.</summary>
internal static class PeerSyncJson
{
    public static JsonObject TelemetryToJson(PeerTelemetrySnapshot telemetry)
    {
        ArgumentNullException.ThrowIfNull(telemetry);
        JsonArray sides = [];
        foreach (PeerSideTelemetry side in telemetry.Sides ?? [])
        {
            sides.Add(new JsonObject
            {
                ["side"] = side.Side,
                ["online"] = side.Online,
                ["liveAccount"] = side.LiveAccount,
                ["appVersion"] = side.AppVersion,
                ["detail"] = side.Detail,
                ["canRelease"] = side.EffectiveCanRelease,
            });
        }

        JsonArray loggedIn = [];
        foreach (string email in telemetry.LoggedInAccounts ?? [])
        {
            loggedIn.Add(email);
        }

        JsonArray parkedPullable = [];
        foreach (string email in telemetry.ParkedPullableAccounts ?? [])
        {
            parkedPullable.Add(email);
        }

        JsonArray storedSecrets = [];
        foreach (PeerStoredSecretSummary secret in telemetry.StoredSecretAccounts ?? [])
        {
            storedSecrets.Add(new JsonObject
            {
                ["email"] = secret.Email,
                ["hasConsoleApiKey"] = secret.HasConsoleApiKey,
                ["hasAdminKey"] = secret.HasAdminKey,
                ["hasCiToken"] = secret.HasCiToken,
            });
        }

        JsonObject? autoRotation = telemetry.ApiKeyAutoRotation is PeerApiKeyAutoRotationSummary rot
            ? new JsonObject
            {
                ["enabled"] = rot.Enabled,
                ["pollIntervalMinutes"] = rot.PollIntervalMinutes,
                ["lastRunAt"] = FormatInstant(rot.LastRunAt),
            }
            : null;

        return new JsonObject
        {
            ["machineId"] = telemetry.MachineId.Value,
            ["machineLabel"] = telemetry.Label,
            ["appVersion"] = telemetry.AppVersion,
            ["sides"] = sides,
            ["loggedInAccounts"] = loggedIn,
            ["parkedPullableAccounts"] = parkedPullable,
            ["storedSecretAccounts"] = storedSecrets,
            ["apiKeyAutoRotation"] = autoRotation,
        };
    }

    public static PeerTelemetrySnapshot? TelemetryFromJson(
        JsonNode? node,
        MachineId expectedMachine,
        string fallbackLabel,
        DateTimeOffset observedAt,
        DateTimeOffset? syncedAt)
    {
        if (node is not JsonObject obj)
        {
            return null;
        }

        string label = Text(obj, "machineLabel") ?? Text(obj, "label") ?? fallbackLabel;
        string? appVersion = Text(obj, "appVersion");

        List<PeerSideTelemetry> sides = [];
        if (obj["sides"] is JsonArray sidesArray)
        {
            foreach (JsonNode? sideNode in sidesArray)
            {
                if (sideNode is JsonObject sideObj && Text(sideObj, "side") is string sideName)
                {
                    sides.Add(new PeerSideTelemetry(
                        sideName,
                        Bool(sideObj, "online"),
                        Text(sideObj, "liveAccount"),
                        Text(sideObj, "appVersion"),
                        Text(sideObj, "detail"),
                        NullableBool(sideObj, "canRelease") ?? !PeerSideTelemetry.IsNativeSideName(sideName)));
                }
            }
        }

        List<string> loggedIn = ParseStringList(obj["loggedInAccounts"]);
        List<string> parkedPullable = ParseStringList(obj["parkedPullableAccounts"]);

        List<PeerStoredSecretSummary> storedSecrets = [];
        if (obj["storedSecretAccounts"] is JsonArray secretsArray)
        {
            foreach (JsonNode? secretNode in secretsArray)
            {
                if (secretNode is JsonObject secretObj && Text(secretObj, "email") is string email)
                {
                    storedSecrets.Add(new PeerStoredSecretSummary(
                        email,
                        Bool(secretObj, "hasConsoleApiKey"),
                        Bool(secretObj, "hasAdminKey"),
                        Bool(secretObj, "hasCiToken")));
                }
            }
        }

        PeerApiKeyAutoRotationSummary? autoRotation = null;
        if (obj["apiKeyAutoRotation"] is JsonObject rotObj)
        {
            int pollMinutes = rotObj["pollIntervalMinutes"] is JsonValue pollVal && pollVal.TryGetValue(out int minutes)
                ? minutes
                : 0;
            autoRotation = new PeerApiKeyAutoRotationSummary(
                Bool(rotObj, "enabled"),
                pollMinutes,
                ParseInstant(Text(rotObj, "lastRunAt")));
        }

        return new PeerTelemetrySnapshot(
            expectedMachine,
            label,
            Online: true,
            LastSeenAt: observedAt,
            LastSyncedAt: syncedAt,
            LastSyncError: null,
            AppVersion: appVersion,
            Sides: sides,
            LoggedInAccounts: loggedIn,
            StoredSecretAccounts: storedSecrets,
            ApiKeyAutoRotation: autoRotation,
            ParkedPullableAccounts: parkedPullable);
    }

    public static JsonObject UsageSnapshotToJson(UsageSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        JsonArray limits = [];
        foreach (UsageLimit limit in snapshot.Limits)
        {
            limits.Add(new JsonObject
            {
                ["rawKind"] = limit.RawKind,
                ["kind"] = limit.Kind.ToString(),
                ["group"] = limit.Group,
                ["percent"] = limit.Percent,
                ["severity"] = limit.Severity,
                ["resetsAt"] = FormatInstant(limit.ResetsAt),
                ["scopeDisplayName"] = limit.ScopeDisplayName,
                ["isActive"] = limit.IsActive,
                ["capturedAt"] = FormatInstant(limit.CapturedAt ?? snapshot.CapturedAt),
            });
        }

        return new JsonObject
        {
            ["account"] = snapshot.Account.Value,
            ["capturedAt"] = FormatInstant(snapshot.CapturedAt),
            ["source"] = snapshot.Source.ToString(),
            ["limits"] = limits,
            ["extraUsage"] = snapshot.ExtraUsage is ExtraUsageState extra
                ? new JsonObject
                {
                    ["isEnabled"] = extra.IsEnabled,
                    ["disabledReason"] = extra.DisabledReason,
                    ["spendLimitReached"] = extra.SpendLimitReached,
                }
                : null,
        };
    }

    public static UsageSnapshot? UsageSnapshotFromJson(JsonNode? node)
    {
        if (node is not JsonObject obj
            || Text(obj, "account") is not string accountText
            || AccountEmail.Parse(accountText) is not { IsSuccess: true } account
            || ParseInstant(Text(obj, "capturedAt")) is not DateTimeOffset capturedAt
            || obj["limits"] is not JsonArray limitsArray)
        {
            return null;
        }

        QuotaSource source = Text(obj, "source") is string sourceText && Enum.TryParse(sourceText, out QuotaSource parsedSource)
            ? parsedSource
            : QuotaSource.Cached;

        List<UsageLimit> limits = [];
        foreach (JsonNode? item in limitsArray)
        {
            if (item is not JsonObject row
                || Text(row, "rawKind") is not string rawKind
                || Text(row, "kind") is not string kindText
                || !Enum.TryParse(kindText, out LimitKind kind)
                || row["percent"] is not JsonValue percentVal
                || !percentVal.TryGetValue(out double percent)
                || percent is < 0 or > 100
                || row["isActive"] is not JsonValue activeVal
                || !activeVal.TryGetValue(out bool isActive))
            {
                continue;
            }

            limits.Add(new UsageLimit(
                rawKind,
                kind,
                Text(row, "group"),
                percent,
                Text(row, "severity"),
                ParseInstant(Text(row, "resetsAt")),
                Text(row, "scopeDisplayName"),
                isActive,
                ParseInstant(Text(row, "capturedAt")) ?? capturedAt));
        }

        ExtraUsageState? extra = null;
        if (obj["extraUsage"] is JsonObject extraObj)
        {
            extra = new ExtraUsageState(
                Bool(extraObj, "isEnabled"),
                Text(extraObj, "disabledReason"),
                Bool(extraObj, "spendLimitReached"));
        }

        return new UsageSnapshot(account.Value, capturedAt, source, limits, extra);
    }

    public static string? FormatInstant(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    public static DateTimeOffset? ParseInstant(string? value) =>
        value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : null;

    public static string? Text(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    public static bool Bool(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out bool parsed) && parsed;

    public static bool? NullableBool(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out bool parsed) ? parsed : null;

    private static List<string> ParseStringList(JsonNode? node)
    {
        List<string> results = [];
        if (node is not JsonArray array)
        {
            return results;
        }

        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (JsonNode? item in array)
        {
            if (item is JsonValue val && val.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
            {
                string trimmed = text.Trim();
                if (seen.Add(trimmed))
                {
                    results.Add(trimmed);
                }
            }
        }

        return results;
    }
}
