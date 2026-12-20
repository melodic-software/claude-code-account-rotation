using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Configuration;

/// <summary>
/// Parses, serializes, and validates optional <c>machine</c> and
/// <c>remotePeers[]</c> fleet configuration sections. Absent or null sections
/// preserve legacy single-machine behavior.
/// </summary>
internal static class FleetConfigurationParser
{
    internal const double MaxCommitBudgetSeconds = 300;
    public static Result<MachineConfiguration?, string> ParseMachine(JsonObject raw)
    {
        if (!raw.TryGetPropertyValue("machine", out JsonNode? node) || node is null)
        {
            return Result<MachineConfiguration?, string>.Success(null);
        }

        if (node is not JsonObject obj)
        {
            return Result<MachineConfiguration?, string>.Failure("machine must be a JSON object");
        }

        string? idText = Text(obj, "id");
        if (idText is null)
        {
            return Result<MachineConfiguration?, string>.Failure("machine.id is required");
        }

        Result<MachineId, string> id = MachineId.Parse(idText);
        if (id.IsFailure)
        {
            return Result<MachineConfiguration?, string>.Failure("machine.id: " + id.Error);
        }

        string label = Text(obj, "label") ?? id.Value.Value;
        Result<MachineRole, string> role = ParseMachineRole(Text(obj, "role"));
        if (role.IsFailure)
        {
            return Result<MachineConfiguration?, string>.Failure(role.Error);
        }

        string? listen = Text(obj, "meshListenAddress");
        Result<TravelReserveConfiguration?, string> travelReserve = ParseTravelReserve(obj);
        if (travelReserve.IsFailure)
        {
            return Result<MachineConfiguration?, string>.Failure(travelReserve.Error);
        }

        return Result<MachineConfiguration?, string>.Success(
            new MachineConfiguration(id.Value, label, role.Value, listen, travelReserve.Value));
    }

    public static Result<List<RemotePeerConfiguration>?, string> ParseRemotePeers(JsonObject raw)
    {
        if (!raw.TryGetPropertyValue("remotePeers", out JsonNode? node) || node is null)
        {
            return Result<List<RemotePeerConfiguration>?, string>.Success(null);
        }

        if (node is not JsonArray entries)
        {
            return Result<List<RemotePeerConfiguration>?, string>.Failure("remotePeers must be a JSON array");
        }

        List<RemotePeerConfiguration> peers = [];
        foreach (JsonNode? entry in entries)
        {
            Result<RemotePeerConfiguration, string> parsed = ParseRemotePeer(entry);
            if (parsed.IsFailure)
            {
                return Result<List<RemotePeerConfiguration>?, string>.Failure(parsed.Error);
            }

            peers.Add(parsed.Value);
        }

        return Result<List<RemotePeerConfiguration>?, string>.Success(peers);
    }

    public static JsonObject? ToJson(MachineConfiguration? machine)
    {
        if (machine is null)
        {
            return null;
        }

        JsonObject? reserveJson = machine.TravelReserve is TravelReserveConfiguration reserve
            ? new JsonObject { ["maxSlots"] = reserve.MaxSlots }
            : null;
        return new JsonObject
        {
            ["id"] = machine.Id.Value,
            ["label"] = machine.Label,
            ["role"] = machine.Role.ToString().ToLowerInvariant(),
            ["meshListenAddress"] = machine.MeshListenAddress,
            ["travelReserve"] = reserveJson,
        };
    }

    public static JsonArray? ToJson(IReadOnlyList<RemotePeerConfiguration>? peers)
    {
        if (peers is null)
        {
            return null;
        }

        JsonArray array = [];
        foreach (RemotePeerConfiguration peer in peers)
        {
            array.Add(new JsonObject
            {
                ["machine"] = peer.Machine.Value,
                ["label"] = peer.Label,
                ["transport"] = ToWireTransport(peer.Endpoint.Transport),
                ["baseUrl"] = peer.Endpoint.BaseUri.ToString(),
                ["pinnedPublicKey"] = peer.Endpoint.PinnedPublicKey,
                ["scope"] = ToWireScope(peer.Policy.Scope),
                ["sides"] = new JsonArray([.. peer.Policy.Sides.Select(static side => (JsonNode)side.Value)]),
                ["commitBudgetSeconds"] = peer.Policy.CommitBudget.TotalSeconds,
            });
        }

        return array;
    }

