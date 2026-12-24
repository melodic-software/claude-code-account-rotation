using System.Collections.ObjectModel;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Sandbox;

internal enum SandboxProviderKind
{
    Fake,
    Replay,
}

internal static class SandboxProvider
{
    public const string Live = "live";
    public const string Fake = "fake";
    public const string Replay = "replay";
}

internal sealed record SandboxOptions(
    string RootDirectory,
    SandboxProviderKind Provider,
    string? ScenarioPath,
    int RequestedPort,
    string? RealConfigPath = null)
{
    public static Result<SandboxOptions, string> FromArguments(StartupArguments arguments, string? configuredConfigPath = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        string? realConfigPath = arguments.ConfigPath ?? configuredConfigPath;
        Result<string, string> guarded = SandboxPathGuard.Validate(arguments.SandboxDirectory, realConfigPath);
        if (guarded.IsFailure)
        {
            return Result<SandboxOptions, string>.Failure(guarded.Error);
        }

        SandboxProviderKind provider = string.Equals(arguments.EffectiveProvider, SandboxProvider.Replay, StringComparison.OrdinalIgnoreCase)
            ? SandboxProviderKind.Replay
            : SandboxProviderKind.Fake;

        return Result<SandboxOptions, string>.Success(new SandboxOptions(
            guarded.Value,
            provider,
            arguments.ScenarioPath,
            arguments.Port ?? 0,
            realConfigPath));
    }

    public static Result<ClaudeCodeAccountRotationConfiguration, string> TryBuildConfiguration(
        string sandboxDir,
        int port = 0,
        SandboxScenario? scenario = null,
        string? realConfigPath = null)
    {
        if (port is < 0 or > 65535)
        {
            return Result<ClaudeCodeAccountRotationConfiguration, string>.Failure("sandbox port must be between 0 and 65535");
        }

        Result<string, string> guarded = SandboxPathGuard.Validate(sandboxDir, realConfigPath);
        if (guarded.IsFailure)
        {
            return Result<ClaudeCodeAccountRotationConfiguration, string>.Failure(guarded.Error);
        }

        string root = guarded.Value;
        string liveConfigDirectory = Path.Combine(root, "live");
        string stateFilePath = Path.Combine(root, ".claude.json");
        string profilesRoot = Path.Combine(root, "profiles");
        string appDataDirectory = Path.Combine(root, "appdata");
        int listenPort = port > 0 ? port : ConfigurationDefaults.DefaultListenPort;

        string organization = string.IsNullOrWhiteSpace(scenario?.Organization)
            ? SandboxScenario.DefaultOrganization
            : scenario.Organization;
        IReadOnlyList<string> laneRepositories = scenario is { LaneRepositories.Count: > 0 }
            ? scenario.LaneRepositories
            : SandboxScenario.DefaultLaneRepositories(organization);
        string machineIdRaw = string.IsNullOrWhiteSpace(scenario?.MachineId)
            ? SandboxScenario.DefaultMachineId
            : scenario.MachineId;
        MachineId machineId = MachineId.Parse(machineIdRaw).Match(
            static ok => ok,
            static _ => MachineId.Parse(SandboxScenario.DefaultMachineId).Value);
        string machineLabel = string.IsNullOrWhiteSpace(scenario?.MachineLabel)
            ? SandboxScenario.DefaultMachineLabel
            : scenario.MachineLabel;

        ClaudeCodeAccountRotationConfiguration config = new(
            LiveConfigDirectory: liveConfigDirectory,
            StateFilePath: stateFilePath,
            ProfilesRoot: profilesRoot,
            AppDataDirectory: appDataDirectory,
            StatuslineTeePath: ConfigurationDefaults.TeePathFor(liveConfigDirectory),
            ListenPort: listenPort,
            RefreshLockWaitBound: TimeSpan.FromMilliseconds(300),
            ClaudeExecutable: null,
            UserAgentProductToken: ConfigurationDefaults.ProductToken,
            BrowserExecutables: ReadOnlyDictionary<string, string>.Empty,
            SharedStore: true,
            Role: RotationRole.Leader,
            Mailbox: null,
            Peers: null,
            RemoteControlTask: null,
            LaneRepositories: laneRepositories,
            LaneCatalog: new LaneCatalogSource(organization + "/lane-catalog", "lane-funding.json", "main"),
            ExtraTokenSecrets: ConfigurationDefaults.DefaultExtraTokenSecrets,
            ApiKeyAutoRotation: new ApiKeyAutoRotationConfiguration(Enabled: false),
            AdmittedSubscriptionTiers: null,
            AdmittedRateLimitTiers: null,
            Machine: new MachineConfiguration(machineId, machineLabel, MachineRole.Standalone),
            RemotePeers: null,
            Observability: ObservabilityOptions.Default with { OtlpEndpoint = null },
            CiAutomation: CiAutomationOptions.Default with { WebhookEndpoint = null });

        return Result<ClaudeCodeAccountRotationConfiguration, string>.Success(config);
    }

    public static ClaudeCodeAccountRotationConfiguration BuildConfiguration(
        string sandboxDir,
        int port = 0,
        SandboxScenario? scenario = null,
        string? realConfigPath = null)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> built = TryBuildConfiguration(sandboxDir, port, scenario, realConfigPath);
        if (built.IsFailure)
        {
            throw new ArgumentException(built.Error, nameof(sandboxDir));
        }

        return built.Value;
    }
}
