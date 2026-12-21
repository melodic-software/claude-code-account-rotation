using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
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
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Holds a Windows switch from its Remote Control read through its restart, so
/// a second switch cannot read or change the account mid-restart.
/// </summary>
internal sealed class RemoteControlRestartLock : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public bool TryEnter() => _semaphore.Wait(TimeSpan.Zero);

    public void Release() => _semaphore.Release();

    public void Dispose() => _semaphore.Dispose();
}

internal static class SwitchEndpoints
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

        mutations.MapPost("/accounts/{email}/switch", static async (
            string email,
            LiveDirectorySwitch executor,
            RateLimitsTeeFileReader tee,
            DashboardState state,
            QuotaRefreshWorker worker,
            QuotaRefresh refresh,
            IRemoteControlTask remoteControl,
            RemoteControlRestartLock restartLock,
            ProfileFolderStore profiles,
            ClaudeStateFile stateFile,
            ICredentialPairStore pairs,
            SharedStoreSlots slots,
            SwitchOptions options,
            RosterFile rosterFile,
            ParkedFamilyHandoffService handoffService,
            PeerSyncTrigger syncTrigger,
            TimeProvider timeProvider,
            ILoggerFactory loggers,
            CancellationToken cancellationToken) =>
        {
            Result<AccountEmail, string> target = AccountEmail.Parse(email);
            if (target.IsFailure)
            {
                return Results.BadRequest(new { error = target.Error });
            }

            await worker.YieldAsync(cancellationToken);

            Result<Unit, SwitchRefusal> retried = await refresh.RetryPausedLoginAsync(target.Value, cancellationToken);
            if (retried.IsFailure)
            {
                return Results.Json(SwitchRefusalView.Of(retried.Error), statusCode: StatusCodes.Status409Conflict);
            }

            if (!restartLock.TryEnter())
            {
                return Results.Json(SwitchRefusalView.Of(SwitchRefusal.MutationInProgress), statusCode: StatusCodes.Status409Conflict);
            }

            try
            {
                return await SwitchAndRestartAsync(
                    target.Value,
                    executor,
                    tee,
                    state,
                    remoteControl,
                    rosterFile,
                    handoffService,
                    syncTrigger,
                    () => SessionFamilyEndpoints.ReadActiveHolderLabelsAsync(
                        target.Value, profiles, stateFile, pairs, slots, options, timeProvider, loggers, cancellationToken),
                    cancellationToken);
            }
            finally
            {
                restartLock.Release();
            }
        });
    }

    private static async Task<IResult> SwitchAndRestartAsync(
        AccountEmail target,
        LiveDirectorySwitch executor,
        RateLimitsTeeFileReader tee,
        DashboardState state,
        IRemoteControlTask remoteControl,
        RosterFile rosterFile,
        ParkedFamilyHandoffService handoffService,
        PeerSyncTrigger syncTrigger,
        Func<Task<IReadOnlyList<string>>> readActiveHolders,
        CancellationToken cancellationToken)
    {
        Result<bool, string> remoteControlState = await remoteControl.IsRunningAsync(cancellationToken);
        bool remoteControlWasRunning = remoteControlState.IsFailure || remoteControlState.Value;

        StatuslineSnapshot? before = await tee.ReadAsync(cancellationToken);
        Result<SwitchOutcome, SwitchRefusal> outcome = await executor.SwitchToAsync(target, cancellationToken);
        if (outcome.IsFailure
            && outcome.Error is SwitchRefusal.TargetHasNoCredentials or SwitchRefusal.NoFreeSessionFamily
            && (await rosterFile.ReadAsync(cancellationToken)).Find(target) is not null)
        {
            Result<ParkedFamilyPullResult, string> pulled = await handoffService.TryPullFromFleetAsync(target, cancellationToken);
            if (pulled.IsSuccess)
            {
                outcome = await executor.SwitchToAsync(target, cancellationToken);
            }
        }

        if (outcome.IsSuccess)
        {
            PreSwitchWindows? windows = before is null
                ? null
                : new PreSwitchWindows(before.FiveHourResetsAt, before.SevenDayResetsAt);
            state.Publish(current => current with { PreSwitchWindows = windows });
            syncTrigger.NotifyLocalMutation();
        }

        if (outcome.IsFailure)
        {
            IReadOnlyList<string>? holders = outcome.Error == SwitchRefusal.NoFreeSessionFamily
                ? await readActiveHolders()
                : null;
            return Results.Json(SwitchRefusalView.Of(outcome.Error, holders), statusCode: StatusCodes.Status409Conflict);
        }

        SwitchOutcome done = outcome.Value;
        (bool restarted, string? warning) = remoteControlWasRunning
            ? await RestartRemoteControlAsync(remoteControl, done, startIfStopped: remoteControlState.IsSuccess)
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

    /// <summary>Why the CLI named no account after the switch: its read failed, or it answered that nobody is logged in or without an account.</summary>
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

    /// <summary>
    /// Restarts Remote Control under the incoming account, after the switch has
    /// released its gate and only once the CLI reports that account: a restart
    /// on any other answer would bind Remote Control to the wrong login. Never
    /// fails the switch, which is already committed; a restart that cannot run
    /// comes back as a warning with the commands that do it by hand. The
    /// request's token is not consulted, for the switch's own reason: an aborted
    /// request must not leave the task ended and not started again.
    /// </summary>
    private static async Task<(bool Restarted, string? Warning)> RestartRemoteControlAsync(IRemoteControlTask remoteControl, SwitchOutcome done, bool startIfStopped)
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
