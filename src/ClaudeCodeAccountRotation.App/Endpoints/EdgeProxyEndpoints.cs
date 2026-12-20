using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Edge-mode status, offline-degraded dashboard, fail-closed control-plane
/// proxy routes, and travel-reserve checkout/checkin/listing routes.
/// </summary>
internal static class EdgeProxyEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        MapEdgeRoutes(routes, mutations);
        MapTravelReserveRoutes(routes, mutations);
    }

    internal static bool IsEdge(HttpContext http) =>
        http.RequestServices.GetRequiredService<ClaudeCodeAccountRotationConfiguration>().Machine?.Role == MachineRole.Edge;

    internal static async Task<IResult> ProxyJsonMutationAsync(
        string method,
        string peerPath,
        JsonObject? body,
        HttpContext http)
    {
        FleetEdgeProxyService edge = http.RequestServices.GetRequiredService<FleetEdgeProxyService>();
        byte[] bytes = body is null ? [] : Encoding.UTF8.GetBytes(body.ToJsonString());
        string pathAndQuery = peerPath + http.Request.QueryString.Value;
        EdgeProxyMutationResult result = await edge.ProxyMutationAsync(method, pathAndQuery, bytes, http.RequestAborted);
        return Results.Content(result.Body, "application/json", statusCode: result.StatusCode);
    }

    private static void MapEdgeRoutes(IEndpointRouteBuilder routes, RouteGroupBuilder mutations)
    {
        routes.MapGet("/api/edge/status", static async (
            ClaudeCodeAccountRotationConfiguration configuration,
            FleetEdgeProxyService edge,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role != MachineRole.Edge)
            {
                return EdgeOnlyRefusal();
            }

            EdgeStatus status = await edge.GetStatusAsync(cancellationToken);
            return Results.Ok(new
            {
                mode = status.Mode == EdgeConnectionMode.OnlineProxied ? "onlineProxied" : "offlineDegraded",
                primaryMachine = status.PrimaryMachine?.Value,
                lastSyncedAt = status.LastSyncedAt,
                reserveSlotCount = status.ReserveSlotCount,
                detail = status.Detail,
            });
        });

        routes.MapGet("/api/edge/dashboard", static async (
            ClaudeCodeAccountRotationConfiguration configuration,
            FleetEdgeProxyService edge,
            CancellationToken cancellationToken) =>
                configuration.Machine?.Role != MachineRole.Edge
                    ? EdgeOnlyRefusal()
                    : Results.Ok(await edge.GetDashboardAsync(cancellationToken)));

        mutations.MapPost("/edge/assign", static (HttpContext http, ClaudeCodeAccountRotationConfiguration configuration, FleetEdgeProxyService edge, CancellationToken ct) =>
            configuration.Machine?.Role != MachineRole.Edge
                ? Task.FromResult(EdgeOnlyRefusal())
                : ForwardMutationAsync(http, "POST", "/api/peer/v2/assign", edge, ct));

        mutations.MapPatch("/edge/accounts/{email}", static async (string email, HttpContext http, ClaudeCodeAccountRotationConfiguration configuration, FleetEdgeProxyService edge, CancellationToken ct) =>
        {
            if (configuration.Machine?.Role != MachineRole.Edge)
            {
                return EdgeOnlyRefusal();
            }

            Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
            return parsed.IsFailure
                ? Results.BadRequest(new { error = parsed.Error })
                : await ForwardMutationAsync(http, "PATCH", "/api/peer/v2/accounts/" + Uri.EscapeDataString(parsed.Value.Value), edge, ct);
        });

        mutations.MapPost("/edge/roles/check", static (HttpContext http, ClaudeCodeAccountRotationConfiguration configuration, FleetEdgeProxyService edge, CancellationToken ct) =>
            configuration.Machine?.Role != MachineRole.Edge
                ? Task.FromResult(EdgeOnlyRefusal())
                : ForwardMutationAsync(http, "POST", "/api/peer/v2/roles/check", edge, ct));

        mutations.MapPost("/edge/kill-switches", static (HttpContext http, ClaudeCodeAccountRotationConfiguration configuration, FleetEdgeProxyService edge, CancellationToken ct) =>
            configuration.Machine?.Role != MachineRole.Edge
                ? Task.FromResult(EdgeOnlyRefusal())
                : ForwardMutationAsync(http, "POST", "/api/peer/v2/kill-switches", edge, ct));

        mutations.MapPost("/edge/refresh", static (HttpContext http, ClaudeCodeAccountRotationConfiguration configuration, FleetEdgeProxyService edge, CancellationToken ct) =>
            configuration.Machine?.Role != MachineRole.Edge
                ? Task.FromResult(EdgeOnlyRefusal())
                : ForwardMutationAsync(http, "POST", "/api/peer/v2/refresh", edge, ct));

        MapEdgeTravelReserveRoutes(routes, mutations);
    }

    private static void MapEdgeTravelReserveRoutes(IEndpointRouteBuilder routes, RouteGroupBuilder mutations)
    {
        routes.MapGet("/api/edge/travel-reserve/slots", static async (
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role != MachineRole.Edge)
            {
                return EdgeOnlyRefusal();
            }

            IReadOnlyList<AccountEmail> slots = await reserve.ListLocalReserveSlotsAsync(cancellationToken);
            return Results.Ok(new
            {
                slots = slots.Select(static email => email.Value).ToArray(),
            });
        });

        mutations.MapPost("/edge/travel-reserve/checkout", static async (
            JsonObject body,
            ClaudeCodeAccountRotationConfiguration configuration,
            FleetEdgeProxyService edge,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role != MachineRole.Edge)
            {
                return EdgeOnlyRefusal();
            }

            Result<AccountEmail, string> email = AccountEmail.Parse(Text(body, "email") ?? string.Empty);
            if (email.IsFailure)
            {
                return Results.BadRequest(new { error = email.Error });
            }

            EdgeProxyMutationResult result = await edge.CheckoutTravelReserveAsync(email.Value, cancellationToken);
            return Results.Content(result.Body, "application/json", statusCode: result.StatusCode);
        });

        mutations.MapPost("/edge/travel-reserve/switch", static async (
            JsonObject body,
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role != MachineRole.Edge)
            {
                return EdgeOnlyRefusal();
            }

            Result<AccountEmail, string> email = AccountEmail.Parse(Text(body, "email") ?? string.Empty);
            if (email.IsFailure)
            {
                return Results.BadRequest(new { error = email.Error });
            }

            Result<AccountEmail, string> switched = await reserve.SwitchLocalWithReserveAsync(email.Value, cancellationToken);
            return switched.Match(
                static target => Results.Ok(new { switchedTo = target.Value }),
                static error => Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict));
        });

        mutations.MapPost("/edge/travel-reserve/checkin", static async (
            JsonObject body,
            ClaudeCodeAccountRotationConfiguration configuration,
            FleetEdgeProxyService edge,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role != MachineRole.Edge)
            {
                return EdgeOnlyRefusal();
            }

            Result<AccountEmail, string> email = AccountEmail.Parse(Text(body, "email") ?? string.Empty);
            if (email.IsFailure)
            {
                return Results.BadRequest(new { error = email.Error });
            }

            EdgeProxyMutationResult result = await edge.CheckinTravelReserveAsync(email.Value, cancellationToken);
            return Results.Content(result.Body, "application/json", statusCode: result.StatusCode);
        });
    }

    private static void MapTravelReserveRoutes(IEndpointRouteBuilder routes, RouteGroupBuilder mutations)
    {
        routes.MapGet("/api/fleet/travel-reserve/slots", static async (
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                IReadOnlyList<AccountEmail> local = await reserve.ListLocalReserveSlotsAsync(cancellationToken);
                return Results.Ok(new
                {
                    role = "edge",
                    slots = local.Select(static email => email.Value).ToArray(),
                });
            }

            IReadOnlyList<TravelReserveLease> leases = await reserve.ListPrimaryReserveLeasesAsync(cancellationToken);
            return Results.Ok(new
            {
                role = "primary",
                slots = leases.Select(static lease => new
                {
                    email = lease.Email.Value,
                    holderMachine = lease.HolderMachine.Value,
                    fingerprint = lease.Fingerprint.Sha256Hex,
                    checkedOutAt = lease.CheckedOutAt,
                }).ToArray(),
            });
        });

        mutations.MapPost("/fleet/travel-reserve/checkout", static async (
            JsonObject body,
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryOnlyRefusal();
            }

            Result<(AccountEmail Email, MachineId Machine), string> parsed = ParseEmailAndMachine(body);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            Result<TravelReserveCheckoutPayload, string> checkedOut =
                await reserve.CheckoutAsync(parsed.Value.Email, parsed.Value.Machine, cancellationToken);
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
        });

        mutations.MapPost("/fleet/travel-reserve/checkout/ack", static async (
            JsonObject body,
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryOnlyRefusal();
            }

            Result<(AccountEmail Email, MachineId Machine), string> parsed = ParseEmailAndMachine(body);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            Result<Unit, string> acked = await reserve.AcknowledgeCheckoutAsync(parsed.Value.Email, parsed.Value.Machine, cancellationToken);
            return acked.Match(
                static _ => Results.Ok(new { acknowledged = true }),
                static error => Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict));
        });

        mutations.MapPost("/fleet/travel-reserve/checkin", static async (
            JsonObject body,
            ClaudeCodeAccountRotationConfiguration configuration,
            TravelReserveCoordinator reserve,
            CancellationToken cancellationToken) =>
        {
            if (configuration.Machine?.Role == MachineRole.Edge)
            {
                return PrimaryOnlyRefusal();
            }

            Result<TravelReserveCheckinRequest, string> parsed = ParseCheckin(body);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            Result<RefreshTokenFingerprint, string> checkedIn = await reserve.CheckinAsync(parsed.Value, cancellationToken);
            return checkedIn.Match(
                static fingerprint => Results.Ok(new { checkedIn = true, fingerprint = fingerprint.Sha256Hex }),
                static error => Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict));
        });
    }

    private static IResult EdgeOnlyRefusal() =>
        Results.Json(
            new { error = "edge proxy endpoints are only available when machine.role is edge" },
            statusCode: StatusCodes.Status409Conflict);

    private static IResult PrimaryOnlyRefusal() =>
        Results.Json(
            new { error = "travel reserve checkout and checkin are served by the primary store, not an edge host" },
            statusCode: StatusCodes.Status409Conflict);

    private static async Task<IResult> ForwardMutationAsync(
        HttpContext http,
        string method,
        string path,
        FleetEdgeProxyService edge,
        CancellationToken cancellationToken)
    {
        if (http.Request.ContentLength > PeerRequestAuthenticator.MaxBodyBytes)
        {
            return Results.Json(
                new { error = "proxy request body exceeds maximum size" },
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        using MemoryStream buffer = new();
        byte[] chunk = new byte[4096];
        int total = 0;
        while (true)
        {
            int read = await http.Request.Body.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > PeerRequestAuthenticator.MaxBodyBytes)
            {
                return Results.Json(
                    new { error = "proxy request body exceeds maximum size" },
                    statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }

        string pathAndQuery = path + http.Request.QueryString.Value;
        EdgeProxyMutationResult result = await edge.ProxyMutationAsync(method, pathAndQuery, buffer.ToArray(), cancellationToken);
        return Results.Content(result.Body, "application/json", statusCode: result.StatusCode);
    }

    private static Result<(AccountEmail Email, MachineId Machine), string> ParseEmailAndMachine(JsonObject body)
    {
        Result<AccountEmail, string> email = AccountEmail.Parse(Text(body, "email") ?? string.Empty);
        if (email.IsFailure)
        {
            return Result<(AccountEmail, MachineId), string>.Failure(email.Error);
        }

        Result<MachineId, string> machine = MachineId.Parse(Text(body, "machine") ?? string.Empty);
        if (machine.IsFailure)
        {
            return Result<(AccountEmail, MachineId), string>.Failure(machine.Error);
        }

        return Result<(AccountEmail, MachineId), string>.Success((email.Value, machine.Value));
    }

    private static Result<TravelReserveCheckinRequest, string> ParseCheckin(JsonObject body)
    {
        Result<(AccountEmail Email, MachineId Machine), string> identity = ParseEmailAndMachine(body);
        if (identity.IsFailure)
        {
            return Result<TravelReserveCheckinRequest, string>.Failure(identity.Error);
        }

        string? fingerprint = Text(body, "fingerprint");
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return Result<TravelReserveCheckinRequest, string>.Failure("fingerprint is required");
        }

        PeerV2Protocol.SealedPayloadWire? wire = body["sealedReturn"] is JsonObject sealedObj
            ? new PeerV2Protocol.SealedPayloadWire(
                Text(sealedObj, "keyId") ?? string.Empty,
                Text(sealedObj, "nonce") ?? string.Empty,
                Text(sealedObj, "ciphertext") ?? string.Empty,
                Text(sealedObj, "tag") ?? string.Empty)
            : null;
        Result<SealedPeerPayload, string> sealedReturn = PeerV2Protocol.FromWire(wire);
        if (sealedReturn.IsFailure)
        {
            return Result<TravelReserveCheckinRequest, string>.Failure(sealedReturn.Error);
        }

        return Result<TravelReserveCheckinRequest, string>.Success(new TravelReserveCheckinRequest(
            identity.Value.Email,
            identity.Value.Machine,
            sealedReturn.Value,
            new RefreshTokenFingerprint(fingerprint)));
    }

    private static string? Text(JsonObject raw, string key) =>
        raw[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
}
