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
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class PeerV2Endpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder peer = routes.MapGroup("/api/peer");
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
            AuthenticatedPeerContext caller = Caller(http);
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

        peer.MapGet("/status", static async (
            HttpContext http,
            [AsParameters] AutomationEndpoints.StatusServices services,
            CancellationToken cancellationToken) =>
        {
            AuthenticatedPeerContext caller = Caller(http);
            if (RefusalIfPaused(services.RuntimeConfig, caller) is IResult pausedRefusal)
            {
                return pausedRefusal;
            }

            (_, string json) = await AutomationEndpoints.BuildLocalStatusAsync(services, sanitizeForPeer: true, cancellationToken);
            var parsed = JsonNode.Parse(json);
            return parsed is not JsonObject obj || PeerPayloadSanitizer.ContainsForbiddenSecretKey(obj)
                ? Results.Json(new { error = "status payload failed sanitization check" }, statusCode: StatusCodes.Status500InternalServerError)
                : Results.Content(json, "application/json; charset=utf-8", System.Text.Encoding.UTF8);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.SyncRead));

        peer.MapGet("/diagnostics", static async (
            HttpContext http,
            int? limit,
            [AsParameters] AutomationEndpoints.DiagnosticsServices services,
            CancellationToken cancellationToken) =>
        {
            AuthenticatedPeerContext caller = Caller(http);
            if (RefusalIfPaused(services.RuntimeConfig, caller) is IResult pausedRefusal)
            {
                return pausedRefusal;
            }

            object payload = await AutomationEndpoints.BuildLocalDiagnosticsAsync(limit, services, sanitizeForPeer: true, cancellationToken);
            string json = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
            var parsed = JsonNode.Parse(json);
            return parsed is not JsonObject obj || PeerPayloadSanitizer.ContainsForbiddenSecretKey(obj)
                ? Results.Json(new { error = "diagnostics payload failed sanitization check" }, statusCode: StatusCodes.Status500InternalServerError)
                : Results.Content(json, "application/json; charset=utf-8", System.Text.Encoding.UTF8);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.SyncRead));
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

            AuthenticatedPeerContext caller = Caller(http);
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

            AuthenticatedPeerContext caller = Caller(http);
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

            AuthenticatedPeerContext caller = Caller(http);
            HandoffEndpointResult result = await handoffService.HandlePullAckAsync(caller, body, cancellationToken);
            return Results.Json(result.Body, statusCode: result.StatusCode);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.PullParkedFamily));
    }

    private static void MapSingleSlotRoutes(RouteGroupBuilder peer)
    {
        peer.MapPost("/import", static async (
            HttpContext http,
            PeerV2ImportHandler handler,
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

            AuthenticatedPeerContext caller = Caller(http);
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(body.TargetSide);
            if (!IsSideAuthorized(caller, targetSide))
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
            CancellationToken cancellationToken) =>
        {
            PeerV2Protocol.PeerV2CommitBody? body =
                await ReadBodyAsync<PeerV2Protocol.PeerV2CommitBody>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid commit request body" });
            }

            AuthenticatedPeerContext caller = Caller(http);
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(body.TargetSide);
            if (!IsSideAuthorized(caller, targetSide))
            {
                return ForbiddenSide(targetSide);
            }

            Result<PeerV2Protocol.PeerV2CommitResultView, string> committed =
                await handler.CommitAsync(caller.Peer.Machine, body, cancellationToken);
            return committed.Match(
                static done => Results.Ok(done),
                static error => ImportFailure(error, StatusCodes.Status409Conflict));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));

        peer.MapPost("/import/abort", static async (
            HttpContext http,
            PeerV2ImportHandler handler,
            CancellationToken cancellationToken) =>
        {
            PeerV2Protocol.PeerV2CommitBody? body =
                await ReadBodyAsync<PeerV2Protocol.PeerV2CommitBody>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid abort request body" });
            }

            AuthenticatedPeerContext caller = Caller(http);
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(body.TargetSide);
            if (!IsSideAuthorized(caller, targetSide))
            {
                return ForbiddenSide(targetSide);
            }

            Result<Unit, string> aborted = await handler.AbortAsync(caller.Peer.Machine, body, cancellationToken);
            return aborted.Match(
                static _ => Results.Ok(new { aborted = true }),
                static error => ImportFailure(error, StatusCodes.Status409Conflict));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));

        peer.MapGet("/import-status", static async (
            HttpContext http,
            string? email,
            string? side,
            string? fingerprint,
            PeerV2ImportHandler handler,
            CancellationToken cancellationToken) =>
        {
            AuthenticatedPeerContext caller = Caller(http);
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(side);
            if (!IsSideAuthorized(caller, targetSide))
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
                static error => ImportFailure(error, StatusCodes.Status503ServiceUnavailable));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));
    }

    private static AuthenticatedPeerContext Caller(HttpContext http) =>
        (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;

    private static IResult ImportFailure(string error, int otherwise) =>
        Results.Json(
            new { error },
            statusCode: PeerV2ImportHandler.IsOwnershipRefusal(error) ? StatusCodes.Status403Forbidden : otherwise);

    private static bool IsSideAuthorized(AuthenticatedPeerContext caller, SideName targetSide) =>
        caller.Peer.Policy.IsInboundSideAuthorized(targetSide)
        || (targetSide == PeerV2ImportHandler.LocalSideName
            && caller.Peer.Policy.IsInboundSideAuthorized(new SideName("local")));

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
            [AsParameters] AssignEndpoints.Services services,
            CancellationToken cancellationToken) =>
        {
            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid assign request body" });
            }

            Result<AssignEndpoints.AssignGuardOptions, string> guards = AssignEndpoints.ReadGuardOptions(http.Request, body);
            return guards.IsFailure
                ? Results.BadRequest(new { error = guards.Error })
                : await AssignEndpoints.AssignAsync(email, body, services, cancellationToken, guards.Value);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/assign", static async (
            HttpContext http,
            [AsParameters] AssignEndpoints.Services services,
            CancellationToken cancellationToken) =>
        {
            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            if (body is null)
            {
                return Results.BadRequest(new { error = "invalid assign request body" });
            }

            Result<AssignEndpoints.AssignGuardOptions, string> guards = AssignEndpoints.ReadGuardOptions(http.Request, body);
            return guards.IsFailure
                ? Results.BadRequest(new { error = guards.Error })
                : await AssignEndpoints.AssignBatchAsync(body, services, cancellationToken, guards.Value);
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

        peer.MapPost("/refresh", static async (
            HttpContext http,
            FleetRuntimeConfig runtimeConfig,
            QuotaRefreshWorker worker,
            QuotaState state,
            ClaudeStateFile stateFile,
            ProfileFolderStore profiles,
            RosterFile rosterFile,
            TimeProvider timeProvider,
            CancellationToken cancellationToken) =>
        {
            AuthenticatedPeerContext caller = Caller(http);
            if (RefusalIfPaused(runtimeConfig, caller) is IResult pausedRefusal)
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
            if (target.IsFailure)
            {
                return Results.BadRequest(new { error = target.Error });
            }

            if (!await RefreshEndpoints.KnownAsync(target.Value, stateFile, profiles, rosterFile, cancellationToken))
            {
                return Results.NotFound(new { error = "This machine has no account called " + target.Value.Value + "." });
            }

            DateTimeOffset now = timeProvider.GetUtcNow();
            if (state.LockedUntil(now) is DateTimeOffset lockedUntil)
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

            if (RefreshEndpoints.Claim(worker, state, timeProvider, RefreshRequest.One(target.Value)) is IResult refused)
            {
                return refused;
            }

            if (!wait)
            {
                return Results.Json(new { started = true }, statusCode: StatusCodes.Status202Accepted);
            }

            Task run = state.CurrentRun;
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                await run.WaitAsync(bounded.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Results.Json(new { started = true, finished = false }, statusCode: StatusCodes.Status202Accepted);
            }

            RefreshOutcome? outcome = state.OutcomeFor(target.Value);
            UsageSnapshot? snapshot = state.LatestFor(target.Value);
            JsonObject response = new()
            {
                ["finished"] = true,
                ["email"] = target.Value.Value,
                ["outcome"] = outcome?.Kind.ToString(),
                ["failureReason"] = outcome is null ? null : RefreshFailureReasons.ToWireCode(outcome.EffectiveFailureReason),
                ["message"] = outcome?.Message,
                ["retryAt"] = outcome?.RetryAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["recordedAt"] = outcome?.RecordedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["snapshot"] = snapshot is null ? null : PeerSyncJson.UsageSnapshotToJson(snapshot),
            };
            return PeerPayloadSanitizer.ContainsForbiddenSecretKey(response)
                ? Results.Json(new { error = "refresh response failed sanitization check" }, statusCode: StatusCodes.Status500InternalServerError)
                : Results.Json(response, statusCode: StatusCodes.Status200OK);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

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
            RateLimitsTeeFileReader tee,
            DashboardState dashboardState,
            IRemoteControlTask remoteControl,
            RemoteControlRestartLock restartLock,
            WslSwitch wslSwitch,
            PeerRegistry localPeers,
            QuotaRefreshWorker worker,
            QuotaRefresh refresh,
            RosterFile rosterFile,
            ParkedFamilyHandoffService handoffService,
            PeerSyncTrigger syncTrigger,
            CancellationToken cancellationToken) =>
        {
            AuthenticatedPeerContext caller = Caller(http);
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
            if (!IsSideAuthorized(caller, targetSide))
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

                Result<bool, string> remoteControlState;
                bool remoteControlWasRunning;
                StatuslineSnapshot? before;
                Result<SwitchOutcome, SwitchRefusal> localOutcome;
                bool restarted = false;
                string? remoteControlWarning = null;
                try
                {
                    remoteControlState = await remoteControl.IsRunningAsync(cancellationToken);
                    remoteControlWasRunning = remoteControlState.IsFailure || remoteControlState.Value;
                    before = await tee.ReadAsync(cancellationToken);

                    localOutcome = await liveSwitch.SwitchToAsync(parsedEmail.Value, cancellationToken);
                    if (localOutcome.IsFailure
                        && localOutcome.Error is SwitchRefusal.TargetHasNoCredentials or SwitchRefusal.NoFreeSessionFamily or SwitchRefusal.HeldByOtherSide
                        && (await rosterFile.ReadAsync(cancellationToken)).Find(parsedEmail.Value) is not null)
                    {
                        Result<ParkedFamilyPullResult, string> pulled = await handoffService.TryPullFromFleetAsync(
                            parsedEmail.Value,
                            cancellationToken,
                            excludePeer: caller.Peer.Machine,
                            originatingPeer: caller.Peer.Machine);
                        if (pulled.IsSuccess)
                        {
                            localOutcome = await liveSwitch.SwitchToAsync(parsedEmail.Value, cancellationToken);
                        }
                    }

                    if (localOutcome.IsSuccess)
                    {
                        PreSwitchWindows? windows = before is null
                            ? null
                            : new PreSwitchWindows(before.FiveHourResetsAt, before.SevenDayResetsAt);
                        dashboardState.Publish(current => current with { PreSwitchWindows = windows });
                        syncTrigger.NotifyLocalMutation();

                        if (remoteControlWasRunning)
                        {
                            (restarted, remoteControlWarning) = await SwitchEndpoints.RestartRemoteControlAsync(
                                remoteControl,
                                localOutcome.Value,
                                startIfStopped: remoteControlState.IsSuccess);
                        }
                    }
                }
                finally
                {
                    restartLock.Release();
                }

                if (localOutcome.IsFailure)
                {
                    return RemoteSwitchRefusal(localOutcome.Error);
                }

                return Results.Ok(new
                {
                    machine = machineId,
                    side = targetSide.Value,
                    now = localOutcome.Value.Now.Value,
                    parkedAs = localOutcome.Value.ParkedAs?.Value,
                    at = localOutcome.Value.At,
                    mode = "local",
                    remoteControlRestarted = restarted,
                    remoteControlWarning,
                });
            }

            if (localPeers.For(targetSide) is null)
            {
                return Results.BadRequest(new { error = "unknown side '" + targetSide.Value + "' on this machine" });
            }

            StatuslineSnapshot? beforeSide = (await wslSwitch.ReadSideAsync(targetSide, cancellationToken)).Usage;
            Result<WslSwitchOutcome, SwitchRefusal> sideOutcome = await wslSwitch.SwitchToAsync(
                targetSide,
                parsedEmail.Value,
                quarantineForeignFamily: false,
                cancellationToken);
            if (sideOutcome.IsFailure
                && sideOutcome.Error is SwitchRefusal.TargetHasNoCredentials or SwitchRefusal.NoFreeSessionFamily or SwitchRefusal.HeldByOtherSide
                && (await rosterFile.ReadAsync(cancellationToken)).Find(parsedEmail.Value) is not null)
            {
                Result<ParkedFamilyPullResult, string> pulled = await handoffService.TryPullFromFleetAsync(
                    parsedEmail.Value,
                    cancellationToken,
                    excludePeer: caller.Peer.Machine,
                    originatingPeer: caller.Peer.Machine);
                if (pulled.IsSuccess)
                {
                    sideOutcome = await wslSwitch.SwitchToAsync(
                        targetSide,
                        parsedEmail.Value,
                        quarantineForeignFamily: false,
                        cancellationToken);
                }
            }

            if (sideOutcome.IsFailure)
            {
                return RemoteSwitchRefusal(sideOutcome.Error);
            }

            PreSwitchWindows? sideWindows = beforeSide is null
                ? null
                : new PreSwitchWindows(beforeSide.FiveHourResetsAt, beforeSide.SevenDayResetsAt);
            dashboardState.Publish(current => current.WithSidePreSwitchWindows(targetSide, sideWindows));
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
            AuthenticatedPeerContext caller = Caller(http);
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

    private static async Task<T?> ReadOptionalBodyAsync<T>(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.Body.Length == 0)
        {
            return default;
        }

        return await ReadBodyAsync<T>(request, cancellationToken);
    }
}

internal sealed record RequiredPeerCapability(PeerCapability Capability);
