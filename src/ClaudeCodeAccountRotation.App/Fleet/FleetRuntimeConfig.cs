using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Fleet;

/// <summary>
/// Thread-safe live fleet runtime settings (<c>machine.label</c>,
/// <c>machine.syncPaused</c>, <c>apiKeyAutoRotation.enabled</c>) backed by
/// atomic, unknown-key-preserving persistence to local <c>config.json</c>.
/// </summary>
internal sealed class FleetRuntimeConfig : IDisposable
{
    private static readonly JsonDocumentOptions _readOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly string _configPath;

    private MachineConfiguration _machine;
    private bool _apiKeyAutoRotationEnabled;
    private readonly int _apiKeyAutoRotationPollIntervalMinutes;

    public FleetRuntimeConfig(
        ClaudeCodeAccountRotationConfiguration configuration,
        string? configPath = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        _configPath = Path.GetFullPath(
            string.IsNullOrWhiteSpace(configPath)
                ? Path.Combine(configuration.AppDataDirectory, "config.json")
                : configPath);
        _machine = configuration.Machine ?? MachineConfiguration.Default;
        _apiKeyAutoRotationEnabled = configuration.ApiKeyAutoRotation?.Enabled == true;
        _apiKeyAutoRotationPollIntervalMinutes = configuration.ApiKeyAutoRotation?.PollIntervalMinutes
            ?? ApiKeyAutoRotationConfiguration.DefaultPollIntervalMinutes;
    }

    public string ConfigPath => _configPath;

    public MachineConfiguration Machine
    {
        get
        {
            lock (_stateLock)
            {
                return _machine;
            }
        }
    }

