using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal static partial class AppComposition
{
    private static async Task<Result<bool, string>?> TryHandleCliSubcommandAsync(
        StartupArguments arguments,
        ClaudeCodeAccountRotationConfiguration configuration,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(arguments.Subcommand))
        {
            return null;
        }

        if (string.Equals(arguments.Subcommand, "mcp", StringComparison.Ordinal))
        {
            if (arguments.SubcommandArgs is { Count: > 0 } mcpArgs)
            {
                await Console.Error.WriteLineAsync($"mcp: unknown argument '{mcpArgs[0]}'".AsMemory(), cancellationToken);
                Environment.ExitCode = 2;
                return Result<bool, string>.Success(false);
            }

            using HttpClient mcpClient = new() { Timeout = CliCommands.DefaultTimeout };
            McpStdioServer server = new(mcpClient, () => InstanceLock.ReadRunning(configuration.AppDataDirectory));
            await server.RunAsync(Console.In, Console.Out, cancellationToken);
            Environment.ExitCode = 0;
            return Result<bool, string>.Success(false);
        }

        using HttpClient cliClient = new() { Timeout = CliCommands.DefaultTimeout };
        int exitCode = await CliCommands.ExecuteAsync(
            arguments.Subcommand,
            arguments.SubcommandArgs ?? [],
            cliClient,
            InstanceLock.ReadRunning(configuration.AppDataDirectory),
            Console.Out,
            Console.Error,
            cancellationToken);
        Environment.ExitCode = exitCode;
        return Result<bool, string>.Success(false);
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
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            filePrefix: logPrefix,
            environment: environment));
        services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<RollingJsonLogProvider>());
        services.AddSingleton(sp => new DiagnosticsRingBuffer(obs, sp.GetService<TimeProvider>() ?? TimeProvider.System));
        services.AddSingleton<ILoggerProvider>(sp => new DiagnosticsRingLoggerProvider(sp.GetRequiredService<DiagnosticsRingBuffer>()));
        services.AddSingleton(_ => new LocalSpanRingBuffer());
        services.AddSingleton(_ => new OperatorActionRing());
        services.AddSingleton(sp => new AppTelemetry(obs, sp.GetRequiredService<LocalSpanRingBuffer>()));
        services.AddSingleton(sp => new UiTelemetryStore(
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<OperatorActionRing>(),
            sp.GetRequiredService<LocalSpanRingBuffer>()));
        services.AddHealthChecks().AddCheck<DiagnosticsHealthCheck>("diagnostics");
    }

    private static void ComposeLeaderAutomationAndFailover(
        IServiceCollection services,
        ClaudeCodeAccountRotationConfiguration configuration,
        Result<string, string> gh,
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
                clock: provider.GetRequiredService<TimeProvider>());
            provider.GetRequiredService<RollingJsonLogProvider>().AttachOtlpExporter(exporter);
            provider.GetRequiredService<UiTelemetryStore>().AttachOtlpExporter(exporter);
            return exporter;
        });
        services.AddHostedService(static provider => provider.GetRequiredService<OtlpJsonExporter>());
        services.AddSingleton(provider => new CiLaneAttributionStore(
            configuration.AppDataDirectory,
            provider.GetRequiredService<ILogger<CiLaneAttributionStore>>()));
        services.AddSingleton<FleetHolderReader>();
        services.AddSingleton<IGhActionsRerunClient>(provider => gh.IsSuccess
            ? new GhActionsRerunClient(gh.Value, TimeSpan.FromSeconds(60), provider.GetRequiredService<GhWriteGate>())
            : new UnavailableGhActionsRerunClient(gh.Error));
        services.AddSingleton<GhActionsRequeueService>();
        services.AddSingleton<CiFailoverSignals>();
        services.AddSingleton<CiFailoverCoordinator>();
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
        CiFailoverCoordinator failover = app.Services.GetRequiredService<CiFailoverCoordinator>();
        eventBus.RegisterHandler(async (evt, ct) =>
        {
            if (!string.Equals(evt.Type, AppEventTypes.QuotaUpdated, StringComparison.Ordinal))
            {
                return;
            }

            string? emailText = evt.Payload["account"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(emailText)
                || AccountEmail.Parse(emailText) is not { IsSuccess: true } parsed
                || quota.LatestFor(parsed.Value) is not UsageSnapshot snapshot)
            {
                return;
            }

            _ = await failover.EvaluateAccountAsync(parsed.Value, snapshot, ct);
        });

        AutomationEndpoints.Map(app);
    }
}
