using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Observability;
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
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class PeerV2Endpoints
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
        peer.MapPost("/import", ImportAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));

        peer.MapPost("/import/commit", CommitImportAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));

        peer.MapPost("/import/abort", AbortImportAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));

        peer.MapGet("/import-status", ReadImportStatusAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));
    }

    private static async Task<IResult> ImportAsync(
        HttpContext http,
        PeerV2ImportHandler handler,
        CancellationToken cancellationToken)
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
    }

    private static async Task<IResult> CommitImportAsync(
        HttpContext http,
        PeerV2ImportHandler handler,
        AppEventBus eventBus,
        CancellationToken cancellationToken)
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
        if (committed is { IsSuccess: true, Value: { AlreadyImported: false } imported })
        {
            if (targetSide == PeerV2ImportHandler.LocalSideName)
            {
                SwitchEndpoints.PublishLocalSwitch(eventBus, body.Email!, imported.Outgoing);
            }
            else
            {
                SideEndpoints.PublishSideSwitch(eventBus, targetSide, body.Email!, imported.Outgoing);
            }
        }

        return committed.Match(
            static done => Results.Ok(done),
            static error => ImportFailure(error, StatusCodes.Status409Conflict));
    }

    private static async Task<IResult> AbortImportAsync(
        HttpContext http,
        PeerV2ImportHandler handler,
        CancellationToken cancellationToken)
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
    }

    private static async Task<IResult> ReadImportStatusAsync(
        HttpContext http,
        string? email,
        string? side,
        string? fingerprint,
        PeerV2ImportHandler handler,
        CancellationToken cancellationToken)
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
        peer.MapPost("/accounts/{email}/assign", AssignAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/assign", AssignBatchAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapGet("/assign/{id}", static (
            string id,
            AssignJobs jobs) =>
                jobs.Find(id) is AssignJob job
                    ? Results.Ok(job.View())
                    : Results.NotFound(new { error = "no assign job with that id is running or finished in the last 10 minutes" }))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPatch("/accounts/{email}", PatchAccountAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapDelete("/accounts/{email}", static (
            string email,
            bool? logout,
            bool? keepStoredKey,
            HttpContext http,
            CancellationToken cancellationToken) =>
                RosterEndpoints.DeleteAccountAsync(email, logout, keepStoredKey, http.RequestServices, cancellationToken))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/roles/check", CheckRolesAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/kill-switches", SetKillSwitchAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/refresh", RefreshAsync)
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

        peer.MapPost("/remote-switch", RemoteSwitchAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/remote-release", RemoteReleaseAsync)
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));
    }

    private static async Task<IResult> AssignAsync(
        string email,
        HttpContext http,
        [AsParameters] AssignEndpoints.Services services,
        CancellationToken cancellationToken)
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
    }

    private static async Task<IResult> AssignBatchAsync(
        HttpContext http,
        [AsParameters] AssignEndpoints.Services services,
        CancellationToken cancellationToken)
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
    }

    private static async Task<IResult> PatchAccountAsync(
        string email,
        HttpContext http,
        [AsParameters] RosterEndpoints.PatchServices services,
        CancellationToken cancellationToken)
    {
        JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
        return body is null
            ? Results.BadRequest(new { error = "invalid account patch body" })
            : await RosterEndpoints.PatchAccountAsync(email, body, services, cancellationToken);
    }

    private static async Task<IResult> CheckRolesAsync(
        HttpContext http,
        [AsParameters] RoleEndpoints.RoleCheckServices services,
        CancellationToken cancellationToken)
    {
        if (services.Reader is UnavailableGhApiReader)
        {
            return Results.Json(
                new { error = "gh CLI is unavailable on this peer" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
        return await RoleEndpoints.CheckRolesAsync(body, services, cancellationToken);
    }

    private static async Task<IResult> SetKillSwitchAsync(
        HttpContext http,
        [AsParameters] RoleEndpoints.KillSwitchServices services,
        CancellationToken cancellationToken)
    {
        if (services.Reader is UnavailableGhApiReader || services.Writer is UnavailableGhVariableWriter)
        {
            return Results.Json(
                new { error = "gh CLI is unavailable on this peer" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
        return await RoleEndpoints.SetKillSwitchAsync(body, services, cancellationToken);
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
        bool needsCredentials = NeedsCredentials(refusal);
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
