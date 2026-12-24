using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Fleet;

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

    internal static bool ResolveCanRelease(string side, bool? explicitCanRelease) =>
        explicitCanRelease ?? !IsNativeSideName(side);

    internal bool EffectiveCanRelease => ResolveCanRelease(Side, CanRelease);
}

internal sealed record PeerStoredSecretSummary(
    string Email,
    bool HasConsoleApiKey,
    bool HasAdminKey,
    bool HasCiToken);

internal sealed record PeerApiKeyAutoRotationSummary(
    bool Enabled,
    int PollIntervalMinutes,
    DateTimeOffset? LastRunAt = null);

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

    public IReadOnlyList<PeerTelemetrySnapshot> SnapshotAll()
    {
        lock (_memoryLock)
        {
            return [.. _snapshots.Values.OrderBy(static item => item.MachineId.Value, StringComparer.Ordinal)];
        }
    }

    public PeerTelemetrySnapshot? TryGet(MachineId machineId)
    {
        lock (_memoryLock)
        {
            return _snapshots.GetValueOrDefault(machineId);
        }
    }

    public async Task<Result<Unit, string>> UpsertAsync(PeerTelemetrySnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        JsonObject serialized = PeerSyncJson.CachedTelemetryToJson(snapshot);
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
                if (PeerSyncJson.CachedTelemetryFromJson(item) is PeerTelemetrySnapshot parsed)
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
            peers.Add(PeerSyncJson.CachedTelemetryToJson(snapshot));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await AtomicJsonFile.WriteAsync(_path, new JsonObject { ["peers"] = peers }, cancellationToken);
    }
}