    /// <summary>
    /// Single source of truth for this machine's user-facing display label across
    /// <c>/api/dashboard</c>, <c>/api/sides</c>, and <c>/api/fleet/config</c>.
    /// </summary>
    public static string ResolveDisplayLabel(string? configuredLabel)
    {
        if (!string.IsNullOrWhiteSpace(configuredLabel))
        {
            string trimmed = configuredLabel.Trim();
            if (!string.Equals(trimmed, MachineConfiguration.Default.Label, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
        }

        return !string.IsNullOrWhiteSpace(Environment.MachineName)
            ? Environment.MachineName.Trim()
            : "This machine";
    }

    /// <summary>
    /// Display label for this machine: returns the configured label when explicit
    /// and non-default, otherwise the host machine name.
    /// </summary>
    public string DashboardMachineLabel
    {
        get
        {
            lock (_stateLock)
            {
                return ResolveDisplayLabel(_machine.Label);
            }
        }
    }

    public bool SyncPaused
    {
        get
        {
            lock (_stateLock)
            {
                return _machine.SyncPaused;
            }
        }
    }

    public bool ApiKeyAutoRotationEnabled
    {
        get
        {
            lock (_stateLock)
            {
                return _apiKeyAutoRotationEnabled;
            }
        }
    }

    public int ApiKeyAutoRotationPollIntervalMinutes
    {
        get
        {
            lock (_stateLock)
            {
                return _apiKeyAutoRotationPollIntervalMinutes;
            }
        }
    }

    /// <summary>
    /// Updates <c>machine.label</c>, <c>machine.syncPaused</c>, and/or
    /// <c>apiKeyAutoRotation.enabled</c> in memory and persists atomically to
    /// <c>config.json</c> while preserving all unknown keys.
    /// </summary>
    public async Task<Result<Unit, string>> UpdateMachineAsync(
        string? label,
        bool? syncPaused,
        bool? apiKeyAutoRotationEnabled,
        CancellationToken cancellationToken)
    {
        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            MachineConfiguration nextMachine;
            bool nextAutoRotation;
            int pollMinutes;
            lock (_stateLock)
            {
                nextMachine = _machine with
                {
                    Label = label ?? _machine.Label,
                    SyncPaused = syncPaused ?? _machine.SyncPaused,
                };
                nextAutoRotation = apiKeyAutoRotationEnabled ?? _apiKeyAutoRotationEnabled;
                pollMinutes = _apiKeyAutoRotationPollIntervalMinutes;
            }

            Result<Unit, string> persisted = await PatchConfigFileUnguardedAsync(
                root =>
                {
                    if (label is not null || syncPaused is not null)
                    {
                        JsonObject machineObj = root["machine"] as JsonObject ?? [];
                        machineObj["id"] = nextMachine.Id.Value;
                        machineObj["label"] = nextMachine.Label;
                        if (machineObj["role"] is null)
                        {
                            machineObj["role"] = nextMachine.Role switch
                            {
                                MachineRole.Standalone => "standalone",
                                _ => "peer",
                            };
                        }

                        if (nextMachine.MeshListenAddress is not null)
                        {
                            machineObj["meshListenAddress"] = nextMachine.MeshListenAddress;
                        }

                        machineObj["syncPaused"] = nextMachine.SyncPaused;
                        root["machine"] = machineObj;
                    }

                    if (apiKeyAutoRotationEnabled is not null)
                    {
                        JsonObject autoObj = root["apiKeyAutoRotation"] as JsonObject ?? [];
                        autoObj["enabled"] = nextAutoRotation;
                        if (autoObj["pollIntervalMinutes"] is null)
                        {
                            autoObj["pollIntervalMinutes"] = pollMinutes;
                        }

                        root["apiKeyAutoRotation"] = autoObj;
                    }
                },
                cancellationToken);
            if (persisted.IsFailure)
            {
                return persisted;
            }

            lock (_stateLock)
            {
                _machine = nextMachine;
                _apiKeyAutoRotationEnabled = nextAutoRotation;
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    /// <summary>
    /// Atomically persists the full <c>remotePeers</c> list into <c>config.json</c>
    /// while preserving all other sections and unknown keys.
    /// </summary>
    public async Task<Result<Unit, string>> SaveRemotePeersAsync(
        IReadOnlyList<RemotePeerConfiguration> peers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peers);
        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            return await PatchConfigFileUnguardedAsync(
                root =>
                {
                    root["remotePeers"] = FleetConfigurationParser.ToJson(peers);
                },
                cancellationToken);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    /// <summary>
    /// Serializes a read-validate-persist-apply mutation against <c>config.json</c>
    /// and the live <see cref="Security.RemotePeerRegistry"/> under the same gate so
    /// concurrent add/patch/delete peer requests can never overwrite each other.
    /// </summary>
    public async Task<Result<TResult, (int StatusCode, string Error)>> MutateRemotePeersAsync<TResult>(
        Func<Result<(IReadOnlyList<RemotePeerConfiguration> NextPeers, Action ApplyInMemory, TResult Output), (int StatusCode, string Error)>> plan,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            Result<(IReadOnlyList<RemotePeerConfiguration> NextPeers, Action ApplyInMemory, TResult Output), (int StatusCode, string Error)> planned = plan();
            if (planned.IsFailure)
            {
                return Result<TResult, (int StatusCode, string Error)>.Failure(planned.Error);
            }

            Result<Unit, string> persisted = await PatchConfigFileUnguardedAsync(
                root =>
                {
                    root["remotePeers"] = FleetConfigurationParser.ToJson(planned.Value.NextPeers);
                },
                cancellationToken);
            if (persisted.IsFailure)
            {
                return Result<TResult, (int StatusCode, string Error)>.Failure((500, persisted.Error));
            }

            planned.Value.ApplyInMemory();
            return Result<TResult, (int StatusCode, string Error)>.Success(planned.Value.Output);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    public void Dispose() => _fileGate.Dispose();

    private async Task<Result<Unit, string>> PatchConfigFileUnguardedAsync(
        Action<JsonObject> mutate,
        CancellationToken cancellationToken)
    {
        try
        {
            JsonObject root;
            if (File.Exists(_configPath))
            {
                byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_configPath, cancellationToken);
                var parsed = JsonNode.Parse(bytes, documentOptions: _readOptions);
                if (parsed is not JsonObject existing)
                {
                    return Result<Unit, string>.Failure("config.json is not a JSON object");
                }

                root = existing;
            }
            else
            {
                root = [];
            }

            mutate(root);
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            await AtomicJsonFile.WriteAsync(_configPath, root, cancellationToken);
            return Result<Unit, string>.Success(Unit.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Result<Unit, string>.Failure("could not persist config.json: " + exception.Message);
        }
    }
}
