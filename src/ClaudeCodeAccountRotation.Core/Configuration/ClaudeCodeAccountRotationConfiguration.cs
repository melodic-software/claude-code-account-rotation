using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Configuration;

public sealed record ClaudeCodeAccountRotationConfiguration(
    string LiveConfigDirectory,
    string StateFilePath,
    string ProfilesRoot,
    string AppDataDirectory,
    string StatuslineTeePath,
    int ListenPort,
    TimeSpan RefreshLockWaitBound,
    string? ClaudeExecutable,
    string UserAgentProductToken,
    IReadOnlyDictionary<string, string> BrowserExecutables,
    bool SharedStore = false,
    RotationRole Role = RotationRole.Leader,
    string? Mailbox = null,
    IReadOnlyList<PeerConfiguration>? Peers = null,
    string? RemoteControlTask = null,
    IReadOnlyList<string>? LaneRepositories = null,
    LaneCatalogSource? LaneCatalog = null,
    IReadOnlyList<string>? ExtraTokenSecrets = null,
    ApiKeyAutoRotationConfiguration? ApiKeyAutoRotation = null,
    IReadOnlyList<string>? AdmittedSubscriptionTiers = null,
    IReadOnlyList<string>? AdmittedRateLimitTiers = null,
    MachineConfiguration? Machine = null,
    IReadOnlyList<RemotePeerConfiguration>? RemotePeers = null,
    ObservabilityOptions? Observability = null,
    CiAutomationOptions? CiAutomation = null,
    UiPreferencesOptions? Ui = null,
    IReadOnlyList<string>? TokenOnlyRolePrefixes = null,
    LocalAutomationOptions? LocalAutomation = null,
    string? LeaderInstanceFile = null,
    string? UsageStateDirectory = null)
{
    public ObservabilityOptions EffectiveObservability => Observability ?? ObservabilityOptions.Default;

    public CiAutomationOptions EffectiveCiAutomation => CiAutomation ?? CiAutomationOptions.Default;

    public LocalAutomationOptions EffectiveLocalAutomation => LocalAutomation ?? LocalAutomationOptions.Default;

    public UiPreferencesOptions EffectiveUi => Ui ?? UiPreferencesOptions.Default;
}

public sealed record ApiKeyAutoRotationConfiguration(
    bool Enabled = false,
    int PollIntervalMinutes = ApiKeyAutoRotationConfiguration.DefaultPollIntervalMinutes)
{
    public const int DefaultPollIntervalMinutes = 15;

    public const int MinPollIntervalMinutes = 5;

    public const int MaxPollIntervalMinutes = 1440;
}

public sealed record LaneCatalogSource(string Repository, string Path, string? Ref);
