using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App.Fleet.Edge;

/// <summary>Result of proxying a control-plane mutation from an edge host to the primary leader.</summary>
internal sealed record EdgeProxyMutationResult(int StatusCode, string Body);

/// <summary>
/// Edge proxy service used when <see cref="MachineRole.Edge"/> is active.
/// Proxies dashboard and control-plane calls to the primary leader over
/// <see cref="IPeerTransport"/>, caches sanitized dashboard snapshots for
/// <see cref="EdgeConnectionMode.OfflineDegraded"/> read-only continuity, and
/// fails closed with HTTP 503 on mutations while offline.
/// </summary>
internal sealed class FleetEdgeProxyService : IDisposable
{
    public const string OfflineMutationError = "primary leader is offline; read-only edge mode";

    private static readonly JsonSerializerOptions _dashboardJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IPeerTransport _transport;
    private readonly FleetSnapshotCache _cache;
    private readonly ClaudeCodeAccountRotationConfiguration _configuration;
    private readonly TravelReserveCoordinator _reserve;
    private readonly TimeProvider _clock;
    private readonly Lock _stateGate = new();
    private readonly SemaphoreSlim _reserveTransferGate = new(1, 1);

    private EdgeConnectionMode _mode = EdgeConnectionMode.OfflineDegraded;
    private DateTimeOffset? _lastSyncedAt;
    private string _detail = "not yet synced with primary leader";

    public FleetEdgeProxyService(
        IPeerTransport transport,
        FleetSnapshotCache cache,
        TravelReserveCoordinator reserve,
        ClaudeCodeAccountRotationConfiguration configuration,
        TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(reserve);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(clock);
        _transport = transport;
        _cache = cache;
        _reserve = reserve;
        _configuration = configuration;
        _clock = clock;
    }

    public MachineId? PrimaryMachine => SelectPrimaryPeer()?.Machine;

