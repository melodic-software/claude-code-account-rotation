using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal static partial class AppComposition
{
    private static async Task<bool> TryHandleCliSubcommandAsync(
        StartupArguments arguments,
        ClaudeCodeAccountRotationConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(arguments.Subcommand))
        {
            return false;
        }

        (string Url, string Token)? ResolveLeader() =>
            InstanceLock.ReadLeader(configuration, arguments.IsSandbox ? static _ => null : Environment.GetEnvironmentVariable);

        if (string.Equals(arguments.Subcommand, "mcp", StringComparison.Ordinal))
        {
            if (arguments.SubcommandArgs is { Count: > 0 } mcpArgs)
            {
                await Console.Error.WriteLineAsync($"mcp: unknown argument '{mcpArgs[0]}'".AsMemory(), cancellationToken);
                Environment.ExitCode = 2;
                return true;
            }

            using HttpClient mcpClient = new() { Timeout = CliCommands.DefaultTimeout };
            McpStdioServer server = new(mcpClient, ResolveLeader);
            await server.RunAsync(Console.In, Console.Out, cancellationToken);
            Environment.ExitCode = 0;
            return true;
        }

        using HttpClient cliClient = new() { Timeout = CliCommands.DefaultTimeout };
        int exitCode = await CliCommands.ExecuteAsync(
            arguments.Subcommand,
            arguments.SubcommandArgs ?? [],
            cliClient,
            ResolveLeader(),
            Console.Out,
            Console.Error,
            cancellationToken);
        Environment.ExitCode = exitCode;
        return true;
    }

    private static void ComposeObservability(
        WebApplicationBuilder builder,
        ClaudeCodeAccountRotationConfiguration configuration,
        bool isFollower,
        bool isSandbox = false)
    {
        ObservabilityOptions obs = configuration.EffectiveObservability;
        string logPrefix = isFollower ? "follower" : "leader";
        Func<string, string?>? environment = isSandbox ? static _ => null : null;

        IServiceCollection services = builder.Services;
        services.AddSingleton(sp => new RollingJsonLogProvider(
            configuration.AppDataDirectory,
            obs,
            sp.GetRequiredService<TimeProvider>(),
            filePrefix: logPrefix,
            environment: environment));
        services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<RollingJsonLogProvider>());
        services.AddSingleton(sp => new DiagnosticsRingBuffer(obs, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ILoggerProvider>(sp => new DiagnosticsRingLoggerProvider(sp.GetRequiredService<DiagnosticsRingBuffer>()));
        services.AddSingleton(_ => new LocalSpanRingBuffer());
        services.AddSingleton(_ => new OperatorActionRing());
        services.AddSingleton(sp => new AppTelemetry(obs, sp.GetRequiredService<LocalSpanRingBuffer>()));
        services.AddSingleton(sp => new UiTelemetryStore(
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<OperatorActionRing>(),
            sp.GetRequiredService<LocalSpanRingBuffer>()));
        services.AddHealthChecks().AddCheck<DiagnosticsHealthCheck>("diagnostics");
    }

    private static void ComposeLeaderAutomationAndFailover(
        IServiceCollection services,
        ClaudeCodeAccountRotationConfiguration configuration,
        Lazy<Result<string, string>> gh,
        bool isSandbox = false)
    {
        services.AddSingleton(provider => new AppEventBus(
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<AppEventBus>>(),
            webhookUrlResolver: isSandbox
                ? static () => null
                : () =>
                {
                    FleetRuntimeConfig runtime = provider.GetRequiredService<FleetRuntimeConfig>();
                    return AppEventBus.ResolveWebhookWithSource(runtime.CiAutomation, Environment.GetEnvironmentVariable).Endpoint;
                },
            hashWebhookEmailsResolver: () => configuration.EffectiveObservability.HashAccountEmailsInMetrics));
        services.AddSingleton(provider =>
        {
            OtlpJsonExporter exporter = new(
                configuration.EffectiveObservability,
                provider.GetRequiredService<ILogger<OtlpJsonExporter>>(),
                environment: isSandbox ? static _ => null : null,
                clock: provider.GetRequiredService<TimeProvider>(),
                owner: provider.GetRequiredService<AppTelemetry>());
            provider.GetRequiredService<RollingJsonLogProvider>().AttachOtlpExporter(exporter);
            provider.GetRequiredService<UiTelemetryStore>().AttachOtlpExporter(exporter);
            return exporter;
        });
        services.AddHostedService(static provider => provider.GetRequiredService<OtlpJsonExporter>());
        services.AddSingleton(provider => new CiLaneAttributionStore(
            configuration.AppDataDirectory,
            provider.GetRequiredService<ILogger<CiLaneAttributionStore>>()));
        services.AddSingleton<FleetHolderReader>();
        services.AddSingleton<RotationFleet>();
        services.AddSingleton<SwitchEndpoints.LocalSwitchServices>();
        services.AddSingleton<SideEndpoints.SideSwitchServices>();
        services.AddSingleton<SideEndpoints.RemoteSideServices>();
        services.AddSingleton<ISideSwitch, SmartSideSwitch>();
        services.AddSingleton<LocalAutoRotator>();
        services.AddSingleton(provider => gh.Value.Match<IGhActionsRerunClient>(
            path => new GhActionsRerunClient(path, _ghTimeout, provider.GetRequiredService<GhWriteGate>()),
            static reason => new UnavailableGhActionsRerunClient(reason)));
        services.AddSingleton<GhActionsRequeuer>();
        services.AddSingleton<CiFailoverSignals>();
        services.AddSingleton<CiFailoverRunner>();
    }

    private static void MapHealthAndAutomationRoutes(WebApplication app, bool isFollower)
    {
        app.MapHealthChecks("/healthz", new HealthCheckOptions
        {
            ResponseWriter = DiagnosticsHealthCheck.WriteHealthResponseAsync,
        });

        if (isFollower)
        {
            return;
        }

        AppTelemetry telemetry = app.Services.GetRequiredService<AppTelemetry>();
        telemetry.RegisterGauges(
            app.Services.GetRequiredService<QuotaState>(),
            app.Services.GetRequiredService<TimeProvider>(),
            app.Services.GetRequiredService<CiLaneAttributionStore>(),
            app.Services.GetService<RemotePeerRegistry>(),
            app.Services.GetService<PeerTelemetryCache>());

        AppEventBus eventBus = app.Services.GetRequiredService<AppEventBus>();
        QuotaState quota = app.Services.GetRequiredService<QuotaState>();
        CiFailoverRunner failover = app.Services.GetRequiredService<CiFailoverRunner>();
        eventBus.RegisterHandler(app.Services.GetRequiredService<LocalAutoRotator>().HandleAsync);
        eventBus.RegisterHandler(async (evt, ct) =>
        {
            if (!string.Equals(evt.Type, AppEventTypes.QuotaUpdated, StringComparison.Ordinal))
            {
                return;
            }

            string? emailText = evt.Payload["account"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(emailText)
                || AccountEmail.Parse(emailText) is not { IsSuccess: true } parsed
                || quota.MergedFor(parsed.Value)?.Merged is not UsageSnapshot snapshot)
            {
                return;
            }

            _ = await failover.EvaluateAccountAsync(parsed.Value, snapshot, ct);
        });

        AutomationEndpoints.Map(app);
    }
}
