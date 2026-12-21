using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Fleet;

/// <summary>One reported side (for example Windows or WSL) on a remote peer.</summary>
internal sealed record PeerSideTelemetry(
    string Side,
    bool Online,
    string? LiveAccount,
    string? AppVersion = null,
    string? Detail = null,
    bool? CanRelease = null)
{
    internal static bool IsNativeSideName(string? side) =>
        side is not null
        && (string.Equals(side, "windows", StringComparison.OrdinalIgnoreCase)
            || string.Equals(side, "macos", StringComparison.OrdinalIgnoreCase)
            || string.Equals(side, "linux", StringComparison.OrdinalIgnoreCase)
            || string.Equals(side, "local", StringComparison.OrdinalIgnoreCase));

    internal bool EffectiveCanRelease => CanRelease ?? !IsNativeSideName(Side);
}

/// <summary>Boolean presence of OS-keychain secrets held on a remote peer (zero secret values).</summary>
internal sealed record PeerStoredSecretSummary(
    string Email,
    bool HasConsoleApiKey,
    bool HasAdminKey,
    bool HasCiToken);

/// <summary>Summary of API key auto-rotation posture on a remote peer.</summary>
internal sealed record PeerApiKeyAutoRotationSummary(
    bool Enabled,
    int PollIntervalMinutes,
    DateTimeOffset? LastRunAt = null);

/// <summary>Sanitized, non-blocking telemetry snapshot for one paired remote peer.</summary>
internal sealed record PeerTelemetrySnapshot(
    MachineId MachineId,
    string Label,
    bool Online,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    string? AppVersion,
    IReadOnlyList<PeerSideTelemetry> Sides,
    IReadOnlyList<string> LoggedInAccounts,
    IReadOnlyList<PeerStoredSecretSummary> StoredSecretAccounts,
    PeerApiKeyAutoRotationSummary? ApiKeyAutoRotation,
    IReadOnlyList<string>? ParkedPullableAccounts = null);

/// <summary>
/// Persists sanitized remote peer telemetry snapshots at
/// <c>&lt;appDataDirectory&gt;/state/peer-telemetry-cache.json</c> using owner-only
/// atomic writes and serves strictly non-blocking in-memory reads for dashboard
/// polling. Refuses to store or load any payload carrying credential fields.
/// </summary>
internal sealed class PeerTelemetryCache : IDisposable
{
    public const string FileName = "peer-telemetry-cache.json";

    private readonly Lock _memoryLock = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<MachineId, PeerTelemetrySnapshot> _snapshots = [];
    private readonly string _path;

