using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Loopback-authenticated in-app fleet and peer management routes for viewing
/// machine pairing bundles, toggling isolation / auto-rotation, and hot-reloading
/// paired remote peers without hand-editing <c>config.json</c>.
/// </summary>
internal static class FleetManagementEndpoints
{
    private static readonly string[] _bundleOverrideFields = ["label", "scope", "sides", "inboundSides", "paused"];

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api/fleet").AddEndpointFilter<SameOriginMutationFilter>();

        routes.MapGet("/api/fleet/config", static (
            FleetRuntimeConfig runtimeConfig,
            PeerKeyMaterial peerKeys,
            RemotePeerRegistry peers,
            PeerRegistry localPeers,
            PeerTelemetryCache telemetryCache) =>
                Results.Ok(BuildConfigView(runtimeConfig, peerKeys, peers, localPeers, telemetryCache)));

        mutations.MapPatch("/machine", HandlePatchMachineAsync);
        mutations.MapPost("/peers", HandleAddPeerAsync);
        mutations.MapPatch("/peers/{machine}", HandlePatchPeerAsync);
        mutations.MapDelete("/peers/{machine}", HandleDeletePeerAsync);
        mutations.MapPost("/peers/sync", HandleSyncAllPeersAsync);
        mutations.MapPost("/peers/{machine}/test", HandleTestPeerAsync);
    }

    private static async Task<IResult> HandlePatchMachineAsync(
        JsonObject? body,
        FleetRuntimeConfig runtimeConfig,
        PeerSyncTrigger syncTrigger,
        CancellationToken cancellationToken)
    {
        if (body is null)
        {
            return Results.BadRequest(new { error = "request body must be a JSON object" });
        }

        string? label = null;
        if (body.TryGetPropertyValue("label", out JsonNode? labelNode))
        {
            Result<string, string> parsedLabel = ParseLabel(labelNode);
            if (parsedLabel.IsFailure)
            {
                return Results.BadRequest(new { error = parsedLabel.Error });
            }

            label = parsedLabel.Value;
        }

        bool? syncPaused = null;
        if (body.TryGetPropertyValue("syncPaused", out JsonNode? pausedNode))
        {
            Result<bool, string> parsedPaused = ParseBool(pausedNode, "syncPaused");
            if (parsedPaused.IsFailure)
            {
                return Results.BadRequest(new { error = parsedPaused.Error });
            }

            syncPaused = parsedPaused.Value;
        }

        bool? autoRotationEnabled = null;
        if (body.TryGetPropertyValue("apiKeyAutoRotationEnabled", out JsonNode? rotNode))
        {
            Result<bool, string> parsedRotation = ParseBool(rotNode, "apiKeyAutoRotationEnabled");
            if (parsedRotation.IsFailure)
            {
                return Results.BadRequest(new { error = parsedRotation.Error });
            }

            autoRotationEnabled = parsedRotation.Value;
        }

        bool wasSyncPaused = runtimeConfig.SyncPaused;
        Result<Unit, string> updated = await runtimeConfig.UpdateMachineAsync(
            label,
            syncPaused,
            autoRotationEnabled,
            cancellationToken);
        if (updated.IsFailure)
        {
            return Results.Json(new { error = updated.Error }, statusCode: StatusCodes.Status500InternalServerError);
        }

        if (wasSyncPaused && syncPaused == false)
        {
            syncTrigger.NotifyLocalMutation();
        }

        MachineConfiguration machine = runtimeConfig.Machine;
        return Results.Ok(new FleetMachineView(
            machine.Id.Value,
            runtimeConfig.DashboardMachineLabel,
            FleetConfigurationParser.ToWireRole(machine.Role),
            machine.MeshListenAddress,
            machine.SyncPaused,
            runtimeConfig.ApiKeyAutoRotationEnabled));
    }

    private static async Task<IResult> HandleAddPeerAsync(
        JsonObject? body,
        FleetRuntimeConfig runtimeConfig,
        PeerKeyMaterial peerKeys,
        RemotePeerRegistry peers,
        PeerRegistry localPeers,
        PeerTelemetryCache telemetryCache,
        PeerSyncService syncService,
        CancellationToken cancellationToken)
    {
        if (body is null)
        {
            return Results.BadRequest(new { error = "request body must be a JSON object" });
        }

        if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(body))
        {
            return Results.BadRequest(new { error = "pairing bundle must contain only public keys, never private keys or tokens" });
        }

        JsonObject bundle = body;
        if (body["bundle"] is JsonValue bundleTextVal && bundleTextVal.TryGetValue(out string? bundleText) && !string.IsNullOrWhiteSpace(bundleText))
        {
            try
            {
                if (JsonNode.Parse(bundleText) is not JsonObject parsedBundle)
                {
                    return Results.BadRequest(new { error = "pairing bundle must be a JSON object" });
                }

                if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(parsedBundle))
                {
                    return Results.BadRequest(new { error = "pairing bundle must contain only public keys, never private keys or tokens" });
                }

                parsedBundle.Remove("inboundSides");
                ApplyTopLevelOverrides(body, parsedBundle);
                bundle = parsedBundle;
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "pairing bundle is not valid JSON" });
            }
        }

        IReadOnlyList<SideName> defaultInboundSides = LocalSides(localPeers);
        Result<RemotePeerConfiguration, (int StatusCode, string Error)> mutated = await runtimeConfig.MutateRemotePeersAsync(
            () =>
            {
                Result<RemotePeerConfiguration, (int StatusCode, string Error)> parsed =
                    ParseAndValidateNewPeer(bundle, runtimeConfig.Machine.Id, peerKeys.PublicBundle.KeyId, peers, defaultInboundSides);
                if (parsed.IsFailure)
                {
                    return Result<(IReadOnlyList<RemotePeerConfiguration>, Action, RemotePeerConfiguration), (int, string)>.Failure(parsed.Error);
                }

                RemotePeerConfiguration candidate = parsed.Value;
                List<RemotePeerConfiguration> nextPeers = [.. peers.All, candidate];
                return Result<(IReadOnlyList<RemotePeerConfiguration>, Action, RemotePeerConfiguration), (int, string)>.Success(
                    (nextPeers, () => peers.Upsert(candidate), candidate));
            },
            cancellationToken);
        if (mutated.IsFailure)
        {
            return Results.Json(new { error = mutated.Error.Error }, statusCode: mutated.Error.StatusCode);
        }

        RemotePeerConfiguration newPeer = mutated.Value;
        PeerSyncOutcome? initialSync = null;
        if (!newPeer.Paused && !runtimeConfig.SyncPaused)
        {
            initialSync = await syncService.SyncPeerAsync(newPeer.Machine, cancellationToken);
        }

        FleetPeerView view = BuildPeerView(newPeer, telemetryCache.TryGet(newPeer.Machine));
        return Results.Created(
            "/api/fleet/peers/" + Uri.EscapeDataString(newPeer.Machine.Value),
            new FleetPeerPairedResponse(view, initialSync is null ? null : ToSyncOutcomeView(initialSync)));
    }

    private static async Task<IResult> HandlePatchPeerAsync(
        string machine,
        JsonObject? body,
        FleetRuntimeConfig runtimeConfig,
        RemotePeerRegistry peers,
        PeerTelemetryCache telemetryCache,
        PeerSyncTrigger syncTrigger,
        CancellationToken cancellationToken)
    {
        if (body is null)
        {
            return Results.BadRequest(new { error = "request body must be a JSON object" });
        }

        Result<MachineId, string> parsedId = MachineId.Parse(machine);
        if (parsedId.IsFailure)
        {
            return Results.BadRequest(new { error = parsedId.Error });
        }

        string? nextLabel = null;
        if (body.TryGetPropertyValue("label", out JsonNode? labelNode))
        {
            Result<string, string> parsedLabel = ParseLabel(labelNode);
            if (parsedLabel.IsFailure)
            {
                return Results.BadRequest(new { error = parsedLabel.Error });
            }

            nextLabel = parsedLabel.Value;
        }

        bool? nextPaused = null;
        if (body.TryGetPropertyValue("paused", out JsonNode? pausedNode))
        {
            Result<bool, string> parsedPaused = ParseBool(pausedNode, "paused");
            if (parsedPaused.IsFailure)
            {
                return Results.BadRequest(new { error = parsedPaused.Error });
            }

            nextPaused = parsedPaused.Value;
        }

        PeerScope? nextScope = null;
        if (body.TryGetPropertyValue("scope", out JsonNode? scopeNode))
        {
            Result<PeerScope, string> parsedScope = ParseScope(scopeNode);
            if (parsedScope.IsFailure)
            {
                return Results.BadRequest(new { error = parsedScope.Error });
            }

            nextScope = parsedScope.Value;
        }

        List<SideName>? nextSides = null;
        if (body.TryGetPropertyValue("sides", out JsonNode? sidesNode))
        {
            Result<List<SideName>, string> parsedSides = ParseSideArray(sidesNode, "sides");
            if (parsedSides.IsFailure)
            {
                return Results.BadRequest(new { error = parsedSides.Error });
            }

            nextSides = parsedSides.Value;
        }

        List<SideName>? nextInboundSides = null;
        if (body.TryGetPropertyValue("inboundSides", out JsonNode? inboundSidesNode))
        {
            Result<List<SideName>, string> parsedInboundSides = ParseSideArray(inboundSidesNode, "inboundSides");
            if (parsedInboundSides.IsFailure)
            {
                return Results.BadRequest(new { error = parsedInboundSides.Error });
            }

            nextInboundSides = parsedInboundSides.Value;
        }

        Result<(RemotePeerConfiguration Previous, RemotePeerConfiguration Updated), (int StatusCode, string Error)> mutated =
            await runtimeConfig.MutateRemotePeersAsync(
                () =>
                {
                    RemotePeerConfiguration? existing = peers.ForMachine(parsedId.Value);
                    if (existing is null)
                    {
                        return Result<(IReadOnlyList<RemotePeerConfiguration>, Action, (RemotePeerConfiguration, RemotePeerConfiguration)), (int, string)>.Failure(
                            (StatusCodes.Status404NotFound, "unknown remote peer '" + parsedId.Value.Value + "'"));
                    }

                    RemotePeerPolicy updatedPolicy = existing.Policy with
                    {
                        Scope = nextScope ?? existing.Policy.Scope,
                        Sides = nextSides ?? existing.Policy.Sides,
                        InboundSides = nextInboundSides
                            ?? (nextSides is not null && existing.Policy.InboundSides is null
                                ? existing.Policy.Sides
                                : existing.Policy.InboundSides),
                    };
                    RemotePeerConfiguration updatedPeer = existing with
                    {
                        Label = nextLabel ?? existing.Label,
                        Paused = nextPaused ?? existing.Paused,
                        Policy = updatedPolicy,
                    };
                    List<RemotePeerConfiguration> nextPeers =
                    [
                        .. peers.All.Select(peer => peer.Machine == updatedPeer.Machine ? updatedPeer : peer),
                    ];
                    return Result<(IReadOnlyList<RemotePeerConfiguration>, Action, (RemotePeerConfiguration, RemotePeerConfiguration)), (int, string)>.Success(
                        (nextPeers, () => peers.Upsert(updatedPeer), (existing, updatedPeer)));
                },
                cancellationToken);
        if (mutated.IsFailure)
        {
            return Results.Json(new { error = mutated.Error.Error }, statusCode: mutated.Error.StatusCode);
        }

        (RemotePeerConfiguration previous, RemotePeerConfiguration updated) = mutated.Value;
        if (previous.Paused && !updated.Paused && !runtimeConfig.SyncPaused)
        {
            syncTrigger.NotifyLocalMutation();
        }

        return Results.Ok(BuildPeerView(updated, telemetryCache.TryGet(updated.Machine)));
    }

    private static async Task<IResult> HandleDeletePeerAsync(
        string machine,
        FleetRuntimeConfig runtimeConfig,
        RemotePeerRegistry peers,
        PeerTelemetryCache telemetryCache,
        PeerSyncCursorStore cursorStore,
        CancellationToken cancellationToken)
    {
        Result<MachineId, string> parsedId = MachineId.Parse(machine);
        if (parsedId.IsFailure)
        {
            return Results.BadRequest(new { error = parsedId.Error });
        }

        Result<Unit, (int StatusCode, string Error)> mutated = await runtimeConfig.MutateRemotePeersAsync(
            () =>
            {
                if (peers.ForMachine(parsedId.Value) is null)
                {
                    return Result<(IReadOnlyList<RemotePeerConfiguration>, Action, Unit), (int, string)>.Failure(
                        (StatusCodes.Status404NotFound, "unknown remote peer '" + parsedId.Value.Value + "'"));
                }

                List<RemotePeerConfiguration> remaining = [.. peers.All.Where(peer => peer.Machine != parsedId.Value)];
                return Result<(IReadOnlyList<RemotePeerConfiguration>, Action, Unit), (int, string)>.Success(
                    (remaining, () => peers.Remove(parsedId.Value), Unit.Value));
            },
            cancellationToken);
        if (mutated.IsFailure)
        {
            return Results.Json(new { error = mutated.Error.Error }, statusCode: mutated.Error.StatusCode);
        }

        await telemetryCache.RemoveAsync(parsedId.Value, cancellationToken);
        await cursorStore.RemoveAsync(parsedId.Value, cancellationToken);
        return Results.Ok(new { removed = true, machine = parsedId.Value.Value });
    }

    private static async Task<IResult> HandleSyncAllPeersAsync(
        FleetRuntimeConfig runtimeConfig,
        PeerSyncService syncService,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<PeerSyncOutcome> outcomes = await syncService.SyncAllActivePeersAsync(cancellationToken);
        return Results.Ok(new FleetSyncAllResponse(
            runtimeConfig.SyncPaused,
            [.. outcomes.Select(ToSyncOutcomeView)]));
    }

    private static async Task<IResult> HandleTestPeerAsync(
        string machine,
        RemotePeerRegistry peers,
        PeerSyncService syncService,
        CancellationToken cancellationToken)
    {
        Result<MachineId, string> parsedId = MachineId.Parse(machine);
        if (parsedId.IsFailure)
        {
            return Results.BadRequest(new { error = parsedId.Error });
        }

        if (peers.ForMachine(parsedId.Value) is null)
        {
            return Results.NotFound(new { error = "unknown remote peer '" + parsedId.Value.Value + "'" });
        }

        PeerProbeOutcome probe = await syncService.ProbePeerAsync(parsedId.Value, cancellationToken);
        return Results.Ok(new FleetPeerTestView(
            probe.Machine.Value,
            probe.Label,
            probe.Reachable,
            probe.StatusCode,
            probe.LatencyMs,
            probe.AppVersion,
            probe.VersionDrift,
            probe.Error));
    }

    private static Result<RemotePeerConfiguration, (int StatusCode, string Error)> ParseAndValidateNewPeer(
        JsonObject bundle,
        MachineId localMachine,
        string localKeyId,
        RemotePeerRegistry existingPeers,
        IReadOnlyList<SideName> defaultInboundSides)
    {
        string? machineText = PeerSyncJson.Text(bundle, "machine");
        Result<MachineId, string> machine = MachineId.Parse(machineText ?? string.Empty);
        if (machine.IsFailure)
        {
            return Fail(StatusCodes.Status400BadRequest, "machine: " + machine.Error);
        }

        if (machine.Value == localMachine)
        {
            return Fail(StatusCodes.Status400BadRequest, "cannot pair this machine with its own machine id");
        }

        if (IsDisallowedMachineId(machine.Value.Value))
        {
            return Fail(StatusCodes.Status400BadRequest, "machine id must not be a wildcard or loopback name");
        }

        if (existingPeers.ForMachine(machine.Value) is not null)
        {
            return Fail(StatusCodes.Status409Conflict, "remote peer '" + machine.Value.Value + "' is already paired");
        }

        string? baseUrlText = PeerSyncJson.Text(bundle, "baseUrl");
        if (baseUrlText is null || !Uri.TryCreate(baseUrlText, UriKind.Absolute, out Uri? baseUri))
        {
            return Fail(StatusCodes.Status400BadRequest, "baseUrl must be an absolute HTTPS URL");
        }

        if (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(StatusCodes.Status400BadRequest, "baseUrl must use https");
        }

        if (!IsRootOriginUri(baseUri))
        {
            return Fail(StatusCodes.Status400BadRequest, "baseUrl must not include a path prefix, query, or fragment");
        }

        if (IsLoopbackOrWildcardHost(baseUri))
        {
            return Fail(StatusCodes.Status400BadRequest, "baseUrl must not target a loopback or wildcard address");
        }

        string? pinnedPublicKey = PeerSyncJson.Text(bundle, "pinnedPublicKey");
        Result<PeerPublicKeyBundle, string> parsedKey = PeerPublicKeyBundle.ParsePinned(pinnedPublicKey);
        if (parsedKey.IsFailure)
        {
            return Fail(StatusCodes.Status400BadRequest, parsedKey.Error);
        }

        if (string.Equals(parsedKey.Value.KeyId, localKeyId, StringComparison.Ordinal))
        {
            return Fail(StatusCodes.Status400BadRequest, "cannot pair a peer using this machine's own public key");
        }

        if (existingPeers.ForKeyId(parsedKey.Value.KeyId) is RemotePeerConfiguration keyOwner)
        {
            return Fail(
                StatusCodes.Status409Conflict,
                "pinnedPublicKey is already paired with remote peer '" + keyOwner.Machine.Value + "'");
        }

        string label = machine.Value.Value;
        if (bundle.TryGetPropertyValue("label", out JsonNode? labelNode) && labelNode is not null)
        {
            Result<string, string> parsedLabel = ParseLabel(labelNode);
            if (parsedLabel.IsFailure)
            {
                return Fail(StatusCodes.Status400BadRequest, parsedLabel.Error);
            }

            label = parsedLabel.Value;
        }

        PeerScope scope = PeerScope.ReadOnlyTelemetry;
        if (bundle.TryGetPropertyValue("scope", out JsonNode? scopeNode) && scopeNode is not null)
        {
            Result<PeerScope, string> parsedScope = ParseScope(scopeNode);
            if (parsedScope.IsFailure)
            {
                return Fail(StatusCodes.Status400BadRequest, parsedScope.Error);
            }

            scope = parsedScope.Value;
        }

        List<SideName> sides = [];
        if (bundle.TryGetPropertyValue("sides", out JsonNode? sidesNode) && sidesNode is not null)
        {
            Result<List<SideName>, string> parsedSides = ParseSideArray(sidesNode, "sides");
            if (parsedSides.IsFailure)
            {
                return Fail(StatusCodes.Status400BadRequest, parsedSides.Error);
            }

            sides = parsedSides.Value;
        }

        IReadOnlyList<SideName> inboundSides = defaultInboundSides;
        if (bundle.TryGetPropertyValue("inboundSides", out JsonNode? inboundSidesNode) && inboundSidesNode is not null)
        {
            Result<List<SideName>, string> parsedInbound = ParseSideArray(inboundSidesNode, "inboundSides");
            if (parsedInbound.IsFailure)
            {
                return Fail(StatusCodes.Status400BadRequest, parsedInbound.Error);
            }

            inboundSides = parsedInbound.Value;
        }

        bool paused = false;
        if (bundle.TryGetPropertyValue("paused", out JsonNode? pausedNode) && pausedNode is not null)
        {
            Result<bool, string> parsedPaused = ParseBool(pausedNode, "paused");
            if (parsedPaused.IsFailure)
            {
                return Fail(StatusCodes.Status400BadRequest, parsedPaused.Error);
            }

            paused = parsedPaused.Value;
        }

        return Result<RemotePeerConfiguration, (int StatusCode, string Error)>.Success(
            new RemotePeerConfiguration(
                machine.Value,
                label,
                new RemotePeerEndpoint(PeerTransportKind.DirectMesh, baseUri, parsedKey.Value.ToPinnedString()),
                new RemotePeerPolicy(scope, sides, RemotePeerPolicy.DefaultCommitBudget, inboundSides),
                paused));
    }

    private static Result<string, string> ParseLabel(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text)
            ? Result<string, string>.Success(text.Trim())
            : Result<string, string>.Failure("label must be a non-empty string");

    private static Result<bool, string> ParseBool(JsonNode? node, string fieldName) =>
        node is JsonValue value && value.TryGetValue(out bool flag)
            ? Result<bool, string>.Success(flag)
            : Result<bool, string>.Failure(fieldName + " must be a boolean");

    private static Result<PeerScope, string> ParseScope(JsonNode? node)
    {
        string? text = node is JsonValue value && value.TryGetValue(out string? raw) ? raw : null;
        return text?.Trim().ToUpperInvariant() switch
        {
            "FULLOPERATOR" or "FULL-OPERATOR" => Result<PeerScope, string>.Success(PeerScope.FullOperator),
            "READONLYTELEMETRY" or "READ-ONLY-TELEMETRY" => Result<PeerScope, string>.Success(PeerScope.ReadOnlyTelemetry),
            "SINGLESLOTLEASED" or "SINGLE-SLOT-LEASED" => Result<PeerScope, string>.Success(PeerScope.SingleSlotLeased),
            _ => Result<PeerScope, string>.Failure("scope must be fullOperator, readOnlyTelemetry, or singleSlotLeased"),
        };
    }

    private static FleetConfigView BuildConfigView(
        FleetRuntimeConfig runtimeConfig,
        PeerKeyMaterial peerKeys,
        RemotePeerRegistry peers,
        PeerRegistry localPeers,
        PeerTelemetryCache telemetryCache)
    {
        MachineConfiguration machine = runtimeConfig.Machine;
        string machineLabel = runtimeConfig.DashboardMachineLabel;
        IReadOnlyList<string> localSideNames = [.. LocalSides(localPeers).Select(static s => s.Value)];
        PairingBundleView pairingBundle = new(
            machine.Id.Value,
            machineLabel,
            DeriveMeshBaseUrl(machine.MeshListenAddress),
            peerKeys.PublicBundle.ToPinnedString(),
            localSideNames);

        List<FleetPeerView> peerViews =
        [
            .. peers.All
                .OrderBy(static peer => peer.Machine.Value, StringComparer.Ordinal)
                .Select(peer => BuildPeerView(peer, telemetryCache.TryGet(peer.Machine))),
        ];

        return new FleetConfigView(
            machine.Id.Value,
            machineLabel,
            FleetConfigurationParser.ToWireRole(machine.Role),
            machine.MeshListenAddress,
            machine.SyncPaused,
            runtimeConfig.ApiKeyAutoRotationEnabled,
            pairingBundle,
            peerViews);
    }

    private static FleetPeerView BuildPeerView(RemotePeerConfiguration peer, PeerTelemetrySnapshot? telemetry)
    {
        bool drift = !string.IsNullOrWhiteSpace(telemetry?.AppVersion)
            && !string.Equals(telemetry.AppVersion, AppComposition.Version, StringComparison.Ordinal);

        return new FleetPeerView(
            peer.Machine.Value,
            peer.Label,
            peer.Endpoint.BaseUri.ToString(),
            peer.Endpoint.PinnedPublicKey,
            FleetConfigurationParser.ToWireScope(peer.Policy.Scope),
            [.. peer.Policy.Sides.Select(static s => s.Value)],
            peer.Paused,
            telemetry?.Online == true,
            telemetry?.LastSeenAt,
            telemetry?.LastSyncedAt,
            telemetry?.LastSyncError,
            telemetry?.AppVersion,
            drift,
            [.. (telemetry?.Sides ?? []).Select(s => new FleetPeerSideView(
                s.Side,
                telemetry!.Online && s.Online,
                s.LiveAccount,
                s.Detail,
                s.EffectiveCanRelease))],
            telemetry?.ApiKeyAutoRotation);
    }

    private static string? DeriveMeshBaseUrl(string? meshListenAddress)
    {
        if (string.IsNullOrWhiteSpace(meshListenAddress))
        {
            return null;
        }

        string trimmed = meshListenAddress.Trim();
        return trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : "https://" + trimmed;
    }

    private static bool IsDisallowedMachineId(string id) =>
        string.Equals(id, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(id, "loopback", StringComparison.OrdinalIgnoreCase)
        || string.Equals(id, "any", StringComparison.OrdinalIgnoreCase);

    private static bool IsLoopbackOrWildcardHost(Uri uri)
    {
        if (uri.IsLoopback)
        {
            return true;
        }

        string host = uri.IdnHost.Trim('[', ']');
        if (string.IsNullOrWhiteSpace(host)
            || host == "*"
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out IPAddress? ip))
        {
            IPAddress normalized = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
            return IPAddress.IsLoopback(normalized)
                || normalized.Equals(IPAddress.Any)
                || normalized.Equals(IPAddress.IPv6Any);
        }

        return false;
    }

    private static bool IsRootOriginUri(Uri uri) =>
        string.IsNullOrEmpty(uri.UserInfo)
        && (string.IsNullOrEmpty(uri.AbsolutePath) || string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
        && string.IsNullOrEmpty(uri.Query)
        && string.IsNullOrEmpty(uri.Fragment);

    private static void ApplyTopLevelOverrides(JsonObject requestBody, JsonObject parsedBundle)
    {
        foreach (string field in _bundleOverrideFields)
        {
            if (requestBody.TryGetPropertyValue(field, out JsonNode? overrideNode) && overrideNode is not null)
            {
                parsedBundle[field] = overrideNode.DeepClone();
            }
        }
    }

    private static List<SideName> LocalSides(PeerRegistry localPeers) =>
    [
        PeerV2ImportHandler.LocalSideName,
        .. localPeers.All
            .Select(static peer => peer.Side)
            .Where(static side => side != PeerV2ImportHandler.LocalSideName)
            .Distinct(),
    ];

    private static Result<List<SideName>, string> ParseSideArray(JsonNode? node, string fieldName)
    {
        if (node is not JsonArray sidesArray)
        {
            return Result<List<SideName>, string>.Failure(fieldName + " must be an array of side names");
        }

        List<SideName> sides = [];
        foreach (JsonNode? item in sidesArray)
        {
            if (item is not JsonValue itemVal || !itemVal.TryGetValue(out string? sideText) || !SideName.IsValidSegment(sideText))
            {
                return Result<List<SideName>, string>.Failure(fieldName + " entries must be valid single-segment side names");
            }

            SideName side = new(sideText);
            if (!sides.Contains(side))
            {
                sides.Add(side);
            }
        }

        return Result<List<SideName>, string>.Success(sides);
    }

    private static FleetPeerSyncOutcomeView ToSyncOutcomeView(PeerSyncOutcome outcome) => new(
        outcome.Machine.Value,
        outcome.Label,
        outcome.Synced,
        outcome.Skipped,
        outcome.PagesExchanged,
        outcome.DurationMs,
        outcome.Error);

    private static Result<RemotePeerConfiguration, (int StatusCode, string Error)> Fail(int statusCode, string error) =>
        Result<RemotePeerConfiguration, (int StatusCode, string Error)>.Failure((statusCode, error));

    internal sealed record PairingBundleView(
        string Machine,
        string Label,
        string? BaseUrl,
        string PinnedPublicKey,
        IReadOnlyList<string>? Sides = null);

    internal sealed record FleetPeerSideView(
        string Side,
        bool Online,
        string? LiveAccount,
        string? Detail,
        bool CanRelease = false);

    internal sealed record FleetPeerView(
        string Machine,
        string Label,
        string BaseUrl,
        string PinnedPublicKey,
        string Scope,
        IReadOnlyList<string> Sides,
        bool Paused,
        bool Online,
        DateTimeOffset? LastSeenAt,
        DateTimeOffset? LastSyncedAt,
        string? LastSyncError,
        string? AppVersion,
        bool VersionDrift,
        IReadOnlyList<FleetPeerSideView> LiveSides,
        PeerApiKeyAutoRotationSummary? ApiKeyAutoRotation);

    internal sealed record FleetConfigView(
        string MachineId,
        string MachineLabel,
        string Role,
        string? MeshListenAddress,
        bool SyncPaused,
        bool ApiKeyAutoRotationEnabled,
        PairingBundleView PairingBundle,
        IReadOnlyList<FleetPeerView> RemotePeers);

    internal sealed record FleetMachineView(
        string MachineId,
        string MachineLabel,
        string Role,
        string? MeshListenAddress,
        bool SyncPaused,
        bool ApiKeyAutoRotationEnabled);

    internal sealed record FleetPeerSyncOutcomeView(
        string Machine,
        string Label,
        bool Synced,
        bool Skipped,
        int PagesExchanged,
        long DurationMs,
        string? Error);

    internal sealed record FleetPeerPairedResponse(
        FleetPeerView Peer,
        FleetPeerSyncOutcomeView? InitialSync);

    internal sealed record FleetSyncAllResponse(
        bool SyncPaused,
        IReadOnlyList<FleetPeerSyncOutcomeView> Peers);

    internal sealed record FleetPeerTestView(
        string Machine,
        string Label,
        bool Reachable,
        int? StatusCode,
        long LatencyMs,
        string? AppVersion,
        bool VersionDrift,
        string? Error);
}
