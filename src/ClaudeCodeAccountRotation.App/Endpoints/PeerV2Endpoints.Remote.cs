using System.Globalization;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class PeerV2Endpoints
{
    internal sealed record PeerRefreshServices(
        FleetRuntimeConfig RuntimeConfig,
        QuotaRefreshWorker Worker,
        QuotaState State,
        ClaudeStateFile StateFile,
        ProfileFolderStore Profiles,
        RosterFile RosterFile,
        TimeProvider Clock);

    internal sealed record RemoteSwitchServices(
        FleetRuntimeConfig RuntimeConfig,
        LiveDirectorySwitch LiveSwitch,
        RateLimitsTeeFileReader Tee,
        DashboardState DashboardState,
        IRemoteControlTask RemoteControl,
        RemoteControlRestartLock RestartLock,
        WslSwitch WslSwitch,
        PeerRegistry LocalPeers,
        QuotaRefreshWorker Worker,
        QuotaRefresh Refresh,
        RosterFile RosterFile,
        ParkedFamilyHandover HandoffService,
        PeerSyncTrigger SyncTrigger,
        AppEventBus EventBus);

    private static async Task<IResult> RefreshAsync(
        HttpContext http,
        [AsParameters] PeerRefreshServices services,
        CancellationToken cancellationToken)
    {
        AuthenticatedPeerContext caller = Caller(http);
        if (RefusalIfPaused(services.RuntimeConfig, caller) is IResult pausedRefusal)
        {
            return pausedRefusal;
        }

        JsonObject? body = await ReadOptionalBodyAsync<JsonObject>(http.Request, cancellationToken);
        string? emailText = body is null ? null : PeerSyncJson.Text(body, "email");
        bool wait = (body is not null && PeerSyncJson.Bool(body, "wait"))
            || (bool.TryParse(http.Request.Query["wait"].ToString(), out bool queryWait) && queryWait);

        if (string.IsNullOrWhiteSpace(emailText))
        {
            return await RefreshEndpoints.RefreshAllAsync(http.RequestServices, wait, cancellationToken);
        }

        Result<AccountEmail, string> target = AccountEmail.Parse(emailText);
        return target.IsFailure
            ? Results.BadRequest(new { error = target.Error })
            : await RefreshOneAsync(target.Value, wait, body is not null && PeerSyncJson.Bool(body, "liveOnly"), services, cancellationToken);
    }

    private static async Task<IResult> RefreshOneAsync(
        AccountEmail target,
        bool wait,
        bool liveOnly,
        PeerRefreshServices services,
        CancellationToken cancellationToken)
    {
        if (!await RefreshEndpoints.KnownAsync(target, services.StateFile, services.Profiles, services.RosterFile, cancellationToken))
        {
            return Results.NotFound(new { error = "This machine has no account called " + target.Value + "." });
        }

        DateTimeOffset now = services.Clock.GetUtcNow();
        if (services.State.LockedUntil(now) is DateTimeOffset lockedUntil)
        {
            TimeSpan remaining = lockedUntil - now;
            return Results.Json(
                new
                {
                    refusal = "RateLimited",
                    message = RefreshMessages.RateLimited(remaining),
                    retryAfterSeconds = Math.Max(1, Math.Ceiling(remaining.TotalSeconds)),
                },
                statusCode: StatusCodes.Status409Conflict);
        }

        if (RefreshEndpoints.Claim(services.Worker, services.State, services.Clock, RefreshRequest.One(target, liveOnly)) is IResult refused)
        {
            return refused;
        }

        if (!wait)
        {
            return Results.Json(new { started = true }, statusCode: StatusCodes.Status202Accepted);
        }

        Task run = services.State.CurrentRun;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(RefreshEndpoints.DefaultBoundedWait);
        try
        {
            await run.WaitAsync(bounded.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Json(new { started = true, finished = false }, statusCode: StatusCodes.Status202Accepted);
        }

        return RefreshAnswer(target, services.State);
    }

    private static IResult RefreshAnswer(AccountEmail target, QuotaState state)
    {
        RefreshOutcome? outcome = state.OutcomeFor(target);
        UsageSnapshot? snapshot = state.LatestFor(target);
        JsonObject response = new()
        {
            ["finished"] = true,
            ["email"] = target.Value,
            ["outcome"] = outcome?.Kind.ToString(),
            ["failureReason"] = outcome is null ? null : RefreshFailureReasons.ToWireCode(outcome.EffectiveFailureReason),
            ["message"] = outcome?.Message,
            ["retryAt"] = outcome?.RetryAt?.ToString("O", CultureInfo.InvariantCulture),
            ["recordedAt"] = outcome?.RecordedAt.ToString("O", CultureInfo.InvariantCulture),
            ["snapshot"] = snapshot is null ? null : PeerSyncJson.UsageSnapshotToJson(snapshot),
        };
        return PeerPayloadSanitizer.ContainsForbiddenSecretKey(response)
            ? Results.Json(new { error = "refresh response failed sanitization check" }, statusCode: StatusCodes.Status500InternalServerError)
            : Results.Json(response, statusCode: StatusCodes.Status200OK);
    }

    private static async Task<IResult> RemoteSwitchAsync(
        HttpContext http,
        [AsParameters] RemoteSwitchServices services,
        CancellationToken cancellationToken)
    {
        AuthenticatedPeerContext caller = Caller(http);
        if (RefusalIfPaused(services.RuntimeConfig, caller) is IResult pausedRefusal)
        {
            return pausedRefusal;
        }

        JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
        if (body is null)
        {
            return Results.BadRequest(new { error = "invalid remote-switch request body" });
        }

        Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(PeerSyncJson.Text(body, "email") ?? string.Empty);
        if (parsedEmail.IsFailure)
        {
            return Results.BadRequest(new { error = parsedEmail.Error });
        }

        SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(PeerSyncJson.Text(body, "side"));
        if (!IsSideAuthorized(caller, targetSide))
        {
            return ForbiddenSide(targetSide);
        }

        AccountEmail? expected = null;
        if (PeerSyncJson.Text(body, "expectedCurrentAccount") is string current)
        {
            Result<AccountEmail, string> parsed = AccountEmail.Parse(current);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            expected = parsed.Value;
        }

        await services.Worker.PrepareForSwitchAsync(PeerSyncJson.Bool(body, "automatic"), cancellationToken);
        Result<Unit, SwitchRefusal> retried = await services.Refresh.RetryPausedLoginAsync(parsedEmail.Value, cancellationToken);
        if (retried.IsFailure)
        {
            return RemoteSwitchRefusal(retried.Error);
        }

        RemoteSwitchRequest request = new(parsedEmail.Value, expected, caller);
        return targetSide == PeerV2ImportHandler.LocalSideName
            ? await SwitchLocalSideAsync(request, services, cancellationToken)
            : await SwitchWslSideAsync(targetSide, request, services, cancellationToken);
    }

    private sealed record RemoteSwitchRequest(AccountEmail Account, AccountEmail? ExpectedCurrentAccount, AuthenticatedPeerContext OriginatingPeer);

    private static async Task<IResult> SwitchLocalSideAsync(
        RemoteSwitchRequest request,
        RemoteSwitchServices services,
        CancellationToken cancellationToken)
    {
        (AccountEmail email, AccountEmail? expected, _) = request;
        if (!services.RestartLock.TryEnter())
        {
            return RemoteSwitchRefusal(SwitchRefusal.MutationInProgress);
        }

        try
        {
            Result<bool, string> remoteControlState = await services.RemoteControl.IsRunningAsync(cancellationToken);
            StatuslineSnapshot? before = await services.Tee.ReadAsync(cancellationToken);

            Result<SwitchOutcome, SwitchRefusal> outcome = await services.LiveSwitch.SwitchToAsync(email, expected, cancellationToken);
            if (outcome.IsFailure && await PullFamilyAsync(outcome.Error, request, services, cancellationToken))
            {
                outcome = await services.LiveSwitch.SwitchToAsync(email, expected, cancellationToken);
            }

            if (outcome.IsFailure)
            {
                return RemoteSwitchRefusal(outcome.Error);
            }

            var windows = PreSwitchWindows.From(before);
            services.DashboardState.Publish(current => current with { PreSwitchWindows = windows });
            services.SyncTrigger.NotifyLocalMutation();
            SwitchEndpoints.PublishLocalSwitch(services.EventBus, outcome.Value.Now.Value, outcome.Value.ParkedAs?.Value);

            bool remoteControlWasRunning = remoteControlState.IsFailure || remoteControlState.Value;
            (bool restarted, string? remoteControlWarning) = remoteControlWasRunning
                ? await SwitchEndpoints.RestartRemoteControlAsync(
                    services.RemoteControl,
                    outcome.Value,
                    startIfStopped: remoteControlState.IsSuccess)
                : (false, null);
            return Results.Ok(new
            {
                machine = services.RuntimeConfig.Machine.Id.Value,
                side = PeerV2ImportHandler.LocalSideName.Value,
                now = outcome.Value.Now.Value,
                parkedAs = outcome.Value.ParkedAs?.Value,
                at = outcome.Value.At,
                mode = "local",
                remoteControlRestarted = restarted,
                remoteControlWarning,
            });
        }
        finally
        {
            services.RestartLock.Release();
        }
    }

    private static async Task<IResult> SwitchWslSideAsync(
        SideName side,
        RemoteSwitchRequest request,
        RemoteSwitchServices services,
        CancellationToken cancellationToken)
    {
        (AccountEmail email, AccountEmail? expected, _) = request;
        if (services.LocalPeers.For(side) is null)
        {
            return Results.BadRequest(new { error = "unknown side '" + side.Value + "' on this machine" });
        }

        StatuslineSnapshot? before = (await services.WslSwitch.ReadSideAsync(side, cancellationToken)).Usage;
        Result<WslSwitchOutcome, SwitchRefusal> outcome = await services.WslSwitch.SwitchToAsync(
            side, email, quarantineForeignFamily: false, expected, cancellationToken);
        if (outcome.IsFailure && await PullFamilyAsync(outcome.Error, request, services, cancellationToken))
        {
            outcome = await services.WslSwitch.SwitchToAsync(side, email, quarantineForeignFamily: false, expected, cancellationToken);
        }

        if (outcome.IsFailure)
        {
            return RemoteSwitchRefusal(outcome.Error);
        }

        var windows = PreSwitchWindows.From(before);
        services.DashboardState.Publish(current => current.WithSidePreSwitchWindows(side, windows));
        services.SyncTrigger.NotifyLocalMutation();
        SideEndpoints.PublishSideSwitch(services.EventBus, side, outcome.Value.Now?.Value ?? email.Value, outcome.Value.ParkedAs?.Value);
        return Results.Ok(new
        {
            machine = services.RuntimeConfig.Machine.Id.Value,
            side = side.Value,
            now = outcome.Value.Now?.Value ?? email.Value,
            parkedAs = outcome.Value.ParkedAs?.Value,
            at = outcome.Value.At,
            mode = "local",
        });
    }

    private static async Task<bool> PullFamilyAsync(
        SwitchRefusal refusal,
        RemoteSwitchRequest request,
        RemoteSwitchServices services,
        CancellationToken cancellationToken)
    {
        (AccountEmail email, _, AuthenticatedPeerContext caller) = request;
        if (!NeedsCredentials(refusal) || (await services.RosterFile.ReadAsync(cancellationToken)).Find(email) is null)
        {
            return false;
        }

        Result<ParkedFamilyPullResult, string> pulled = await services.HandoffService.TryPullFromFleetAsync(
            email,
            cancellationToken,
            excludePeer: caller.Peer.Machine,
            originatingPeer: caller.Peer.Machine);
        return pulled.IsSuccess;
    }

    private static async Task<IResult> RemoteReleaseAsync(
        HttpContext http,
        [AsParameters] RemoteSwitchServices services,
        CancellationToken cancellationToken)
    {
        AuthenticatedPeerContext caller = Caller(http);
        if (RefusalIfPaused(services.RuntimeConfig, caller) is IResult pausedRefusal)
        {
            return pausedRefusal;
        }

        JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
        if (body is null)
        {
            return Results.BadRequest(new { error = "invalid remote-release request body" });
        }

        string? sideText = PeerSyncJson.Text(body, "side");
        if (string.IsNullOrWhiteSpace(sideText))
        {
            return Results.BadRequest(new { error = "side is required" });
        }

        SideName targetSide = new(sideText);
        if (!IsSideAuthorized(caller, targetSide))
        {
            return ForbiddenSide(targetSide);
        }

        if (targetSide == PeerV2ImportHandler.LocalSideName)
        {
            return Results.Json(
                new
                {
                    refusal = "ReleaseUnsupported",
                    message = "The native local side cannot be released.",
                },
                statusCode: StatusCodes.Status409Conflict);
        }

        if (services.LocalPeers.For(targetSide) is null)
        {
            return Results.BadRequest(new { error = "unknown side '" + targetSide.Value + "' on this machine" });
        }

        await services.Worker.YieldAsync(cancellationToken);
        Result<WslSwitchOutcome, SwitchRefusal> releaseOutcome =
            await services.WslSwitch.ReleaseAsync(targetSide, quarantineForeignFamily: false, cancellationToken);
        if (releaseOutcome.IsFailure)
        {
            return RemoteSwitchRefusal(releaseOutcome.Error);
        }

        services.SyncTrigger.NotifyLocalMutation();
        SideEndpoints.PublishSideRelease(
            services.EventBus, targetSide, releaseOutcome.Value.ParkedAs?.Value);
        return Results.Ok(new
        {
            machine = services.RuntimeConfig.Machine.Id.Value,
            side = targetSide.Value,
            now = (string?)null,
            parkedAs = releaseOutcome.Value.ParkedAs?.Value,
            at = releaseOutcome.Value.At,
        });
    }
}