    public PeerTelemetryCache(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), "state", FileName);
    }

    public string CachePath => _path;

    /// <summary>Non-blocking in-memory read of all cached remote peer telemetry snapshots, ordered by machine ID.</summary>
    public IReadOnlyList<PeerTelemetrySnapshot> SnapshotAll()
    {
        lock (_memoryLock)
        {
            return [.. _snapshots.Values.OrderBy(static item => item.MachineId.Value, StringComparer.Ordinal)];
        }
    }

    /// <summary>Non-blocking in-memory lookup for one remote peer.</summary>
    public PeerTelemetrySnapshot? TryGet(MachineId machineId)
    {
        lock (_memoryLock)
        {
            return _snapshots.GetValueOrDefault(machineId);
        }
    }

    /// <summary>
    /// Validates that <paramref name="snapshot"/> carries no secret material,
    /// updates the in-memory view, and atomically persists the cache file.
    /// </summary>
    public async Task<Result<Unit, string>> UpsertAsync(PeerTelemetrySnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        JsonObject serialized = ToJson(snapshot);
        if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(serialized))
        {
            return Result<Unit, string>.Failure("peer telemetry snapshot contains forbidden credential material and cannot be cached");
        }

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            lock (_memoryLock)
            {
                _snapshots[snapshot.MachineId] = snapshot;
            }

            await PersistUnguardedAsync(cancellationToken);
            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Removes an unpaired peer's telemetry snapshot from memory and disk.</summary>
    public async Task RemoveAsync(MachineId machineId, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            bool removed;
            lock (_memoryLock)
            {
                removed = _snapshots.Remove(machineId);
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

    /// <summary>
    /// Loads all valid, sanitized telemetry snapshots from disk into memory.
    /// Tolerant of missing or corrupt files; rejects any payload carrying secret material.
    /// </summary>
    public async Task<IReadOnlyList<PeerTelemetrySnapshot>> LoadAsync(CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_path))
            {
                return [];
            }

            JsonObject? raw;
            try
            {
                byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
                raw = JsonNode.Parse(bytes) as JsonObject;
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
                return [];
            }

            if (raw is null || PeerPayloadSanitizer.ContainsForbiddenSecretKey(raw) || raw["peers"] is not JsonArray peersArray)
            {
                return [];
            }

            List<PeerTelemetrySnapshot> loaded = [];
            foreach (JsonNode? item in peersArray)
            {
                if (FromJson(item) is PeerTelemetrySnapshot parsed)
                {
                    loaded.Add(parsed);
                }
            }

            lock (_memoryLock)
            {
                _snapshots.Clear();
                foreach (PeerTelemetrySnapshot snapshot in loaded)
                {
                    _snapshots[snapshot.MachineId] = snapshot;
                }
            }

            return loaded;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose() => _writeGate.Dispose();

    private async Task PersistUnguardedAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<PeerTelemetrySnapshot> current = SnapshotAll();
        JsonArray peers = [];
        foreach (PeerTelemetrySnapshot snapshot in current)
        {
            peers.Add(ToJson(snapshot));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await AtomicJsonFile.WriteAsync(_path, new JsonObject { ["peers"] = peers }, cancellationToken);
    }

    private static JsonObject ToJson(PeerTelemetrySnapshot snapshot)
    {
        JsonArray sides = [];
        foreach (PeerSideTelemetry side in snapshot.Sides ?? [])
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
        foreach (string email in snapshot.LoggedInAccounts ?? [])
        {
            loggedIn.Add(email);
        }

        JsonArray parkedPullable = [];
        foreach (string email in snapshot.ParkedPullableAccounts ?? [])
        {
            parkedPullable.Add(email);
        }

        JsonArray storedSecrets = [];
        foreach (PeerStoredSecretSummary secret in snapshot.StoredSecretAccounts ?? [])
        {
            storedSecrets.Add(new JsonObject
            {
                ["email"] = secret.Email,
                ["hasConsoleApiKey"] = secret.HasConsoleApiKey,
                ["hasAdminKey"] = secret.HasAdminKey,
                ["hasCiToken"] = secret.HasCiToken,
            });
        }

        JsonObject? autoRotation = snapshot.ApiKeyAutoRotation is PeerApiKeyAutoRotationSummary summary
            ? new JsonObject
            {
                ["enabled"] = summary.Enabled,
                ["pollIntervalMinutes"] = summary.PollIntervalMinutes,
                ["lastRunAt"] = FormatInstant(summary.LastRunAt),
            }
            : null;

        return new JsonObject
        {
            ["machineId"] = snapshot.MachineId.Value,
            ["label"] = snapshot.Label,
            ["online"] = snapshot.Online,
            ["lastSeenAt"] = FormatInstant(snapshot.LastSeenAt),
            ["lastSyncedAt"] = FormatInstant(snapshot.LastSyncedAt),
            ["lastSyncError"] = snapshot.LastSyncError,
            ["appVersion"] = snapshot.AppVersion,
            ["sides"] = sides,
            ["loggedInAccounts"] = loggedIn,
            ["parkedPullableAccounts"] = parkedPullable,
            ["storedSecretAccounts"] = storedSecrets,
            ["apiKeyAutoRotation"] = autoRotation,
        };
    }

    private static PeerTelemetrySnapshot? FromJson(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return null;
        }

        string? machineIdText = Text(obj, "machineId");
        if (machineIdText is null)
        {
            return null;
        }

        Result<MachineId, string> machineId = MachineId.Parse(machineIdText);
        if (machineId.IsFailure)
        {
            return null;
        }

        string label = Text(obj, "label") ?? machineId.Value.Value;
        bool online = Bool(obj, "online");
        DateTimeOffset? lastSeenAt = ParseInstant(Text(obj, "lastSeenAt"));
        DateTimeOffset? lastSyncedAt = ParseInstant(Text(obj, "lastSyncedAt"));
        string? lastSyncError = Text(obj, "lastSyncError");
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

        List<string> loggedIn = [];
        if (obj["loggedInAccounts"] is JsonArray loggedInArray)
        {
            foreach (JsonNode? accountNode in loggedInArray)
            {
                if (accountNode is JsonValue value && value.TryGetValue(out string? email) && !string.IsNullOrWhiteSpace(email))
                {
                    loggedIn.Add(email.Trim());
                }
            }
        }

        List<string> parkedPullable = [];
        if (obj["parkedPullableAccounts"] is JsonArray parkedArray)
        {
            foreach (JsonNode? accountNode in parkedArray)
            {
                if (accountNode is JsonValue value && value.TryGetValue(out string? email) && !string.IsNullOrWhiteSpace(email))
                {
                    parkedPullable.Add(email.Trim());
                }
            }
        }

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
            machineId.Value,
            label,
            online,
            lastSeenAt,
            lastSyncedAt,
            lastSyncError,
            appVersion,
            sides,
            loggedIn,
            storedSecrets,
            autoRotation,
            parkedPullable);
    }

    private static string? FormatInstant(DateTimeOffset? value) =>
        value?.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseInstant(string? value) =>
        value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : null;

    private static string? Text(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private static bool Bool(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out bool parsed) && parsed;

    private static bool? NullableBool(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out bool parsed) ? parsed : null;
}