    public static Result<Unit, string> Validate(ClaudeCodeAccountRotationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.Machine is MachineConfiguration machine)
        {
            if (string.IsNullOrWhiteSpace(machine.Label))
            {
                return Result<Unit, string>.Failure("machine.label must not be blank");
            }

            if (machine.MeshListenAddress is string listen)
            {
                Result<MeshListenEndpoint, string> parsedListen = MeshListenEndpoint.Parse(listen);
                if (parsedListen.IsFailure)
                {
                    return Result<Unit, string>.Failure(parsedListen.Error);
                }
            }

            if (machine.TravelReserve is TravelReserveConfiguration reserve)
            {
                Result<TravelReserveConfiguration, string> validReserve = TravelReserveConfiguration.Create(reserve.MaxSlots);
                if (validReserve.IsFailure)
                {
                    return Result<Unit, string>.Failure(validReserve.Error);
                }
            }
        }

        if (configuration.RemotePeers is null)
        {
            return Result<Unit, string>.Success(Unit.Value);
        }

        HashSet<MachineId> seen = [];
        foreach (RemotePeerConfiguration peer in configuration.RemotePeers)
        {
            Result<Unit, string> peerVerdict = ValidatePeer(peer, configuration.Machine?.Id, seen);
            if (peerVerdict.IsFailure)
            {
                return peerVerdict;
            }
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    private static Result<Unit, string> ValidatePeer(
        RemotePeerConfiguration peer,
        MachineId? localMachine,
        HashSet<MachineId> seen)
    {
        if (!seen.Add(peer.Machine))
        {
            return Result<Unit, string>.Failure("remotePeers contains duplicate machine id: " + peer.Machine.Value);
        }

        if (localMachine is MachineId local && local == peer.Machine)
        {
            return Result<Unit, string>.Failure("remotePeers must not reference this machine's own id: " + peer.Machine.Value);
        }

        if (string.IsNullOrWhiteSpace(peer.Label))
        {
            return Result<Unit, string>.Failure("remotePeers label must not be blank for " + peer.Machine.Value);
        }

        if (!IsAllowedRemoteUri(peer.Endpoint.BaseUri))
        {
            return Result<Unit, string>.Failure("remotePeers baseUrl must use https (or http on loopback for SSH tunnel): " + peer.Endpoint.BaseUri);
        }

        if (!IsRootOriginUri(peer.Endpoint.BaseUri))
        {
            return Result<Unit, string>.Failure("remotePeers baseUrl must not include a path prefix, query, or fragment: " + peer.Endpoint.BaseUri);
        }

        Result<PeerPublicKeyBundle, string> key = PeerPublicKeyBundle.ParsePinned(peer.Endpoint.PinnedPublicKey);
        if (key.IsFailure)
        {
            return Result<Unit, string>.Failure("remotePeers " + peer.Machine.Value + ": " + key.Error);
        }

        if (peer.Policy.CommitBudget <= TimeSpan.Zero || peer.Policy.CommitBudget > TimeSpan.FromSeconds(MaxCommitBudgetSeconds))
        {
            return Result<Unit, string>.Failure(
                "remotePeers commitBudgetSeconds must be greater than 0 and at most 300 for " + peer.Machine.Value);
        }

        if (peer.Policy.Sides.Count == 0 || peer.Policy.Sides.Any(static side => !IsSafeSideSegment(side.Value)))
        {
            return Result<Unit, string>.Failure("remotePeers sides must list at least one valid single-segment side name for " + peer.Machine.Value);
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    private static Result<RemotePeerConfiguration, string> ParseRemotePeer(JsonNode? node)
    {
        if (node is not JsonObject peer)
        {
            return Result<RemotePeerConfiguration, string>.Failure("each remotePeers entry must be a JSON object");
        }

        Result<MachineId, string> machine = MachineId.Parse(Text(peer, "machine") ?? string.Empty);
        if (machine.IsFailure)
        {
            return Result<RemotePeerConfiguration, string>.Failure("remotePeers.machine: " + machine.Error);
        }

        string label = Text(peer, "label") ?? machine.Value.Value;
        Result<PeerTransportKind, string> transport = ParseTransport(Text(peer, "transport"));
        if (transport.IsFailure)
        {
            return Result<RemotePeerConfiguration, string>.Failure(transport.Error);
        }

        string? baseUrlText = Text(peer, "baseUrl");
        if (baseUrlText is null || !Uri.TryCreate(baseUrlText, UriKind.Absolute, out Uri? baseUri))
        {
            return Result<RemotePeerConfiguration, string>.Failure("remotePeers.baseUrl must be an absolute URI");
        }

        string? pinnedKey = Text(peer, "pinnedPublicKey");
        if (pinnedKey is null)
        {
            return Result<RemotePeerConfiguration, string>.Failure("remotePeers.pinnedPublicKey is required");
        }

        Result<PeerScope, string> scope = ParseScope(Text(peer, "scope"));
        if (scope.IsFailure)
        {
            return Result<RemotePeerConfiguration, string>.Failure(scope.Error);
        }

        Result<List<SideName>, string> sides = ParseSides(peer);
        if (sides.IsFailure)
        {
            return Result<RemotePeerConfiguration, string>.Failure(sides.Error);
        }

        TimeSpan budget = RemotePeerPolicy.DefaultCommitBudget;
        if (peer.TryGetPropertyValue("commitBudgetSeconds", out JsonNode? budgetNode) && budgetNode is not null)
        {
            if (budgetNode is not JsonValue budgetVal || !budgetVal.TryGetValue(out double seconds))
            {
                return Result<RemotePeerConfiguration, string>.Failure("remotePeers.commitBudgetSeconds must be a number");
            }

            if (!double.IsFinite(seconds) || seconds <= 0 || seconds > MaxCommitBudgetSeconds)
            {
                return Result<RemotePeerConfiguration, string>.Failure(
                    "remotePeers.commitBudgetSeconds must be greater than 0 and at most 300");
            }

            budget = TimeSpan.FromSeconds(seconds);
        }

        return Result<RemotePeerConfiguration, string>.Success(new RemotePeerConfiguration(
            machine.Value,
            label,
            new RemotePeerEndpoint(transport.Value, baseUri, pinnedKey),
            new RemotePeerPolicy(scope.Value, sides.Value, budget)));
    }

    private static Result<List<SideName>, string> ParseSides(JsonObject peer)
    {
        if (peer["sides"] is not JsonArray entries || entries.Count == 0)
        {
            return Result<List<SideName>, string>.Failure("remotePeers.sides must be a non-empty array of side names");
        }

        List<SideName> sides = [];
        foreach (JsonNode? item in entries)
        {
            if (item is not JsonValue value || !value.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text))
            {
                return Result<List<SideName>, string>.Failure("remotePeers.sides entries must be non-empty strings");
            }

            sides.Add(new SideName(text.Trim()));
        }

        return Result<List<SideName>, string>.Success(sides);
    }

    private static Result<TravelReserveConfiguration?, string> ParseTravelReserve(JsonObject machine)
    {
        if (!machine.TryGetPropertyValue("travelReserve", out JsonNode? node) || node is null)
        {
            return Result<TravelReserveConfiguration?, string>.Success(null);
        }

        if (node is not JsonObject obj)
        {
            return Result<TravelReserveConfiguration?, string>.Failure("machine.travelReserve must be a JSON object");
        }

        if (!obj.TryGetPropertyValue("maxSlots", out JsonNode? maxSlotsNode) || maxSlotsNode is null)
        {
            return Result<TravelReserveConfiguration?, string>.Success(new TravelReserveConfiguration());
        }

        if (maxSlotsNode is not JsonValue maxSlotsValue || !maxSlotsValue.TryGetValue(out int maxSlots))
        {
            return Result<TravelReserveConfiguration?, string>.Failure("machine.travelReserve.maxSlots must be an integer");
        }

        return Result<TravelReserveConfiguration?, string>.Success(new TravelReserveConfiguration(maxSlots));
    }

    private static Result<MachineRole, string> ParseMachineRole(string? role) =>
        string.IsNullOrWhiteSpace(role)
            ? Result<MachineRole, string>.Success(MachineRole.Standalone)
            : role.Trim().ToUpperInvariant() switch
            {
                "STANDALONE" => Result<MachineRole, string>.Success(MachineRole.Standalone),
                "PRIMARY" => Result<MachineRole, string>.Success(MachineRole.Primary),
                "EDGE" => Result<MachineRole, string>.Success(MachineRole.Edge),
                _ => Result<MachineRole, string>.Failure("machine.role must be standalone, primary, or edge"),
            };

    private static Result<PeerTransportKind, string> ParseTransport(string? transport) =>
        string.IsNullOrWhiteSpace(transport)
            ? Result<PeerTransportKind, string>.Success(PeerTransportKind.DirectMesh)
            : transport.Trim().ToUpperInvariant() switch
            {
                "LOCALMAILBOX" or "LOCAL-MAILBOX" => Result<PeerTransportKind, string>.Success(PeerTransportKind.LocalMailbox),
                "DIRECTMESH" or "DIRECT-MESH" => Result<PeerTransportKind, string>.Success(PeerTransportKind.DirectMesh),
                "OUTBOUNDRELAY" or "OUTBOUND-RELAY" => Result<PeerTransportKind, string>.Success(PeerTransportKind.OutboundRelay),
                _ => Result<PeerTransportKind, string>.Failure("remotePeers.transport must be localMailbox, directMesh, or outboundRelay"),
            };

    private static Result<PeerScope, string> ParseScope(string? scope) =>
        string.IsNullOrWhiteSpace(scope)
            ? Result<PeerScope, string>.Success(PeerScope.SingleSlotLeased)
            : scope.Trim().ToUpperInvariant() switch
            {
                "LOCALWSL" or "LOCAL-WSL" => Result<PeerScope, string>.Success(PeerScope.LocalWsl),
                "FULLOPERATOR" or "FULL-OPERATOR" => Result<PeerScope, string>.Success(PeerScope.FullOperator),
                "SINGLESLOTLEASED" or "SINGLE-SLOT-LEASED" => Result<PeerScope, string>.Success(PeerScope.SingleSlotLeased),
                "READONLYTELEMETRY" or "READ-ONLY-TELEMETRY" => Result<PeerScope, string>.Success(PeerScope.ReadOnlyTelemetry),
                _ => Result<PeerScope, string>.Failure("remotePeers.scope must be localWsl, fullOperator, singleSlotLeased, or readOnlyTelemetry"),
            };

    private static string ToWireTransport(PeerTransportKind transport) => transport switch
    {
        PeerTransportKind.LocalMailbox => "localMailbox",
        PeerTransportKind.DirectMesh => "directMesh",
        PeerTransportKind.OutboundRelay => "outboundRelay",
        _ => "directMesh",
    };

    private static string ToWireScope(PeerScope scope) => scope switch
    {
        PeerScope.LocalWsl => "localWsl",
        PeerScope.FullOperator => "fullOperator",
        PeerScope.SingleSlotLeased => "singleSlotLeased",
        PeerScope.ReadOnlyTelemetry => "readOnlyTelemetry",
        _ => "singleSlotLeased",
    };

    private static bool IsAllowedRemoteUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
        {
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback;
    }

    private static bool IsRootOriginUri(Uri uri) =>
        (string.IsNullOrEmpty(uri.AbsolutePath) || string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment);

    private static bool IsSafeSideSegment(string side) =>
        !string.IsNullOrWhiteSpace(side)
        && side == side.Trim()
        && side is not ("." or "..")
        && side.AsSpan().IndexOfAny('/', '\\', ':') < 0;

    private static string? Text(JsonObject raw, string key) =>
        raw[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
}
