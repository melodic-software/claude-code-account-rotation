using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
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
        MapSingleSlotRoutes(peer);
        MapTravelReservePeerRoutes(peer);
        MapControlPlaneRoutes(peer);
        MapPrimaryControlPlaneMutationRoutes(peer);
    }

    private static void MapTelemetryRoutes(RouteGroupBuilder peer)
    {
        peer.MapGet("/dashboard", static async (
            PeerV2ImportHandler handler,
            CancellationToken cancellationToken) =>
                Results.Ok(await handler.ReadDashboardAsync(cancellationToken)))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ReportTelemetry));

        peer.MapGet("/fleet-dashboard", static async (
            ClaudeCodeAccountRotationConfiguration configuration,
            DashboardAssembler assembler,
            CancellationToken cancellationToken) =>
                configuration.Machine?.Role == MachineRole.Edge
                    ? Results.Json(
                        new { error = "fleet dashboard is served by the primary store, not an edge host" },
                        statusCode: StatusCodes.Status409Conflict)
                    : Results.Ok(await assembler.AssembleAsync(cancellationToken)))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ReadRoster));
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

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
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

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            SideName targetSide = PeerV2ImportHandler.ResolveTargetSide(body.TargetSide);
            if (!IsSideAuthorized(caller, targetSide))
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
            if (!IsSideAuthorized(caller, targetSide))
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
            CancellationToken cancellationToken) =>
        {
            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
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
                static error => Results.Json(
                    new { error },
                    statusCode: PeerV2ImportHandler.IsOwnershipRefusal(error)
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status503ServiceUnavailable));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ExchangeSingleSlot));
    }

    private static bool IsSideAuthorized(AuthenticatedPeerContext caller, SideName targetSide) =>
        caller.Peer.Policy.Sides.Contains(targetSide);

    private static IResult ForbiddenSide(SideName targetSide) =>
        Results.Json(
            new { error = "peer is not authorized for side '" + targetSide.Value + "'" },
            statusCode: StatusCodes.Status403Forbidden);

    private static void MapTravelReservePeerRoutes(RouteGroupBuilder peer)
    {
        peer.MapGet("/travel-reserve/slots", static async (
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return Results.Json(new { error = "travel reserve slots are served by the primary store" }, statusCode: StatusCodes.Status409Conflict);
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            if (!IsSideAuthorized(caller, TravelReserveRules.ReserveSide))
            {
                return ForbiddenSide(TravelReserveRules.ReserveSide);
            }

            IReadOnlyList<TravelReserveLease> leases = await reserve.ListPrimaryReserveLeasesAsync(cancellationToken);
            return Results.Ok(new
            {
                slots = leases
                    .Where(lease => lease.HolderMachine == caller.Peer.Machine)
                    .Select(static lease => new
                    {
                        email = lease.Email.Value,
                        holderMachine = lease.HolderMachine.Value,
                        fingerprint = lease.Fingerprint.Sha256Hex,
                        checkedOutAt = lease.CheckedOutAt,
                    })
                    .ToArray(),
            });
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.TravelReserve));

        peer.MapPost("/travel-reserve/checkout", static async (
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return Results.Json(new { error = "travel reserve checkout is served by the primary store" }, statusCode: StatusCodes.Status409Conflict);
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            Result<AccountEmail, string> email = AccountEmail.Parse(PeerText(body, "email") ?? string.Empty);
            if (email.IsFailure)
            {
                return Results.BadRequest(new { error = email.Error });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            if (!IsSideAuthorized(caller, TravelReserveRules.ReserveSide))
            {
                return ForbiddenSide(TravelReserveRules.ReserveSide);
            }

            Result<TravelReserveCheckoutPayload, string> checkedOut =
                await reserve.CheckoutAsync(email.Value, caller.Peer.Machine, cancellationToken, caller.Peer.Policy.Scope);
            return checkedOut.Match(
                static payload => Results.Ok(new
                {
                    email = payload.Lease.Email.Value,
                    holderMachine = payload.Lease.HolderMachine.Value,
                    fingerprint = payload.Lease.Fingerprint.Sha256Hex,
                    checkedOutAt = payload.Lease.CheckedOutAt,
                    account = payload.AccountBlock,
                    sealedCredentials = PeerV2Protocol.ToWire(payload.SealedCredentials),
                }),
                static error => Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.TravelReserve));

        peer.MapPost("/travel-reserve/checkout/ack", static async (
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return Results.Json(new { error = "travel reserve ack is served by the primary store" }, statusCode: StatusCodes.Status409Conflict);
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            Result<AccountEmail, string> email = AccountEmail.Parse(PeerText(body, "email") ?? string.Empty);
            if (email.IsFailure)
            {
                return Results.BadRequest(new { error = email.Error });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            if (!IsSideAuthorized(caller, TravelReserveRules.ReserveSide))
            {
                return ForbiddenSide(TravelReserveRules.ReserveSide);
            }

            Result<Unit, string> acked = await reserve.AcknowledgeCheckoutAsync(email.Value, caller.Peer.Machine, cancellationToken);
            return acked.Match(
                static _ => Results.Ok(new { acknowledged = true }),
                static error => Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict));
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.TravelReserve));

        peer.MapPost("/travel-reserve/checkin", static async (
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return Results.Json(new { error = "travel reserve checkin is served by the primary store" }, statusCode: StatusCodes.Status409Conflict);
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            Result<AccountEmail, string> email = AccountEmail.Parse(PeerText(body, "email") ?? string.Empty);
            if (email.IsFailure)
            {
                return Results.BadRequest(new { error = email.Error });
            }

            string? fingerprint = PeerText(body, "fingerprint");
            if (string.IsNullOrWhiteSpace(fingerprint))
            {
                return Results.BadRequest(new { error = "fingerprint is required" });
            }

            PeerV2Protocol.SealedPayloadWire? wire = body?["sealedReturn"] is JsonObject sealedObj
                ? new PeerV2Protocol.SealedPayloadWire(
                    PeerText(sealedObj, "keyId") ?? string.Empty,
                    PeerText(sealedObj, "nonce") ?? string.Empty,
                    PeerText(sealedObj, "ciphertext") ?? string.Empty,
                    PeerText(sealedObj, "tag") ?? string.Empty)
                : null;
            Result<SealedPeerPayload, string> sealedReturn = PeerV2Protocol.FromWire(wire);
            if (sealedReturn.IsFailure)
            {
                return Results.BadRequest(new { error = sealedReturn.Error });
            }

            var caller = (AuthenticatedPeerContext)http.Items[typeof(AuthenticatedPeerContext)]!;
            if (!IsSideAuthorized(caller, TravelReserveRules.ReserveSide))
            {
                return ForbiddenSide(TravelReserveRules.ReserveSide);
            }

            Result<RefreshTokenFingerprint, string> checkedIn = await reserve.CheckinAsync(
                new TravelReserveCheckinRequest(email.Value, caller.Peer.Machine, sealedReturn.Value, new RefreshTokenFingerprint(fingerprint)),
                cancellationToken);
            if (checkedIn.IsSuccess)
            {
                return Results.Ok(new { checkedIn = true, fingerprint = checkedIn.Value.Sha256Hex });
            }

            bool stillReservedByCaller = await reserve.IsStillReservedByAsync(email.Value, caller.Peer.Machine, cancellationToken);
            return Results.Json(
                new { error = checkedIn.Error, stillReservedByCaller },
                statusCode: StatusCodes.Status409Conflict);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.TravelReserve));
    }

    private static string? PeerText(JsonObject? raw, string key) =>
        raw?[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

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

    private static void MapPrimaryControlPlaneMutationRoutes(RouteGroupBuilder peer)
    {
        peer.MapPost("/accounts/{email}/assign", static async (
            string email,
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryControlPlaneRefusal();
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return body is null
                ? Results.BadRequest(new { error = "invalid assign request body" })
                : await AssignEndpoints.AssignSingleFromPeerAsync(email, body, http.RequestServices, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/assign", static async (
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryControlPlaneRefusal();
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return body is null
                ? Results.BadRequest(new { error = "invalid assign request body" })
                : await AssignEndpoints.AssignBatchFromPeerAsync(body, http.RequestServices, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapGet("/assign/{id}", static (
            string id,
            ClaudeCodeAccountRotationConfiguration configuration,
            AssignJobs jobs) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryControlPlaneRefusal();
            }

            return jobs.Find(id) is AssignJob job
                ? Results.Ok(job.View())
                : Results.NotFound(new { error = "no assign job with that id is running or finished in the last 10 minutes" });
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPatch("/accounts/{email}", static async (
            string email,
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            [AsParameters] RosterEndpoints.PatchServices services,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryControlPlaneRefusal();
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return body is null
                ? Results.BadRequest(new { error = "invalid account patch body" })
                : await RosterEndpoints.PatchAccountAsync(email, body, services, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapDelete("/accounts/{email}", static async (
            string email,
            bool? logout,
            bool? keepStoredKey,
            HttpContext http,
            CancellationToken cancellationToken) =>
        {
            ClaudeCodeAccountRotationConfiguration configuration = http.RequestServices.GetRequiredService<ClaudeCodeAccountRotationConfiguration>();
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryControlPlaneRefusal();
            }

            return await RosterEndpoints.DeleteAccountAsync(email, logout, keepStoredKey, http.RequestServices, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/roles/check", static async (
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            [AsParameters] RoleEndpoints.RoleCheckServices services,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryControlPlaneRefusal();
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return await RoleEndpoints.CheckRolesAsync(body, services, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/kill-switches", static async (
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            [AsParameters] RoleEndpoints.KillSwitchServices services,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryControlPlaneRefusal();
            }

            JsonObject? body = await ReadBodyAsync<JsonObject>(http.Request, cancellationToken);
            return await RoleEndpoints.SetKillSwitchAsync(body, services, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/refresh", static (
            ClaudeCodeAccountRotationConfiguration configuration,
            QuotaRefreshWorker worker,
            QuotaState state,
            TimeProvider timeProvider) =>
                configuration.Machine?.Role == MachineRole.Edge
                    ? PrimaryControlPlaneRefusal()
                    : RefreshEndpoints.Start(worker, state, timeProvider, RefreshRequest.All))
            .WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));

        peer.MapPost("/accounts/{email}/refresh", static async (
            string email,
            HttpContext http,
            ClaudeCodeAccountRotationConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryControlPlaneRefusal();
            }

            Result<AccountEmail, string> target = AccountEmail.Parse(email);
            return target.IsFailure
                ? Results.BadRequest(new { error = target.Error })
                : await RefreshEndpoints.RefreshAccountAsync(target.Value, http.RequestServices, cancellationToken);
        }).WithMetadata(new RequiredPeerCapability(PeerCapability.ControlPlane));
    }

    private static IResult PrimaryControlPlaneRefusal() =>
        Results.Json(
            new { error = "control-plane mutations are served by the primary store, not an edge host" },
            statusCode: StatusCodes.Status409Conflict);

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
