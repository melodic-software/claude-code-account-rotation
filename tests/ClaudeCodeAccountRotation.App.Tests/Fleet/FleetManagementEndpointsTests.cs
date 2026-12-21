using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class FleetManagementEndpointsTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string BetaEmail = "beta@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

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

        JsonObject seed = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        seed["customOperatorNote"] = "keep-this-unknown-key";
        await File.WriteAllTextAsync(factory.ConfigPath, seed.ToJsonString(), Token);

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

        factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().IsEnabled.ShouldBeTrue();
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

        JsonObject seed = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        seed["preserveMe"] = 42;
        await File.WriteAllTextAsync(factory.ConfigPath, seed.ToJsonString(), Token);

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

        (await client.PostAsJsonAsync("/api/fleet/peers", new { machine = "desktop-01", baseUrl = "https://100.64.0.2:48215", pinnedPublicKey = validSpki }, Token))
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

        (await client.PostAsJsonAsync(
            "/api/fleet/peers",
            new { machine = "laptop-02", baseUrl = "https://100.64.0.3:48215", pinnedPublicKey = validSpki, paused = true },
            Token)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        RemotePeerRegistry registry = factory.Services.GetRequiredService<RemotePeerRegistry>();
        MachineId peerId = MachineId.Parse("laptop-02").Value;
        registry.ForMachine(peerId).ShouldNotBeNull();
        factory.Services.GetRequiredService<Core.Ports.IPeerCrypto>()
            .Seal("hello"u8.ToArray(), peerId, "aad"u8.ToArray()).IsSuccess.ShouldBeTrue();

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        _ = await cache.UpsertAsync(
            new PeerTelemetrySnapshot(peerId, "Field Laptop", true, factory.Clock.GetUtcNow(), factory.Clock.GetUtcNow(), null, "1.0.0", [], [], [], null),
            Token);

        HttpResponseMessage patched = await client.PatchAsJsonAsync(
            "/api/fleet/peers/laptop-02",
            new { label = "Travel Laptop", paused = true },
            Token);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        registry.ForMachine(peerId)!.Label.ShouldBe("Travel Laptop");

        JsonObject afterPatchConfig = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        afterPatchConfig["preserveMe"]!.GetValue<int>().ShouldBe(42);
        afterPatchConfig["remotePeers"]!.AsArray().Count.ShouldBe(1);
        afterPatchConfig["remotePeers"]![0]!["label"]!.GetValue<string>().ShouldBe("Travel Laptop");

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

        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/v2/remote-switch");
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/v2/import");

        const string gammaEmail = "gamma@example.com";
        await mesh.Desktop.ParkedProfileAsync(gammaEmail, "refresh-gamma-desk", Token);
        mesh.SentRequests.Clear();

        HttpResponseMessage fallback = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/" + side + "/switch",
            new { email = gammaEmail },
            Token);

        fallback.StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/v2/remote-switch");
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/v2/import");

        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(mesh.Laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-gamma-desk").Fingerprint);
    }
}