    public async Task<EdgeStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        int reserveCount = (await _reserve.ListLocalReserveSlotsAsync(cancellationToken)).Count;
        lock (_stateGate)
        {
            return new EdgeStatus(_mode, PrimaryMachine, _lastSyncedAt, reserveCount, _detail);
        }
    }

    public async Task<JsonObject> GetDashboardAsync(CancellationToken cancellationToken)
    {
        MachineId? primary = PrimaryMachine;
        if (primary is MachineId primaryId)
        {
            Result<PeerTransportResponse, string> response = await _transport.SendAsync(
                new PeerTransportRequest(
                    new TargetId(primaryId, SideName.Windows),
                    "GET /api/peer/v2/fleet-dashboard",
                    ReadOnlyMemory<byte>.Empty,
                    _clock.GetUtcNow()),
                cancellationToken);
            if (response.IsSuccess && response.Value.StatusCode is >= 200 and < 300)
            {
                JsonObject? parsed = TryParseObject(response.Value.Payload.Span);
                if (parsed is not null)
                {
                    DateTimeOffset syncedAt = _clock.GetUtcNow();
                    Result<Unit, string> saved = await _cache.SaveAsync(
                        new CachedFleetSnapshot(syncedAt, primaryId, parsed),
                        cancellationToken);
                    if (saved.IsSuccess)
                    {
                        UpdateConnectionState(EdgeConnectionMode.OnlineProxied, syncedAt, "connected to primary " + primaryId.Value);
                        IReadOnlyList<AccountEmail> reserveSlots = await _reserve.ListLocalReserveSlotsAsync(cancellationToken);
                        AccountEmail? localLive = await _reserve.ResolveLiveEmailWithStateFallbackAsync(cancellationToken);
                        EdgeStatus status = await GetStatusAsync(cancellationToken);
                        JsonObject view = parsed.DeepClone().AsObject();
                        view["edgeStatus"] = BuildEdgeStatusJson(
                            status,
                            readOnly: false,
                            localLive?.Value,
                            [.. reserveSlots.Select(static email => email.Value)]);
                        return view;
                    }
                }
            }
        }

        return await BuildDegradedDashboardAsync(cancellationToken);
    }

    public async Task<EdgeProxyMutationResult> ProxyMutationAsync(
        string method,
        string pathAndQuery,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken)
    {
        MachineId? primary = PrimaryMachine;
        if (primary is not MachineId primaryId)
        {
            UpdateConnectionState(EdgeConnectionMode.OfflineDegraded, syncedAt: null, "no primary leader configured");
            return Offline503();
        }

        string operation = method.ToUpperInvariant() + " " + pathAndQuery;
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(primaryId, SideName.Windows), operation, body, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            UpdateConnectionState(EdgeConnectionMode.OfflineDegraded, syncedAt: null, "primary unreachable: " + response.Error);
            return Offline503();
        }

        UpdateConnectionState(EdgeConnectionMode.OnlineProxied, _clock.GetUtcNow(), "connected to primary " + primaryId.Value);
        return new EdgeProxyMutationResult(
            response.Value.StatusCode,
            Encoding.UTF8.GetString(response.Value.Payload.Span));
    }

    public async Task<EdgeProxyMutationResult> CheckoutTravelReserveAsync(
        AccountEmail email,
        CancellationToken cancellationToken)
    {
        if (!await _reserveTransferGate.WaitAsync(0, cancellationToken))
        {
            return JsonError(StatusCodes.Status409Conflict, "another travel-reserve transfer is already in progress on this edge host");
        }

        try
        {
            return await CheckoutTravelReserveUnderGateAsync(email, cancellationToken);
        }
        finally
        {
            _reserveTransferGate.Release();
        }
    }

    private async Task<EdgeProxyMutationResult> CheckoutTravelReserveUnderGateAsync(
        AccountEmail email,
        CancellationToken cancellationToken)
    {
        Result<Unit, string> localCapacity = await _reserve.CanAcceptLocalReserveSlotAsync(email, cancellationToken);
        if (localCapacity.IsFailure)
        {
            return JsonError(StatusCodes.Status409Conflict, localCapacity.Error);
        }

        if (PrimaryMachine is not MachineId primaryId)
        {
            UpdateConnectionState(EdgeConnectionMode.OfflineDegraded, syncedAt: null, "no primary leader configured");
            return Offline503();
        }

        byte[] requestBody = Encoding.UTF8.GetBytes(new JsonObject { ["email"] = email.Value }.ToJsonString());
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(primaryId, SideName.Windows), "POST /api/peer/v2/travel-reserve/checkout", requestBody, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            UpdateConnectionState(EdgeConnectionMode.OfflineDegraded, syncedAt: null, "primary unreachable: " + response.Error);
            return Offline503();
        }

        UpdateConnectionState(EdgeConnectionMode.OnlineProxied, _clock.GetUtcNow(), "connected to primary " + primaryId.Value);
        if (response.Value.StatusCode is < 200 or >= 300)
        {
            return new EdgeProxyMutationResult(response.Value.StatusCode, Encoding.UTF8.GetString(response.Value.Payload.Span));
        }

        Result<EdgeReserveDeposit, string> deposit = ParseCheckoutDeposit(email, primaryId, response.Value.Payload.Span);
        if (deposit.IsFailure)
        {
            return JsonError(StatusCodes.Status502BadGateway, deposit.Error);
        }

        Result<Unit, string> stored = await _reserve.StoreLocalReserveAsync(deposit.Value, cancellationToken);
        if (stored.IsFailure)
        {
            return JsonError(StatusCodes.Status409Conflict, stored.Error);
        }

        Result<PeerTransportResponse, string> ackResponse = await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(primaryId, SideName.Windows), "POST /api/peer/v2/travel-reserve/checkout/ack", requestBody, _clock.GetUtcNow()),
            CancellationToken.None);
        bool acknowledged = ackResponse.IsSuccess && ackResponse.Value.StatusCode is >= 200 and < 300;
        JsonObject ok = new()
        {
            ["email"] = email.Value,
            ["primaryMachine"] = primaryId.Value,
            ["fingerprint"] = deposit.Value.ExpectedFingerprint.Sha256Hex,
            ["acknowledged"] = acknowledged,
        };
        return new EdgeProxyMutationResult(StatusCodes.Status200OK, ok.ToJsonString());
    }

    public async Task<EdgeProxyMutationResult> CheckinTravelReserveAsync(
        AccountEmail email,
        CancellationToken cancellationToken)
    {
        if (!await _reserveTransferGate.WaitAsync(0, cancellationToken))
        {
            return JsonError(StatusCodes.Status409Conflict, "another travel-reserve transfer is already in progress on this edge host");
        }

        try
        {
            return await CheckinTravelReserveUnderGateAsync(email, cancellationToken);
        }
        finally
        {
            _reserveTransferGate.Release();
        }
    }

    private async Task<EdgeProxyMutationResult> CheckinTravelReserveUnderGateAsync(
        AccountEmail email,
        CancellationToken cancellationToken)
    {
        if (PrimaryMachine is not MachineId primaryId)
        {
            UpdateConnectionState(EdgeConnectionMode.OfflineDegraded, syncedAt: null, "no primary leader configured");
            return Offline503();
        }

        Result<EdgePreparedCheckin, string> prepared = await _reserve.PrepareLocalCheckinAsync(email, primaryId, cancellationToken);
        if (prepared.IsFailure)
        {
            return JsonError(StatusCodes.Status409Conflict, prepared.Error);
        }

        PeerV2Protocol.SealedPayloadWire wire = PeerV2Protocol.ToWire(prepared.Value.SealedCredentials);
        byte[] body = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["email"] = email.Value,
            ["fingerprint"] = prepared.Value.Fingerprint.Sha256Hex,
            ["sealedReturn"] = new JsonObject
            {
                ["keyId"] = wire.KeyId,
                ["nonce"] = wire.Nonce,
                ["ciphertext"] = wire.Ciphertext,
                ["tag"] = wire.Tag,
            },
        }.ToJsonString());

        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(primaryId, SideName.Windows), "POST /api/peer/v2/travel-reserve/checkin", body, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            UpdateConnectionState(EdgeConnectionMode.OfflineDegraded, syncedAt: null, "primary unreachable: " + response.Error);
            return Offline503();
        }

        UpdateConnectionState(EdgeConnectionMode.OnlineProxied, _clock.GetUtcNow(), "connected to primary " + primaryId.Value);
        if (response.Value.StatusCode is >= 400 and < 500)
        {
            if (IsStillReservedByCaller(response.Value.Payload.Span))
            {
                await _reserve.AbortLocalCheckinAsync(email, CancellationToken.None);
            }

            return new EdgeProxyMutationResult(response.Value.StatusCode, Encoding.UTF8.GetString(response.Value.Payload.Span));
        }

        if (response.Value.StatusCode is < 200 or >= 300)
        {
            return new EdgeProxyMutationResult(response.Value.StatusCode, Encoding.UTF8.GetString(response.Value.Payload.Span));
        }

        Result<Unit, string> cleaned = await _reserve.CompleteLocalCheckinCleanupAsync(email, prepared.Value.Fingerprint, CancellationToken.None);
        JsonObject ok = new()
        {
            ["email"] = email.Value,
            ["checkedIn"] = true,
            ["fingerprint"] = prepared.Value.Fingerprint.Sha256Hex,
            ["cleanedUp"] = cleaned.IsSuccess,
        };
        return new EdgeProxyMutationResult(StatusCodes.Status200OK, ok.ToJsonString());
    }

    private static Result<EdgeReserveDeposit, string> ParseCheckoutDeposit(
        AccountEmail email,
        MachineId primaryId,
        ReadOnlySpan<byte> payload)
    {
        JsonObject? body = TryParseObject(payload);
        if (body is null)
        {
            return Result<EdgeReserveDeposit, string>.Failure("primary returned invalid travel-reserve checkout JSON");
        }

        string? fingerprint = body["fingerprint"] is JsonValue fpValue && fpValue.TryGetValue(out string? fpText) && !string.IsNullOrWhiteSpace(fpText)
            ? fpText.Trim()
            : null;
        if (fingerprint is null)
        {
            return Result<EdgeReserveDeposit, string>.Failure("primary checkout response is missing fingerprint");
        }

        PeerV2Protocol.SealedPayloadWire? wire = null;
        if (body["sealedCredentials"] is JsonObject sealedObj)
        {
            try
            {
                wire = JsonSerializer.Deserialize<PeerV2Protocol.SealedPayloadWire>(sealedObj.ToJsonString(), PeerV2Protocol.JsonOptions);
            }
            catch (JsonException)
            {
                return Result<EdgeReserveDeposit, string>.Failure("primary checkout response has malformed sealed credentials");
            }
        }
        Result<SealedPeerPayload, string> sealedPayload = PeerV2Protocol.FromWire(wire);
        if (sealedPayload.IsFailure)
        {
            return Result<EdgeReserveDeposit, string>.Failure("primary checkout response has invalid sealed credentials: " + sealedPayload.Error);
        }

        var accountBlock = body["account"] as JsonObject;
        return Result<EdgeReserveDeposit, string>.Success(new EdgeReserveDeposit(
            email,
            primaryId,
            sealedPayload.Value,
            new RefreshTokenFingerprint(fingerprint),
            accountBlock));
    }

    private static bool IsStillReservedByCaller(ReadOnlySpan<byte> payload) =>
        TryParseObject(payload) is JsonObject body
        && body["stillReservedByCaller"] is JsonValue flagValue
        && flagValue.TryGetValue(out bool stillReserved)
        && stillReserved;

    private static EdgeProxyMutationResult JsonError(int statusCode, string error) =>
        new(statusCode, new JsonObject { ["error"] = error }.ToJsonString());

    private async Task<JsonObject> BuildDegradedDashboardAsync(CancellationToken cancellationToken)
    {
        CachedFleetSnapshot? cached = await _cache.LoadAsync(cancellationToken);
        DateTimeOffset? syncedAt = cached?.CachedAt;
        string detail = cached is null
            ? "primary leader offline; no cached fleet snapshot available"
            : "primary leader offline; serving cached read-only snapshot";
        UpdateConnectionState(EdgeConnectionMode.OfflineDegraded, syncedAt, detail);

        IReadOnlyList<AccountEmail> reserveSlots = await _reserve.ListLocalReserveSlotsAsync(cancellationToken);
        AccountEmail? localLive = await _reserve.ResolveLiveEmailWithStateFallbackAsync(cancellationToken);
        EdgeStatus status = await GetStatusAsync(cancellationToken);

        JsonObject dashboard = cached?.Dashboard.DeepClone().AsObject()
            ?? BuildEmptyDashboardViewJson(detail);
        dashboard["edgeStatus"] = BuildEdgeStatusJson(
            status,
            readOnly: true,
            localLive?.Value,
            [.. reserveSlots.Select(static email => email.Value)]);
        return dashboard;
    }

    private JsonObject BuildEmptyDashboardViewJson(string warning)
    {
        DashboardView empty = new(
            LiveAccount: null,
            Accounts: [],
            Banner: null,
            Setup: null,
            Warnings: [warning],
            CapturedAt: _clock.GetUtcNow(),
            Refresh: new RefreshView(InProgress: false, LockedUntil: null, Summary: null),
            Alerts: [],
            AlertsComputedAt: null,
            AlertThresholds: [],
            TokenOnlyRolePrefixes: [],
            LaneCatalog: new LaneCatalogView(Configured: false, Source: null, ReadAt: null, Error: null, Organization: null, Roles: []));
        return JsonSerializer.SerializeToNode(empty, _dashboardJsonOptions)!.AsObject();
    }

    private void UpdateConnectionState(EdgeConnectionMode mode, DateTimeOffset? syncedAt, string detail)
    {
        lock (_stateGate)
        {
            _mode = mode;
            if (syncedAt is DateTimeOffset stamp)
            {
                _lastSyncedAt = stamp;
            }

            _detail = detail;
        }
    }

    private RemotePeerConfiguration? SelectPrimaryPeer()
    {
        IReadOnlyList<RemotePeerConfiguration>? peers = _configuration.RemotePeers;
        if (peers is null || peers.Count == 0)
        {
            return null;
        }

        return peers.FirstOrDefault(static peer => peer.Policy.Scope == PeerScope.FullOperator) ?? peers[0];
    }

    private static EdgeProxyMutationResult Offline503() =>
        new(StatusCodes.Status503ServiceUnavailable, "{\"error\":\"" + OfflineMutationError + "\"}");

    private static JsonObject BuildEdgeStatusJson(
        EdgeStatus status,
        bool readOnly,
        string? localLive,
        IReadOnlyList<string> localReserve) => new()
        {
            ["mode"] = status.Mode == EdgeConnectionMode.OnlineProxied ? "onlineProxied" : "offlineDegraded",
            ["readOnly"] = readOnly,
            ["primaryMachine"] = status.PrimaryMachine?.Value,
            ["lastSyncedAt"] = status.LastSyncedAt,
            ["reserveSlotCount"] = status.ReserveSlotCount,
            ["detail"] = status.Detail,
            ["localLiveAccount"] = localLive,
            ["localReserveAccounts"] = new JsonArray([.. localReserve.Select(static email => (JsonNode)email)]),
        };

    public void Dispose() => _reserveTransferGate.Dispose();

    private static JsonObject? TryParseObject(ReadOnlySpan<byte> payload)
    {
        try
        {
            return JsonNode.Parse(payload) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
