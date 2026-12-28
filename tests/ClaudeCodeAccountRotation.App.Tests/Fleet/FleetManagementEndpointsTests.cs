using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class FleetManagementEndpointsTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string BetaEmail = "beta@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StandaloneHostCreatesOnePersistentIdentityAtFirstPairingRequest()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateClient();
        string keyPath = PeerKeyStore.KeyPath(factory.AppData);
        File.Exists(keyPath).ShouldBeFalse();

        JsonObject config = (await client.GetFromJsonAsync<JsonObject>("/api/fleet/config", Token))!;
        string advertised = config["pairingBundle"]!["pinnedPublicKey"]!.GetValue<string>();
        File.Exists(keyPath).ShouldBeTrue();
        using PeerKeyMaterial stored = PeerKeyStore.LoadOrCreate(factory.AppData).Value;
        stored.PublicBundle.ToPinnedString().ShouldBe(advertised);
        factory.Services.GetRequiredService<IPeerCrypto>().Sign(ReadOnlyMemory<byte>.Empty).Value.KeyId.ShouldBe(stored.PublicBundle.KeyId);
    }

    [Fact]
    public async Task GetFleetConfigExposesPublicPairingBundleOnlyAndZeroPrivateKeys()
    {
        await using var mesh = InProcessPeerMesh.Create();
        using HttpClient client = mesh.Desktop.CreateClient();

        HttpResponseMessage response = await client.GetAsync(new Uri("/api/fleet/config", UriKind.Relative), Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        string raw = await response.Content.ReadAsStringAsync(Token);

        raw.ShouldNotContain("signingPkcs8");
        raw.ShouldNotContain("encryptionPkcs8");
        raw.ShouldNotContain("PRIVATE KEY");
        PeerPayloadSanitizer.ContainsForbiddenSecretKey(JsonNode.Parse(raw)).ShouldBeFalse();

        JsonObject json = JsonNode.Parse(raw)!.AsObject();
        json["machineId"]!.GetValue<string>().ShouldBe("desktop-01");
        json["machineLabel"]!.GetValue<string>().ShouldBe("Desktop");
        json["role"]!.GetValue<string>().ShouldBe("peer");
        json["syncPaused"]!.GetValue<bool>().ShouldBeFalse();
        json["apiKeyAutoRotationEnabled"]!.GetValue<bool>().ShouldBeFalse();

        JsonObject bundle = json["pairingBundle"]!.AsObject();
        bundle["machine"]!.GetValue<string>().ShouldBe("desktop-01");
        bundle["label"]!.GetValue<string>().ShouldBe("Desktop");
        string pinnedKey = bundle["pinnedPublicKey"]!.GetValue<string>();
        PeerPublicKeyBundle.ParsePinned(pinnedKey).IsSuccess.ShouldBeTrue();

        json["remotePeers"]!.AsArray().Count.ShouldBe(1);
    }

    [Fact]
    public async Task PatchFleetMachineUpdatesLiveRuntimeStateAndPersistsToConfigPreservingUnknownKeys()
    {
        await using AppFactory factory = new();
        factory.ConfigureMachine(MachineId.Parse("workstation-01").Value, "Workstation");

        factory.EditConfiguration(static raw => raw["customOperatorNote"] = "keep-this-unknown-key");

        using HttpClient client = factory.CreateMutatingClient();
        HttpResponseMessage patched = await client.PatchAsJsonAsync(
            "/api/fleet/machine",
            new
            {
                label = "Studio Desktop",
                syncPaused = true,
                apiKeyAutoRotationEnabled = true,
            },
            Token);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);

        factory.Services.GetRequiredService<ApiKeyAutoRotator>().IsEnabled.ShouldBeTrue();
        JsonObject? dash = await client.GetFromJsonAsync<JsonObject>("/api/dashboard", Token);
        dash!["machineLabel"]!.GetValue<string>().ShouldBe("Studio Desktop");
        dash["syncPaused"]!.GetValue<bool>().ShouldBeTrue();
        dash["apiKeyAutoRotation"]!["enabled"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject persisted = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        persisted["customOperatorNote"]!.GetValue<string>().ShouldBe("keep-this-unknown-key");
        persisted["machine"]!["label"]!.GetValue<string>().ShouldBe("Studio Desktop");
        persisted["machine"]!["syncPaused"]!.GetValue<bool>().ShouldBeTrue();
        persisted["apiKeyAutoRotation"]!["enabled"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task PostPatchDeleteFleetPeersValidatesInputsPersistsConfigAndHotReloadsRegistry()
    {
        await using AppFactory factory = new();
        factory.ConfigureMachine(MachineId.Parse("desktop-01").Value, "Desktop");

        factory.EditConfiguration(static raw => raw["preserveMe"] = 42);

        using var peerKeys = PeerKeyMaterial.Generate();
        string validSpki = peerKeys.PublicBundle.ToPinnedString();
        using HttpClient client = factory.CreateMutatingClient();

        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-01", baseUrl = "https://100.64.0.2:48215", pinnedPublicKey = "v1:not-valid" }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-01", baseUrl = "http://100.64.0.2:48215", pinnedPublicKey = validSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-01", baseUrl = "https://127.0.0.1:48215", pinnedPublicKey = validSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-01", baseUrl = "https://localhost:48215", pinnedPublicKey = validSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-01", baseUrl = "https://0.0.0.0:48215", pinnedPublicKey = validSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-01", baseUrl = "https://[::ffff:127.0.0.1]:48215", pinnedPublicKey = validSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-01", baseUrl = "https://[::ffff:0.0.0.0]:48215", pinnedPublicKey = validSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-01", baseUrl = "https://user:pass@100.64.0.2:48215", pinnedPublicKey = validSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "desktop-01", baseUrl = "https://100.64.0.2:48215", pinnedPublicKey = validSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        string selfSpki = factory.Services.GetRequiredService<PeerKeyMaterial>().PublicBundle.ToPinnedString();
        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "lap-self-key", baseUrl = "https://100.64.0.2:48215", pinnedPublicKey = selfSpki }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        HttpResponseMessage added = await client.PostAsJsonAsync(
            "/api/fleet/peers",
            new
            {
                machine = "laptop-02",
                label = "Field Laptop",
                baseUrl = "https://100.64.0.2:48215",
                pinnedPublicKey = validSpki,
                paused = true,
            },
            Token);
        added.StatusCode.ShouldBe(HttpStatusCode.Created);
        JsonObject? addedJson = await added.Content.ReadFromJsonAsync<JsonObject>(Token);
        addedJson!["peer"]!["scope"]!.GetValue<string>().ShouldBe("readOnlyTelemetry");

        (await client.PostAsJsonAsync(
            "/api/fleet/peers",
            new { machine = "laptop-02", baseUrl = "https://100.64.0.3:48215", pinnedPublicKey = validSpki, paused = true },
            Token)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        (await client.PostAsJsonAsync(
            "/api/fleet/peers",
            new { machine = "laptop-03", baseUrl = "https://100.64.0.4:48215", pinnedPublicKey = validSpki, paused = true },
            Token)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        RemotePeerRegistry registry = factory.Services.GetRequiredService<RemotePeerRegistry>();
        MachineId peerId = MachineId.Parse("laptop-02").Value;
        registry.ForMachine(peerId).ShouldNotBeNull();
        registry.ForMachine(peerId)!.Policy.Scope.ShouldBe(PeerScope.ReadOnlyTelemetry);
        factory.Services.GetRequiredService<Core.Ports.IPeerCrypto>()
            .Seal("hello"u8.ToArray(), peerId, "aad"u8.ToArray()).IsSuccess.ShouldBeTrue();

        using var operatorKeys = PeerKeyMaterial.Generate();
        HttpResponseMessage addedOperator = await client.PostAsJsonAsync(
            "/api/fleet/peers",
            new
            {
                machine = "laptop-04",
                label = "Operator Laptop",
                baseUrl = "https://100.64.0.5:48215",
                pinnedPublicKey = operatorKeys.PublicBundle.ToPinnedString(),
                scope = "fullOperator",
                paused = true,
            },
            Token);
        addedOperator.StatusCode.ShouldBe(HttpStatusCode.Created);
        MachineId operatorPeerId = MachineId.Parse("laptop-04").Value;
        registry.ForMachine(operatorPeerId)!.Policy.Scope.ShouldBe(PeerScope.FullOperator);
        (await client.DeleteAsync(new Uri("/api/fleet/peers/laptop-04", UriKind.Relative), Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        _ = await cache.UpsertAsync(
            new PeerTelemetrySnapshot(peerId, "Field Laptop", true, factory.Clock.GetUtcNow(), factory.Clock.GetUtcNow(), null, "1.0.0", [], [], [], null),
            Token);

        (await client.PatchAsJsonAsync("/api/fleet/peers/laptop-02", new { scope = "not-a-scope" }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        HttpResponseMessage patched = await client.PatchAsJsonAsync(
            "/api/fleet/peers/laptop-02",
            new { label = "Travel Laptop", paused = true, scope = "fullOperator" },
            Token);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        registry.ForMachine(peerId)!.Label.ShouldBe("Travel Laptop");
        registry.ForMachine(peerId)!.Policy.Scope.ShouldBe(PeerScope.FullOperator);

        JsonObject afterPatchConfig = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        afterPatchConfig["preserveMe"]!.GetValue<int>().ShouldBe(42);
        afterPatchConfig["remotePeers"]!.AsArray().Count.ShouldBe(1);
        afterPatchConfig["remotePeers"]![0]!["label"]!.GetValue<string>().ShouldBe("Travel Laptop");
        afterPatchConfig["remotePeers"]![0]!["scope"]!.GetValue<string>().ShouldBe("fullOperator");

        HttpResponseMessage deleted = await client.DeleteAsync(new Uri("/api/fleet/peers/laptop-02", UriKind.Relative), Token);
        deleted.StatusCode.ShouldBe(HttpStatusCode.OK);
        registry.ForMachine(peerId).ShouldBeNull();
        cache.TryGet(peerId).ShouldBeNull();
        JsonObject afterDeleteConfig = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        afterDeleteConfig["remotePeers"]!.AsArray().Count.ShouldBe(0);
        afterDeleteConfig["preserveMe"]!.GetValue<int>().ShouldBe(42);
    }

    [Fact]
    public async Task SyncAndTestEndpointsReturnLivePeerOutcomesAndProbeTelemetry()
    {
        await using var mesh = InProcessPeerMesh.Create();
        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();

        HttpResponseMessage testResp = await laptopClient.PostAsync(new Uri("/api/fleet/peers/desktop-01/test", UriKind.Relative), content: null, Token);
        testResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject? testJson = await testResp.Content.ReadFromJsonAsync<JsonObject>(Token);
        testJson!["reachable"]!.GetValue<bool>().ShouldBeTrue();
        testJson["statusCode"]!.GetValue<int>().ShouldBe(200);
        testJson["appVersion"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();

        HttpResponseMessage syncResp = await laptopClient.PostAsync(new Uri("/api/fleet/peers/sync", UriKind.Relative), content: null, Token);
        syncResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject? syncJson = await syncResp.Content.ReadFromJsonAsync<JsonObject>(Token);
        syncJson!["syncPaused"]!.GetValue<bool>().ShouldBeFalse();
        syncJson["peers"]!.AsArray().Count.ShouldBe(1);
        syncJson["peers"]![0]!["synced"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task RemoteSwitchUsesTokenFreeCommandWhenTargetHoldsCredentialsAndFallsBackToSealedHandoffOtherwise()
    {
        await using var mesh = InProcessPeerMesh.Create();
        string side = InProcessPeerMesh.LocalSide.Value;

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        await mesh.Laptop.ParkedProfileAsync(BetaEmail, "refresh-beta-lap", Token);
        mesh.Laptop.Cli.Email = BetaEmail;

        mesh.SentRequests.Clear();
        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        HttpResponseMessage tokenFree = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/" + side + "/switch",
            new { email = BetaEmail },
            Token);

        tokenFree.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject? switchedJson = await tokenFree.Content.ReadFromJsonAsync<JsonObject>(Token);
        switchedJson!["now"]!.GetValue<string>().ShouldBe(BetaEmail);

        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/remote-switch");
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/import");

        const string gammaEmail = "gamma@example.com";
        await mesh.Desktop.ParkedProfileAsync(gammaEmail, "refresh-gamma-desk", Token);
        mesh.SentRequests.Clear();

        HttpResponseMessage fallback = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/" + side + "/switch",
            new { email = gammaEmail },
            Token);

        fallback.StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/remote-switch");
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/import");

        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(mesh.Laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-gamma-desk").Fingerprint);

        mesh.Laptop.Services.GetRequiredService<AppEventBus>().Recent()
            .Where(static evt => evt.Type == AppEventTypes.AccountSwitched)
            .Select(static evt => evt.Payload["previousAccount"]!.GetValue<string>() + " -> " + evt.Payload["account"]!.GetValue<string>())
            .ShouldBe([AlphaEmail + " -> " + BetaEmail, BetaEmail + " -> " + gammaEmail]);
    }

    [Fact]
    public async Task RemotePeerHttpClientPoolEnforcesLiveKestrelSpkiPinningAndHotReloadsOnlyOnKeyChange()
    {
        using var serverKeys = PeerKeyMaterial.Generate();
        using var callerKeys = PeerKeyMaterial.Generate();
        using var wrongKeys = PeerKeyMaterial.Generate();
        DateTimeOffset now = TimeProvider.System.GetUtcNow();
        using X509Certificate2 serverCert = serverKeys.CreateSelfSignedTlsCertificate(IPAddress.Loopback, null, now);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listenOptions => listenOptions.UseHttps(serverCert)));
        await using WebApplication app = builder.Build();
        app.MapGet("/api/peer/telemetry", static () => Results.Json(new { appVersion = "1.0.0-test" }));
        await app.StartAsync(Token);
        try
        {
            string boundHttps = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .Single(static address => address.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            Uri baseUri = new(boundHttps.TrimEnd('/') + "/");

            MachineId peerId = MachineId.Parse("live-tls-peer").Value;
            RemotePeerRegistry registry = new([]);
            using RemotePeerHttpClientPool pool = new(registry);
            EcdsaEcdhPeerCrypto crypto = new(callerKeys, registry);
            DirectMeshHttpsTransport transport = new(
                crypto,
                (peer, useProbeTimeout) => pool.TryGetClient(peer, useProbeTimeout),
                registry,
                TimeProvider.System);

            RemotePeerConfiguration matchedPeer = new(
                peerId,
                "Live TLS Peer",
                new RemotePeerEndpoint(PeerTransportKind.DirectMesh, baseUri, serverKeys.PublicBundle.ToPinnedString()),
                new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));
            registry.Upsert(matchedPeer).ShouldBeTrue();

            Core.Result<HttpClient, string> probeBeforeRename = pool.TryGetClient(peerId, useSyncProbeTimeout: true);
            probeBeforeRename.IsSuccess.ShouldBeTrue();
            probeBeforeRename.Value.Timeout.ShouldBe(Timeout.InfiniteTimeSpan);

            Core.Result<PeerTransportResponse, string> ok = await transport.SendAsync(
                new PeerTransportRequest(new TargetId(peerId, SideName.Windows), "GET /api/peer/telemetry", ReadOnlyMemory<byte>.Empty, now),
                Token);
            ok.IsSuccess.ShouldBeTrue(ok.IsFailure ? ok.Error : null);
            ok.Value.StatusCode.ShouldBe(StatusCodes.Status200OK);

            registry.Upsert(matchedPeer with { Label = "Renamed Peer", Paused = true }).ShouldBeTrue();
            Core.Result<HttpClient, string> probeAfterRename = pool.TryGetClient(peerId, useSyncProbeTimeout: true);
            probeAfterRename.IsSuccess.ShouldBeTrue();
            ReferenceEquals(probeBeforeRename.Value, probeAfterRename.Value).ShouldBeTrue();

            RemotePeerConfiguration wrongKeyPeer = matchedPeer with
            {
                Endpoint = matchedPeer.Endpoint with { PinnedPublicKey = wrongKeys.PublicBundle.ToPinnedString() },
            };
            registry.Upsert(wrongKeyPeer).ShouldBeTrue();
            Core.Result<HttpClient, string> probeAfterKeyRotate = pool.TryGetClient(peerId, useSyncProbeTimeout: true);
            probeAfterKeyRotate.IsSuccess.ShouldBeTrue();
            ReferenceEquals(probeBeforeRename.Value, probeAfterKeyRotate.Value).ShouldBeFalse();

            Core.Result<PeerTransportResponse, string> rejected = await transport.SendAsync(
                new PeerTransportRequest(new TargetId(peerId, SideName.Windows), "GET /api/peer/telemetry", ReadOnlyMemory<byte>.Empty, now),
                Token);
            rejected.IsFailure.ShouldBeTrue();
        }
        finally
        {
            await app.StopAsync(Token);
        }
    }

    [Fact]
    public async Task PeerV2TelemetryAndRemoteSwitchReturn409WhenSyncPausedOrCallerPeerPaused()
    {
        await using var mesh = InProcessPeerMesh.Create();
        string side = InProcessPeerMesh.LocalSide.Value;

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        await mesh.Laptop.ParkedProfileAsync(BetaEmail, "refresh-beta-lap", Token);
        mesh.Laptop.Cli.Email = BetaEmail;

        IPeerTransport desktopTransport = mesh.Desktop.Services.GetRequiredService<IPeerTransport>();
        TargetId laptopTarget = new(InProcessPeerMesh.LaptopId, InProcessPeerMesh.LocalSide);
        byte[] switchPayload = System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["side"] = side, ["email"] = BetaEmail }.ToJsonString());

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        (await laptopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        Core.Result<PeerTransportResponse, string> pausedTelemetry = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "GET /api/peer/telemetry", ReadOnlyMemory<byte>.Empty, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        pausedTelemetry.IsSuccess.ShouldBeTrue();
        pausedTelemetry.Value.StatusCode.ShouldBe(StatusCodes.Status409Conflict);

        Core.Result<PeerTransportResponse, string> pausedSwitch = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/remote-switch", switchPayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        pausedSwitch.IsSuccess.ShouldBeTrue();
        pausedSwitch.Value.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
        (await CredentialFiles.FingerprintAsync(mesh.Laptop.LiveDirectory, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alpha-lap").Fingerprint);

        (await laptopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = false }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await laptopClient.PatchAsJsonAsync("/api/fleet/peers/desktop-01", new { paused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        Core.Result<PeerTransportResponse, string> callerPausedTelemetry = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "GET /api/peer/telemetry", ReadOnlyMemory<byte>.Empty, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        callerPausedTelemetry.IsSuccess.ShouldBeTrue();
        callerPausedTelemetry.Value.StatusCode.ShouldBe(StatusCodes.Status409Conflict);

        Core.Result<PeerTransportResponse, string> callerPausedSwitch = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/remote-switch", switchPayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        callerPausedSwitch.IsSuccess.ShouldBeTrue();
        callerPausedSwitch.Value.StatusCode.ShouldBe(StatusCodes.Status409Conflict);

        (await laptopClient.PatchAsJsonAsync("/api/fleet/peers/desktop-01", new { paused = false }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        Core.Result<PeerTransportResponse, string> resumedTelemetry = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "GET /api/peer/telemetry", ReadOnlyMemory<byte>.Empty, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        resumedTelemetry.IsSuccess.ShouldBeTrue();
        resumedTelemetry.Value.StatusCode.ShouldBe(StatusCodes.Status200OK);

        Core.Result<PeerTransportResponse, string> resumedSwitch = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/remote-switch", switchPayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        resumedSwitch.IsSuccess.ShouldBeTrue();
        resumedSwitch.Value.StatusCode.ShouldBe(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task TokenFreeRemoteSwitchTreatsEmptyOrUnparsable2xxAsSuccessAndRefuses5xxWithoutLegacyFallback()
    {
        await using var mesh = InProcessPeerMesh.Create();
        string side = InProcessPeerMesh.LocalSide.Value;

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-desk", Token);

        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();

        foreach (byte[] raw2xxPayload in new[] { Array.Empty<byte>(), "not-json-body"u8.ToArray() })
        {
            mesh.SentRequests.Clear();
            mesh.InterceptOperation = (_, op) => op == "POST /api/peer/remote-switch"
                ? new PeerTransportResponse(StatusCodes.Status200OK, raw2xxPayload)
                : null;

            HttpResponseMessage okResp = await desktopClient.PostAsJsonAsync(
                "/api/machines/laptop-01/sides/" + side + "/switch",
                new { email = BetaEmail },
                Token);
            okResp.StatusCode.ShouldBe(HttpStatusCode.OK);
            JsonObject? okJson = await okResp.Content.ReadFromJsonAsync<JsonObject>(Token);
            okJson!["now"]!.GetValue<string>().ShouldBe(BetaEmail);
            mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/remote-switch");
            mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/import");
        }

        foreach ((int status, byte[] payload) in new (int, byte[])[]
        {
            (StatusCodes.Status500InternalServerError, """{"error":"partial failure"}"""u8.ToArray()),
            (StatusCodes.Status503ServiceUnavailable, """{"error":"service unavailable"}"""u8.ToArray()),
            (StatusCodes.Status403Forbidden, """{"error":"peer is not authorized for side 'wsl'"}"""u8.ToArray()),
            (StatusCodes.Status403Forbidden, """{"error":"peer scope ReadOnlyTelemetry does not permit ControlPlane"}"""u8.ToArray()),
        })
        {
            mesh.SentRequests.Clear();
            mesh.InterceptOperation = (_, op) => op == "POST /api/peer/remote-switch"
                ? new PeerTransportResponse(status, payload)
                : null;

            HttpResponseMessage failResp = await desktopClient.PostAsJsonAsync(
                "/api/machines/laptop-01/sides/" + side + "/switch",
                new { email = BetaEmail },
                Token);
            failResp.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
            JsonObject? failJson = await failResp.Content.ReadFromJsonAsync<JsonObject>(Token);
            failJson!["refusal"]!.GetValue<string>().ShouldBe("SideOffline");
            mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/import");
        }

        mesh.SentRequests.Clear();
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/remote-switch"
            ? new PeerTransportResponse(
                StatusCodes.Status409Conflict,
                """{"refusal":"MutationInProgress","message":"busy","needsCredentials":false}"""u8.ToArray())
            : null;
        HttpResponseMessage nonCredConflict = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/" + side + "/switch",
            new { email = BetaEmail },
            Token);
        nonCredConflict.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/import");

        mesh.SentRequests.Clear();
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/remote-switch"
            ? new PeerTransportResponse(
                StatusCodes.Status409Conflict,
                """{"refusal":"TargetHasNoCredentials","message":"missing locally","needsCredentials":true}"""u8.ToArray())
            : null;
        mesh.Laptop.Cli.Email = BetaEmail;

        HttpResponseMessage needsCredFallback = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/" + side + "/switch",
            new { email = BetaEmail },
            Token);
        needsCredFallback.StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/import");

        mesh.SentRequests.Clear();
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/remote-switch"
            ? new PeerTransportResponse(StatusCodes.Status404NotFound, """{"error":"legacy peer"}"""u8.ToArray())
            : null;
        mesh.Laptop.Cli.Email = AlphaEmail;

        HttpResponseMessage legacyFallback = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/" + side + "/switch",
            new { email = AlphaEmail },
            Token);
        legacyFallback.StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/import");
    }
}
