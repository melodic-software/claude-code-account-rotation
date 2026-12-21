using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Signed, scope-enforced <c>/api/peer/v2/*</c> routes for multi-machine
/// dashboard telemetry, E2E-sealed two-phase credential hand-offs, and
/// two-phase fleet drain.
/// </summary>
internal static class PeerV2Endpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder peer = routes.MapGroup("/api/peer/v2");
        peer.AddEndpointFilter(static async (context, next) =>
        {
            RequiredPeerCapability? required = context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<RequiredPeerCapability>();
            if (required is null)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            PeerRequestAuthenticator authenticator = context.HttpContext.RequestServices.GetRequiredService<PeerRequestAuthenticator>();
            PeerCapabilityFilter filter = new(authenticator, required.Capability);
            return await filter.InvokeAsync(context, next);
        });

        MapTelemetryRoutes(peer);
        MapSyncAndHandoffRoutes(peer);
        MapSingleSlotRoutes(peer);
        MapControlPlaneRoutes(peer);
        MapPeerControlPlaneMutationRoutes(peer);
    }

    private static void MapTelemetryRoutes(RouteGroupBuilder peer)
    {
        peer.MapGet("/dashboard", static async (
            PeerV2ImportHandler handler,
            CancellationToken cancellationToken) =>
                Results.Ok(await handler.ReadDashboardAsync(cancellationToken)))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ReportTelemetry));

        peer.MapGet("/telemetry", static async (
            HttpContext http,
            FleetRuntimeConfig runtimeConfig,
            PeerSyncService syncService,
            CancellationToken cancellationToken) =>
        {
            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            if (RefusalIfPaused(runtimeConfig, caller) is IResult pausedRefusal)
            {
                return pausedRefusal;
            }

            PeerTelemetrySnapshot telemetry = await syncService.BuildLocalTelemetryAsync(cancellationToken);
            JsonObject wire = PeerSyncJson.TelemetryToJson(telemetry);
            return PeerPayloadSanitizer.ContainsForbiddenSecretKey(wire)
                ? Results.Json(new { error = "telemetry payload failed sanitization check" }, statusCode: StatusCodes.Status500InternalServerError)
                : Results.Json(wire, statusCode: StatusCodes.Status200OK);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.SyncRead));

        peer.MapGet("/fleet-dashboard", static async (
            DashboardAssembler assembler,
            CancellationToken cancellationToken) =>
                Results.Ok(await assembler.AssembleAsync(cancellationToken)))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ReadRoster));
    }

    private static void MapSyncAndHandoffRoutes(RouteGroupBuilder peer)
    {
        peer.MapPost("/sync", static async (
            HttpContext http,
            PeerSyncService syncService,
            CancellationToken cancellationToken) =>
        {
            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid sync request body" });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            IncomingSyncResult result = await syncService.HandleIncomingSyncAsync(caller, body, cancellationToken);
            return Results.Json(result.Body, statusCode: result.StatusCode);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.SyncWrite));

        peer.MapPost("/families/pull", static async (
            HttpContext http,
            ParkedFamilyHandoffService handoffService,
            CancellationToken cancellationToken) =>
        {
            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid family pull request body" });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            HandoffEndpointResult result = await handoffService.HandlePullRequestAsync(caller, body, cancellationToken);
            return Results.Json(result.Body, statusCode: result.StatusCode);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.PullParkedFamily));

        peer.MapPost("/families/pull/ack", static async (
            HttpContext http,
            ParkedFamilyHandoffService handoffService,
            CancellationToken cancellationToken) =>
        {
            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid family pull ack body" });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            HandoffEndpointResult result = await handoffService.HandlePullAckAsync(caller, body, cancellationToken);
            return Results.Json(result.Body, statusCode: result.StatusCode);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.PullParkedFamily));
    }

    private static void MapSingleSlotRoutes(RouteGroupBuilder peer)
    {
        peer.MapPost("/import", static async (
            HttpContext http,
            PeerV2ImportHandler handler,
            PeerRegistry localPeers,
            CancellationToken cancellationToken) =>
        {
            PeerV2Protocol.PeerV2ImportRequestBody? body =
                await ReadBodyAsync<PeerV2Protocol.PeerV2ImportRequestBody>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid import request body" });
            }

            Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(body.Email ?? string.Empty);
            if (parsedEmail.IsFailure)
            {
                return Results.BadRequest(new { error = parsedEmail.Error });
            }

            if (PeerV2ImportHandler.ValidateIncomingAccountBlock(body.Account, parsedEmail.Value) is string accountRefusal)
            {
                return Results.BadRequest(new { error = accountRefusal });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(body.TargetSide);
            if (!IsSideAuthorized(caller, targetSide, localPeers))
            {
                return ForbiddenSide(targetSide);
            }

            Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer =
                await handler.ImportAsync(caller.Peer.Machine, body, cancellationToken, caller.Peer.Policy.CommitBudget);
            return answer.Match(
                static done => Results.Ok(done),
                static error => Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));

        peer.MapPost("/import/commit", static async (
            HttpContext http,
            PeerV2ImportHandler handler,
            PeerRegistry localPeers,
            CancellationToken cancellationToken) =>
        {
            PeerV2Protocol.PeerV2CommitBody? body =
                await ReadBodyAsync<PeerV2Protocol.PeerV2CommitBody>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid commit request body" });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(body.TargetSide);
            if (!IsSideAuthorized(caller, targetSide, localPeers))
            {
                return ForbiddenSide(targetSide);
            }

            Result<PeerV2Protocol.PeerV2CommitResultView, string> committed =
                await handler.CommitAsync(caller.Peer.Machine, body, cancellationToken);
            return committed.Match(
                static done => Results.Ok(done),
                static error => Results.Json(
                    new { error },
                    statusCode: PeerV2ImportHandler.IsOwnershipRefusal(error)
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status409Conflict));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));

        peer.MapPost("/import/abort", static async (
            HttpContext http,
            PeerV2ImportHandler handler,
            PeerRegistry localPeers,
            CancellationToken cancellationToken) =>
        {
            PeerV2Protocol.PeerV2CommitBody? body =
                await ReadBodyAsync<PeerV2Protocol.PeerV2CommitBody>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid abort request body" });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(body.TargetSide);
            if (!IsSideAuthorized(caller, targetSide, localPeers))
            {
                return ForbiddenSide(targetSide);
            }

            Result<Unit, string> aborted = await handler.AbortAsync(caller.Peer.Machine, body, cancellationToken);
            return aborted.Match(
                static _ => Results.Ok(new { aborted = true }),
                static error => Results.Json(
                    new { error },
                    statusCode: PeerV2ImportHandler.IsOwnershipRefusal(error)
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status409Conflict));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));

        peer.MapGet("/import-status", static async (
            HttpContext http,
            string? email,
            string? side,
            string? fingerprint,
            PeerV2ImportHandler handler,
            PeerRegistry localPeers,
            CancellationToken cancellationToken) =>
        {
            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(side);
            if (!IsSideAuthorized(caller, targetSide, localPeers))
            {
                return ForbiddenSide(targetSide);
            }

            AccountEmail? parsedEmail = null;
            if (!string.IsNullOrWhiteSpace(email))
            {
                Result<AccountEmail, string> emailResult = AccountEmail.Parse(email);
                if (emailResult.IsFailure)
                {
                    return Results.BadRequest(new { error = emailResult.Error });
                }

                parsedEmail = emailResult.Value;
            }

            SideName? parsedSide = string.IsNullOrWhiteSpace(side) ? null : new SideName(side.Trim());
            RefreshTokenFingerprint? parsedFingerprint = string.IsNullOrWhiteSpace(fingerprint)
                ? null
                : new RefreshTokenFingerprint(fingerprint.Trim());
            Result<PeerV2Protocol.PeerV2ImportStatusView, string> status =
                await handler.StatusAsync(caller.Peer.Machine, parsedEmail, parsedSide, cancellationToken, parsedFingerprint);
            return status.Match(
                static ok => Results.Ok(ok),
                static error => Results.Json(
                    new { error },
                    statusCode: PeerV2ImportHandler.IsOwnershipRefusal(error)
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status503ServiceUnavailable));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));
    }

    private static bool IsSideAuthorized(AuthenticatedPeerContext caller, SideName targetSide, PeerRegistry localPeers)
    {
        bool IsHostedLocally(SideName side) => side == PeerV2ImportHandler.LocalSideName || localPeers.For(side) is not null;
        if (caller.Peer.Policy.IsInboundSideAuthorized(targetSide, IsHostedLocally))
        {
            return true;
        }

        return targetSide == PeerV2ImportHandler.LocalSideName
            && caller.Peer.Policy.IsInboundSideAuthorized(new SideName("local"), IsHostedLocally);
    }

    private static IResult ForbiddenSide(SideName targetSide) =>
        Results.Json(
            new { error = "peer is not authorized for side '" + targetSide.Value + "'" },
            statusCode: StatusCodes.Status403Forbidden);

    private static void MapControlPlaneRoutes(RouteGroupBuilder peer)
    {
        peer.MapPost("/drain/prepare", static async (
            PeerDrainCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            PeerDrainPrepareResult result = await coordinator.PrepareAsync(cancellationToken);
            return result.Ready
                ? Results.Ok(result)
                : Results.Json(result, statusCode: StatusCodes.Status409Conflict);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/drain/commit", static async (
            HttpContext http,
            PeerDrainCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            PeerV2Protocol.PeerV2DrainTokenBody? body =
                await ReadBodyAsync<PeerV2Protocol.PeerV2DrainTokenBody>(http.Request, cancellationToken);
            PeerDrainCommitResult result = await coordinator.CommitAsync(
                body?.Token ?? string.Empty,
                stop => http.Response.OnCompleted(() =>
                {
                    stop();
                    return Task.CompletedTask;
                }),
                cancellationToken);
            return result.Stopped
                ? Results.Ok(result)
                : Results.Json(result, statusCode: StatusCodes.Status409Conflict);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/drain/cancel", static async (
            HttpContext http,
            PeerDrainCoordinator coordinator,
            CancellationToken cancellationToken) =>
        {
            PeerV2Protocol.PeerV2DrainTokenBody? body =
                await ReadBodyAsync<PeerV2Protocol.PeerV2DrainTokenBody>(http.Request, cancellationToken);
            bool cancelled = await coordinator.CancelAsync(body?.Token ?? string.Empty, cancellationToken);
            return Results.Ok(new { cancelled });
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapGet("/roster", static async (
            RosterFile rosterFile,
            CancellationToken cancellationToken) =>
        {
            Roster roster = await rosterFile.ReadAsync(cancellationToken);
            return Results.Ok(roster.Entries.Select(static entry => new { email = entry.Email.Value, alias = entry.Alias, paused = entry.Paused }));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ReadRoster));

        peer.MapPost("/ci-secrets/check", static () => Results.Ok(new { permitted = true }))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.CiSecrets));
    }

    private static void MapPeerControlPlaneMutationRoutes(RouteGroupBuilder peer)
    {
        peer.MapPost("/accounts/{email}/assign", static async (
            string email,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return body is null
                ? Results.BadRequest(new { error = "invalid assign request body" })
                : await AssignEndpoints.AssignSingleFromPeerAsync(email, body, http.RequestServices, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/assign", static async (
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return body is null
                ? Results.BadRequest(new { error = "invalid assign request body" })
                : await AssignEndpoints.AssignBatchFromPeerAsync(body, http.RequestServices, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapGet("/assign/{id}", static (
            string id,
            AssignJobs jobs) =>
                jobs.Find(id) is AssignJob job
                    ? Results.Ok(job.View())
                    : Results.NotFound(new { error = "no assign job with that id is running or finished in the last 10 minutes" }))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPatch("/accounts/{email}", static async (
            string email,
            HttpContext http,
            [AsParameters] RosterEndpoints.PatchServices services,
            CancellationToken cancellationToken) =>
        {
            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return body is null
                ? Results.BadRequest(new { error = "invalid account patch body" })
                : await RosterEndpoints.PatchAccountAsync(email, body, services, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapDelete("/accounts/{email}", static (
            string email,
            bool? logout,
            bool? keepStoredKey,
            HttpContext http,
            CancellationToken cancellationToken) =>
                RosterEndpoints.DeleteAccountAsync(email, logout, keepStoredKey, http.RequestServices, cancellationToken))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/roles/check", static async (
            HttpContext http,
            [AsParameters] RoleEndpoints.RoleCheckServices services,
            CancellationToken cancellationToken) =>
        {
            if (services.Reader is UnavailableGhApiReader)
            {
                return Results.Json(
                    new { error = "gh CLI is unavailable on this peer" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return await RoleEndpoints.CheckRolesAsync(body, services, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/kill-switches", static async (
            HttpContext http,
            [AsParameters] RoleEndpoints.KillSwitchServices services,
            CancellationToken cancellationToken) =>
        {
            if (services.Reader is UnavailableGhApiReader || services.Writer is UnavailableGhVariableWriter)
            {
                return Results.Json(
                    new { error = "gh CLI is unavailable on this peer" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return await RoleEndpoints.SetKillSwitchAsync(body, services, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/refresh", static (
            QuotaRefreshWorker worker,
            QuotaState state,
            TimeProvider timeProvider) =>
                RefreshEndpoints.Start(worker, state, timeProvider, RefreshRequest.All))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/accounts/{email}/refresh", static async (
            string email,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            Result<AccountEmail, string> target = AccountEmail.Parse(email);
            return target.IsFailure
                ? Results.BadRequest(new { error = target.Error })
                : await RefreshEndpoints.RefreshAccountAsync(target.Value, http.RequestServices, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/remote-switch", static async (
            HttpContext http,
            FleetRuntimeConfig runtimeConfig,
            LiveDirectorySwitch liveSwitch,
            RemoteControlRestartLock restartLock,
            WslSwitch wslSwitch,
            PeerRegistry localPeers,
            QuotaRefreshWorker worker,
            QuotaRefresh refresh,
            PeerSyncTrigger syncTrigger,
            CancellationToken cancellationToken) =>
        {
            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            if (RefusalIfPaused(runtimeConfig, caller) is IResult pausedRefusal)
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
            if (!IsSideAuthorized(caller, targetSide, localPeers))
            {
                return ForbiddenSide(targetSide);
            }

            await worker.YieldAsync(cancellationToken);
            Result<Unit, SwitchRefusal> retried = await refresh.RetryPausedLoginAsync(parsedEmail.Value, cancellationToken);
            if (retried.IsFailure)
            {
                return RemoteSwitchRefusal(retried.Error);
            }

            string machineId = runtimeConfig.Machine.Id.Value;
            if (targetSide == PeerV2ImportHandler.LocalSideName)
            {
                if (!restartLock.TryEnter())
                {
                    return RemoteSwitchRefusal(SwitchRefusal.MutationInProgress);
                }

                Result<SwitchOutcome, SwitchRefusal> localOutcome;
                try
                {
                    localOutcome = await liveSwitch.SwitchToAsync(parsedEmail.Value, cancellationToken);
                }
                finally
                {
                    restartLock.Release();
                }

                if (localOutcome.IsFailure)
                {
                    return RemoteSwitchRefusal(localOutcome.Error);
                }

                syncTrigger.NotifyLocalMutation();
                return Results.Ok(new
                {
                    machine = machineId,
                    side = targetSide.Value,
                    now = localOutcome.Value.Now.Value,
                    parkedAs = localOutcome.Value.ParkedAs?.Value,
                    at = localOutcome.Value.At,
                    mode = "local",
                });
            }

            if (localPeers.For(targetSide) is null)
            {
                return Results.BadRequest(new { error = "unknown side '" + targetSide.Value + "' on this machine" });
            }

            Result<WslSwitchOutcome, SwitchRefusal> sideOutcome = await wslSwitch.SwitchToAsync(
                targetSide,
                parsedEmail.Value,
                quarantineForeignFamily: false,
                cancellationToken);
            if (sideOutcome.IsFailure)
            {
                return RemoteSwitchRefusal(sideOutcome.Error);
            }

            syncTrigger.NotifyLocalMutation();
            return Results.Ok(new
            {
                machine = machineId,
                side = targetSide.Value,
                now = sideOutcome.Value.Now?.Value ?? parsedEmail.Value.Value,
                parkedAs = sideOutcome.Value.ParkedAs?.Value,
                at = sideOutcome.Value.At,
                mode = "local",
            });
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/remote-release", static async (
            HttpContext http,
            FleetRuntimeConfig runtimeConfig,
            WslSwitch wslSwitch,
            PeerRegistry localPeers,
            QuotaRefreshWorker worker,
            PeerSyncTrigger syncTrigger,
            CancellationToken cancellationToken) =>
        {
            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            if (RefusalIfPaused(runtimeConfig, caller) is IResult pausedRefusal)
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
            if (!IsSideAuthorized(caller, targetSide, localPeers))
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

            if (localPeers.For(targetSide) is null)
            {
                return Results.BadRequest(new { error = "unknown side '" + targetSide.Value + "' on this machine" });
            }

            await worker.YieldAsync(cancellationToken);
            Result<WslSwitchOutcome, SwitchRefusal> releaseOutcome =
                await wslSwitch.ReleaseAsync(targetSide, quarantineForeignFamily: false, cancellationToken);
            if (releaseOutcome.IsFailure)
            {
                return RemoteSwitchRefusal(releaseOutcome.Error);
            }

            syncTrigger.NotifyLocalMutation();
            return Results.Ok(new
            {
                machine = runtimeConfig.Machine.Id.Value,
                side = targetSide.Value,
                now = (string?)null,
                parkedAs = releaseOutcome.Value.ParkedAs?.Value,
                at = releaseOutcome.Value.At,
            });
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));
    }

    private static IResult? RefusalIfPaused(FleetRuntimeConfig runtimeConfig, AuthenticatedPeerContext caller)
    {
        if (runtimeConfig.SyncPaused)
        {
            return Results.Json(
                new { error = "sync is paused on this machine", syncPaused = true },
                statusCode: StatusCodes.Status409Conflict);
        }

        if (caller.Peer.Paused)
        {
            return Results.Json(
                new { error = "sync is paused for peer " + caller.Peer.Machine.Value, paused = true },
                statusCode: StatusCodes.Status409Conflict);
        }

        return null;
    }

    private static IResult RemoteSwitchRefusal(SwitchRefusal refusal)
    {
        var view = SwitchRefusalView.Of(refusal);
        bool needsCredentials = refusal is SwitchRefusal.TargetHasNoCredentials
            or SwitchRefusal.NoFreeSessionFamily
            or SwitchRefusal.HeldByOtherSide;
        return Results.Json(
            new
            {
                refusal = view.Refusal,
                message = view.Message,
                needsCredentials,
            },
            statusCode: StatusCodes.Status409Conflict);
    }

    private static async Task<T?> ReadBodyAsync<T>(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            request.Body.Position = 0;
            return await JsonSerializer.DeserializeAsync<T>(request.Body, PeerV2Protocol.JsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}

/// <summary>Declares the peer capability enforced by the group-level fail-closed filter.</summary>
internal sealed record RequiredPeerCapability(PeerCapability Capability);
