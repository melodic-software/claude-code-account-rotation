using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.App.Tests.Hosting;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Tests;

internal sealed class AppFactory : WebApplicationFactory<Program>
{
    private const string GhUnavailable = "The test host has no GitHub CLI";

    private readonly bool _stateFileWatcher;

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
            ["claudeExecutable"] = Path.Combine(Root, "unavailable-claude"),
            ["tokenOnlyRolePrefixes"] = new JsonArray(),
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
        EditConfiguration(raw => raw["machine"] = new JsonObject
        {
            ["id"] = id.Value,
            ["label"] = label ?? id.Value,
            ["role"] = role.ToString().ToLowerInvariant(),
        });
    }

    public void EditConfiguration(Action<JsonObject> edit)
    {
        JsonObject raw = JsonNode.Parse(File.ReadAllText(ConfigPath))!.AsObject();
        edit(raw);
        File.WriteAllText(ConfigPath, raw.ToJsonString());
    }

    public Action<IServiceCollection>? Overrides { get; set; }

    public string Root { get; }

    public string LiveDirectory { get; }

    public string StateFilePath { get; }

    public string ProfilesRoot { get; }

    public string AppData { get; }

    public string ConfigPath { get; }

    public CannedCli Cli { get; } = new();

    public Quota.ScriptedLiveUsage LiveUsage { get; } = new();

    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero));

    public LoginChildScript LoginChild { get; } = new();

    public BrowserRecorder Browser { get; } = new();

    public FakeRemoteControlTask RemoteControl { get; } = new();

    public SetupTokenScript SetupToken { get; } = new();

    public RecordingSecretWriter Secrets { get; } = new();

    public RecordingVariableWriter Variables { get; } = new();

    public CannedBrowserProfiles BrowserProfiles { get; } = new();

    public LogSink Logs { get; } = new();

    public RecordingHandler Outbound { get; } = new();

    public Quota.RecordingDesktopNotifier Desktop { get; } = new();

    public Pacer Waits { get; } = new();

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

    public async Task MakeLiveAsync(string email, CancellationToken cancellationToken, string refreshToken = "refresh-live")
    {
        await CredentialFiles.WriteAsync(LiveDirectory, refreshToken, cancellationToken);
        await WriteStateFileAsync(email, cancellationToken);
        Cli.Email = email;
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

    public async Task<string> HeldProfileAsync(string email, HolderRecord holder, CancellationToken cancellationToken)
    {
        string folder = Path.Combine(ProfilesRoot, email);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "profile.json"), AccountJson(email).ToJsonString(), cancellationToken);
        await HolderRecordFile.WriteAsync(folder, holder, cancellationToken);
        return folder;
    }

    public HttpClient CreateMutatingClient()
    {
        HttpClient client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Claude-Code-Account-Rotation", "1");
        return client;
    }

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
        InitializeClient(client, Services);
    }

    internal static void PrepareEndpoints(IServiceProvider services) =>
        _ = services.GetRequiredService<EndpointDataSource>().Endpoints;

    internal static void InitializeClient(HttpClient client, IServiceProvider services)
    {
        PrepareEndpoints(services);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            services.GetRequiredService<InstanceLock>().Token);
    }

    internal static void ConfigureHostServices(IServiceCollection services, LogSink logs, bool stateFileWatcher)
    {
        services.RemoveAll<ILoggerProvider>();
        services.AddSingleton<ILoggerProvider>(logs);
        services.AddSingleton<ILoggerProvider, DiagnosticsRingLoggerProvider>();
        if (stateFileWatcher)
        {
            return;
        }

        foreach (ServiceDescriptor watcher in services.Where(static descriptor => descriptor.ServiceType == typeof(IHostedService) && descriptor.ImplementationType == typeof(StateFileWatcher)).ToList())
        {
            services.Remove(watcher);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ClaudeCodeAccountRotation:ConfigPath", ConfigPath);
        builder.ConfigureTestServices(services =>
        {
            ConfigureHostServices(services, Logs, _stateFileWatcher);
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(new UnavailableGhApiReader(GhUnavailable)));
            services.Replace(ServiceDescriptor.Singleton<IGhActionsRerunClient>(new UnavailableGhActionsRerunClient(GhUnavailable)));

            OutboundHandlerStub.Install(services, Outbound);
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock));
            services.Replace(ServiceDescriptor.Singleton<Func<TimeSpan, CancellationToken, Task>>(Waits.RecordAsync));
            services.Replace(ServiceDescriptor.Singleton<IDesktopNotifier>(Desktop));
            services.Replace(ServiceDescriptor.Singleton<PeerSyncDelay>(static (_, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken)));
            services.Replace(ServiceDescriptor.Singleton<IClaudeCliAuthStatus>(Cli));
            services.Replace(ServiceDescriptor.Singleton<ILiveUsageReader>(LiveUsage));
            services.Replace(ServiceDescriptor.Singleton<IClaudeCliLogout>(Cli));
            services.Replace(ServiceDescriptor.Singleton<IBrowserLauncher>(Browser));
            services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask>(RemoteControl));
            services.Replace(ServiceDescriptor.Singleton<IBrowserProfileReader>(BrowserProfiles));
            services.Replace(ServiceDescriptor.Singleton(provider => new ClaudeCliLoginSessionRunner(
                new LoginCommands(
                    LoginChild.Start,
                    provider.GetRequiredService<IClaudeCliAuthStatus>(),
                    provider.GetRequiredService<IClaudeCliLogout>(),
                    provider.GetRequiredService<SubscriptionTierPolicy>()),
                provider.GetRequiredService<LoginFolders>(),
                provider.GetRequiredService<CredentialMutationGate>(),
                Clock,
                provider.GetRequiredService<ILogger<ClaudeCliLoginSessionRunner>>())));
            services.Replace(ServiceDescriptor.Singleton<ILoginSessionRunner>(static provider => provider.GetRequiredService<ClaudeCliLoginSessionRunner>()));
            services.Replace(ServiceDescriptor.Singleton<ISessionFamilyLoginRunner>(static provider => provider.GetRequiredService<ClaudeCliLoginSessionRunner>()));
            services.Replace(ServiceDescriptor.Singleton<ICiSecretWriter>(Secrets));
            services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(Variables));
            services.Replace(ServiceDescriptor.Singleton<ICiTokenSessionRunner>(provider => new ClaudeCliSetupTokenRunner(
                SetupToken.Start,
                new CiTokenDelivery(
                    Secrets,
                    provider.GetRequiredService<RosterFile>(),
                    new StoredKeyAccess(
                        provider.GetRequiredService<ISecretStore>(),
                        provider.GetRequiredService<CredentialMutationGate>(),
                        provider.GetRequiredService<KeyCreditMarks>())),
                Clock,
                provider.GetRequiredService<ILogger<ClaudeCliSetupTokenRunner>>())));
            Overrides?.Invoke(services);
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await DeleteRootAsync();
    }

    private async Task DeleteRootAsync()
    {
        int attemptsLeft = 20;
        while (Directory.Exists(Root))
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception exception) when (attemptsLeft > 0 && exception is IOException or UnauthorizedAccessException)
            {
                attemptsLeft--;
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
        }
    }

    internal sealed class Pacer
    {
        private readonly ConcurrentQueue<TimeSpan> _requested = new();

        public IReadOnlyCollection<TimeSpan> Requested => _requested;

        public Action? DuringWait { get; set; }

        public Task RecordAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            _requested.Enqueue(delay);
            DuringWait?.Invoke();
            return cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;
        }
    }

    internal sealed class FakeRemoteControlTask : IRemoteControlTask
    {
        public string? Name => "claude-remote-control";

        public bool Running { get; set; }

        public string? RestartError { get; set; }

        public int Restarts { get; private set; }

        public TaskCompletionSource RestartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? HoldRestart { get; set; }

        public string? RunningError { get; set; }

        public Task<Result<bool, string>> IsRunningAsync(CancellationToken cancellationToken) =>
            Task.FromResult(RunningError is string error ? Result<bool, string>.Failure(error) : Result<bool, string>.Success(Running));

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

    internal sealed class CannedBrowserProfiles : IBrowserProfileReader
    {
        public List<BrowserProfile> Found { get; } = [];

        public Task<IReadOnlyList<BrowserProfile>> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BrowserProfile>>(Found);
    }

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

        public Dictionary<string, string?> EmailByDirectory { get; } =
            [with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];

        public string? SubscriptionType { get; set; } = "max";

        public string? ReadError { get; set; }

        public bool LoggedIn { get; set; } = true;

        public Exception? ReadFault { get; set; }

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
}
