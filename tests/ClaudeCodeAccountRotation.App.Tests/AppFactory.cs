using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.App.Tests.Hosting;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Tests;

/// <summary>
/// Hosts the app in-process over a temp layout (live directory, state file,
/// profiles root, app data) with the CLI port doubled, so no test ever touches
/// the machine's real Claude Code directories.
/// </summary>
internal sealed class AppFactory : WebApplicationFactory<Program>
{
    private readonly bool _stateFileWatcher;

    /// <param name="sharedStore">
    /// <c>store.shared</c>, off by default exactly as production is, so every
    /// test written before this key existed still exercises the behavior the
    /// operator's own build has.
    /// </param>
    /// <param name="profilesRoot">
    /// Where the store sits, for the one case that cannot use a root of its
    /// own: a leader and a follower hosted together share one store, and the
    /// mailbox both of them name is derived from this path.
    /// </param>
    /// <param name="peerStorePath">
    /// <c>peers[].storePathFromPeer</c> for a <c>wsl</c> entry, or null for no
    /// peers at all, which is the ordinary state.
    /// </param>
    /// <param name="stateFileWatcher">
    /// Runs <see cref="StateFileWatcher"/>, off by default: its startup pass
    /// takes the mutation gate about a second after the host starts, and a
    /// test that needs the gate free then is refused under load.
    /// </param>
    public AppFactory(bool sharedStore = false, string? profilesRoot = null, string? peerStorePath = null, bool stateFileWatcher = false)
    {
        _stateFileWatcher = stateFileWatcher;
        Root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        LiveDirectory = Path.Combine(Root, "live");
        StateFilePath = Path.Combine(Root, ".claude.json");
        ProfilesRoot = profilesRoot ?? Path.Combine(Root, "profiles");
        AppData = Path.Combine(Root, "appdata");
        Directory.CreateDirectory(LiveDirectory);
        Directory.CreateDirectory(ProfilesRoot);
        Directory.CreateDirectory(AppData);
        ConfigPath = Path.Combine(AppData, "config.json");
        JsonObject configuration = new()
        {
            ["liveConfigDirectory"] = LiveDirectory,
            ["stateFilePath"] = StateFilePath,
            ["profilesRoot"] = ProfilesRoot,
            ["appDataDirectory"] = AppData,
            ["refreshLockWaitSeconds"] = 0.3,
            ["claudeExecutable"] = null,
            ["store"] = new JsonObject { ["shared"] = sharedStore },
        };
        if (peerStorePath is not null)
        {
            configuration["peers"] = new JsonArray(new JsonObject
            {
                ["side"] = SideName.Wsl.Value,
                ["baseAddress"] = "http://127.0.0.1:1/",
                ["storePathFromPeer"] = peerStorePath,
            });
        }

        File.WriteAllText(ConfigPath, configuration.ToJsonString());
    }

    public void ConfigureMachine(
        Core.Fleet.MachineId id,
        string? label = null,
        Core.Fleet.MachineRole role = Core.Fleet.MachineRole.Peer)
    {
        JsonObject raw = JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();
        raw["machine"] = new JsonObject
        {
            ["id"] = id.Value,
            ["label"] = label ?? id.Value,
            ["role"] = role.ToString().ToLowerInvariant(),
        };
        File.WriteAllText(ConfigPath, raw.ToJsonString());
    }

    /// <summary>
    /// Services replaced after this factory's own, for the dependency a test
    /// must build from another host: the peer registry of a leader wired to a
    /// follower. Set before the first client, which is when the host is built.
    /// </summary>
    public Action<IServiceCollection>? Overrides { get; set; }

    public string Root { get; }

    public string LiveDirectory { get; }

    public string StateFilePath { get; }

    public string ProfilesRoot { get; }

    public string AppData { get; }

    public string ConfigPath { get; }

    public CannedCli Cli { get; } = new();

    public Quota.ScriptedLiveUsage LiveUsage { get; } = new();

