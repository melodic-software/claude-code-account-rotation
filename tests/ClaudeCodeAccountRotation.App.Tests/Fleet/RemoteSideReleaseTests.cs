using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class RemoteSideReleaseTests
{
    private const string HeldEmail = "held@example.com";
    private const string LiveEmail = "live@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PeerV2RemoteReleaseReleasesAuthorizedWslSideAndTriggersSync()
    {
        await using FollowerAppFactory laptopWsl = new();
        SideEndpointTests.PeerLink link = new();
        AppFactory laptopFactory = new(sharedStore: true, profilesRoot: laptopWsl.Roots.Store, peerStorePath: laptopWsl.Roots.Store);
        using HttpClient toWsl = laptopWsl.CreateDefaultClient(link);

        await using var mesh = InProcessPeerMesh.Create(
            laptopOverrides: services => services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, laptopWsl.Roots.Store)]))),
            laptopFactory: laptopFactory);

        RefreshTokenFingerprint heldFingerprint = await laptopWsl.Roots.WriteLiveAsync(HeldEmail, "refresh-wsl-held", Token);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-laptop-live", Token);
        await mesh.Laptop.WriteStateFileAsync(LiveEmail, Token);
        string slotPath = Path.Combine(laptopWsl.Roots.Store, HeldEmail);
        Directory.CreateDirectory(slotPath);
        await File.WriteAllTextAsync(
            Path.Combine(slotPath, ProfileFolderStore.ProfileFileName),
            AppFactory.AccountJson(HeldEmail).ToJsonString(),
            Token);
        await HolderRecordFile.WriteAsync(
            slotPath,
            new HolderRecord(SideName.Wsl, heldFingerprint, mesh.Laptop.Clock.GetUtcNow()),
            Token);

        await StopPeerSyncWorkerAsync(mesh.Laptop);
        PeerSyncTrigger laptopTrigger = mesh.Laptop.Services.GetRequiredService<PeerSyncTrigger>();
        _ = laptopTrigger.DrainPending();

        IPeerTransport desktopTransport = mesh.Desktop.Services.GetRequiredService<IPeerTransport>();
        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject { ["side"] = SideName.Wsl.Value }.ToJsonString());
        Result<PeerTransportResponse, string> response = await desktopTransport.SendAsync(
            new PeerTransportRequest(
                new TargetId(InProcessPeerMesh.LaptopId, SideName.Wsl),
                "POST /api/peer/v2/remote-release",
                payload,
                mesh.Desktop.Clock.GetUtcNow()),
            Token);

        response.IsSuccess.ShouldBeTrue(response.IsFailure ? response.Error : null);
        response.Value.StatusCode.ShouldBe(StatusCodes.Status200OK);
        JsonObject body = JsonNode.Parse(response.Value.Payload.Span)!.AsObject();
        body["machine"]!.GetValue<string>().ShouldBe(InProcessPeerMesh.LaptopId.Value);
        body["side"]!.GetValue<string>().ShouldBe("wsl");
        body["now"].ShouldBeNull();
        body["parkedAs"]!.GetValue<string>().ShouldBe(HeldEmail);
        body["at"]!.GetValue<DateTimeOffset>().ShouldNotBe(default);

        File.Exists(laptopWsl.Roots.LivePath).ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(slotPath, Token)).ShouldBe(heldFingerprint);
        laptopTrigger.TryConsume().ShouldBeTrue();
    }

    [Fact]
    public async Task PeerV2RemoteReleaseRefusesNativeSideUnauthorizedSideUnknownChildAndPausedSync()
    {
        await using var mesh = InProcessPeerMesh.Create();
        IPeerTransport desktopTransport = mesh.Desktop.Services.GetRequiredService<IPeerTransport>();
        TargetId laptopTarget = new(InProcessPeerMesh.LaptopId, InProcessPeerMesh.LocalSide);

        byte[] missingSidePayload = Encoding.UTF8.GetBytes("{}");
        Result<PeerTransportResponse, string> missingSideResponse = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/v2/remote-release", missingSidePayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        missingSideResponse.IsSuccess.ShouldBeTrue();
        missingSideResponse.Value.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        byte[] nativePayload = Encoding.UTF8.GetBytes(new JsonObject { ["side"] = PeerV2ImportHandler.LocalSideName.Value }.ToJsonString());
        Result<PeerTransportResponse, string> nativeResponse = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/v2/remote-release", nativePayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        nativeResponse.IsSuccess.ShouldBeTrue();
        nativeResponse.Value.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
        JsonObject nativeBody = JsonNode.Parse(nativeResponse.Value.Payload.Span)!.AsObject();
        nativeBody["refusal"]!.GetValue<string>().ShouldBe("ReleaseUnsupported");

        byte[] unauthorizedPayload = Encoding.UTF8.GetBytes(new JsonObject { ["side"] = "ubuntu" }.ToJsonString());
        Result<PeerTransportResponse, string> unauthorizedResponse = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/v2/remote-release", unauthorizedPayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        unauthorizedResponse.IsSuccess.ShouldBeTrue();
        unauthorizedResponse.Value.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        byte[] unknownChildPayload = Encoding.UTF8.GetBytes(new JsonObject { ["side"] = SideName.Wsl.Value }.ToJsonString());
        Result<PeerTransportResponse, string> unknownChildResponse = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/v2/remote-release", unknownChildPayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        unknownChildResponse.IsSuccess.ShouldBeTrue();
        unknownChildResponse.Value.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        (await laptopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        Result<PeerTransportResponse, string> pausedResponse = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/v2/remote-release", unknownChildPayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        pausedResponse.IsSuccess.ShouldBeTrue();
        pausedResponse.Value.StatusCode.ShouldBe(StatusCodes.Status409Conflict);

        (await laptopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = false }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await laptopClient.PatchAsJsonAsync("/api/fleet/peers/desktop-01", new { paused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        Result<PeerTransportResponse, string> peerPausedResponse = await desktopTransport.SendAsync(
            new PeerTransportRequest(laptopTarget, "POST /api/peer/v2/remote-release", unknownChildPayload, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        peerPausedResponse.IsSuccess.ShouldBeTrue();
        peerPausedResponse.Value.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task MachineSideReleaseHappyPathSyncsPeerTelemetryAndHandlesLegacyOfflineAndErrors()
    {
        await using FollowerAppFactory laptopWsl = new();
        SideEndpointTests.PeerLink link = new();
        AppFactory laptopFactory = new(sharedStore: true, profilesRoot: laptopWsl.Roots.Store, peerStorePath: laptopWsl.Roots.Store);
        using HttpClient toWsl = laptopWsl.CreateDefaultClient(link);

        await using var mesh = InProcessPeerMesh.Create(
            laptopOverrides: services => services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, laptopWsl.Roots.Store)]))),
            laptopFactory: laptopFactory);

        RefreshTokenFingerprint heldFingerprint = await laptopWsl.Roots.WriteLiveAsync(HeldEmail, "refresh-wsl-happy", Token);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-laptop-live", Token);
        await mesh.Laptop.WriteStateFileAsync(LiveEmail, Token);
        string slotPath = Path.Combine(laptopWsl.Roots.Store, HeldEmail);
        Directory.CreateDirectory(slotPath);
        await File.WriteAllTextAsync(
            Path.Combine(slotPath, ProfileFolderStore.ProfileFileName),
            AppFactory.AccountJson(HeldEmail).ToJsonString(),
            Token);
        await HolderRecordFile.WriteAsync(
            slotPath,
            new HolderRecord(SideName.Wsl, heldFingerprint, mesh.Laptop.Clock.GetUtcNow()),
            Token);

        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        mesh.SentRequests.Clear();

        using HttpResponseMessage ok = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);

        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject okBody = (await ok.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        okBody["machine"]!.GetValue<string>().ShouldBe("laptop-01");
        okBody["side"]!.GetValue<string>().ShouldBe("wsl");
        okBody["parkedAs"]!.GetValue<string>().ShouldBe(HeldEmail);
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/v2/remote-release");
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/v2/sync");

        PeerTelemetrySnapshot? synced = mesh.Desktop.Services.GetRequiredService<PeerTelemetryCache>()
            .TryGet(InProcessPeerMesh.LaptopId);
        synced.ShouldNotBeNull();
        synced.Sides.Single(static s => s.Side == "wsl").LiveAccount.ShouldBeNull();

        using HttpResponseMessage unknownPeer = await desktopClient.PostAsync(
            new Uri("/api/machines/unknown-99/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);
        unknownPeer.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using HttpResponseMessage unconfiguredSide = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/ubuntu/release", UriKind.Relative),
            content: null,
            Token);
        unconfiguredSide.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/v2/remote-release"
            ? new PeerTransportResponse(StatusCodes.Status404NotFound, """{"error":"not found"}"""u8.ToArray())
            : null;
        using HttpResponseMessage legacyPeer = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);
        legacyPeer.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject legacyBody = (await legacyPeer.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        legacyBody["refusal"]!.GetValue<string>().ShouldBe("ReleaseUnsupported");
        legacyBody["message"]!.GetValue<string>().ShouldBe("Update the remote peer to release sides remotely.");

        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/v2/remote-release"
            ? new PeerTransportResponse(StatusCodes.Status500InternalServerError, """{"error":"internal error"}"""u8.ToArray())
            : null;
        using HttpResponseMessage upstream500 = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);
        upstream500.StatusCode.ShouldBe(HttpStatusCode.BadGateway);

        mesh.InterceptOperation = null;
        mesh.Disconnected = true;
        using HttpResponseMessage offline = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);
        offline.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject offlineBody = (await offline.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        offlineBody["refusal"]!.GetValue<string>().ShouldBe("SideOffline");
    }

    [Theory]
    [InlineData(PeerScope.ReadOnlyTelemetry)]
    [InlineData(PeerScope.SingleSlotLeased)]
    public async Task MachineSideReleaseRefusesNonFullOperatorPeersWithoutCallingRemote(PeerScope scope)
    {
        await using var mesh = InProcessPeerMesh.Create(desktopSeesLaptopScope: scope);
        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        mesh.SentRequests.Clear();

        using HttpResponseMessage refused = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await refused.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["refusal"]!.GetValue<string>().ShouldBe("ReleaseUnsupported");
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/v2/remote-release");
    }

    [Fact]
    public async Task MachineSideReleaseRefusesWhenLocalSyncOrPeerIsPausedWithoutCallingRemote()
    {
        await using var mesh = InProcessPeerMesh.Create();
        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();

        (await desktopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.Clear();

        using HttpResponseMessage machinePaused = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);
        machinePaused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject machinePausedBody = (await machinePaused.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        machinePausedBody["refusal"]!.GetValue<string>().ShouldBe("SyncPaused");
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/v2/remote-release");

        (await desktopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = false }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await desktopClient.PatchAsJsonAsync("/api/fleet/peers/laptop-01", new { paused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.Clear();

        using HttpResponseMessage peerPaused = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);
        peerPaused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject peerPausedBody = (await peerPaused.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        peerPausedBody["refusal"]!.GetValue<string>().ShouldBe("SyncPaused");
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/v2/remote-release");
    }

    [Fact]
    public async Task LocalSideReleaseTriggersPeerSyncMutationOnSuccess()
    {
        await using FollowerAppFactory follower = new();
        SideEndpointTests.PeerLink link = new();
        await using AppFactory leader = SideEndpointTests.LeaderOver(follower, link);

        RefreshTokenFingerprint held = await follower.Roots.WriteLiveAsync(HeldEmail, "refresh-local-release", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-live-owner", Token);
        await leader.WriteStateFileAsync(LiveEmail, Token);
        string slot = Path.Combine(follower.Roots.Store, HeldEmail);
        Directory.CreateDirectory(slot);
        await File.WriteAllTextAsync(
            Path.Combine(slot, ProfileFolderStore.ProfileFileName),
            AppFactory.AccountJson(HeldEmail).ToJsonString(),
            Token);
        await HolderRecordFile.WriteAsync(slot, new HolderRecord(SideName.Wsl, held, leader.Clock.GetUtcNow()), Token);

        await StopPeerSyncWorkerAsync(leader);
        PeerSyncTrigger trigger = leader.Services.GetRequiredService<PeerSyncTrigger>();
        _ = trigger.DrainPending();

        using HttpClient client = leader.CreateMutatingClient();
        using HttpResponseMessage response = await client.PostAsync(new Uri("/api/sides/wsl/release", UriKind.Relative), content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        trigger.TryConsume().ShouldBeTrue();
    }

    private static async Task StopPeerSyncWorkerAsync(AppFactory factory)
    {
        foreach (IHostedService service in factory.Services.GetServices<IHostedService>())
        {
            if (service is PeerSyncWorker worker)
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }
    }
}
