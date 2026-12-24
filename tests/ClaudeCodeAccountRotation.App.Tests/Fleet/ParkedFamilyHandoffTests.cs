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
            if (op == "POST /api/peer/families/pull/ack" && dropAck)
            {
                dropAck = false;
                return true;
            }

            return false;
        };

        Core.Result<ParkedFamilyPullResult, string> pulled =
            await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().TryPullFromFleetAsync(beta, Token);
        pulled.IsFailure.ShouldBeTrue();

        string laptopBetaCred = Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName);
        File.Exists(laptopBetaCred).ShouldBeFalse();

        string laptopStagingRoot = Path.Combine(mesh.Laptop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.RequesterStagingDirectoryName);
        Directory.GetDirectories(laptopStagingRoot).Length.ShouldBe(1);

        string handoffRoot = Path.Combine(mesh.Desktop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.HandoffTransitDirectoryName);
        Directory.GetDirectories(handoffRoot).Length.ShouldBe(1);
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        (_, int replayed) = await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        replayed.ShouldBe(1);
        Directory.GetDirectories(handoffRoot).ShouldBeEmpty();
        Directory.GetDirectories(laptopStagingRoot).ShouldBeEmpty();

        File.Exists(laptopBetaCred).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail), Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-ack-drop").Fingerprint);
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
                "POST /api/peer/families/pull",
                System.Text.Encoding.UTF8.GetBytes("""{"email":"beta@example.com"}"""),
                mesh.Laptop.Clock.GetUtcNow()),
            Token);

        pullResp.IsSuccess.ShouldBeTrue();
        pullResp.Value.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;
        await using var pausedPeerMesh = InProcessPeerMesh.Create(laptopPaused: true);
        _ = await pausedPeerMesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-paused-peer", Token);
        await pausedPeerMesh.Laptop.Services.GetRequiredService<PeerTelemetryCache>().UpsertAsync(
            new PeerTelemetrySnapshot(
                InProcessPeerMesh.DesktopId,
                "Desktop",
                Online: true,
                LastSeenAt: pausedPeerMesh.Laptop.Clock.GetUtcNow(),
                LastSyncedAt: pausedPeerMesh.Laptop.Clock.GetUtcNow(),
                LastSyncError: null,
                AppVersion: "3.7.0",
                Sides: [],
                LoggedInAccounts: [BetaEmail],
                StoredSecretAccounts: [],
                ApiKeyAutoRotation: null,
                ParkedPullableAccounts: [BetaEmail]),
            Token);

        pausedPeerMesh.SentRequests.Clear();
        Core.Result<ParkedFamilyPullResult, string> pausedPeerPull =
            await pausedPeerMesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().TryPullFromFleetAsync(beta, Token);
        pausedPeerPull.IsFailure.ShouldBeTrue();
        pausedPeerMesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/families/pull");

        await using var syncPausedMesh = InProcessPeerMesh.Create();
        _ = await syncPausedMesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-sync-paused", Token);
        await syncPausedMesh.Laptop.Services.GetRequiredService<PeerTelemetryCache>().UpsertAsync(
            new PeerTelemetrySnapshot(
                InProcessPeerMesh.DesktopId,
                "Desktop",
                Online: true,
                LastSeenAt: syncPausedMesh.Laptop.Clock.GetUtcNow(),
                LastSyncedAt: syncPausedMesh.Laptop.Clock.GetUtcNow(),
                LastSyncError: null,
                AppVersion: "3.7.0",
                Sides: [],
                LoggedInAccounts: [BetaEmail],
                StoredSecretAccounts: [],
                ApiKeyAutoRotation: null,
                ParkedPullableAccounts: [BetaEmail]),
            Token);
        (await syncPausedMesh.Laptop.Services.GetRequiredService<FleetRuntimeConfig>()
            .UpdateMachineAsync(label: null, syncPaused: true, apiKeyAutoRotationEnabled: null, Token))
            .IsSuccess.ShouldBeTrue();

        syncPausedMesh.SentRequests.Clear();
        Core.Result<ParkedFamilyPullResult, string> syncPausedPull =
            await syncPausedMesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().TryPullFromFleetAsync(beta, Token);
        syncPausedPull.IsFailure.ShouldBeTrue();
        syncPausedPull.Error.ShouldContain("paused", Case.Insensitive);
        syncPausedMesh.SentRequests.ShouldNotContain(static req => req.Operation == "POST /api/peer/families/pull");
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
            if (op == "POST /api/peer/families/pull/ack" && dropAck)
            {
                dropAck = false;
                return true;
            }

            return false;
        };

        Core.Result<ParkedFamilyPullResult, string> pulled =
            await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().TryPullFromFleetAsync(beta, Token);
        pulled.IsFailure.ShouldBeTrue();

        string laptopBetaCred = Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName);
        File.Exists(laptopBetaCred).ShouldBeFalse();

        string laptopStagingRoot = Path.Combine(mesh.Laptop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.RequesterStagingDirectoryName);
        Directory.GetDirectories(laptopStagingRoot).Length.ShouldBe(1);

        mesh.AdvanceClocks(ParkedFamilyHandoffService.DefaultHandoffTimeout + TimeSpan.FromSeconds(5));
        (int reclaimed, _) = await mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        reclaimed.ShouldBe(1);
        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();

        (_, int replayed) = await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        replayed.ShouldBe(1);
        File.Exists(laptopBetaCred).ShouldBeFalse();
        Directory.GetDirectories(laptopStagingRoot).ShouldBeEmpty();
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
            mesh.Desktop.Services.GetRequiredService<RecoveryFiles>(),
            mesh.Desktop.Services.GetRequiredService<ILoginSessionRunner>(),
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

    [Fact]
    public async Task ReconcileRacingWithInFlightPullSkipsInFlightHandoffSoSourceDoesNotRetireEarly()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-race", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        var ackPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        mesh.BeforeOperationAsync = async (_, op, ct) =>
        {
            if (op == "POST /api/peer/families/pull/ack")
            {
                ackPaused.TrySetResult();
                await releaseAck.Task.WaitAsync(ct);
            }
        };

        ParkedFamilyHandoffService laptopHandoff = mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        Task<Core.Result<ParkedFamilyPullResult, string>> pullTask = laptopHandoff.TryPullFromFleetAsync(beta, Token);
        await ackPaused.Task.WaitAsync(Token);

        string handoffRoot = Path.Combine(mesh.Desktop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.HandoffTransitDirectoryName);
        Directory.GetDirectories(handoffRoot).Length.ShouldBe(1);

        (_, int replayedWhileInFlight) = await laptopHandoff.ReconcileAsync(Token);
        replayedWhileInFlight.ShouldBe(0);
        Directory.GetDirectories(handoffRoot).Length.ShouldBe(1);
        File.Exists(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        releaseAck.SetResult();
        Core.Result<ParkedFamilyPullResult, string> pulled = await pullTask;
        pulled.IsSuccess.ShouldBeTrue(pulled.IsFailure ? pulled.Error : null);
        Directory.GetDirectories(handoffRoot).ShouldBeEmpty();
        File.Exists(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task FailedInlineAckKeepsCredentialsQuarantinedAndPreventsLiveActivation()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-quarantine", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        bool failInlineAck = true;
        mesh.InterceptOperation = (_, op) =>
        {
            if (op == "POST /api/peer/families/pull/ack" && failInlineAck)
            {
                failInlineAck = false;
                return new PeerTransportResponse(StatusCodes.Status503ServiceUnavailable, """{"error":"transient"}"""u8.ToArray());
            }

            return null;
        };

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage switched = await laptopClient.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(BetaEmail) + "/switch", UriKind.Relative),
            content: null,
            Token);

        switched.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await CredentialFiles.FingerprintAsync(mesh.Laptop.LiveDirectory, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alpha-lap").Fingerprint);
        File.Exists(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        string laptopStagingRoot = Path.Combine(mesh.Laptop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.RequesterStagingDirectoryName);
        Directory.GetDirectories(laptopStagingRoot).Length.ShouldBe(1);

        (_, int replayed) = await mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        replayed.ShouldBe(1);
        Directory.GetDirectories(laptopStagingRoot).ShouldBeEmpty();
        File.Exists(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
    }

    [Fact]
    public async Task MissingLocalStagedFileCausesReplayToSendAcceptedFalseSoSourceReclaimsCopy()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-missing-local", Token);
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
            if (op == "POST /api/peer/families/pull/ack" && dropAck)
            {
                dropAck = false;
                return true;
            }

            return false;
        };

        ParkedFamilyHandoffService laptopHandoff = mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        (await laptopHandoff.TryPullFromFleetAsync(beta, Token)).IsFailure.ShouldBeTrue();

        string laptopStagingRoot = Path.Combine(mesh.Laptop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.RequesterStagingDirectoryName);
        Directory.Delete(laptopStagingRoot, recursive: true);

        mesh.SentRequests.Clear();
        (_, int replayed) = await laptopHandoff.ReconcileAsync(Token);
        replayed.ShouldBe(1);

        (Core.Fleet.MachineId From, Core.Fleet.MachineId To, string Operation, byte[] Payload) ackReq = mesh.SentRequests.Single(static r => r.Operation == "POST /api/peer/families/pull/ack");
        var ackBody = JsonNode.Parse(ackReq.Payload) as JsonObject;
        ackBody!["accepted"]!.GetValue<bool>().ShouldBeFalse();

        File.Exists(Path.Combine(desktopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(desktopBetaFolder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-missing-local").Fingerprint);
        string pendingDir = Path.Combine(mesh.Laptop.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);
        Directory.GetFiles(pendingDir, "*.json").ShouldBeEmpty();
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status403Forbidden)]
    public async Task TerminalAckRejectionCleansUpStagedCopyAndPendingAckWithoutLooping(int terminalStatus)
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-terminal", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        bool dropFirstAck = true;
        mesh.DropOperation = (_, op) =>
        {
            if (op == "POST /api/peer/families/pull/ack" && dropFirstAck)
            {
                dropFirstAck = false;
                return true;
            }

            return false;
        };

        ParkedFamilyHandoffService laptopHandoff = mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        (await laptopHandoff.TryPullFromFleetAsync(beta, Token)).IsFailure.ShouldBeTrue();

        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/families/pull/ack"
            ? new PeerTransportResponse(terminalStatus, """{"error":"terminal rejection","handoffRefusal":true}"""u8.ToArray())
            : null;

        (_, int replayed) = await laptopHandoff.ReconcileAsync(Token);
        replayed.ShouldBe(1);

        string laptopStagingRoot = Path.Combine(mesh.Laptop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.RequesterStagingDirectoryName);
        Directory.GetDirectories(laptopStagingRoot).ShouldBeEmpty();
        string pendingDir = Path.Combine(mesh.Laptop.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);
        Directory.GetFiles(pendingDir, "*.json").ShouldBeEmpty();
        File.Exists(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();

        mesh.SentRequests.Clear();
        (_, int secondPass) = await laptopHandoff.ReconcileAsync(Token);
        secondPass.ShouldBe(0);
        mesh.SentRequests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(StatusCodes.Status400BadRequest)]
    [InlineData(StatusCodes.Status403Forbidden)]
    public async Task InlineTerminalAckRejectionDiscardsStagedCopyAndPendingAckImmediately(int terminalStatus)
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-inline-terminal", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/families/pull/ack"
            ? new PeerTransportResponse(terminalStatus, """{"error":"terminal inline rejection","handoffRefusal":true}"""u8.ToArray())
            : null;

        ParkedFamilyHandoffService laptopHandoff = mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        Core.Result<ParkedFamilyPullResult, string> pulled = await laptopHandoff.TryPullFromFleetAsync(beta, Token);
        pulled.IsFailure.ShouldBeTrue();

        string laptopStagingRoot = Path.Combine(mesh.Laptop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.RequesterStagingDirectoryName);
        if (Directory.Exists(laptopStagingRoot))
        {
            Directory.GetDirectories(laptopStagingRoot).ShouldBeEmpty();
        }

        string pendingDir = Path.Combine(mesh.Laptop.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);
        if (Directory.Exists(pendingDir))
        {
            Directory.GetFiles(pendingDir, "*.json").ShouldBeEmpty();
        }

        File.Exists(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail, FileSystemCredentialPairStore.FileName)).ShouldBeFalse();
    }

    [Fact]
    public async Task SourceReconcileCleansOrphanMetadataBeforeMoveAndPreservesStagingWhenDestinationIsOccupied()
    {
        await using var mesh = InProcessPeerMesh.Create();
        string desktopBetaFolder = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-existing-dest", Token);
        string handoffRoot = Path.Combine(mesh.Desktop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.HandoffTransitDirectoryName);
        DateTimeOffset expired = mesh.Desktop.Clock.GetUtcNow() - TimeSpan.FromMinutes(2);

        string metadataOnlyDir = Path.Combine(handoffRoot, "orphanbeforemove1");
        Directory.CreateDirectory(metadataOnlyDir);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(metadataOnlyDir, "handoff.json"),
            new JsonObject
            {
                ["handoffId"] = "orphanbeforemove1",
                ["email"] = BetaEmail,
                ["requesterMachine"] = InProcessPeerMesh.LaptopId.Value,
                ["sourceSlotPath"] = desktopBetaFolder,
                ["familyId"] = "default",
                ["fingerprint"] = CredentialFiles.Pair("refresh-beta-existing-dest").Fingerprint.Sha256Hex,
                ["stagedAt"] = PeerSyncJson.FormatInstant(expired - TimeSpan.FromMinutes(1)),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expired),
            },
            Token);

        string occupiedDir = Path.Combine(handoffRoot, "occupiedreclaim1");
        Directory.CreateDirectory(occupiedDir);
        await CredentialFiles.WriteAsync(occupiedDir, "refresh-beta-staged-different", Token);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(occupiedDir, "handoff.json"),
            new JsonObject
            {
                ["handoffId"] = "occupiedreclaim1",
                ["email"] = BetaEmail,
                ["requesterMachine"] = InProcessPeerMesh.LaptopId.Value,
                ["sourceSlotPath"] = desktopBetaFolder,
                ["familyId"] = "default",
                ["fingerprint"] = CredentialFiles.Pair("refresh-beta-staged-different").Fingerprint.Sha256Hex,
                ["stagedAt"] = PeerSyncJson.FormatInstant(expired - TimeSpan.FromMinutes(1)),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expired),
            },
            Token);

        (int reclaimed, _) = await mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        reclaimed.ShouldBe(0);

        Directory.Exists(metadataOnlyDir).ShouldBeFalse();
        File.Exists(Path.Combine(occupiedDir, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(occupiedDir, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-staged-different").Fingerprint);
        (await CredentialFiles.FingerprintAsync(desktopBetaFolder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-existing-dest").Fingerprint);
    }

    [Fact]
    public async Task SourceGateContentionDuringAckReturns503SoRequesterKeepsQuarantineAndReplaysCleanly()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-gate-busy", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        List<IDisposable> heldPermits = [];
        mesh.BeforeOperationAsync = async (_, op, ct) =>
        {
            if (op == "POST /api/peer/families/pull/ack" && heldPermits.Count == 0)
            {
                heldPermits.Add(await mesh.Desktop.Services.GetRequiredService<CredentialMutationGate>()
                    .AcquireAsync(TimeSpan.FromSeconds(5), ct));
            }
        };

        ParkedFamilyHandoffService laptopHandoff = mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        try
        {
            Core.Result<ParkedFamilyPullResult, string> pulled = await laptopHandoff.TryPullFromFleetAsync(beta, Token);
            pulled.IsFailure.ShouldBeTrue();
            pulled.Error.ShouldContain("503");
        }
        finally
        {
            foreach (IDisposable permit in heldPermits)
            {
                permit.Dispose();
            }

            mesh.BeforeOperationAsync = null;
        }

        string laptopStagingRoot = Path.Combine(mesh.Laptop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.RequesterStagingDirectoryName);
        Directory.GetDirectories(laptopStagingRoot).Length.ShouldBe(1);
        string pendingDir = Path.Combine(mesh.Laptop.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);
        Directory.GetFiles(pendingDir, "*.json").Length.ShouldBe(1);

        (_, int replayed) = await laptopHandoff.ReconcileAsync(Token);
        replayed.ShouldBe(1);
        Directory.GetDirectories(laptopStagingRoot).ShouldBeEmpty();
        Directory.GetFiles(pendingDir, "*.json").ShouldBeEmpty();
        (await CredentialFiles.FingerprintAsync(Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail), Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-gate-busy").Fingerprint);
    }

    [Fact]
    public async Task StalePendingAckAfterPostAckPromotionAndReceiptPruningDoesNotRollBackInstalledFamily()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        _ = await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-post-promote", Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha)).With(new RosterEntry(beta)),
            Token);

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha-lap", Token);
        await mesh.Laptop.WriteStateFileAsync(AlphaEmail, Token);
        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        ParkedFamilyHandoffService laptopHandoff = mesh.Laptop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        Core.Result<ParkedFamilyPullResult, string> pulled = await laptopHandoff.TryPullFromFleetAsync(beta, Token);
        pulled.IsSuccess.ShouldBeTrue();

        string pendingDir = Path.Combine(mesh.Laptop.AppData, "state", ParkedFamilyHandoffService.PendingAcksDirectoryName);
        Directory.CreateDirectory(pendingDir);
        string stagedPath = Path.Combine(
            mesh.Laptop.ProfilesRoot,
            FileSystemCredentialPairStore.TransitDirectoryName,
            ParkedFamilyHandoffService.RequesterStagingDirectoryName,
            pulled.Value.HandoffId,
            FileSystemCredentialPairStore.FileName);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(pendingDir, pulled.Value.HandoffId + ".json"),
            new JsonObject
            {
                ["handoffId"] = pulled.Value.HandoffId,
                ["sourceMachine"] = InProcessPeerMesh.DesktopId.Value,
                ["email"] = BetaEmail,
                ["fingerprint"] = CredentialFiles.Pair("refresh-beta-post-promote").Fingerprint.Sha256Hex,
                ["stagedPath"] = stagedPath,
            },
            Token);

        mesh.AdvanceClocks(TimeSpan.FromHours(25));
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/families/pull/ack"
            ? new PeerTransportResponse(StatusCodes.Status409Conflict, """{"error":"handoff expired and was reclaimed","reclaimed":true}"""u8.ToArray())
            : null;

        (_, int replayed) = await laptopHandoff.ReconcileAsync(Token);
        replayed.ShouldBe(1);
        Directory.GetFiles(pendingDir, "*.json").ShouldBeEmpty();

        string laptopBetaFolder = Path.Combine(mesh.Laptop.ProfilesRoot, BetaEmail);
        File.Exists(Path.Combine(laptopBetaFolder, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(laptopBetaFolder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-post-promote").Fingerprint);
    }

    [Fact]
    public async Task SourceReclaimPreservesStagingAndContinuesLoopWhenDestinationDirectoryCannotBeCreated()
    {
        await using var mesh = InProcessPeerMesh.Create();
        string handoffRoot = Path.Combine(mesh.Desktop.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandoffService.HandoffTransitDirectoryName);
        DateTimeOffset expired = mesh.Desktop.Clock.GetUtcNow() - TimeSpan.FromMinutes(2);

        string blockingFile = Path.Combine(mesh.Desktop.ProfilesRoot, "blocked-parent-file");
        await File.WriteAllTextAsync(blockingFile, "not-a-directory", Token);
        string impossibleSlot = Path.Combine(blockingFile, "child-slot");

        string blockedDir = Path.Combine(handoffRoot, "blockedreclaim01");
        Directory.CreateDirectory(blockedDir);
        await CredentialFiles.WriteAsync(blockedDir, "refresh-beta-blocked", Token);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(blockedDir, "handoff.json"),
            new JsonObject
            {
                ["handoffId"] = "blockedreclaim01",
                ["email"] = BetaEmail,
                ["requesterMachine"] = InProcessPeerMesh.LaptopId.Value,
                ["sourceSlotPath"] = impossibleSlot,
                ["familyId"] = "default",
                ["fingerprint"] = CredentialFiles.Pair("refresh-beta-blocked").Fingerprint.Sha256Hex,
                ["stagedAt"] = PeerSyncJson.FormatInstant(expired - TimeSpan.FromMinutes(1)),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expired),
            },
            Token);

        string validSlot = Path.Combine(mesh.Desktop.ProfilesRoot, BetaEmail);
        Directory.CreateDirectory(validSlot);
        string reclaimableDir = Path.Combine(handoffRoot, "reclaimable00002");
        Directory.CreateDirectory(reclaimableDir);
        await CredentialFiles.WriteAsync(reclaimableDir, "refresh-beta-reclaim-ok", Token);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(reclaimableDir, "handoff.json"),
            new JsonObject
            {
                ["handoffId"] = "reclaimable00002",
                ["email"] = BetaEmail,
                ["requesterMachine"] = InProcessPeerMesh.LaptopId.Value,
                ["sourceSlotPath"] = validSlot,
                ["familyId"] = "default",
                ["fingerprint"] = CredentialFiles.Pair("refresh-beta-reclaim-ok").Fingerprint.Sha256Hex,
                ["stagedAt"] = PeerSyncJson.FormatInstant(expired - TimeSpan.FromMinutes(1)),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expired),
            },
            Token);

        (int reclaimed, _) = await mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>().ReconcileAsync(Token);
        reclaimed.ShouldBe(1);
        File.Exists(Path.Combine(blockedDir, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
        Directory.Exists(reclaimableDir).ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(validSlot, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-beta-reclaim-ok").Fingerprint);
    }
}
