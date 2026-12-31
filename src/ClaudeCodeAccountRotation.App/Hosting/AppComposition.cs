using System.Net;
using System.Security.Cryptography.X509Certificates;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Adapters.SecretStore;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal static class AppComposition
{
    private const string ConfigPathSettingKey = "ClaudeCodeAccountRotation:ConfigPath";
    private const string ConfigFileName = "config.json";
    private static readonly TimeSpan _cliTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _ghTimeout = TimeSpan.FromMinutes(1);

    internal const string ConsoleTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";

    internal static void ConfigureConsoleTimestamp(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);
        logging.AddSimpleConsole(static options =>
        {
            options.TimestampFormat = ConsoleTimestampFormat;
            options.UseUtcTimestamp = true;
        });
    }

    public static string Version => AppVersion.Current;

    public static async Task<Result<bool, string>> ComposeAsync(WebApplicationBuilder builder, StartupArguments arguments, IReadOnlyList<string> commandLine, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(commandLine);
        ConfigureConsoleTimestamp(builder.Logging);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        // Hosting diagnostics log each request's URL, query string included, at Information, so a key in a URL would be logged:
        // https://github.com/dotnet/aspnetcore/blob/main/src/Hosting/Hosting/src/Internal/HostingRequestStartingLog.cs
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);

        Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string> loaded =
            await LoadConfigurationAsync(builder, arguments, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<bool, string>.Failure(loaded.Error);
        }

        (ClaudeCodeAccountRotationConfiguration configuration, string configPath, SandboxRuntime? sandboxRuntime) = loaded.Value;
        if (await ObservabilityComposition.TryHandleCliSubcommandAsync(arguments, configuration, cancellationToken))
        {
            return Result<bool, string>.Success(false);
        }

        if (arguments.ReadCiUsage)
        {
            return await ReadCiUsageAsync(arguments, configuration, cancellationToken);
        }

        Result<bool, string> needsSandboxMarker = SandboxRootLacksMarker(sandboxRuntime);
        if (needsSandboxMarker.IsFailure)
        {
            return needsSandboxMarker;
        }

        int bindPort = arguments.Port == 0 || (arguments.IsSandbox && arguments.Port is null) ? 0 : configuration.ListenPort;
        string listenUrl = Uri.UriSchemeHttp + "://" + IPAddress.Loopback + ":" + bindPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Result<InstanceLock, string> instance = InstanceLock.TryAcquire(configuration.AppDataDirectory, listenUrl);
        if (instance.IsFailure)
        {
            return OpenRunningInstance(arguments, configuration) ? Result<bool, string>.Success(false) : Result<bool, string>.Failure(instance.Error);
        }

        if (sandboxRuntime is not null && needsSandboxMarker.Value)
        {
            SandboxComposition.WriteSandboxMarker(sandboxRuntime.Options.RootDirectory);
        }

        if (DetachedLeader.Applies(arguments.Open, OperatingSystem.IsWindows(), configuration.Role))
        {
            instance.Value.Dispose();
            return await StartDetachedLeaderAsync(configuration, commandLine, bindPort, cancellationToken);
        }

        if (sandboxRuntime is not null)
        {
            await SandboxComposition.SeedSandboxFilesAsync(
                configuration,
                sandboxRuntime.Scenario,
                sandboxRuntime.Options.RealConfigPath,
                cancellationToken);
        }

        AddSharedServices(builder.Services, configuration, instance.Value);
        if (configuration.Role == RotationRole.Follower)
        {
            ObservabilityComposition.ComposeObservability(builder, configuration, isFollower: true, isSandbox: sandboxRuntime is not null);
            ComposeFollower(builder.Services, configuration);
            ListenOn(builder, bindPort, meshEndpoint: null, meshCertificate: null);
            builder.Services.Configure<HostFilteringOptions>(static options => options.AllowedHosts = ["localhost", "127.0.0.1", "[::1]"]);
            return Result<bool, string>.Success(true);
        }

        return ComposeLeader(builder, configuration, configPath, bindPort, sandboxRuntime);
    }

    private static Result<bool, string> SandboxRootLacksMarker(SandboxRuntime? sandbox)
    {
        if (sandbox is null)
        {
            return Result<bool, string>.Success(false);
        }

        Result<Unit, string> rootCheck = SandboxComposition.ValidateSandboxRootForSeeding(
            sandbox.Options.RootDirectory,
            sandbox.Options.RealConfigPath);
        return rootCheck.IsFailure
            ? Result<bool, string>.Failure(rootCheck.Error)
            : Result<bool, string>.Success(!File.Exists(Path.Combine(sandbox.Options.RootDirectory, SandboxComposition.MarkerFileName)));
    }

    private static async Task<Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>> LoadConfigurationAsync(
        WebApplicationBuilder builder,
        StartupArguments arguments,
        CancellationToken cancellationToken)
    {
        if (arguments.IsSandbox)
        {
            string? explicitConfigPath = arguments.ConfigPath ?? builder.Configuration[ConfigPathSettingKey];
            return await LoadSandboxConfigurationAsync(arguments, explicitConfigPath, cancellationToken);
        }

        ClaudeCodeAccountRotationConfiguration defaults = ConfigurationDefaults.ForCurrentUser();
        string configPath = arguments.ConfigPath
            ?? builder.Configuration[ConfigPathSettingKey]
            ?? Path.Combine(defaults.AppDataDirectory, ConfigFileName);
        string fullConfigPath = Path.GetFullPath(configPath);
        bool created = !File.Exists(fullConfigPath);

        List<string> configNotices = [];
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(
            configPath,
            defaults,
            cancellationToken,
            configNotices.Add);
        if (loaded.IsFailure)
        {
            return Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>.Failure(loaded.Error);
        }

        if (created)
        {
            await Console.Error.WriteLineAsync("Created configuration at " + fullConfigPath, cancellationToken);
        }

        foreach (string notice in configNotices)
        {
            await Console.Error.WriteLineAsync(notice, cancellationToken);
        }

        ClaudeCodeAccountRotationConfiguration configuration = arguments.Port is int port && port != 0
            ? loaded.Value with { ListenPort = port }
            : loaded.Value;
        Result<Unit, string> verdict = ConfigurationValidator.Validate(
            configuration,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ConfigurationValidator.VolumeOf,
            Environment.GetEnvironmentVariable);
        return verdict.IsFailure
            ? Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>.Failure("configuration refused (" + configPath + "): " + verdict.Error)
            : Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>.Success((configuration, fullConfigPath, null));
    }

    private static async Task<Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>> LoadSandboxConfigurationAsync(
        StartupArguments arguments,
        string? explicitConfigPath,
        CancellationToken cancellationToken)
    {
        Result<SandboxOptions, string> sbOpts = SandboxOptions.FromArguments(arguments, explicitConfigPath);
        if (sbOpts.IsFailure)
        {
            return Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>.Failure(sbOpts.Error);
        }

        Result<SandboxScenario, string> sbScenario = sbOpts.Value.ScenarioPath is string scenarioPath
            ? await SandboxScenario.LoadFromFileAsync(scenarioPath, cancellationToken)
            : Result<SandboxScenario, string>.Success(SandboxScenario.CreateDefault());
        if (sbScenario.IsFailure)
        {
            return Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>.Failure(sbScenario.Error);
        }

        Result<ClaudeCodeAccountRotationConfiguration, string> sbConfig = SandboxOptions.TryBuildConfiguration(
            sbOpts.Value.RootDirectory,
            sbOpts.Value.RequestedPort,
            sbScenario.Value,
            sbOpts.Value.RealConfigPath);
        if (sbConfig.IsFailure)
        {
            return Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>.Failure(sbConfig.Error);
        }

        string fullConfigPath = Path.Combine(sbConfig.Value.AppDataDirectory, ConfigFileName);
        SandboxRuntime sandboxRuntime = new(sbOpts.Value, sbConfig.Value, sbScenario.Value);
        return Result<(ClaudeCodeAccountRotationConfiguration Configuration, string Path, SandboxRuntime? Sandbox), string>.Success((sbConfig.Value, fullConfigPath, sandboxRuntime));
    }

    private static async Task<Result<bool, string>> ReadCiUsageAsync(
        StartupArguments arguments,
        ClaudeCodeAccountRotationConfiguration configuration,
        CancellationToken cancellationToken)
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

    private static bool OpenRunningInstance(StartupArguments arguments, ClaudeCodeAccountRotationConfiguration configuration)
    {
        if (!arguments.Open || InstanceLock.ReadRunning(configuration.AppDataDirectory) is not var (url, token))
        {
            return false;
        }

        OpenDashboard(url, token);
        return true;
    }

    private static async Task<Result<bool, string>> StartDetachedLeaderAsync(
        ClaudeCodeAccountRotationConfiguration configuration,
        IReadOnlyList<string> commandLine,
        int bindPort,
        CancellationToken cancellationToken)
    {
        if (DetachedLeader.PortInUse(bindPort) is string busy)
        {
            return Result<bool, string>.Failure(busy);
        }

        Result<(string Url, string Token), string> leader = await DetachedLeader.StartAsync(
            new LeaderProcess(ProcessLeaderChild.Start, DetachedLeader.ProbeAsync), commandLine, configuration.AppDataDirectory, DetachedLeader.StartBound, cancellationToken);
        if (leader.IsFailure)
        {
            return Result<bool, string>.Failure(leader.Error);
        }

        OpenDashboard(leader.Value.Url, leader.Value.Token);
        return Result<bool, string>.Success(false);
    }

    private static void AddSharedServices(IServiceCollection services, ClaudeCodeAccountRotationConfiguration configuration, InstanceLock instance)
    {
        SecurityHeadersStartupFilter.AddFirst(services);
        services.AddSingleton(_ => instance);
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
    }

    private static Result<bool, string> ComposeLeader(
        WebApplicationBuilder builder,
        ClaudeCodeAccountRotationConfiguration configuration,
        string fullConfigPath,
        int bindPort,
        SandboxRuntime? sandboxRuntime)
    {
        IServiceCollection services = builder.Services;
        ObservabilityComposition.ComposeObservability(builder, configuration, isFollower: false, isSandbox: sandboxRuntime is not null);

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
        services.AddSingleton(provider => ConfigurationDefaults.CreateTeeReader(
            configuration,
            provider.GetRequiredService<ILogger<RateLimitsTeeFileReader>>()));
        services.AddSingleton<PeerSyncTrigger>();
        services.AddSingleton(provider =>
        {
            RosterFile rosterFile = new(
                configuration.AppDataDirectory,
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<RosterFile>>(),
                configuration.Machine?.Id,
                provider.GetRequiredService<PeerSyncTrigger>());
            if (provider.GetService<AppEventBus>() is AppEventBus eventBus)
            {
                rosterFile.AttachEventBus(eventBus);
            }

            return rosterFile;
        });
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
        Result<ClaudeExecutable, string> cli = LocateCli(configuration);
        AddCli(services, cli, configuration);
        AddLiveUsageReader(services, cli, configuration);
        LoginChildFactory loginChild = cli.IsSuccess
            ? ProcessLoginChild.Factory(cli.Value)
            : (_, _) => Result<ILoginChild, string>.Failure(cli.Error);
        services.AddSingleton<LoginFolders>();
        services.AddSingleton(provider => new ClaudeCliLoginSessionRunner(
            new LoginCommands(
                loginChild,
                provider.GetRequiredService<IClaudeCliAuthStatus>(),
                provider.GetRequiredService<IClaudeCliLogout>(),
                provider.GetRequiredService<SubscriptionTierPolicy>()),
            provider.GetRequiredService<LoginFolders>(),
            provider.GetRequiredService<CredentialMutationGate>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<ClaudeCliLoginSessionRunner>>()));
        services.AddSingleton<ILoginSessionRunner>(static provider => provider.GetRequiredService<ClaudeCliLoginSessionRunner>());
        services.AddSingleton<ISessionFamilyLoginRunner>(static provider => provider.GetRequiredService<ClaudeCliLoginSessionRunner>());
        LoginChildFactory setupTokenChild = cli.IsSuccess
            ? PseudoTerminalChild.Factory(cli.Value)
            : (_, _) => Result<ILoginChild, string>.Failure(cli.Error);
        Lazy<Result<string, string>> gh = new(static () =>
            GhSecretWriter.Locate(Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows()));
        AddGhWriters(services, gh);
        services.AddSingleton(_ => gh.Value.Match<IGhApiReader>(
            static path => new GhApiReader(path, _ghTimeout),
            static reason => new UnavailableGhApiReader(reason)));
        services.AddSingleton<LaneCatalogStore>();
        services.AddSingleton<KeyCreditMarks>();
        services.AddSingleton<AssignJobs>();
        services.AddSingleton<IAssignAdmissionGate>(static provider => provider.GetRequiredService<AssignJobs>());
        services.AddSingleton(provider => new ApiKeyAutoRotationStateFile(provider.GetRequiredService<SwitchOptions>().AppDataDirectory));
        services.AddSingleton<CiSecretServices>();
        services.AddSingleton<ApiKeyAutoRotationSettings>();
        services.AddSingleton<ApiKeyAutoRotationMarks>();
        services.AddSingleton<ApiKeyAutoRotator>();
        services.AddSingleton<ICiTokenSessionRunner>(provider => new ClaudeCliSetupTokenRunner(
            setupTokenChild,
            new CiTokenDelivery(
                provider.GetRequiredService<ICiSecretWriter>(),
                provider.GetRequiredService<RosterFile>(),
                new StoredKeyAccess(
                    provider.GetRequiredService<ISecretStore>(),
                    provider.GetRequiredService<CredentialMutationGate>(),
                    provider.GetRequiredService<KeyCreditMarks>(),
                    provider.GetRequiredService<SwitchOptions>().MutationGateTimeout)),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<ClaudeCliSetupTokenRunner>>()));
        services.AddSingleton(PlatformSecretStore());
        services.AddSingleton(provider => new LiveOwnerRecord(
            configuration.AppDataDirectory,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<LiveOwnerRecord>>()));
        services.AddSingleton<AccountFiles>();
        services.AddSingleton<SwitchGuards>();
        services.AddSingleton<LiveDirectorySwitch>();
        services.AddSingleton<IStaleIdentityRepair>(static provider => provider.GetRequiredService<LiveDirectorySwitch>());
        services.AddSingleton<IRemoteControlTask>(provider => OperatingSystem.IsWindows() && configuration.RemoteControlTask is string remoteControlTask
            ? new ScheduledTaskRemoteControl(
                remoteControlTask,
                new ScheduledTaskTools(
                    ScheduledTaskRemoteControl.WindowsRunner(Path.Combine(Environment.SystemDirectory, "schtasks.exe")),
                    ScheduledTaskRemoteControl.WindowsPowerShell(Environment.SystemDirectory),
                    ScheduledTaskRemoteControl.WindowsProcessLister(ScheduledTaskRemoteControl.WindowsPowerShell(Environment.SystemDirectory)),
                    ScheduledTaskRemoteControl.KillRecordedAsync),
                TimeProvider.System,
                new ScheduledTaskStopWait(ScheduledTaskRemoteControl.StopBound, TimeSpan.FromMilliseconds(500)),
                provider.GetRequiredService<ILogger<ScheduledTaskRemoteControl>>())
            : new NoRemoteControlTask());
        services.AddSingleton<RemoteControlRestartLock>();
        ComposePeers(services, configuration);
        services.AddSingleton(new WslSwitchJournal(configuration.AppDataDirectory));
        services.AddSingleton(new RemoteSwitchJournal(configuration.AppDataDirectory));
        services.AddSingleton<WslSwitchJournals>();
        services.AddSingleton<WslHandOffServices>();
        services.AddSingleton<WslSwitch>();
        services.AddSingleton<DetachedWorkDrain>();
        services.AddSingleton(provider =>
        {
            WslReconciliationScheduler scheduler = new(
                provider.GetRequiredService<WslSwitch>(),
                banner => provider.GetRequiredService<DashboardState>().Publish(current => current with { HandOffBanner = banner }),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<WslReconciliationScheduler>>());
            provider.GetRequiredService<DetachedWorkDrain>().Add(scheduler.StopAsync);
            return scheduler;
        });
        Result<PeerKeyMaterial?, string> peerKeyCheck = FleetComposition.ComposeRemotePeerServices(services, configuration, fullConfigPath);
        if (peerKeyCheck.IsFailure)
        {
            return Result<bool, string>.Failure(peerKeyCheck.Error);
        }

        ObservabilityComposition.ComposeLeaderAutomationAndFailover(services, configuration, gh, _ghTimeout, isSandbox: sandboxRuntime is not null);
        services.AddSingleton<DashboardState>();
        services.AddSingleton<DashboardFigures>();
        services.AddSingleton<DashboardSwitches>();
        services.AddSingleton<DashboardFleet>();
        services.AddSingleton<DashboardAssembler>();
        AddRefresh(services);
        services.AddHostedService<InstanceLockHolder>();
        services.AddSingleton<StartupReconciliationCoordinators>();
        services.AddSingleton<StartupReconciliationServices>();
        // Hosted services start in registration order, so SideSupervisor starts after StartupReconciliation has run:
        // https://learn.microsoft.com/aspnet/core/fundamentals/host/hosted-services#ihostedservice-interface
        services.AddHostedService<StartupReconciliation>();
        services.AddSingleton(static provider => new SideSupervisor(
            provider.GetRequiredService<PeerRegistry>(),
            Version,
            provider.GetRequiredService<ILogger<SideSupervisor>>(),
            provider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        services.AddHostedService(static provider => provider.GetRequiredService<SideSupervisor>());
        services.AddHostedService(static provider => provider.GetRequiredService<DetachedWorkDrain>());
        services.AddHostedService<StateFileWatcher>();
        services.AddSingleton<QuotaRefreshWorker>();
        services.AddSingleton<RefreshAccountTrigger>(static provider =>
        {
            QuotaRefreshWorker worker = provider.GetRequiredService<QuotaRefreshWorker>();
            return email => worker.TryStart(RefreshRequest.One(email));
        });
        services.AddHostedService(static provider => provider.GetRequiredService<QuotaRefreshWorker>());
        services.AddSingleton<StatuslineCarryover>(static provider =>
        {
            DashboardState state = provider.GetRequiredService<DashboardState>();
            return snapshot => state.Read().PreSwitchWindows?.StillCarriedBy(snapshot) == true;
        });
        services.AddHostedService<RateLimitsTeeWatcher>();
        services.AddSingleton<ActiveUsageRefreshDelay>(static (interval, cancellationToken) => Task.Delay(interval, cancellationToken));
        services.AddHostedService<ActiveUsageRefreshLoop>();
        services.AddSingleton<CiRoleWaitDelay>(static (ceiling, cancellationToken) => Task.Delay(ceiling, cancellationToken));
        services.AddSingleton<ApiKeyAutoRotationDelay>(static (interval, cancellationToken) => Task.Delay(interval, cancellationToken));
        services.AddHostedService<ApiKeyAutoRotationSchedule>();

        if (sandboxRuntime is not null)
        {
            SandboxComposition.ApplySandboxServices(services, sandboxRuntime);
        }

        Result<Unit, string> listening = ListenOnConfigured(builder, bindPort, configuration.Machine?.MeshListenAddress, peerKeyCheck.Value);
        if (listening.IsFailure)
        {
            return Result<bool, string>.Failure(listening.Error);
        }

        IReadOnlyList<string> allowedHosts = MeshListenEndpoint.BuildAllowedHosts(configuration);
        services.Configure<HostFilteringOptions>(options => options.AllowedHosts = [.. allowedHosts]);
        return Result<bool, string>.Success(true);
    }

    private static ISecretStore PlatformSecretStore()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsCredentialStore();
        }

        return OperatingSystem.IsLinux()
            ? LibsecretStore.ForCurrentProcess()
            : new UnavailableSecretStore("this platform has no OS secret store this tool supports");
    }

    private static Result<Unit, string> ListenOnConfigured(
        WebApplicationBuilder builder,
        int port,
        string? meshListenAddress,
        PeerKeyMaterial? peerKeys)
    {
        if (meshListenAddress is null)
        {
            ListenOn(builder, port, meshEndpoint: null, meshCertificate: null);
            return Result<Unit, string>.Success(Unit.Value);
        }

        Result<MeshListenEndpoint, string> mesh = MeshListenEndpoint.Parse(meshListenAddress);
        if (mesh.IsFailure)
        {
            return Result<Unit, string>.Failure(mesh.Error);
        }

        ArgumentNullException.ThrowIfNull(peerKeys);
        X509Certificate2 certificate = peerKeys.CreateSelfSignedTlsCertificate(
            mesh.Value.Address,
            mesh.Value.Host,
            TimeProvider.System.GetUtcNow());
        builder.Services.AddSingleton(_ => certificate);
        ListenOn(builder, port, mesh.Value, certificate);
        return Result<Unit, string>.Success(Unit.Value);
    }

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
        app.UseMiddleware<LoopbackHostMiddleware>();
        app.UseMiddleware<LoopbackTokenMiddleware>();
        app.UseMiddleware<RequestTelemetryMiddleware>();
        app.UseMiddleware<RosterUnreadableMiddleware>();

        bool isFollower = app.Services.GetRequiredService<ClaudeCodeAccountRotationConfiguration>().Role == RotationRole.Follower;
        ObservabilityComposition.MapHealthAndAutomationRoutes(app, isFollower);

        if (isFollower)
        {
            ImportEndpoints.Map(app);
            ShutdownEndpoints.Map(app);
            return;
        }

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new EmbeddedFileProvider(typeof(AppComposition).Assembly, "ClaudeCodeAccountRotation.App.wwwroot"),
            OnPrepareResponse = static context =>
            {
                if (string.Equals(context.File.Name, "index.html", StringComparison.OrdinalIgnoreCase))
                {
                    context.Context.Response.Headers.CacheControl = "no-cache";
                }
            },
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
        FleetManagementEndpoints.Map(app);
        PeerV2Endpoints.Map(app);

        if (app.Services.GetService<SandboxRuntime>() is SandboxRuntime sandboxRuntime)
        {
            SandboxEndpoints.Map(app.MapGroup("/api"), sandboxRuntime);
        }
    }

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

    private static Result<ClaudeExecutable, string> LocateCli(ClaudeCodeAccountRotationConfiguration configuration) =>
        ClaudeExecutableLocator.Locate(
            configuration.ClaudeExecutable,
            Environment.GetEnvironmentVariable("PATH"),
            OperatingSystem.IsWindows(),
            Environment.SystemDirectory);

    private static void ComposeFollower(IServiceCollection services, ClaudeCodeAccountRotationConfiguration configuration)
    {
        services.AddSingleton(new ClaudeStateFile(configuration.StateFilePath));
        services.AddSingleton<CredentialMutationGate>();
        services.AddSingleton(provider => ConfigurationDefaults.CreateTeeReader(
            configuration,
            provider.GetRequiredService<ILogger<RateLimitsTeeFileReader>>()));
        services.AddHttpClient("leader-statusline-push", static client => client.Timeout = TimeSpan.FromSeconds(5));
        services.AddSingleton(provider => new FollowerStatuslinePusher(
            () => provider.GetRequiredService<IHttpClientFactory>().CreateClient("leader-statusline-push"),
            () => InstanceLock.ReadLeader(configuration, Environment.GetEnvironmentVariable),
            FollowerStatuslinePusher.ResolveSideName(configuration),
            provider.GetRequiredService<ILogger<FollowerStatuslinePusher>>()));
        services.AddHostedService(static provider => new RateLimitsTeeWatcher(
            provider.GetRequiredService<RateLimitsTeeFileReader>(),
            provider.GetRequiredService<FollowerStatuslinePusher>().PushAsync,
            provider.GetRequiredService<ILogger<RateLimitsTeeWatcher>>()));
        AddUsageClient(services, AnthropicEndpoints.UserAgent(configuration.UserAgentProductToken, Version));
        AddLiveUsageReader(services, LocateCli(configuration), configuration);
        services.AddSingleton(new ImportJournal(configuration.AppDataDirectory));
        services.AddSingleton(provider => new StagedImportCredentialPairStore(
            configuration.LiveConfigDirectory,
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<FollowerFiles>();
        services.AddSingleton<FollowerGuards>();
        services.AddSingleton<ImportReconciler>();
        services.AddSingleton<FollowerImport>();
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

    internal static void AddUsageClient(IServiceCollection services, string userAgent)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(nameof(AnthropicUsageEndpointClient))
            .ConfigurePrimaryHttpMessageHandler(static () => OutboundPrimaryHandler.Create())
            .AddTypedClient<IUsageEndpointClient>((http, provider) => new AnthropicUsageEndpointClient(http, userAgent, provider.GetRequiredService<TimeProvider>()));
    }

    private static void AddRefresh(IServiceCollection services)
    {
        services.AddSingleton<QuotaState>();
        services.AddSingleton<UsageSnapshotCache>();
        services.AddSingleton(provider => new RecoveryFiles(
            provider.GetRequiredService<SwitchOptions>().AppDataDirectory,
            new ParkedCredentials(provider.GetRequiredService<ICredentialPairStore>(), provider.GetRequiredService<ProfileFolderStore>()),
            provider.GetRequiredService<QuotaState>(),
            provider.GetRequiredService<ILogger<RecoveryFiles>>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<OldCredentialFiles>();
        services.AddSingleton(provider => new RefreshBudget(provider.GetRequiredService<TimeProvider>()));
        // A singleton that keeps a typed client can stop reacting to DNS changes, so the engine gets factories:
        // https://learn.microsoft.com/dotnet/core/extensions/httpclient-factory#avoid-typed-clients-in-singleton-services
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
        services.AddSingleton<RefreshCalls>();
        services.AddSingleton<RefreshRecords>();
        services.AddSingleton<RefreshGate>();
        services.AddSingleton<FleetPeers>();
        services.AddSingleton<QuotaRefresh>();
    }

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
            CliConfigDirectory(configuration),
            _cliTimeout,
            provider.GetRequiredService<ILogger<ClaudeCliProcessAuthStatus>>()));
        services.AddSingleton<IClaudeCliAuthStatus>(static provider => provider.GetRequiredService<ClaudeCliProcessAuthStatus>());
        services.AddSingleton<IClaudeCliLogout>(static provider => provider.GetRequiredService<ClaudeCliProcessAuthStatus>());
    }

    private static Result<string?, string> CliConfigDirectory(ClaudeCodeAccountRotationConfiguration configuration) =>
        ClaudeCliUsageReader.ConfigDirectoryFor(
            configuration.LiveConfigDirectory,
            configuration.StateFilePath,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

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
            CliConfigDirectory(configuration),
            Path.Combine(configuration.AppDataDirectory, "cli-usage"),
            ClaudeCliUsageReader.Bound,
            provider.GetRequiredService<TimeProvider>()));
    }

    private sealed class UnavailableLiveUsageReader(string reason) : ILiveUsageReader
    {
        public Task<Result<LiveUsageAnswer, string>> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result<LiveUsageAnswer, string>.Failure(reason));
    }

    private sealed class UnavailableClaudeCli(string reason) : IClaudeCliAuthStatus, IClaudeCliLogout
    {
        public Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(Result<ClaudeAuthStatus, string>.Failure(reason));

        public Task<Result<Unit, string>> LogoutAsync(string configDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Failure(reason));
    }

    internal static void AddGhWriters(IServiceCollection services, Lazy<Result<string, string>> gh)
    {
        services.AddSingleton(_ => new GhWriteGate(TimeProvider.System));
        services.AddSingleton(provider => gh.Value.Match<ICiSecretWriter>(
            path => new GhSecretWriter(path, _ghTimeout, provider.GetRequiredService<GhWriteGate>()),
            static reason => new UnavailableCiSecretWriter(reason)));
        services.AddSingleton(provider => gh.Value.Match<IGhVariableWriter>(
            path => new GhVariableWriter(path, _ghTimeout, provider.GetRequiredService<GhWriteGate>()),
            static reason => new UnavailableGhVariableWriter(reason)));
    }
}
