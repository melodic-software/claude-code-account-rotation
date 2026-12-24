using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Observability;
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

internal static class FleetManagementEndpoints
{
    private static readonly string[] _bundleOverrideFields = ["label", "scope", "sides", "inboundSides", "paused"];

    internal sealed record PairingServices(
        FleetRuntimeConfig RuntimeConfig,
        PeerKeyMaterial PeerKeys,
        RemotePeerRegistry Peers,
        PeerRegistry LocalPeers,
        PeerTelemetryCache TelemetryCache,
        PeerSyncService SyncService);

    private sealed record PeerPatch(
        string? Label,
        bool? Paused,
        PeerScope? Scope,
        IReadOnlyList<SideName>? Sides,
        IReadOnlyList<SideName>? InboundSides)
    {
        public RemotePeerConfiguration ApplyTo(RemotePeerConfiguration existing)
        {
            IReadOnlyList<SideName>? defaultInboundSides = Sides is not null && existing.Policy.InboundSides is null
                ? existing.Policy.Sides
                : existing.Policy.InboundSides;
            return existing with
            {
                Label = Label ?? existing.Label,
                Paused = Paused ?? existing.Paused,
                Policy = existing.Policy with
                {
                    Scope = Scope ?? existing.Policy.Scope,
                    Sides = Sides ?? existing.Policy.Sides,
                    InboundSides = InboundSides ?? defaultInboundSides,
                },
            };
        }
    }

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
        AppEventBus eventBus,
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

