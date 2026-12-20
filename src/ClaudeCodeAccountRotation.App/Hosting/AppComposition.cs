using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Adapters.SecretStore;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Hosting;

/// <summary>
/// The composition root: configuration, validation, the single-instance lock,
/// every service with its explicit type, Kestrel on loopback, and the routes.
/// </summary>
internal static class AppComposition
{
    private const string ConfigPathSettingKey = "ClaudeCodeAccountRotation:ConfigPath";
    private const string ConfigFileName = "config.json";
    private static readonly TimeSpan _cliTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The host's simple console formatter prints no timestamp when
    /// <see cref="Microsoft.Extensions.Logging.Console.ConsoleFormatterOptions.TimestampFormat"/>
    /// is left null, which is its default. A trailing space keeps the stamp
    /// off the level word. UTC, so two machines do not have to share a zone
    /// before a line can be ordered.
    /// </summary>
    internal const string ConsoleTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";

    /// <summary>
    /// Selects the simple formatter and stamps every console line. Setting the
    /// formatter name is required: while it is null the provider copies the
    /// deprecated console options, whose timestamp is also null, over the
    /// simple formatter's own options.
    /// </summary>
    internal static void ConfigureConsoleTimestamp(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);
        logging.AddSimpleConsole(static options =>
        {
            options.TimestampFormat = ConsoleTimestampFormat;
            options.UseUtcTimestamp = true;
        });
    }

    public static string Version =>
        typeof(AppComposition).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AppComposition).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    /// <summary>
    /// Composes the host. False, not a failure, when <c>--open</c> found an
    /// instance already running, or started a detached leader, and opened its
    /// page instead: there is nothing to run in this process.
    /// </summary>
    public static async Task<Result<bool, string>> ComposeAsync(WebApplicationBuilder builder, StartupArguments arguments, IReadOnlyList<string> commandLine, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(commandLine);
        ConfigureConsoleTimestamp(builder.Logging);
        // Hosting diagnostics log each request's URL, query string included, at Information, so a key in a URL would be logged:
        // https://github.com/dotnet/aspnetcore/blob/main/src/Hosting/Hosting/src/Internal/HostingRequestStartingLog.cs
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

        ClaudeCodeAccountRotationConfiguration defaults = ConfigurationDefaults.ForCurrentUser();
        string configPath = arguments.ConfigPath
            ?? builder.Configuration[ConfigPathSettingKey]
            ?? Path.Combine(defaults.AppDataDirectory, ConfigFileName);
        string fullConfigPath = Path.GetFullPath(configPath);
        bool created = !File.Exists(fullConfigPath);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(configPath, defaults, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<bool, string>.Failure(loaded.Error);
        }

        if (created)
        {
            await Console.Out.WriteLineAsync("Created configuration at " + fullConfigPath, cancellationToken);
        }

        ClaudeCodeAccountRotationConfiguration configuration = arguments.Port is int port && port != 0
            ? loaded.Value with { ListenPort = port }
            : loaded.Value;
        Result<Unit, string> verdict = ConfigurationValidator.Validate(
            configuration,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ConfigurationValidator.VolumeOf,
            Environment.GetEnvironmentVariable);
        if (verdict.IsFailure)
        {
            return Result<bool, string>.Failure("configuration refused (" + configPath + "): " + verdict.Error);
        }

        if (arguments.ReadCiUsage)
        {
            using HttpClient client = new() { Timeout = CiUsageTrigger.ClientTimeout };
            Result<CiUsageReport, string> read = await CiUsageTrigger.PostAsync(client, configuration.Role, InstanceLock.ReadRunning(configuration.AppDataDirectory), arguments.AllAccounts, cancellationToken);
            if (read.IsFailure)
            {
                return Result<bool, string>.Failure(read.Error);
            }

            await Console.Out.WriteLineAsync(CiUsageTrigger.Format(read.Value, arguments.Emails, arguments.AllAccounts), cancellationToken);
            return Result<bool, string>.Success(false);
        }

        int bindPort = arguments.Port == 0 ? 0 : configuration.ListenPort;
        string listenUrl = Uri.UriSchemeHttp + "://" + IPAddress.Loopback + ":" + bindPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Result<InstanceLock, string> instance = InstanceLock.TryAcquire(configuration.AppDataDirectory, listenUrl);
        if (instance.IsFailure)
        {
            if (arguments.Open && InstanceLock.ReadRunning(configuration.AppDataDirectory) is var (runningUrl, runningToken))
            {
                OpenDashboard(runningUrl, runningToken);
                return Result<bool, string>.Success(false);
            }

            return Result<bool, string>.Failure(instance.Error);
        }

        if (DetachedLeader.Applies(arguments.Open, OperatingSystem.IsWindows(), configuration.Role))
        {
            instance.Value.Dispose();
            if (DetachedLeader.PortInUse(bindPort) is string busy)
            {
                return Result<bool, string>.Failure(busy);
            }

            Result<(string Url, string Token), string> leader = await DetachedLeader.StartAsync(
                ProcessLeaderChild.Start, commandLine, configuration.AppDataDirectory, DetachedLeader.ProbeAsync, DetachedLeader.StartBound, cancellationToken);
            if (leader.IsFailure)
            {
                return Result<bool, string>.Failure(leader.Error);
            }

            OpenDashboard(leader.Value.Url, leader.Value.Token);
            return Result<bool, string>.Success(false);
        }

        IServiceCollection services = builder.Services;
        InstanceLock acquired = instance.Value;
        services.AddSingleton(_ => acquired);
        services.AddSingleton(configuration);
        services.AddSingleton(SubscriptionTierPolicy.Create(configuration.AdmittedSubscriptionTiers, configuration.AdmittedRateLimitTiers).Value);
        services.AddSingleton(new LoopbackOrigins(configuration.ListenPort));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new SwitchOptions(
            configuration.LiveConfigDirectory,
            configuration.StateFilePath,
            configuration.ProfilesRoot,
            configuration.AppDataDirectory,
            configuration.RefreshLockWaitBound,
            MutationGateTimeout: TimeSpan.Zero,
            configuration.Mailbox,
            Environment.GetEnvironmentVariable(CrashInjection.EnvironmentVariableName),
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(CrashInjection.CorruptExportEnvironmentVariableName))));
        // The default 30 s shutdown timeout is below a gated refresh unit's ~30 s worst case:
        // https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/generic-host#shutdown-timeout
        services.Configure<Microsoft.Extensions.Hosting.HostOptions>(
            static options => options.ShutdownTimeout = TimeSpan.FromSeconds(45));
        if (configuration.Role == RotationRole.Follower)
        {
            ComposeFollower(services, configuration);
            ListenOn(builder, bindPort, meshEndpoint: null, meshCertificate: null);
            services.Configure<HostFilteringOptions>(static options => options.AllowedHosts = ["localhost", "127.0.0.1", "[::1]"]);
            return Result<bool, string>.Success(true);
        }

        services.AddSingleton(new ClaudeStateFile(configuration.StateFilePath));
        services.AddSingleton<CliLogoutMonitor>();
        services.AddSingleton(provider => new FileSystemCredentialPairStore(
            configuration.LiveConfigDirectory,
            configuration.ProfilesRoot,
            TimeProvider.System,
            cliLogout: provider.GetRequiredService<CliLogoutMonitor>()));
        services.AddSingleton<ICredentialPairStore>(static provider => provider.GetRequiredService<FileSystemCredentialPairStore>());
        services.AddSingleton(provider => new ProfileFolderStore(
            configuration.ProfilesRoot,
            provider.GetRequiredService<ILogger<ProfileFolderStore>>()));
        services.AddSingleton(new SessionFamilyStore(configuration.ProfilesRoot));
        services.AddSingleton(new RateLimitsTeeFileReader(configuration.StatuslineTeePath));
        services.AddSingleton(provider => new RosterFile(
            configuration.AppDataDirectory,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<RosterFile>>()));
        services.AddSingleton<IBrowserLauncher>(new ChromiumFamilyBrowserLauncher(configuration.BrowserExecutables));
        services.AddSingleton<IBrowserProfileReader>(new ChromiumLocalStateProfileReader());

        AddOutboundClients(services, AnthropicEndpoints.UserAgent(configuration.UserAgentProductToken, Version));
        services.AddSingleton(new SwitchJournal(configuration.AppDataDirectory));
        services.AddSingleton<CredentialMutationGate>();
        services.AddSingleton(provider => new SharedStoreSlots(
            configuration.ProfilesRoot,
            configuration.SharedStore || configuration.RemotePeers is { Count: > 0 },
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<ILoginSessionRunner>(),
            provider.GetRequiredService<ILogger<SharedStoreSlots>>())
        {
            LocalMachine = configuration.Machine?.Id,
        });
        services.AddSingleton(ManagedLoginPolicyReader.ForCurrentMachine());
        Result<ClaudeExecutable, string> cli = ClaudeExecutableLocator.Locate(
            configuration.ClaudeExecutable,
            Environment.GetEnvironmentVariable("PATH"),
            OperatingSystem.IsWindows(),
            Environment.SystemDirectory);
        AddCli(services, cli, configuration);
        AddLiveUsageReader(services, cli, configuration);
        LoginChildFactory loginChild = cli.IsSuccess
            ? ProcessLoginChild.Factory(cli.Value)
            : (_, _) => Result<ILoginChild, string>.Failure(cli.Error);
        services.AddSingleton(provider => new ClaudeCliLoginSessionRunner(
            loginChild,
            provider.GetRequiredService<ProfileFolderStore>(),
            provider.GetRequiredService<ClaudeStateFile>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<IClaudeCliAuthStatus>(),
            provider.GetRequiredService<IClaudeCliLogout>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<ClaudeCliLoginSessionRunner>>(),
            provider.GetRequiredService<SubscriptionTierPolicy>(),
            provider.GetRequiredService<ICredentialPairStore>(),
            provider.GetRequiredService<SessionFamilyStore>()));
        services.AddSingleton<ILoginSessionRunner>(static provider => provider.GetRequiredService<ClaudeCliLoginSessionRunner>());
        services.AddSingleton<ISessionFamilyLoginRunner>(static provider => provider.GetRequiredService<ClaudeCliLoginSessionRunner>());
        LoginChildFactory setupTokenChild = cli.IsSuccess
            ? PseudoTerminalChild.Factory(cli.Value)
            : (_, _) => Result<ILoginChild, string>.Failure(cli.Error);
        Result<string, string> gh = GhSecretWriter.Locate(Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows());
        AddGhWriters(services, gh);
        services.AddSingleton<IGhApiReader>(gh.IsSuccess
            ? new GhApiReader(gh.Value, TimeSpan.FromSeconds(60))
            : new UnavailableGhApiReader(gh.Error));
        services.AddSingleton<LaneCatalogStore>();
        services.AddSingleton<KeyCreditMarks>();
        services.AddSingleton<AssignJobs>();
        services.AddSingleton<ApiKeyAutoRotationStateFile>();
        services.AddSingleton<ApiKeyAutoRotationCoordinator>();
        services.AddSingleton<ICiTokenSessionRunner>(provider => new ClaudeCliSetupTokenRunner(
            setupTokenChild,
            provider.GetRequiredService<ICiSecretWriter>(),
            provider.GetRequiredService<RosterFile>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<ClaudeCliSetupTokenRunner>>(),
            keys: provider.GetRequiredService<ISecretStore>(),
            gate: provider.GetRequiredService<CredentialMutationGate>(),
            gateTimeout: provider.GetRequiredService<SwitchOptions>().MutationGateTimeout,
            marks: provider.GetRequiredService<KeyCreditMarks>()));
        ISecretStore secretStore;
        if (OperatingSystem.IsWindows())
        {
            secretStore = new WindowsCredentialStore();
        }
        else
        {
            secretStore = OperatingSystem.IsLinux()
                ? LibsecretStore.ForCurrentProcess()
                : new UnavailableSecretStore("this platform has no OS secret store this tool supports");
        }

        services.AddSingleton<ISecretStore>(secretStore);
        services.AddSingleton(provider => new LiveOwnerRecord(
            configuration.AppDataDirectory,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<LiveOwnerRecord>>()));
        services.AddSingleton<LiveDirectorySwitch>();
        services.AddSingleton<IStaleIdentityRepair>(static provider => provider.GetRequiredService<LiveDirectorySwitch>());
        services.AddSingleton<IRemoteControlTask>(provider => OperatingSystem.IsWindows() && configuration.RemoteControlTask is string remoteControlTask
            ? new ScheduledTaskRemoteControl(
                remoteControlTask,
                ScheduledTaskRemoteControl.WindowsRunner(Path.Combine(Environment.SystemDirectory, "schtasks.exe")),
                ScheduledTaskRemoteControl.WindowsPowerShell(Environment.SystemDirectory),
                ScheduledTaskRemoteControl.WindowsProcessLister(ScheduledTaskRemoteControl.WindowsPowerShell(Environment.SystemDirectory)),
                ScheduledTaskRemoteControl.KillRecordedAsync,
                TimeProvider.System,
                ScheduledTaskRemoteControl.StopBound,
                TimeSpan.FromMilliseconds(500),
                provider.GetRequiredService<ILogger<ScheduledTaskRemoteControl>>())
            : new NoRemoteControlTask());
        services.AddSingleton<RemoteControlRestartLock>();
        ComposePeers(services, configuration);
        services.AddSingleton(new WslSwitchJournal(configuration.AppDataDirectory));
        services.AddSingleton(new RemoteSwitchJournal(configuration.AppDataDirectory));
        services.AddSingleton<WslSwitch>();
        Result<PeerKeyMaterial, string> peerKeyCheck = ComposeRemotePeerServices(services, configuration);
        if (peerKeyCheck.IsFailure)
        {
            return Result<bool, string>.Failure(peerKeyCheck.Error);
        }
        services.AddSingleton<DashboardState>();
        services.AddSingleton<DashboardAssembler>();
        AddRefresh(services);
        services.AddHostedService<InstanceLockHolder>();
        services.AddSingleton(static provider => new StartupReconciliationCoordinators(
            provider.GetRequiredService<LiveDirectorySwitch>(),
            provider.GetRequiredService<WslSwitch>(),
            provider.GetRequiredService<RemotePeerSwitch>(),
            provider.GetRequiredService<PeerV2ImportHandler>()));
        services.AddSingleton(static provider => new StartupReconciliationServices(
            provider.GetRequiredService<SessionFamilyStore>(),
            provider.GetRequiredService<RecoveryFiles>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<SwitchOptions>(),
            provider.GetRequiredService<UsageSnapshotCache>(),
            provider.GetRequiredService<QuotaState>()));
        services.AddHostedService<StartupReconciliation>();
        services.AddSingleton(static provider => new SideSupervisor(
            provider.GetRequiredService<PeerRegistry>(),
            Version,
            provider.GetRequiredService<ILogger<SideSupervisor>>(),
            provider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        services.AddHostedService(static provider => provider.GetRequiredService<SideSupervisor>());
        services.AddHostedService<StateFileWatcher>();
        services.AddSingleton<QuotaRefreshWorker>();
        services.AddHostedService(static provider => provider.GetRequiredService<QuotaRefreshWorker>());
        services.AddSingleton<ScheduleDelay>(static (interval, cancellationToken) => Task.Delay(interval, cancellationToken));
        services.AddSingleton<CiRoleWaitDelay>(static (ceiling, cancellationToken) => Task.Delay(ceiling, cancellationToken));
        services.AddHostedService<CiUsageSchedule>();
        services.AddSingleton<UsageResetDelay>(static (wait, cancellationToken) => Task.Delay(wait, cancellationToken));
        services.AddHostedService<UsageResetSchedule>();
        services.AddSingleton<ApiKeyAutoRotationDelay>(static (interval, cancellationToken) => Task.Delay(interval, cancellationToken));
        services.AddHostedService<ApiKeyAutoRotationSchedule>();
        services.AddHealthChecks();

        MeshListenEndpoint? meshEndpoint = null;
        X509Certificate2? meshCertificate = null;
        if (configuration.Machine?.MeshListenAddress is string meshListen)
        {
            Result<MeshListenEndpoint, string> parsedMesh = MeshListenEndpoint.Parse(meshListen);
            if (parsedMesh.IsFailure)
            {
                return Result<bool, string>.Failure(parsedMesh.Error);
            }

            meshEndpoint = parsedMesh.Value;
            X509Certificate2 ownedCert = peerKeyCheck.Value.CreateSelfSignedTlsCertificate(
                meshEndpoint.Address,
                meshEndpoint.Host,
                TimeProvider.System.GetUtcNow());
            services.AddSingleton(_ => ownedCert);
            meshCertificate = ownedCert;
        }

        ListenOn(builder, bindPort, meshEndpoint, meshCertificate);
        IReadOnlyList<string> allowedHosts = MeshListenEndpoint.BuildAllowedHosts(configuration);
        services.Configure<HostFilteringOptions>(options => options.AllowedHosts = [.. allowedHosts]);
        return Result<bool, string>.Success(true);
    }

    /// <summary>
    /// Prints the dashboard URL once Kestrel has bound, and opens it in the
    /// default browser only when <paramref name="open"/> is set.
    /// Port 0 has no number until then; the instance file is rewritten with
    /// the address that was actually taken.
    /// </summary>
    public static void AnnounceDashboard(WebApplication app, bool open)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            string? url = LoopbackDashboardUrl(app);
            if (url is null)
            {
                return;
            }

            if (Uri.TryCreate(url, UriKind.Absolute, out Uri? bound) && bound.Port > 0)
            {
                app.Services.GetRequiredService<LoopbackOrigins>().UseBoundPort(bound.Port);
            }

            InstanceLock instanceLock = app.Services.GetRequiredService<InstanceLock>();
            instanceLock.PublishListenUrl(url);
            Console.Out.WriteLine("Dashboard: " + url);
            Console.Out.WriteLine("Instance file: " + instanceLock.UrlFilePath);
            if (open)
            {
                OpenDashboard(url, instanceLock.Token);
            }
        });
    }

    /// <summary>
    /// Opens the page in the default browser with the token in the fragment,
    /// which the browser never sends and the page removes once read.
    /// </summary>
    private static void OpenDashboard(string url, string token)
    {
        try
        {
            using var browser = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(url + "/#t=" + Uri.EscapeDataString(token)) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            Console.Error.WriteLine("Could not open a browser (" + exception.GetType().Name + "); visit " + url);
        }
    }

    public static void MapRoutes(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseMiddleware<LoopbackHostMiddleware>();
        app.UseMiddleware<LoopbackTokenMiddleware>();

        app.MapHealthChecks("/healthz");

        if (app.Services.GetRequiredService<ClaudeCodeAccountRotationConfiguration>().Role == RotationRole.Follower)
        {
            ImportEndpoints.Map(app);
            ShutdownEndpoints.Map(app);
            return;
        }

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new EmbeddedFileProvider(typeof(AppComposition).Assembly, "ClaudeCodeAccountRotation.App.wwwroot"),
        });
        DashboardEndpoints.Map(app);
        SwitchEndpoints.Map(app);
        SideEndpoints.Map(app);
        RosterEndpoints.Map(app);
        RefreshEndpoints.Map(app);
        LoginEndpoints.Map(app);
        SessionFamilyEndpoints.Map(app);
        CiTokenEndpoints.Map(app);
        ApiKeyEndpoints.Map(app);
        AssignEndpoints.Map(app);
        ConsolePageEndpoints.Map(app);
        RoleEndpoints.Map(app);
        KeyCreditEndpoints.Map(app);
        OldCredentialEndpoints.Map(app);
        ShutdownEndpoints.Map(app);
        ShutdownEndpoints.MapStop(app);
        PeerV2Endpoints.Map(app);
        EdgeProxyEndpoints.Map(app);
    }

    /// <summary>
    /// Loopback first, plus an optional non-wildcard mesh listener when
    /// <c>machine.meshListenAddress</c> is configured. Port 0 is a dynamic bind,
    /// which <c>ListenLocalhost</c> refuses, so that launch takes one IPv4
    /// loopback socket and the printed URL is its port.
    /// </summary>
    private static void ListenOn(
        WebApplicationBuilder builder,
        int port,
        MeshListenEndpoint? meshEndpoint,
        X509Certificate2? meshCertificate)
    {
        builder.WebHost.ConfigureKestrel(kestrel =>
            MeshListenEndpoint.ConfigureKestrelListeners(kestrel, port, meshEndpoint, meshCertificate));
    }

    private static string? LoopbackDashboardUrl(WebApplication app)
    {
        IServer server = app.Services.GetRequiredService<IServer>();
        IServerAddressesFeature? addresses = server.Features.Get<IServerAddressesFeature>();
        return addresses is null ? null : LoopbackDashboardUrl(addresses.Addresses);
    }

    /// <summary>
    /// The IPv4 loopback address among the bound ones. <c>ListenLocalhost</c>
    /// reports <c>http://localhost:&lt;port&gt;</c>, which is read as 127.0.0.1.
    /// </summary>
    internal static string? LoopbackDashboardUrl(IEnumerable<string> addresses)
    {
        foreach (string address in addresses)
        {
            if (address.StartsWith("http://127.0.0.1:", StringComparison.Ordinal))
            {
                return address;
            }

            if (address.StartsWith("http://localhost:", StringComparison.Ordinal))
            {
                return "http://127.0.0.1:" + address["http://localhost:".Length..];
            }
        }

        return null;
    }

    /// <summary>
    /// The other sides of this machine, from <c>peers[]</c>. An empty list
    /// registers an empty registry: the coordinator resolves, refuses every
    /// side as offline, and the page shows no side — which is this lane's
    /// whole rollback.
    /// </summary>
    private static void ComposePeers(IServiceCollection services, ClaudeCodeAccountRotationConfiguration configuration)
    {
        foreach (PeerConfiguration peer in configuration.Peers ?? [])
        {
            Directory.CreateDirectory(FileSystemCredentialPairStore.MailboxPath(configuration.ProfilesRoot, peer.Side));
            services.AddHttpClient(PeerClientName(peer.Side), client =>
            {
                client.BaseAddress = peer.BaseAddress;
                client.Timeout = WslSwitch.ImportTimeout + TimeSpan.FromSeconds(30);
            }).AddHttpMessageHandler(provider => new FollowerLoopbackTokenHandler(
                new WslFollowerInstanceTokenSource(peer),
                provider.GetRequiredService<ILogger<FollowerLoopbackTokenHandler>>()));
        }

        services.AddSingleton(provider => new PeerRegistry(
        [
            .. (configuration.Peers ?? []).Select(peer => new Peer(
                new HttpPeerRotationInstance(
                    peer.Side,
                    provider.GetRequiredService<IHttpClientFactory>().CreateClient(PeerClientName(peer.Side))),
                peer.Launch is null
                    ? null
                    : new WslDistributionPeerHost(peer.Side, peer.Launch, Version, provider.GetRequiredService<ILogger<WslDistributionPeerHost>>()),
                peer.StorePathFromPeer)),
        ]));
    }

    private static string PeerClientName(SideName side) => "peer-" + side.Value;

    private static string RemotePeerClientName(Core.Fleet.MachineId machine) => "remote-peer-" + machine.Value;

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership of PeerKeyMaterial is transferred to the DI container via AddSingleton factory registration.")]
    private static Result<PeerKeyMaterial, string> ComposeRemotePeerServices(IServiceCollection services, ClaudeCodeAccountRotationConfiguration configuration)
    {
        bool fleetMode = configuration.RemotePeers is { Count: > 0 }
            || configuration.Machine is { Role: not Core.Fleet.MachineRole.Standalone };
        Result<PeerKeyMaterial, string> loadedKeys = PeerKeyStore.LoadOrCreate(configuration.AppDataDirectory);
        PeerKeyMaterial ownedKeys;
        if (loadedKeys.IsFailure)
        {
            if (fleetMode)
            {
                return Result<PeerKeyMaterial, string>.Failure(
                    "peer identity key could not be loaded (" + PeerKeyStore.KeyPath(configuration.AppDataDirectory) + "): " + loadedKeys.Error);
            }

            ownedKeys = PeerKeyMaterial.Generate();
        }
        else
        {
            ownedKeys = loadedKeys.Value;
        }

        services.AddSingleton(_ => ownedKeys);

        RemotePeerRegistry remoteRegistry = new(configuration.RemotePeers);
        services.AddSingleton(remoteRegistry);
        services.AddSingleton<IPeerCrypto>(static provider => new EcdsaEcdhPeerCrypto(
            provider.GetRequiredService<PeerKeyMaterial>(),
            provider.GetRequiredService<RemotePeerRegistry>().PinnedBundles()));
        services.AddSingleton<PeerNonceReplayCache>();
        services.AddSingleton<PeerRequestAuthenticator>();
        foreach (Core.Fleet.RemotePeerConfiguration peer in configuration.RemotePeers ?? [])
        {
            Result<PeerPublicKeyBundle, string> parsedBundle = PeerPublicKeyBundle.ParsePinned(peer.Endpoint.PinnedPublicKey);
            if (parsedBundle.IsSuccess)
            {
                byte[] expectedSigningSpki = Convert.FromBase64String(parsedBundle.Value.SigningSpkiBase64);
                services.AddHttpClient(RemotePeerClientName(peer.Machine))
                    .ConfigurePrimaryHttpMessageHandler(() => DirectMeshHttpsTransport.CreatePrimaryHandler(expectedSigningSpki));
            }
        }

        services.AddHttpClient(nameof(DirectMeshHttpsTransport))
            .ConfigurePrimaryHttpMessageHandler(static () => OutboundPrimaryHandler.Create());
        services.AddSingleton<IPeerTransport>(static provider => new DirectMeshHttpsTransport(
            provider.GetRequiredService<IPeerCrypto>(),
            machine =>
            {
                IHttpClientFactory factory = provider.GetRequiredService<IHttpClientFactory>();
                RemotePeerRegistry registry = provider.GetRequiredService<RemotePeerRegistry>();
                return registry.ForMachine(machine) is not null
                    ? factory.CreateClient(RemotePeerClientName(machine))
                    : factory.CreateClient(nameof(DirectMeshHttpsTransport));
            },
            provider.GetRequiredService<RemotePeerRegistry>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(static provider => new PeerV2ImportStorage(
            provider.GetRequiredService<SwitchOptions>(),
            provider.GetRequiredService<ClaudeStateFile>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<PeerRegistry>())
        {
            PolicyReader = provider.GetRequiredService<ManagedLoginPolicyReader>(),
        });
        services.AddSingleton<PeerV2ImportHandler>();
        services.AddSingleton(static provider => new RemotePeerSwitchStorage(
            provider.GetRequiredService<FileSystemCredentialPairStore>(),
            provider.GetRequiredService<ProfileFolderStore>(),
            provider.GetRequiredService<RemoteSwitchJournal>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<SwitchOptions>())
        {
            Logins = provider.GetRequiredService<ILoginSessionRunner>(),
        });
        services.AddSingleton<RemotePeerSwitch>();
        services.AddSingleton(new FleetSnapshotCache(configuration.AppDataDirectory));
        services.AddSingleton(static provider => new TravelReserveStorage(
            provider.GetRequiredService<FileSystemCredentialPairStore>(),
            provider.GetRequiredService<ProfileFolderStore>(),
            provider.GetRequiredService<ClaudeStateFile>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<SwitchOptions>())
        {
            Logins = provider.GetRequiredService<ILoginSessionRunner>(),
            Recovery = provider.GetRequiredService<RecoveryFiles>(),
            Quota = provider.GetService<QuotaState>(),
        });
        services.AddSingleton<TravelReserveCoordinator>();
        services.AddHostedService<TravelReserveStartupReconciler>();
        services.AddSingleton<FleetEdgeProxyService>();
        services.AddSingleton(static provider => new PeerDrainCoordinator(
            provider.GetRequiredService<CredentialMutationGate>(),
            async ct => await provider.GetRequiredService<SwitchJournal>().ReadOpenAsync(ct) is not null
                || await provider.GetRequiredService<WslSwitchJournal>().ReadOpenAsync(ct) is not null
                || await provider.GetRequiredService<RemoteSwitchJournal>().ReadOpenAsync(ct) is not null
                || provider.GetRequiredService<PeerV2ImportHandler>().HasPendingWork,
            provider.GetRequiredService<AssignJobs>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IHostApplicationLifetime>()));
        return Result<PeerKeyMaterial, string>.Success(ownedKeys);
    }

    /// <summary>
    /// The follower's container: a live directory, a journal, and the staged
    /// import. No profiles root, no roster, no login runner, no refresh engine,
    /// no browser — the WSL side holds one live pair and takes another when the
    /// leader hands it one.
    /// </summary>
    private static void ComposeFollower(IServiceCollection services, ClaudeCodeAccountRotationConfiguration configuration)
    {
        services.AddSingleton(new ClaudeStateFile(configuration.StateFilePath));
        services.AddSingleton<CredentialMutationGate>();
        services.AddSingleton(new RateLimitsTeeFileReader(configuration.StatuslineTeePath));
        AddUsageClient(services, AnthropicEndpoints.UserAgent(configuration.UserAgentProductToken, Version));
        AddLiveUsageReader(
            services,
            ClaudeExecutableLocator.Locate(configuration.ClaudeExecutable, Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows(), Environment.SystemDirectory),
            configuration);
        services.AddSingleton(new ImportJournal(configuration.AppDataDirectory));
        services.AddSingleton(provider => new StagedImportCredentialPairStore(
            configuration.LiveConfigDirectory,
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new ImportReconciler(
            provider.GetRequiredService<SwitchOptions>(),
            provider.GetRequiredService<StagedImportCredentialPairStore>(),
            provider.GetRequiredService<ImportJournal>(),
            provider.GetRequiredService<ClaudeStateFile>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<ImportReconciler>>()));
        services.AddSingleton(provider => new FollowerImport(
            provider.GetRequiredService<SwitchOptions>(),
            provider.GetRequiredService<StagedImportCredentialPairStore>(),
            provider.GetRequiredService<ImportJournal>(),
            provider.GetRequiredService<ImportReconciler>(),
            provider.GetRequiredService<ClaudeStateFile>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<FollowerImport>>()));
        services.AddSingleton<IStaleIdentityRepair>(static provider => provider.GetRequiredService<FollowerImport>());
        services.AddHostedService<InstanceLockHolder>();
        services.AddHostedService<StateFileWatcher>();
        services.AddHostedService(static provider => new FollowerUpgradeWatcher(
            Environment.GetEnvironmentVariable(FollowerUpgrade.LeaderVersionVariable),
            Environment.ProcessPath,
            Version,
            FollowerUpgradeWatcher.ReadInstalledVersionAsync,
            cancellationToken => FollowerUpgradeWatcher.TryExitAsync(
                provider.GetRequiredService<CredentialMutationGate>(),
                provider.GetRequiredService<ImportJournal>(),
                provider.GetRequiredService<IHostApplicationLifetime>(),
                cancellationToken),
            TimeSpan.FromSeconds(15),
            provider.GetRequiredService<ILogger<FollowerUpgradeWatcher>>()));
        services.AddHealthChecks();
    }

    /// <summary>
    /// The outbound calls the tool ever makes, on demand or from the scheduled
    /// usage reads (<see cref="CiUsageSchedule"/>, <see cref="UsageResetSchedule"/>),
    /// each through the factory so no captive HttpClient outlives DNS.
    /// The factory's logging handler names every header at Trace and redacts
    /// every value unless told otherwise, which is what keeps a bearer token out
    /// of a log file. Naming headers to redact would *narrow* that default, so
    /// this deliberately names none. Each client gets its own primary handler
    /// from <see cref="OutboundPrimaryHandler"/>, which refuses redirects so a
    /// 307 or 308 cannot replay a refresh-token POST. Registered here rather
    /// than inline so a test exercises the same wiring the app runs.
    /// </summary>
    internal static void AddOutboundClients(IServiceCollection services, string userAgent)
    {
        AddUsageClient(services, userAgent);
        services.AddHttpClient(nameof(ClaudeOAuthTokenRefreshClient))
            .ConfigurePrimaryHttpMessageHandler(static () => OutboundPrimaryHandler.Create())
            .AddTypedClient<ITokenRefreshClient>((http, provider) => new ClaudeOAuthTokenRefreshClient(http, userAgent, provider.GetRequiredService<TimeProvider>()));
        services.AddHttpClient(nameof(AnthropicAdminKeysClient))
            .ConfigurePrimaryHttpMessageHandler(static () => OutboundPrimaryHandler.Create())
            .AddTypedClient<IAdminApiKeysClient>(http => new AnthropicAdminKeysClient(http, userAgent));
    }

    /// <summary>
    /// The usage client alone, which is all the follower registers: it reads
    /// usage when the leader asks, with its own live access token, and has no
    /// token client to refresh anything with.
    /// </summary>
    internal static void AddUsageClient(IServiceCollection services, string userAgent)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(nameof(AnthropicUsageEndpointClient))
            .ConfigurePrimaryHttpMessageHandler(static () => OutboundPrimaryHandler.Create())
            .AddTypedClient<IUsageEndpointClient>((http, provider) => new AnthropicUsageEndpointClient(http, userAgent, provider.GetRequiredService<TimeProvider>()));
    }

    /// <summary>
    /// The refresh engine and everything it needs that is not already registered.
    /// <para>
    /// Two of these are delegates rather than the services themselves. The typed
    /// clients are transient (a singleton capturing one would hold a handler past
    /// its rotation), so the engine resolves a fresh one per call through a
    /// factory. The pacing delegate exists because <c>TestClock</c> overrides only
    /// <c>GetUtcNow</c>: a <c>Task.Delay</c> driven by a <see cref="TimeProvider"/>
    /// would really sleep in a test, so production hands the engine the real delay
    /// and a test hands it a recorder.
    /// </para>
    /// </summary>
    private static void AddRefresh(IServiceCollection services)
    {
        services.AddSingleton<QuotaState>();
        services.AddSingleton<UsageSnapshotCache>();
        services.AddSingleton<RecoveryFiles>();
        services.AddSingleton<OldCredentialFiles>();
        services.AddSingleton(provider => new RefreshBudget(provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<Func<IUsageEndpointClient>>(static provider => provider.GetRequiredService<IUsageEndpointClient>);
        services.AddSingleton<Func<ITokenRefreshClient>>(static provider => provider.GetRequiredService<ITokenRefreshClient>);
        services.AddSingleton<Func<TimeSpan, CancellationToken, Task>>(static provider =>
        {
            TimeProvider timeProvider = provider.GetRequiredService<TimeProvider>();
            return (delay, cancellationToken) => Task.Delay(delay, timeProvider, cancellationToken);
        });
        services.AddSingleton<IDesktopNotifier>(static _ => DesktopNotifier());
        services.AddSingleton(static provider => new UsageAlertNotifier(
            provider.GetRequiredService<ClaudeCodeAccountRotationConfiguration>().AppDataDirectory,
            provider.GetRequiredService<IDesktopNotifier>(),
            provider.GetRequiredService<ILogger<UsageAlertNotifier>>()));
        services.AddSingleton<QuotaRefresh>();
    }

    /// <summary>A toast on Windows, <c>notify-send</c> where it is on PATH, else none: the alert still shows on the page.</summary>
    private static IDesktopNotifier DesktopNotifier()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsToastNotifier(ScheduledTaskRemoteControl.WindowsPowerShell(Environment.SystemDirectory));
        }

        return NotifySendNotifier.Locate(Environment.GetEnvironmentVariable("PATH")) is string notifySend
            ? new NotifySendNotifier(ScheduledTaskRemoteControl.WindowsRunner(notifySend))
            : new UnavailableDesktopNotifier("no notify-send on PATH");
    }

    /// <summary>
    /// The one CLI process adapter, registered under both of the ports it serves.
    /// Through the container rather than by hand, because the adapter needs a
    /// logger: what a failing child printed goes there and never into the
    /// failure string the page renders.
    /// </summary>
    private static void AddCli(IServiceCollection services, Result<ClaudeExecutable, string> located, ClaudeCodeAccountRotationConfiguration configuration)
    {
        if (located.IsFailure)
        {
            UnavailableClaudeCli unavailable = new(located.Error);
            services.AddSingleton<IClaudeCliAuthStatus>(unavailable);
            services.AddSingleton<IClaudeCliLogout>(unavailable);
            return;
        }

        ClaudeExecutable executable = located.Value;
        services.AddSingleton(provider => new ClaudeCliProcessAuthStatus(
            executable,
            ClaudeCliUsageReader.ConfigDirectoryFor(
                configuration.LiveConfigDirectory,
                configuration.StateFilePath,
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            _cliTimeout,
            provider.GetRequiredService<ILogger<ClaudeCliProcessAuthStatus>>()));
        services.AddSingleton<IClaudeCliAuthStatus>(static provider => provider.GetRequiredService<ClaudeCliProcessAuthStatus>());
        services.AddSingleton<IClaudeCliLogout>(static provider => provider.GetRequiredService<ClaudeCliProcessAuthStatus>());
    }

    /// <summary>
    /// The live account's usage read through the CLI, on either side, under
    /// this side's own live directory and from a folder of the tool's own. With
    /// no CLI it reports why, and every live read goes to the usage endpoint.
    /// </summary>
    private static void AddLiveUsageReader(IServiceCollection services, Result<ClaudeExecutable, string> located, ClaudeCodeAccountRotationConfiguration configuration)
    {
        if (located.IsFailure)
        {
            services.AddSingleton<ILiveUsageReader>(new UnavailableLiveUsageReader(located.Error));
            return;
        }

        ClaudeExecutable executable = located.Value;
        services.AddSingleton<ILiveUsageReader>(provider => new ClaudeCliUsageReader(
            executable,
            configuration.LiveConfigDirectory,
            configuration.StateFilePath,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Path.Combine(configuration.AppDataDirectory, "cli-usage"),
            ClaudeCliUsageReader.Bound,
            provider.GetRequiredService<TimeProvider>()));
    }

    private sealed class UnavailableLiveUsageReader(string reason) : ILiveUsageReader
    {
        public Task<Result<LiveUsageAnswer, string>> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result<LiveUsageAnswer, string>.Failure(reason));
    }

    /// <summary>Stands in when no CLI could be resolved: every call reports why.</summary>
    private sealed class UnavailableClaudeCli(string reason) : IClaudeCliAuthStatus, IClaudeCliLogout
    {
        public Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(Result<ClaudeAuthStatus, string>.Failure(reason));

        public Task<Result<Unit, string>> LogoutAsync(string configDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Failure(reason));
    }

    /// <summary>
    /// The two gh writers: CI secret sets and the kill-switch toggle (a PATCH
    /// of an existing organization variable's value). Both pass one gate, so
    /// every gh write runs one at a time, at least a second apart, on the wall clock.
    /// </summary>
    internal static void AddGhWriters(IServiceCollection services, Result<string, string> gh)
    {
        services.AddSingleton(_ => new GhWriteGate(TimeProvider.System));
        services.AddSingleton<ICiSecretWriter>(provider => gh.IsSuccess
            ? new GhSecretWriter(gh.Value, TimeSpan.FromSeconds(60), provider.GetRequiredService<GhWriteGate>())
            : new UnavailableCiSecretWriter(gh.Error));
        services.AddSingleton<IGhVariableWriter>(provider => gh.IsSuccess
            ? new GhVariableWriter(gh.Value, TimeSpan.FromSeconds(60), provider.GetRequiredService<GhWriteGate>())
            : new UnavailableGhVariableWriter(gh.Error));
    }
}
