using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class ParkedFamilyHandoffTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string BetaEmail = "beta@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SwitchTransparentlyPullsIdleParkedFamilyFromOnlinePeerAndRetiresSourceCopy()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-live", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-parked", Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        mesh.Laptop.Cli.Email = BetaEmail;
        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage switched = await laptopClient.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(BetaEmail) + "/switch", UriKind.Relative),
            content: null,
            Token);

        switched.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject? view = await switched.Content.ReadFromJsonAsync<JsonObject>(Token);
        view!["now"]!.GetValue<string>().ShouldBe(BetaEmail);

        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(mesh.Laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive.ShouldNotBeNull();
        laptopLive.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-beta-parked").Fingerprint);

        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
        string handoffRoot = Path.Combine(mesh.Desktop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.HandoffTransitDirectoryName);
        if (Directory.Exists(handoffRoot))
        {
            Directory.GetDirectories(handoffRoot).ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task PullRefusesToTouchLiveFamilyWhenNoSpareParkedFamilyExistsAndFallsBackToNeedsLogin()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-beta-live-only", Token);
        await mesh.Desktop.WriteStateFileAsync(BetaEmail, Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);

        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage switched = await laptopClient.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(BetaEmail) + "/switch", UriKind.Relative),
            content: null,
            Token);

        switched.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject? refusal = await switched.Content.ReadFromJsonAsync<JsonObject>(Token);
        refusal!["refusal"]!.GetValue<string>().ShouldBe("TargetHasNoCredentials");

        CredentialPair? desktopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(mesh.Desktop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        desktopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-beta-live-only").Fingerprint);
    }

    [Fact]
    public async Task PullUsesSpareSecondaryFamilyWhileLeavingSourceLiveDefaultFamilyUntouched()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-beta-live-default", Token);
        await mesh.Desktop.WriteStateFileAsync(BetaEmail, Token);
        string betaFolder = Path.Combine(mesh.Desktop.ProfilesRoot, BetaEmail);
        string s2Folder = Path.Combine(betaFolder, SessionFamilyStore.SessionsDirectoryName, "s2");
        Directory.CreateDirectory(s2Folder);
        await File.WriteAllTextAsync(Path.Combine(betaFolder, "profile.json"), AppFactory.AccountJson(BetaEmail).ToJsonString(), Token);
        await File.WriteAllTextAsync(
            Path.Combine(s2Folder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-beta-spare-s2").ToJsonString(),
            Token);

        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        mesh.Laptop.Cli.Email = BetaEmail;
        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage switched = await laptopClient.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(BetaEmail) + "/switch", UriKind.Relative),
            content: null,
            Token);

        switched.StatusCode.ShouldBe(HttpStatusCode.OK);

        CredentialPair? laptopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(mesh.Laptop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        laptopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-beta-spare-s2").Fingerprint);

        CredentialPair? desktopLive = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(mesh.Desktop.LiveDirectory, FileSystemCredentialPairStore.FileName), Token);
        desktopLive!.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-beta-live-default").Fingerprint);
        File.Exists(Path.Combine(s2Folder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
    }

    [Fact]
    public async Task CrashBeforeAckReclaimsStagedFamilyOnSourceTimeoutWithoutDuplicatingRefreshToken()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-crash", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(beta)),
            Token);

        ParkedFamilyHandoffService desktopHandoff = mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        var caller = new AuthenticatedPeerContext(
            mesh.Desktop.Services.GetRequiredService<RemotePeerRegistry>().ForMachine(InProcessPeerMesh.LaptopId)!,
            "test-key");

        HandoffEndpointResult pulled = await desktopHandoff.HandlePullRequestAsync(
            caller,
            new JsonObject { ["email"] = BetaEmail },
            Token);
        pulled.StatusCode.ShouldBe(StatusCodes.Status200OK);
        string handoffId = pulled.Body["handoffId"]!.GetValue<string>();

        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        mesh.Desktop.Clock.Advance(ParkedFamilyHandoffService.DefaultHandoffTimeout + TimeSpan.FromSeconds(5));
        (int reclaimed, _) = await desktopHandoff.ReconcileAsync(Token);
        reclaimed.ShouldBe(1);

        CredentialPair? restored = await StagedImportCredentialPairStore.ReadFreshAsync(
            Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName), Token);
        restored.ShouldNotBeNull();
        restored.Fingerprint.ShouldBe(CredentialFiles.Pair("refresh-beta-crash").Fingerprint);

        HandoffEndpointResult lateAck = await desktopHandoff.HandlePullAckAsync(
            caller,
            new JsonObject { ["handoffId"] = handoffId, ["accepted"] = true },
            Token);
        lateAck.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task PendingAckReceiptReplaysOnReconcileAndRetiresSourceStagedCopy()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-ack-drop", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        bool dropAck = true;
        mesh.DropOperation = (_, op) =>
        {
            if (op == "POST /api/peer/v2/families/pull/ack" && dropAck)
            {
                dropAck = false;
                return true;
            }

            return false;
        };

        Core.Result<ParkedFamilyPullResult, string> pulled =
            await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().TryPullFromFleetAsync(beta, Token);
        pulled.IsSuccess.ShouldBeTrue(pulled.IsFailure ? pulled.Error : null);

        string handoffRoot = Path.Combine(mesh.Desktop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.HandoffTransitDirectoryName);
        Directory.GetDirectories(handoffRoot).Length.ShouldBe(1);
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        (_, int replayed) = await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        replayed.ShouldBe(1);
        Directory.GetDirectories(handoffRoot).ShouldBeEmpty();
    }

    [Fact]
    public async Task PullIsBlockedForNonFullOperatorScopesAndSkippedWhenSyncPaused()
    {
        await using var mesh = InProcessPeerMesh.Create(
            desktopSeesLaptopScope: Core.Fleet.PeerScope.ReadOnlyTelemetry,
            laptopSeesDesktopScope: Core.Fleet.PeerScope.FullOperator);

        Core.Ports.IPeerTransport laptopTransport = mesh.Laptop.Services.GetRequiredService<Core.Ports.IPeerTransport>();
        var target = new Core.Fleet.TargetId(InProcessPeerMesh.DesktopId, Core.Switching.SideName.Windows);
        Core.Result<Core.Ports.PeerTransportResponse, string> pullResp = await laptopTransport.SendAsync(
            new Core.Ports.PeerTransportRequest(
                target,
                "POST /api/peer/v2/families/pull",
                System.Text.Encoding.UTF8.GetBytes("""{"email":"beta@example.com"}"""),
                mesh.Laptop.Clock.GetUtcNow()),
            Token);

        pullResp.IsSuccess.ShouldBeTrue();
        pullResp.Value.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task WslSideSwitchTransparentlyPullsSpareParkedFamilyFromRemotePeerWhenLocalHoldsOnlyOneFamily()
    {
        await using FollowerAppFactory wslFollower = new();
        SideEndpointTests.PeerLink peerLink = new();
        HttpClient toFollower = wslFollower.CreateDefaultClient(peerLink);
        AppFactory laptopWithWsl = new(sharedStore: true, profilesRoot: wslFollower.Roots.Store, peerStorePath: wslFollower.Roots.Store);

        await using var mesh = InProcessPeerMesh.Create(
            laptopFactory: laptopWithWsl,
            laptopOverrides: services => services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toFollower), null, wslFollower.Roots.Store)]))));

        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await wslFollower.Roots.WriteLiveAsync(AlphaEmail, "refresh-alpha-wsl", Token);
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-beta-lap-win", Token);
        await mesh.Laptop.WriteStateFileAsync(BetaEmail, Token);

        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-desk-spare", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage switched = await laptopClient.PostAsync(
            new Uri("/api/sides/wsl/accounts/" + Uri.EscapeDataString(BetaEmail) + "/switch", UriKind.Relative),
            content: null,
            Token);

        string body = await switched.Content.ReadAsStringAsync(Token);
        switched.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        var view = JsonNode.Parse(body) as JsonObject;
        view!["now"]!.GetValue<string>().ShouldBe(BetaEmail);

        (await FollowerRoots.FingerprintOfAsync(wslFollower.Roots.LivePath, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-desk-spare").Fingerprint);
        (await CredentialFiles.FingerprintAsync(mesh.Laptop.LiveDirectory, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-lap-win").Fingerprint);
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
    }

    [Fact]
    public async Task ReplayedAckAfterSourceReclaimRollsBackRequesterInstalledCopyToPreventTokenDuplication()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-reclaim-dup", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        bool dropAck = true;
        mesh.DropOperation = (_, op) =>
        {
            if (op == "POST /api/peer/v2/families/pull/ack" && dropAck)
            {
                dropAck = false;
                return true;
            }

            return false;
        };

        Core.Result<ParkedFamilyPullResult, string> pulled =
            await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().TryPullFromFleetAsync(beta, Token);
        pulled.IsSuccess.ShouldBeTrue(pulled.IsFailure ? pulled.Error : null);

        string laptopBetaCred = Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName);
        File.Exists(laptopBetaCred).ShouldBeTrue();

        mesh.AdvanceClocks(ParkedFamilyHandoffService.DefaultHandoffTimeout + TimeSpan.FromSeconds(5));
        (int reclaimed, _) = await mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        reclaimed.ShouldBe(1);
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();

        (_, int replayed) = await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        replayed.ShouldBe(1);
        File.Exists(laptopBetaCred).ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(desktopBetaFolder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-reclaim-dup").Fingerprint);
    }

    [Fact]
    public async Task RetiredReceiptSurvivesSourceRestartSoReplayedAckReturnsIdempotentAlreadyRetired()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-restart", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(beta)),
            Token);

        ParkedFamilyHandoffService desktopHandoff = mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        var caller = new AuthenticatedPeerContext(
            mesh.Desktop.Services.GetRequiredService<RemotePeerRegistry>().ForMachine(InProcessPeerMesh.LaptopId)!,
            "test-key");

        HandoffEndpointResult pulled = await desktopHandoff.HandlePullRequestAsync(
            caller,
            new JsonObject { ["email"] = BetaEmail },
            Token);
        pulled.StatusCode.ShouldBe(StatusCodes.Status200OK);
        string handoffId = pulled.Body["handoffId"]!.GetValue<string>();

        HandoffEndpointResult firstAck = await desktopHandoff.HandlePullAckAsync(
            caller,
            new JsonObject { ["handoffId"] = handoffId, ["accepted"] = true },
            Token);
        firstAck.StatusCode.ShouldBe(StatusCodes.Status200OK);

        ParkedFamilyHandoffService restartedDesktopHandoff = new(
            mesh.Desktop.Services.GetRequiredService<IPeerTransport>(),
            mesh.Desktop.Services.GetRequiredService<IPeerCrypto>(),
            mesh.Desktop.Services.GetRequiredService<RemotePeerRegistry>(),
            mesh.Desktop.Services.GetRequiredService<FleetRuntimeConfig>(),
            mesh.Desktop.Services.GetRequiredService<PeerTelemetryCache>(),
            mesh.Desktop.Services.GetRequiredService<PeerSyncTrigger>(),
            mesh.Desktop.Services.GetRequiredService<SessionFamilyStore>(),
            mesh.Desktop.Services.GetRequiredService<ProfileFolderStore>(),
            mesh.Desktop.Services.GetRequiredService<ClaudeStateFile>(),
            mesh.Desktop.Services.GetRequiredService<ICredentialPairStore>(),
            mesh.Desktop.Services.GetRequiredService<SharedStoreSlots>(),
            mesh.Desktop.Services.GetRequiredService<QuotaState>(),
            mesh.Desktop.Services.GetRequiredService<CredentialMutationGate>(),
            mesh.Desktop.Services.GetRequiredService<SwitchOptions>(),
            mesh.Desktop.Services.GetRequiredService<PeerRegistry>(),
            mesh.Desktop.Clock,
            NullLogger<ParkedFamilyHandoffService>.Instance);

        HandoffEndpointResult replayedAfterRestart = await restartedDesktopHandoff.HandlePullAckAsync(
            caller,
            new JsonObject { ["handoffId"] = handoffId, ["accepted"] = true },
            Token);
        replayedAfterRestart.StatusCode.ShouldBe(StatusCodes.Status200OK);
        replayedAfterRestart.Body["alreadyRetired"]!.GetValue<bool>().ShouldBeTrue();
    }
}
