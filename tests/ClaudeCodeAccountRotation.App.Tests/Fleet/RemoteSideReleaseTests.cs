using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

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
        await using var mesh = InProcessPeerMesh.Create(laptopFactory: SideEndpointTests.LeaderOver(laptopWsl, link));

        RefreshTokenFingerprint heldFingerprint = await laptopWsl.Roots.WriteLiveAsync(HeldEmail, "refresh-wsl-held", Token);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-laptop-live", Token);
        await mesh.Laptop.WriteStateFileAsync(LiveEmail, Token);
        string slotPath = await mesh.Laptop.HeldProfileAsync(HeldEmail, new HolderRecord(SideName.Wsl, heldFingerprint, mesh.Laptop.Clock.GetUtcNow()), Token);

        await InProcessPeerMesh.StopPeerWorkersAsync(mesh.Laptop);
        PeerSyncTrigger laptopTrigger = mesh.Laptop.Services.GetRequiredService<PeerSyncTrigger>();
        _ = laptopTrigger.DrainPending();

        IPeerTransport desktopTransport = mesh.Desktop.Services.GetRequiredService<IPeerTransport>();
        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject { ["side"] = SideName.Wsl.Value }.ToJsonString());
        Result<PeerTransportResponse, string> response = await desktopTransport.SendAsync(
            new PeerTransportRequest(
                new TargetId(InProcessPeerMesh.LaptopId, SideName.Wsl),
                "POST /api/peer/remote-release",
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

        byte[] missingSidePayload = Encoding.UTF8.GetBytes("{}");
        PeerTransportResponse missingSideResponse = await SendReleaseAsync(mesh, missingSidePayload);
        missingSideResponse.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        byte[] nativePayload = Encoding.UTF8.GetBytes(new JsonObject { ["side"] = PeerV2ImportHandler.LocalSideName.Value }.ToJsonString());
        PeerTransportResponse nativeResponse = await SendReleaseAsync(mesh, nativePayload);
        nativeResponse.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
        JsonObject nativeBody = JsonNode.Parse(nativeResponse.Payload.Span)!.AsObject();
        nativeBody["refusal"]!.GetValue<string>().ShouldBe("ReleaseUnsupported");

        byte[] unauthorizedPayload = Encoding.UTF8.GetBytes(new JsonObject { ["side"] = "ubuntu" }.ToJsonString());
        PeerTransportResponse unauthorizedResponse = await SendReleaseAsync(mesh, unauthorizedPayload);
        unauthorizedResponse.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        byte[] unknownChildPayload = Encoding.UTF8.GetBytes(new JsonObject { ["side"] = SideName.Wsl.Value }.ToJsonString());
        PeerTransportResponse unknownChildResponse = await SendReleaseAsync(mesh, unknownChildPayload);
        unknownChildResponse.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        (await laptopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        PeerTransportResponse pausedResponse = await SendReleaseAsync(mesh, unknownChildPayload);
        pausedResponse.StatusCode.ShouldBe(StatusCodes.Status409Conflict);

        (await laptopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = false }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await laptopClient.PatchAsJsonAsync("/api/fleet/peers/desktop-01", new { paused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        PeerTransportResponse peerPausedResponse = await SendReleaseAsync(mesh, unknownChildPayload);
        peerPausedResponse.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task MachineSideReleaseHappyPathSyncsPeerTelemetryAndHandlesLegacyOfflineAndErrors()
    {
        await using FollowerAppFactory laptopWsl = new();
        SideEndpointTests.PeerLink link = new();
        await using var mesh = InProcessPeerMesh.Create(laptopFactory: SideEndpointTests.LeaderOver(laptopWsl, link));

        RefreshTokenFingerprint heldFingerprint = await laptopWsl.Roots.WriteLiveAsync(HeldEmail, "refresh-wsl-happy", Token);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-laptop-live", Token);
        await mesh.Laptop.WriteStateFileAsync(LiveEmail, Token);
        _ = await mesh.Laptop.HeldProfileAsync(HeldEmail, new HolderRecord(SideName.Wsl, heldFingerprint, mesh.Laptop.Clock.GetUtcNow()), Token);

        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        mesh.SentRequests.Clear();

        using HttpResponseMessage ok = await PostReleaseAsync(desktopClient, "laptop-01", "wsl");

        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject okBody = (await ok.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        okBody["machine"]!.GetValue<string>().ShouldBe("laptop-01");
        okBody["side"]!.GetValue<string>().ShouldBe("wsl");
        okBody["parkedAs"]!.GetValue<string>().ShouldBe(HeldEmail);
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/remote-release");
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/sync");

        PeerTelemetrySnapshot? synced = mesh.Desktop.Services.GetRequiredService<PeerTelemetryCache>()
            .TryGet(InProcessPeerMesh.LaptopId);
        synced.ShouldNotBeNull();
        synced.Sides.Single(static s => s.Side == "wsl").LiveAccount.ShouldBeNull();

        using HttpResponseMessage unknownPeer = await PostReleaseAsync(desktopClient, "unknown-99", "wsl");
        unknownPeer.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using HttpResponseMessage unconfiguredSide = await PostReleaseAsync(desktopClient, "laptop-01", "ubuntu");
        unconfiguredSide.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/remote-release"
            ? new PeerTransportResponse(StatusCodes.Status404NotFound, """{"error":"not found"}"""u8.ToArray())
            : null;
        using HttpResponseMessage legacyPeer = await PostReleaseAsync(desktopClient, "laptop-01", "wsl");
        legacyPeer.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject legacyBody = (await legacyPeer.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        legacyBody["refusal"]!.GetValue<string>().ShouldBe("ReleaseUnsupported");
        legacyBody["message"]!.GetValue<string>().ShouldBe("Update the remote peer to release sides remotely.");

        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/remote-release"
            ? new PeerTransportResponse(StatusCodes.Status500InternalServerError, """{"error":"internal error"}"""u8.ToArray())
            : null;
        using HttpResponseMessage upstream500 = await PostReleaseAsync(desktopClient, "laptop-01", "wsl");
        upstream500.StatusCode.ShouldBe(HttpStatusCode.BadGateway);

        mesh.InterceptOperation = null;
        mesh.Disconnected = true;
        using HttpResponseMessage offline = await PostReleaseAsync(desktopClient, "laptop-01", "wsl");
        offline.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject offlineBody = (await offline.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        offlineBody["refusal"]!.GetValue<string>().ShouldBe("SideOffline");
    }

    [Theory]
    [InlineData(PeerScope.ReadOnlyTelemetry)]
    [InlineData(PeerScope.SingleSlotLeased)]
    public async Task MachineSideReleaseRefusesNonFullOperatorPeersWithoutCallingRemote(PeerScope scope)
    {
        await using var mesh = InProcessPeerMesh.Create(desktop: new MeshSide(Pairing: new MeshPairing(scope)));
        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        mesh.SentRequests.Clear();

        using HttpResponseMessage refused = await PostReleaseAsync(desktopClient, "laptop-01", "wsl");

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await refused.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["refusal"]!.GetValue<string>().ShouldBe("ReleaseUnsupported");
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/remote-release");
    }

    [Fact]
    public async Task MachineSideReleaseRefusesWhenLocalSyncOrPeerIsPausedWithoutCallingRemote()
    {
        await using var mesh = InProcessPeerMesh.Create();
        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();

        (await desktopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.Clear();

        using HttpResponseMessage machinePaused = await PostReleaseAsync(desktopClient, "laptop-01", "wsl");
        machinePaused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject machinePausedBody = (await machinePaused.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        machinePausedBody["refusal"]!.GetValue<string>().ShouldBe("SyncPaused");
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/remote-release");

        (await desktopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = false }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await desktopClient.PatchAsJsonAsync("/api/fleet/peers/laptop-01", new { paused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.Clear();

        using HttpResponseMessage peerPaused = await PostReleaseAsync(desktopClient, "laptop-01", "wsl");
        peerPaused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject peerPausedBody = (await peerPaused.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        peerPausedBody["refusal"]!.GetValue<string>().ShouldBe("SyncPaused");
        mesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/remote-release");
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
        _ = await leader.HeldProfileAsync(HeldEmail, new HolderRecord(SideName.Wsl, held, leader.Clock.GetUtcNow()), Token);

        await InProcessPeerMesh.StopPeerWorkersAsync(leader);
        PeerSyncTrigger trigger = leader.Services.GetRequiredService<PeerSyncTrigger>();
        _ = trigger.DrainPending();

        using HttpClient client = leader.CreateMutatingClient();
        using HttpResponseMessage response = await client.PostAsync(new Uri("/api/sides/wsl/release", UriKind.Relative), content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        trigger.TryConsume().ShouldBeTrue();
    }

    private static async Task<PeerTransportResponse> SendReleaseAsync(InProcessPeerMesh mesh, byte[] payload)
    {
        Result<PeerTransportResponse, string> response = await mesh.Desktop.Services.GetRequiredService<IPeerTransport>().SendAsync(
            new PeerTransportRequest(
                new TargetId(InProcessPeerMesh.LaptopId, InProcessPeerMesh.LocalSide),
                "POST /api/peer/remote-release",
                payload,
                mesh.Desktop.Clock.GetUtcNow()),
            Token);
        response.IsSuccess.ShouldBeTrue();
        return response.Value;
    }

    private static Task<HttpResponseMessage> PostReleaseAsync(HttpClient client, string machine, string side) =>
        client.PostAsync(new Uri($"/api/machines/{machine}/sides/{side}/release", UriKind.Relative), content: null, Token);
}