    /// <summary>Moved by hand, so the ten-minute login expiry is asserted without a sleep.</summary>
    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero));

    /// <summary>The scripted <c>claude auth login</c> every login test drives.</summary>
    public LoginChildScript LoginChild { get; } = new();

    public BrowserRecorder Browser { get; } = new();

    /// <summary>The Remote Control task, doubled so no test reads or restarts this machine's own.</summary>
    public FakeRemoteControlTask RemoteControl { get; } = new();

    /// <summary>Active Claude Code session detector, doubled so tests never observe live host processes.</summary>
    public FakeActiveClaudeSessionDetector ActiveSessions { get; } = new();

    /// <summary>The scripted <c>claude setup-token</c> every CI token test drives.</summary>
    public SetupTokenScript SetupToken { get; } = new();

    /// <summary>What would have been handed to <c>gh secret set</c>.</summary>
    public RecordingSecretWriter Secrets { get; } = new();

    /// <summary>What would have been sent via PATCH to an organization variable: never the real gh.</summary>
    public RecordingVariableWriter Variables { get; } = new();

    /// <summary>
    /// What the machine's browsers are said to publish. Doubled like every other
    /// out-of-process port: the real reader would read this developer's own
    /// <c>Local State</c>, which is neither this machine's business to expose nor
    /// something a test can assert against.
    /// </summary>
    public CannedBrowserProfiles BrowserProfiles { get; } = new();

    /// <summary>Every log line the host wrote, so a test can assert what never reaches one.</summary>
    public LogSink Logs { get; } = new();

    /// <summary>
    /// The socket at the bottom of every outbound handler chain. Empty by
    /// default, so an unexpected outbound call throws rather than reaching the
    /// network or quietly answering: this is the assertion that no test in this
    /// repository talks to Anthropic. A test scripts it with
    /// <see cref="Adapters.RecordingHandler.Enqueue"/> after the host is built,
    /// and both named clients share the one queue, so a pass's token POST and its
    /// usage GET are recorded in the order they were actually sent.
    /// </summary>
    public RecordingHandler Outbound { get; } = new();

    /// <summary>Every desktop notification a usage alert raised; none reaches this machine's desktop.</summary>
    public Quota.RecordingDesktopNotifier Desktop { get; } = new();

    /// <summary>
    /// Every delay the refresh engine asked for, in order, and none of them
    /// taken. The engine paces itself with an injected delegate rather than
    /// <c>Task.Delay</c> precisely so this can exist: <see cref="TestClock"/>
    /// overrides only <c>GetUtcNow</c>, so a delay driven by the container's
    /// <see cref="TimeProvider"/> would really sleep and a pass over ten accounts
    /// would take ten seconds of wall clock per test.
    /// </summary>
    public Pacer Waits { get; } = new();

    /// <summary>
    /// The account block as the CLI writes it, with <c>profileFetchedAt</c> in
    /// epoch milliseconds only when a caller says when the login was made: a
    /// block written before the CLI carried that key has no such field, which is
    /// the state a card has to render as an unknown login age.
    /// </summary>
    public static JsonObject AccountJson(string email, DateTimeOffset? profileFetchedAt = null)
    {
        JsonObject account = new() { ["accountUuid"] = "uuid-" + email, ["emailAddress"] = email };
        if (profileFetchedAt is DateTimeOffset stamp)
        {
            account["profileFetchedAt"] = stamp.ToUnixTimeMilliseconds();
        }

        return account;
    }

    public async Task WriteStateFileAsync(string email, CancellationToken cancellationToken, DateTimeOffset? profileFetchedAt = null)
    {
        JsonObject state = new() { ["numStartups"] = 3, ["oauthAccount"] = AccountJson(email, profileFetchedAt) };
        await File.WriteAllTextAsync(StateFilePath, state.ToJsonString(), cancellationToken);
    }

    public async Task<string> ParkedProfileAsync(
        string email,
        string refreshToken,
        CancellationToken cancellationToken,
        DateTimeOffset? loginExpiresAt = null,
        DateTimeOffset? profileFetchedAt = null)
    {
        string folder = Path.Combine(ProfilesRoot, email);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(
            Path.Combine(folder, CredentialFiles.FileName),
            CredentialFiles.Shape(refreshToken, loginExpiresAt: loginExpiresAt).ToJsonString(),
            cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder, "profile.json"), AccountJson(email, profileFetchedAt).ToJsonString(), cancellationToken);
        return folder;
    }

    public HttpClient CreateMutatingClient()
    {
        HttpClient client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Claude-Code-Account-Rotation", "1");
        return client;
    }

    /// <summary>A client with the instance bearer removed, for a refusal.</summary>
    public HttpClient CreateAnonymousClient()
    {
        HttpClient client = CreateClient();
        client.DefaultRequestHeaders.Authorization = null;
        return client;
    }

    protected override void ConfigureClient(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            Services.GetRequiredService<InstanceLock>().Token);
    }

    internal static void RemoveStateFileWatcher(IServiceCollection services)
    {
        foreach (ServiceDescriptor watcher in services.Where(static descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(StateFileWatcher)).ToList())
        {
            services.Remove(watcher);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ClaudeCodeAccountRotation:ConfigPath", ConfigPath);
        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddProvider(Logs);
        });
        builder.ConfigureTestServices(services =>
        {
            if (!_stateFileWatcher)
            {
                RemoveStateFileWatcher(services);
            }

            OutboundHandlerStub.Install(services, Outbound);
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            services.Replace(ServiceDescriptor.Singleton<Func<TimeSpan, CancellationToken, Task>>(Waits.RecordAsync));
            services.Replace(ServiceDescriptor.Singleton<IDesktopNotifier>(Desktop));
            services.Replace(ServiceDescriptor.Singleton<UsageResetDelay>(static (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken)));
            services.Replace(ServiceDescriptor.Singleton<PeerSyncDelay>(static (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken)));
            services.Replace(ServiceDescriptor.Singleton<IClaudeCliAuthStatus>(Cli));
            services.Replace(ServiceDescriptor.Singleton<ILiveUsageReader>(LiveUsage));
            services.Replace(ServiceDescriptor.Singleton<IClaudeCliLogout>(Cli));
            services.Replace(ServiceDescriptor.Singleton<IBrowserLauncher>(Browser));
            services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask>(RemoteControl));
            services.Replace(ServiceDescriptor.Singleton<IActiveClaudeSessionDetector>(ActiveSessions));
            services.Replace(ServiceDescriptor.Singleton<IBrowserProfileReader>(BrowserProfiles));
            services.Replace(ServiceDescriptor.Singleton(provider => new ClaudeCliLoginSessionRunner(
                LoginChild.Start,
                provider.GetRequiredService<ProfileFolderStore>(),
                provider.GetRequiredService<ClaudeStateFile>(),
                provider.GetRequiredService<CredentialMutationGate>(),
                provider.GetRequiredService<IClaudeCliAuthStatus>(),
                provider.GetRequiredService<IClaudeCliLogout>(),
                Clock,
                provider.GetRequiredService<ILogger<ClaudeCliLoginSessionRunner>>(),
                provider.GetRequiredService<SubscriptionTierPolicy>(),
                provider.GetRequiredService<ICredentialPairStore>(),
                provider.GetRequiredService<SessionFamilyStore>())));
            services.Replace(ServiceDescriptor.Singleton<ILoginSessionRunner>(static provider => provider.GetRequiredService<ClaudeCliLoginSessionRunner>()));
            services.Replace(ServiceDescriptor.Singleton<ISessionFamilyLoginRunner>(static provider => provider.GetRequiredService<ClaudeCliLoginSessionRunner>()));
            services.Replace(ServiceDescriptor.Singleton<ICiSecretWriter>(Secrets));
            services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(Variables));
            services.Replace(ServiceDescriptor.Singleton<ICiTokenSessionRunner>(provider => new ClaudeCliSetupTokenRunner(
                SetupToken.Start,
                Secrets,
                provider.GetRequiredService<RosterFile>(),
                Clock,
                provider.GetRequiredService<ILogger<ClaudeCliSetupTokenRunner>>(),
                keys: provider.GetRequiredService<ISecretStore>(),
                gate: provider.GetRequiredService<CredentialMutationGate>(),
                marks: provider.GetRequiredService<KeyCreditMarks>())));
            Overrides?.Invoke(services);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }
    }

    /// <summary>The pacing delegate as a recorder: it answers at once and remembers what it was asked to wait.</summary>
    internal sealed class Pacer
    {
        private readonly ConcurrentQueue<TimeSpan> _requested = new();

        public IReadOnlyCollection<TimeSpan> Requested => _requested;

        /// <summary>Runs inside each wait, before it answers: where a test ends a pass mid-wait.</summary>
        public Action? DuringWait { get; set; }

        public Task RecordAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            _requested.Enqueue(delay);
            DuringWait?.Invoke();
            return cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
        }
    }

    /// <summary>A Remote Control task a test says is running or not, and whose restarts it counts.</summary>
    internal sealed class FakeRemoteControlTask : IRemoteControlTask
    {
        public string? Name => "claude-remote-control";

        public bool Running { get; set; }

        /// <summary>When set, every restart fails with this reason.</summary>
        public string? RestartError { get; set; }

        public int Restarts { get; private set; }

        /// <summary>Completed when a restart begins.</summary>
        public TaskCompletionSource RestartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, a restart waits for it before it answers.</summary>
        public TaskCompletionSource? HoldRestart { get; set; }

        /// <summary>When set, the state cannot be read and this is why.</summary>
        public string? RunningError { get; set; }

        public Task<Result<bool, string>> IsRunningAsync(CancellationToken cancellationToken) =>
            Task.FromResult(RunningError is string error ? Result<bool, string>.Failure(error) : Result<bool, string>.Success(Running));

        /// <summary>What the last restart was told about starting a stopped task.</summary>
        public bool? LastStartIfStopped { get; private set; }

        [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Test double intentionally awaits an externally triggered TaskCompletionSource to pause restart mid-flight.")]
        public async Task<Result<Unit, string>> RestartAsync(bool startIfStopped, CancellationToken cancellationToken)
        {
            Restarts++;
            LastStartIfStopped = startIfStopped;
            RestartEntered.TrySetResult();
            if (HoldRestart is TaskCompletionSource hold)
            {
                await hold.Task;
            }

            return RestartError is string error
                ? Result<Unit, string>.Failure(error)
                : Result<Unit, string>.Success(Unit.Value);
        }
    }

    /// <summary>Records what the login flow asked the browser to open, and with which profile.</summary>
    internal sealed class BrowserRecorder : IBrowserLauncher
    {
        public List<(BrowserFamily Browser, string? ProfileDirectory, Uri Url)> Launched { get; } = [];

        public string? Error { get; set; }

        public Result<Unit, string> Launch(BrowserFamily browser, string? profileDirectory, Uri signInUrl)
        {
            if (Error is string error)
            {
                return Result<Unit, string>.Failure(error);
            }

            Launched.Add((browser, profileDirectory, signInUrl));
            return Result<Unit, string>.Success(Unit.Value);
        }
    }

    /// <summary>The browser profiles a test says this machine publishes.</summary>
    internal sealed class CannedBrowserProfiles : IBrowserProfileReader
    {
        public List<BrowserProfile> Found { get; } = [];

        public Task<IReadOnlyList<BrowserProfile>> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserProfile>>(Found);
    }

    /// <summary>Collects every formatted log message the host writes.</summary>
    internal sealed class LogSink : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyCollection<string> Lines => _lines;

        public ILogger CreateLogger(string categoryName) => new Collector(_lines);

        public void Dispose() => GC.SuppressFinalize(this);

        private sealed class Collector(ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                ArgumentNullException.ThrowIfNull(formatter);
                lines.Enqueue(logLevel.ToString() + " " + formatter(state, exception) + " " + exception);
            }
        }
    }

    internal sealed class CannedCli : IClaudeCliAuthStatus, IClaudeCliLogout
    {
        public string? Email { get; set; }

        /// <summary>The address a folder's own login reports, for the folders that differ from <see cref="Email"/>.</summary>
        public Dictionary<string, string?> EmailByDirectory { get; } =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        /// <summary>What every folder reports; "max" is the only tier the roster admits.</summary>
        public string? SubscriptionType { get; set; } = "max";

        /// <summary>Set to make every status read fail, the way an unreadable or unparsable one does.</summary>
        public string? ReadError { get; set; }

        /// <summary>Set to false to make every status read report a folder with no login.</summary>
        public bool LoggedIn { get; set; } = true;

        /// <summary>Set to make every status read throw, the way a fault in the CLI adapter would.</summary>
        public Exception? ReadFault { get; set; }

        /// <summary>Every config directory <c>auth logout</c> was run under, in order.</summary>
        public List<string> LogoutCalls { get; } = [];

        public string? LogoutError { get; set; }

        public Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken)
        {
            if (ReadFault is Exception fault)
            {
                return Task.FromException<Result<ClaudeAuthStatus, string>>(fault);
            }

            if (ReadError is string error)
            {
                return Task.FromResult(Result<ClaudeAuthStatus, string>.Failure(error));
            }

            ClaudeAuthStatus status = LoggedIn
                ? new ClaudeAuthStatus(true, EmailFor(configDirectory), "claude.ai", "Personal", SubscriptionType, null)
                : new ClaudeAuthStatus(false, null, "none", null, null, null);
            return Task.FromResult(Result<ClaudeAuthStatus, string>.Success(status));
        }

        private string? EmailFor(string? configDirectory) =>
            configDirectory is not null && EmailByDirectory.TryGetValue(configDirectory, out string? email) ? email : Email;

        public Task<Result<Unit, string>> LogoutAsync(string configDirectory, CancellationToken cancellationToken)
        {
            LogoutCalls.Add(configDirectory);
            return Task.FromResult(LogoutError is string error
                ? Result<Unit, string>.Failure(error)
                : Result<Unit, string>.Success(Unit.Value));
        }
    }

    /// <summary>Configurable active Claude Code session detector for switch endpoint tests.</summary>
    internal sealed class FakeActiveClaudeSessionDetector : IActiveClaudeSessionDetector
    {
        public IReadOnlyList<ActiveClaudeSession> Sessions { get; set; } = [];

        public string? ProbeError { get; set; }

        public int DetectCalls { get; private set; }

        public Task<ActiveClaudeSessionsSnapshot> DetectAsync(CancellationToken cancellationToken)
        {
            DetectCalls++;
            return Task.FromResult(new ActiveClaudeSessionsSnapshot(Sessions, ProbeError));
        }
    }
}
