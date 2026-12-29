using System.Diagnostics;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal sealed class RemoteControlRestartLock : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public bool TryEnter() => _semaphore.Wait(TimeSpan.Zero);

    public void Release() => _semaphore.Release();

    public void Dispose() => _semaphore.Dispose();
}

internal static partial class SwitchEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        routes.MapGet("/api/remote-control", static async (IRemoteControlTask remoteControl, CancellationToken cancellationToken) =>
        {
            Result<bool, string> running = await remoteControl.IsRunningAsync(cancellationToken);
            return Results.Ok(new RemoteControlView(remoteControl.Name, running.IsSuccess ? running.Value : null, running.IsFailure ? running.Error : null));
        });

        mutations.MapPost("/accounts/{email}/switch", HandleSwitchAsync);
        mutations.MapPost("/local/smart-switch", HandleSmartSwitchAsync);
    }

    internal sealed record LocalSwitchServices(
        LiveDirectorySwitch Executor,
        RateLimitsTeeFileReader Tee,
        DashboardState State,
        QuotaRefreshWorker Worker,
        QuotaRefresh Refresh,
        IRemoteControlTask RemoteControl,
        RemoteControlRestartLock RestartLock,
        ProfileFolderStore Profiles,
        ClaudeStateFile StateFile,
        ICredentialPairStore Pairs,
        SharedStoreSlots Slots,
        LiveOwnerRecord LiveOwner,
        RosterFile RosterFile,
        ParkedFamilyHandover HandoffService,
        PeerSyncTrigger SyncTrigger,
        AppTelemetry Telemetry,
        DiagnosticsRingBuffer Diagnostics,
        AppEventBus EventBus);

    private static async Task<IResult> HandleSwitchAsync(
        string email,
        [AsParameters] LocalSwitchServices services,
        CancellationToken cancellationToken)
    {
        Result<AccountEmail, string> target = AccountEmail.Parse(email);
        if (target.IsFailure)
        {
            return Results.BadRequest(new { error = target.Error });
        }

        return await ExecuteLocalAsync(target.Value, services, null, cancellationToken);
    }

    internal static async Task<IResult> ExecuteLocalAsync(
        AccountEmail email, LocalSwitchServices services, SideSwitchPlan? plan, CancellationToken cancellationToken)
    {
        using Activity? activity = services.Telemetry.StartActivity("switch.local");
        long started = Stopwatch.GetTimestamp();

        await services.Worker.PrepareForSwitchAsync(plan?.Automatic == true, cancellationToken);

        Result<Unit, SwitchRefusal> retried = await services.Refresh.RetryPausedLoginAsync(email, cancellationToken);
        if (retried.IsFailure)
        {
            RecordSwitchRefusal(services.Telemetry, services.Diagnostics, retried.Error, started);
            return Refused(retried.Error);
        }

        if (!services.RestartLock.TryEnter())
        {
            RecordSwitchRefusal(services.Telemetry, services.Diagnostics, SwitchRefusal.MutationInProgress, started);
            return Refused(SwitchRefusal.MutationInProgress);
        }

        try
        {
            return await SwitchAndRestartAsync(email, services, started, plan, cancellationToken);
        }
        finally
        {
            services.RestartLock.Release();
        }
    }

    private static void RecordSwitchRefusal(AppTelemetry telemetry, DiagnosticsRingBuffer diagnostics, SwitchRefusal refusal, long startedTimestamp)
    {
        double elapsedMs = Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;
        telemetry.RecordSwitch("local", succeeded: false, elapsedMs, refusal.ToString());
        var view = SwitchRefusalView.Of(refusal);
        diagnostics.RecordRefusal(nameof(SwitchEndpoints), view.Refusal, view.Message);
    }

    private static async Task<IResult> SwitchAndRestartAsync(
        AccountEmail target,
        LocalSwitchServices services,
        long startedTimestamp,
        SideSwitchPlan? plan,
        CancellationToken cancellationToken)
    {
        Result<bool, string> remoteControlState = await services.RemoteControl.IsRunningAsync(cancellationToken);
        bool remoteControlWasRunning = remoteControlState.IsFailure || remoteControlState.Value;

        StatuslineSnapshot? before = await services.Tee.ReadAsync(cancellationToken);
        Result<SwitchOutcome, SwitchRefusal> outcome = await services.Executor.SwitchToAsync(target, plan?.PreviousAccount, cancellationToken);
        if (outcome.IsFailure
            && NeedsCredentials(outcome.Error)
            && (await services.RosterFile.ReadAsync(cancellationToken)).Find(target) is not null)
        {
            Result<ParkedFamilyPullResult, string> pulled = await services.HandoffService.TryPullFromFleetAsync(target, cancellationToken);
            if (pulled.IsSuccess)
            {
                outcome = await services.Executor.SwitchToAsync(target, plan?.PreviousAccount, cancellationToken);
            }
        }

        if (outcome.IsSuccess)
        {
            var windows = PreSwitchWindows.From(before);
            services.State.Publish(current => current with { PreSwitchWindows = windows });
            services.SyncTrigger.NotifyLocalMutation();
        }

        if (outcome.IsFailure)
        {
            RecordSwitchRefusal(services.Telemetry, services.Diagnostics, outcome.Error, startedTimestamp);
            if (outcome.Error != SwitchRefusal.NoFreeSessionFamily)
            {
                return Refused(outcome.Error);
            }

            WindowsHold hold = await new WindowsHoldResolver(services.Profiles, services.LiveOwner, services.Slots.LocalMachine)
                .ReadAsync(services.StateFile, services.Pairs, cancellationToken);
            return Refused(outcome.Error, await SessionFamilyEndpoints.ReadActiveHolderLabelsAsync(
                target, hold, services.Profiles.FolderPathFor(target), services.Slots, cancellationToken));
        }

        services.Telemetry.RecordSwitch("local", succeeded: true, Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);

        SwitchOutcome done = outcome.Value;
        PublishLocalSwitch(services.EventBus, done.Now.Value, done.ParkedAs?.Value, plan?.Trigger);
        (bool restarted, string? warning) = remoteControlWasRunning
            ? await RestartRemoteControlAsync(services.RemoteControl, done, startIfStopped: remoteControlState.IsSuccess)
            : (false, null);
        return Results.Ok(new SwitchOutcomeView(
            done.Now.Value,
            done.ParkedAs?.Value,
            done.CliVerification.IsSuccess ? done.CliVerification.Value.Email : null,
            CliError(done.CliVerification),
            done.IdentityMismatchWarning,
            done.At,
            restarted,
            warning));
    }

    internal static void PublishLocalSwitch(AppEventBus eventBus, string account, string? previousAccount, string? trigger = null) =>
        eventBus.PublishSwitch(trigger, new JsonObject
        {
            ["scope"] = "local",
            ["side"] = PeerV2ImportHandler.LocalSideName.Value,
            ["account"] = account,
            ["previousAccount"] = previousAccount,
        });

    private static string? CliError(Result<ClaudeAuthStatus, string> verification)
    {
        if (verification.IsFailure)
        {
            return verification.Error;
        }

        if (!verification.Value.LoggedIn)
        {
            return "claude auth status reports no login";
        }

        return string.IsNullOrWhiteSpace(verification.Value.Email) ? "claude auth status names no account" : null;
    }

    internal static async Task<(bool Restarted, string? Warning)> RestartRemoteControlAsync(IRemoteControlTask remoteControl, SwitchOutcome done, bool startIfStopped)
    {
        string manual = "; restart it by hand: Stop-ScheduledTask " + remoteControl.Name
            + ", end the claude.exe running remote-control that it leaves behind, then Start-ScheduledTask " + remoteControl.Name;
        bool reportsIncoming = done.CliVerification.IsSuccess
            && done.CliVerification.Value.LoggedIn
            && string.Equals(done.CliVerification.Value.Email?.Trim(), done.Now.Value, StringComparison.OrdinalIgnoreCase);
        if (!reportsIncoming)
        {
            return (false, "Remote Control was not restarted, because the CLI did not report a login for " + done.Now.Value + manual);
        }

        Result<Unit, string> restart = await remoteControl.RestartAsync(startIfStopped, CancellationToken.None);
        return restart.IsSuccess
            ? (true, null)
            : (false, "Remote Control was not restarted: " + restart.Error + manual);
    }
}
