using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

internal sealed class RefreshHarness : IDisposable
{
    private readonly PeerRegistry? _peers;

    public RefreshHarness(bool sharedStore = false, Core.Peers.IPeerRotationInstance? side = null, TimeSpan? gateWait = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        LiveDirectory = Path.Combine(Root, "live");
        StateFilePath = Path.Combine(Root, ".claude.json");
        ProfilesRoot = Path.Combine(Root, "profiles");
        AppData = Path.Combine(Root, "appdata");
        Directory.CreateDirectory(LiveDirectory);
        Directory.CreateDirectory(ProfilesRoot);
        Directory.CreateDirectory(AppData);

        SwitchOptions options = new(LiveDirectory, StateFilePath, ProfilesRoot, AppData, TimeSpan.FromSeconds(2), MutationGateTimeout: TimeSpan.Zero);
        Store = new FaultyPairStore(new FileSystemCredentialPairStore(LiveDirectory, ProfilesRoot, TimeProvider.System));
        Profiles = new ProfileFolderStore(ProfilesRoot, NullLogger<ProfileFolderStore>.Instance);
        Roster = new RosterFile(AppData);
        ClaudeStateFile stateFile = new(StateFilePath);
        Recovery = new RecoveryFiles(options.AppDataDirectory, new ParkedCredentials(Store, Profiles), State, RecoveryLog, Clock);
        Slots = new SharedStoreSlots(ProfilesRoot, sharedStore, Gate, Logins, NullLogger<SharedStoreSlots>.Instance);
        AccountFiles files = new(Profiles, stateFile, Slots, Recovery);
        ManagedLoginPolicyReader policy = new(Path.Combine(Root, "managed-settings.json"), static () => null, static () => null);
        Executor = new LiveDirectorySwitch(
            Store,
            files,
            new SwitchGuards(Gate, Logins, policy, State, options, Clock),
            new SwitchJournal(AppData),
            new CannedIdentity(),
            NullLogger<LiveDirectorySwitch>.Instance);
        Budget = new RefreshBudget(Clock);
        Cache = new UsageSnapshotCache(options);
        _peers = side is null ? null : new PeerRegistry([new Peer(side, null, ProfilesRoot)]);
        FleetHolderReader holders = new(
            ConfigurationDefaults.ForUser(Root, AppData, null),
            stateFile,
            NullLogger<FleetHolderReader>.Instance,
            localPeers: _peers);
        Engine = new QuotaRefresh(
            Store,
            files,
            new RefreshCalls(() => Usage, () => Tokens, Waits.RecordAsync, Clock, LiveUsage),
            new RefreshRecords(Roster, State, Cache, Budget, holders),
            new RefreshGate(Gate, Logins, Executor, Wait: gateWait ?? TimeSpan.FromMilliseconds(50)),
            new RefreshPeers(_peers),
            RefreshLog);
    }

    public string Root { get; }

    public string LiveDirectory { get; }

    public string StateFilePath { get; }

    public string ProfilesRoot { get; }

    public string AppData { get; }

    public SharedStoreSlots Slots { get; }

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero));

    public ScriptedUsage Usage { get; } = new();

    public ScriptedLiveUsage LiveUsage { get; } = new();

    public ScriptedTokens Tokens { get; } = new();

    public ScriptedLogins Logins { get; } = new();

    public AppFactory.Pacer Waits { get; } = new();

    public CredentialMutationGate Gate { get; } = new();

    public RosterFile Roster { get; }

    public QuotaState State { get; } = new();

    public FaultyPairStore Store { get; }

    public ProfileFolderStore Profiles { get; }

    public RecoveryFiles Recovery { get; }

    public LiveDirectorySwitch Executor { get; }

    public RefreshBudget Budget { get; }

    public UsageSnapshotCache Cache { get; }

    public QuotaRefresh Engine { get; }

    public RecordingLogger<QuotaRefresh> RefreshLog { get; } = new();

    public RecordingLogger<RecoveryFiles> RecoveryLog { get; } = new();

    public DateTimeOffset Expired => Clock.GetUtcNow() - TimeSpan.FromHours(1);

    public DateTimeOffset Valid => Clock.GetUtcNow() + TimeSpan.FromHours(1);

    public static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    public string FolderFor(string email) => Path.Combine(ProfilesRoot, email);

    public async Task<string> ParkAsync(
        string email,
        string refreshToken,
        DateTimeOffset accessTokenExpiresAt,
        CancellationToken cancellationToken,
        DateTimeOffset? loginExpiresAt = null)
    {
        string folder = FolderFor(email);
        Directory.CreateDirectory(folder);
        JsonObject shape = CredentialFiles.Shape(refreshToken, accessTokenExpiresAt, loginExpiresAt ?? Clock.GetUtcNow().AddDays(28));

        await File.WriteAllTextAsync(
            Path.Combine(folder, CredentialFiles.FileName),
            shape.ToJsonString(),
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(folder, "profile.json"),
            AppFactory.AccountJson(email).ToJsonString(),
            cancellationToken);
        return folder;
    }

    public Task PauseAsync(string email, CancellationToken cancellationToken) =>
        Roster.UpdateAsync(roster => roster.With(new RosterEntry(Email(email), null, null, null, Paused: true, null)), cancellationToken);

    public Task AddToRosterAsync(string email, CancellationToken cancellationToken) =>
        Roster.UpdateAsync(roster => roster.With(new RosterEntry(Email(email), null, null, null, Paused: false, null)), cancellationToken);

    public Task WriteLiveIdentityAsync(string email, CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(
            StateFilePath,
            new JsonObject { ["numStartups"] = 3, ["oauthAccount"] = AppFactory.AccountJson(email) }.ToJsonString(),
            cancellationToken);

    public Task WriteLivePairAsync(string refreshToken, DateTimeOffset accessTokenExpiresAt, CancellationToken cancellationToken) =>
        File.WriteAllTextAsync(
            Path.Combine(LiveDirectory, CredentialFiles.FileName),
            CredentialFiles.Shape(refreshToken, accessTokenExpiresAt, Clock.GetUtcNow().AddDays(28)).ToJsonString(),
            cancellationToken);

    public static async Task<JsonObject> ParkedOAuthAsync(string folder, CancellationToken cancellationToken) =>
        JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, CredentialFiles.FileName), cancellationToken))!
            .AsObject()["claudeAiOauth"]!
            .AsObject();

    public static async Task<string> ParkedRefreshTokenAsync(string folder, CancellationToken cancellationToken) =>
        (await ParkedOAuthAsync(folder, cancellationToken))["refreshToken"]!.GetValue<string>();

    public RefreshOutcome? OutcomeFor(string email) => State.OutcomeFor(Email(email));

    public void Dispose()
    {
        _peers?.Dispose();
        Roster.Dispose();
        Gate.Dispose();
        Cache.Dispose();
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }

        Usage.Unscripted.ShouldBeFalse("the pass made a usage read this test did not script");
        Tokens.Unscripted.ShouldBeFalse("the pass made a token refresh this test did not script");
    }
}
