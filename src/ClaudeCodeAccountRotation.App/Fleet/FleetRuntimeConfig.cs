using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Fleet;

internal sealed record AutomationSettings(CiAutomationOptions Ci, LocalAutomationOptions Local)
{
    public bool ActiveRefreshEnabled => Local.Enabled || Ci.ActiveRefreshEnabled;
}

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
    private UiPreferencesOptions _ui;
    private bool _uiConfigured;
    private AutomationSettings _automation;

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
        _ui = configuration.EffectiveUi;
        _uiConfigured = configuration.Ui is not null;
        CiAutomationOptions configuredAuto = configuration.EffectiveCiAutomation;
        bool explicitLegacyOff = configuration.ApiKeyAutoRotation is { Enabled: false };
        _apiKeyAutoRotationEnabled = configuration.ApiKeyAutoRotation is { } legacyAuto
            ? legacyAuto.Enabled
            : configuredAuto.ApiKeyAutoRotationEnabled;
        _automation = new AutomationSettings(
            explicitLegacyOff ? configuredAuto with { ApiKeyAutoRotationEnabled = false } : configuredAuto,
            configuration.EffectiveLocalAutomation);
        ApiKeyAutoRotationPollIntervalMinutes = configuration.ApiKeyAutoRotation?.PollIntervalMinutes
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

        return string.IsNullOrWhiteSpace(Environment.MachineName)
            ? "This machine"
            : Environment.MachineName.Trim();
    }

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

    public UiPreferencesOptions Ui
    {
        get
        {
            lock (_stateLock)
            {
                return _ui;
            }
        }
    }

    public bool UiConfigured
    {
        get
        {
            lock (_stateLock)
            {
                return _uiConfigured;
            }
        }
    }

    public AutomationSettings Automation
    {
        get
        {
            lock (_stateLock)
            {
                return _automation;
            }
        }
    }

    public CiAutomationOptions CiAutomation => Automation.Ci;

    public LocalAutomationOptions LocalAutomation => Automation.Local;

    public int ApiKeyAutoRotationPollIntervalMinutes { get; }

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
            lock (_stateLock)
            {
                nextMachine = _machine with
                {
                    Label = label ?? _machine.Label,
                    SyncPaused = syncPaused ?? _machine.SyncPaused,
                };
                nextAutoRotation = apiKeyAutoRotationEnabled ?? _apiKeyAutoRotationEnabled;
            }

            Result<Unit, string> persisted = await PatchConfigFileUnguardedAsync(
                root =>
                {
                    if (label is not null || syncPaused is not null)
                    {
                        WriteMachine(root, nextMachine);
                    }

                    if (apiKeyAutoRotationEnabled is not null)
                    {
                        WriteApiKeyAutoRotation(root, nextAutoRotation);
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
                if (apiKeyAutoRotationEnabled == false)
                {
                    _automation = _automation with { Ci = _automation.Ci with { ApiKeyAutoRotationEnabled = false } };
                }
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    private static void WriteMachine(JsonObject root, MachineConfiguration machine)
    {
        JsonObject machineObj = root["machine"] as JsonObject ?? [];
        machineObj["id"] = machine.Id.Value;
        machineObj["label"] = machine.Label;
        if (machineObj["role"] is null)
        {
            machineObj["role"] = FleetConfigurationParser.ToWireRole(machine.Role);
        }

        if (machine.MeshListenAddress is not null)
        {
            machineObj["meshListenAddress"] = machine.MeshListenAddress;
        }

        machineObj["syncPaused"] = machine.SyncPaused;
        root["machine"] = machineObj;
    }

    private void WriteApiKeyAutoRotation(JsonObject root, bool enabled)
    {
        JsonObject autoObj = root["apiKeyAutoRotation"] as JsonObject ?? [];
        autoObj["enabled"] = enabled;
        if (autoObj["pollIntervalMinutes"] is null)
        {
            autoObj["pollIntervalMinutes"] = ApiKeyAutoRotationPollIntervalMinutes;
        }

        root["apiKeyAutoRotation"] = autoObj;

        if (!enabled && root["ciAutomation"] is JsonObject ciObj)
        {
            ciObj["apiKeyAutoRotationEnabled"] = false;
        }
    }

    public async Task<Result<UiPreferencesOptions, string>> UpdateUiAsync(
        UiPreferencesOptions nextUi,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nextUi);
        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            Result<Unit, string> persisted = await PatchConfigFileUnguardedAsync(
                root =>
                {
                    root["ui"] = new JsonObject
                    {
                        ["preset"] = nextUi.Preset,
                        ["mode"] = nextUi.Mode,
                        ["accentHue"] = nextUi.AccentHue,
                        ["shell"] = nextUi.Shell,
                        ["density"] = nextUi.Density,
                        ["typography"] = nextUi.Typography,
                        ["radiusLg"] = nextUi.RadiusLg,
                    };
                },
                cancellationToken);
            if (persisted.IsFailure)
            {
                return Result<UiPreferencesOptions, string>.Failure(persisted.Error);
            }

            lock (_stateLock)
            {
                _ui = nextUi;
                _uiConfigured = true;
            }

            return Result<UiPreferencesOptions, string>.Success(nextUi);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    public async Task<Result<CiAutomationOptions, string>> UpdateCiAutomationAsync(
        CiAutomationOptions nextAutomation,
        CancellationToken cancellationToken,
        bool updateLegacyApiKeyAutoRotation = false)
    {
        ArgumentNullException.ThrowIfNull(nextAutomation);
        Result<AutomationSettings, (int StatusCode, string Error)> saved = await UpdateAutomationAsync(
            current => Result<AutomationSettings, (int, string)>.Success(current with { Ci = nextAutomation }),
            updateLegacyApiKeyAutoRotation,
            cancellationToken);
        return saved.IsSuccess
            ? Result<CiAutomationOptions, string>.Success(saved.Value.Ci)
            : Result<CiAutomationOptions, string>.Failure(saved.Error.Error);
    }

    public async Task<Result<LocalAutomationOptions, string>> UpdateLocalAutomationAsync(
        LocalAutomationOptions nextLocal,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(nextLocal);
        Result<AutomationSettings, (int StatusCode, string Error)> saved = await UpdateAutomationAsync(
            current => Result<AutomationSettings, (int, string)>.Success(current with { Local = nextLocal }),
            updateLegacyApiKeyAutoRotation: false,
            cancellationToken);
        return saved.IsSuccess
            ? Result<LocalAutomationOptions, string>.Success(saved.Value.Local)
            : Result<LocalAutomationOptions, string>.Failure(saved.Error.Error);
    }

    public async Task<Result<AutomationSettings, (int StatusCode, string Error)>> UpdateAutomationAsync(
        Func<AutomationSettings, Result<AutomationSettings, (int StatusCode, string Error)>> patch,
        bool updateLegacyApiKeyAutoRotation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            AutomationSettings current = Automation;
            Result<AutomationSettings, (int StatusCode, string Error)> planned = patch(current);
            if (planned.IsFailure)
            {
                return planned;
            }

            AutomationSettings next = planned.Value;
            Result<Unit, string> persisted = await PatchConfigFileUnguardedAsync(
                root =>
                {
                    if (next.Ci != current.Ci || updateLegacyApiKeyAutoRotation)
                    {
                        root["ciAutomation"] = ConfigurationFile.ToJson(next.Ci);
                    }

                    if (next.Local != current.Local)
                    {
                        root["localAutomation"] = ConfigurationFile.ToJson(next.Local);
                    }

                    if (updateLegacyApiKeyAutoRotation)
                    {
                        WriteApiKeyAutoRotation(root, next.Ci.ApiKeyAutoRotationEnabled);
                    }
                },
                cancellationToken);
            if (persisted.IsFailure)
            {
                return Result<AutomationSettings, (int, string)>.Failure((500, persisted.Error));
            }

            lock (_stateLock)
            {
                _automation = next;
                if (updateLegacyApiKeyAutoRotation)
                {
                    _apiKeyAutoRotationEnabled = next.Ci.ApiKeyAutoRotationEnabled;
                }
            }

            return planned;
        }
        finally
        {
            _fileGate.Release();
        }
    }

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