        _ = eventBus.Publish(AppEventTypes.SettingsChanged, new JsonObject { ["section"] = "machine" });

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
        [AsParameters] PairingServices services,
        CancellationToken cancellationToken)
    {
        if (body is null)
        {
            return Results.BadRequest(new { error = "request body must be a JSON object" });
        }

        Result<JsonObject, string> bundle = ReadPairingBundle(body);
        if (bundle.IsFailure)
        {
            return Results.BadRequest(new { error = bundle.Error });
        }

        FleetRuntimeConfig runtimeConfig = services.RuntimeConfig;
        RemotePeerRegistry peers = services.Peers;
        IReadOnlyList<SideName> defaultInboundSides = LocalSides(services.LocalPeers);
        Result<RemotePeerConfiguration, (int StatusCode, string Error)> mutated = await runtimeConfig.MutateRemotePeersAsync(
            () =>
            {
                Result<RemotePeerConfiguration, (int StatusCode, string Error)> parsed =
                    ParseAndValidateNewPeer(bundle.Value, runtimeConfig.Machine.Id, services.PeerKeys.PublicBundle.KeyId, peers, defaultInboundSides);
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
            initialSync = await services.SyncService.SyncPeerAsync(newPeer.Machine, cancellationToken);
        }

        FleetPeerView view = BuildPeerView(newPeer, services.TelemetryCache.TryGet(newPeer.Machine));
        return Results.Created(
            "/api/fleet/peers/" + Uri.EscapeDataString(newPeer.Machine.Value),
            new FleetPeerPairedResponse(view, initialSync is null ? null : ToSyncOutcomeView(initialSync)));
    }

    private static Result<JsonObject, string> ReadPairingBundle(JsonObject body)
    {
        const string SecretsRefused = "pairing bundle must contain only public keys, never private keys or tokens";
        if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(body))
        {
            return Result<JsonObject, string>.Failure(SecretsRefused);
        }

        if (body["bundle"] is not JsonValue bundleValue || !bundleValue.TryGetValue(out string? bundleText) || string.IsNullOrWhiteSpace(bundleText))
        {
            return Result<JsonObject, string>.Success(body);
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(bundleText);
        }
        catch (JsonException)
        {
            return Result<JsonObject, string>.Failure("pairing bundle is not valid JSON");
        }

        if (parsed is not JsonObject bundle)
        {
            return Result<JsonObject, string>.Failure("pairing bundle must be a JSON object");
        }

        if (PeerPayloadSanitizer.ContainsForbiddenSecretKey(bundle))
        {
            return Result<JsonObject, string>.Failure(SecretsRefused);
        }

        bundle.Remove("inboundSides");
        ApplyTopLevelOverrides(body, bundle);
        return Result<JsonObject, string>.Success(bundle);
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

        Result<PeerPatch, string> parsedPatch = ParsePeerPatch(body);
        if (parsedPatch.IsFailure)
        {
            return Results.BadRequest(new { error = parsedPatch.Error });
        }

        PeerPatch patch = parsedPatch.Value;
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

                    RemotePeerConfiguration updatedPeer = patch.ApplyTo(existing);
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

    private static Result<PeerPatch, string> ParsePeerPatch(JsonObject body)
    {
        string? nextLabel = null;
        if (body.TryGetPropertyValue("label", out JsonNode? labelNode))
        {
            Result<string, string> parsedLabel = ParseLabel(labelNode);
            if (parsedLabel.IsFailure)
            {
                return Result<PeerPatch, string>.Failure(parsedLabel.Error);
            }

            nextLabel = parsedLabel.Value;
        }

        bool? nextPaused = null;
        if (body.TryGetPropertyValue("paused", out JsonNode? pausedNode))
        {
            Result<bool, string> parsedPaused = ParseBool(pausedNode, "paused");
            if (parsedPaused.IsFailure)
            {
                return Result<PeerPatch, string>.Failure(parsedPaused.Error);
            }

            nextPaused = parsedPaused.Value;
        }

        PeerScope? nextScope = null;
        if (body.TryGetPropertyValue("scope", out JsonNode? scopeNode))
        {
            Result<PeerScope, string> parsedScope = ParseScope(scopeNode);
            if (parsedScope.IsFailure)
            {
                return Result<PeerPatch, string>.Failure(parsedScope.Error);
            }

            nextScope = parsedScope.Value;
        }

        List<SideName>? nextSides = null;
        if (body.TryGetPropertyValue("sides", out JsonNode? sidesNode))
        {
            Result<List<SideName>, string> parsedSides = ParseSideArray(sidesNode, "sides");
            if (parsedSides.IsFailure)
            {
                return Result<PeerPatch, string>.Failure(parsedSides.Error);
            }

            nextSides = parsedSides.Value;
        }

        List<SideName>? nextInboundSides = null;
        if (body.TryGetPropertyValue("inboundSides", out JsonNode? inboundSidesNode))
        {
            Result<List<SideName>, string> parsedInboundSides = ParseSideArray(inboundSidesNode, "inboundSides");
            if (parsedInboundSides.IsFailure)
            {
                return Result<PeerPatch, string>.Failure(parsedInboundSides.Error);
            }

            nextInboundSides = parsedInboundSides.Value;
        }

        return Result<PeerPatch, string>.Success(new PeerPatch(nextLabel, nextPaused, nextScope, nextSides, nextInboundSides));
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
        Result<MachineId, (int StatusCode, string Error)> machine = ParseNewMachine(bundle, localMachine, existingPeers);
        if (machine.IsFailure)
        {
            return Fail<RemotePeerConfiguration>(machine.Error.StatusCode, machine.Error.Error);
        }

        Result<Uri, string> baseUri = ParseBaseUri(PeerSyncJson.Text(bundle, "baseUrl"));
        if (baseUri.IsFailure)
        {
            return Fail<RemotePeerConfiguration>(StatusCodes.Status400BadRequest, baseUri.Error);
        }

        Result<PeerPublicKeyBundle, (int StatusCode, string Error)> publicKey = ParseNewPublicKey(bundle, localKeyId, existingPeers);
        if (publicKey.IsFailure)
        {
            return Fail<RemotePeerConfiguration>(publicKey.Error.StatusCode, publicKey.Error.Error);
        }

        Result<PeerPatch, string> settings = ParsePeerPatch(WithoutNullFields(bundle));
        if (settings.IsFailure)
        {
            return Fail<RemotePeerConfiguration>(StatusCodes.Status400BadRequest, settings.Error);
        }

        RemotePeerPolicy policy = new(
            settings.Value.Scope ?? PeerScope.ReadOnlyTelemetry,
            settings.Value.Sides ?? [],
            RemotePeerPolicy.DefaultCommitBudget,
            settings.Value.InboundSides ?? defaultInboundSides);
        return Result<RemotePeerConfiguration, (int StatusCode, string Error)>.Success(
            new RemotePeerConfiguration(
                machine.Value,
                settings.Value.Label ?? machine.Value.Value,
                new RemotePeerEndpoint(PeerTransportKind.DirectMesh, baseUri.Value, publicKey.Value.ToPinnedString()),
                policy,
                settings.Value.Paused ?? false));
    }

    private static Result<MachineId, (int StatusCode, string Error)> ParseNewMachine(
        JsonObject bundle,
        MachineId localMachine,
        RemotePeerRegistry existingPeers)
    {
        Result<MachineId, string> machine = MachineId.Parse(PeerSyncJson.Text(bundle, "machine") ?? string.Empty);
        if (machine.IsFailure)
        {
            return Fail<MachineId>(StatusCodes.Status400BadRequest, "machine: " + machine.Error);
        }

        if (machine.Value == localMachine)
        {
            return Fail<MachineId>(StatusCodes.Status400BadRequest, "cannot pair this machine with its own machine id");
        }

        if (IsDisallowedMachineId(machine.Value.Value))
        {
            return Fail<MachineId>(StatusCodes.Status400BadRequest, "machine id must not be a wildcard or loopback name");
        }

        return existingPeers.ForMachine(machine.Value) is null
            ? Result<MachineId, (int StatusCode, string Error)>.Success(machine.Value)
            : Fail<MachineId>(StatusCodes.Status409Conflict, "remote peer '" + machine.Value.Value + "' is already paired");
    }

    private static Result<Uri, string> ParseBaseUri(string? text)
    {
        if (text is null || !Uri.TryCreate(text, UriKind.Absolute, out Uri? baseUri))
        {
            return Result<Uri, string>.Failure("baseUrl must be an absolute HTTPS URL");
        }

        if (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Result<Uri, string>.Failure("baseUrl must use https");
        }

        if (!IsRootOriginUri(baseUri))
        {
            return Result<Uri, string>.Failure("baseUrl must not include a path prefix, query, or fragment");
        }

        return IsLoopbackOrWildcardHost(baseUri)
            ? Result<Uri, string>.Failure("baseUrl must not target a loopback or wildcard address")
            : Result<Uri, string>.Success(baseUri);
    }

    private static Result<PeerPublicKeyBundle, (int StatusCode, string Error)> ParseNewPublicKey(
        JsonObject bundle,
        string localKeyId,
        RemotePeerRegistry existingPeers)
    {
        Result<PeerPublicKeyBundle, string> parsedKey = PeerPublicKeyBundle.ParsePinned(PeerSyncJson.Text(bundle, "pinnedPublicKey"));
        if (parsedKey.IsFailure)
        {
            return Fail<PeerPublicKeyBundle>(StatusCodes.Status400BadRequest, parsedKey.Error);
        }

        if (string.Equals(parsedKey.Value.KeyId, localKeyId, StringComparison.Ordinal))
        {
            return Fail<PeerPublicKeyBundle>(StatusCodes.Status400BadRequest, "cannot pair a peer using this machine's own public key");
        }

        return existingPeers.ForKeyId(parsedKey.Value.KeyId) is RemotePeerConfiguration keyOwner
            ? Fail<PeerPublicKeyBundle>(
                StatusCodes.Status409Conflict,
                "pinnedPublicKey is already paired with remote peer '" + keyOwner.Machine.Value + "'")
            : Result<PeerPublicKeyBundle, (int StatusCode, string Error)>.Success(parsedKey.Value);
    }

    private static JsonObject WithoutNullFields(JsonObject body)
    {
        JsonObject present = body.DeepClone().AsObject();
        foreach ((string name, _) in body.Where(static field => field.Value is null))
        {
            present.Remove(name);
        }

        return present;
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

    private static Result<T, (int StatusCode, string Error)> Fail<T>(int statusCode, string error) =>
        Result<T, (int StatusCode, string Error)>.Failure((statusCode, error));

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
