using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Dashboard;

public sealed class UnifiedFleetMatrixContractTests
{
    private static readonly MachineId _desktopId = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _laptopId = MachineId.Parse("laptop-01").Value;
    private static readonly MachineId _workstationId = MachineId.Parse("workstation-02").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DashboardExposesLocalSideMatchingLocalSideName()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateClient();

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;

        dashboard["localSide"]!.GetValue<string>().ShouldBe(PeerV2ImportHandler.LocalSideName.Value);
    }

    [Fact]
    public async Task CanReleaseRoundTripsInTelemetryAndFallsBackForLegacyPeers()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            DateTimeOffset now = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);
            JsonObject legacyWire = new()
            {
                ["machineId"] = _laptopId.Value,
                ["machineLabel"] = "Laptop",
                ["appVersion"] = "3.8.0",
                ["sides"] = new JsonArray(
                    new JsonObject { ["side"] = "windows", ["online"] = true, ["liveAccount"] = "alpha@example.com" },
                    new JsonObject { ["side"] = "macos", ["online"] = true, ["liveAccount"] = null },
                    new JsonObject { ["side"] = "linux", ["online"] = true, ["liveAccount"] = null },
                    new JsonObject { ["side"] = "local", ["online"] = true, ["liveAccount"] = null },
                    new JsonObject { ["side"] = "wsl", ["online"] = true, ["liveAccount"] = "beta@example.com" }),
                ["loggedInAccounts"] = new JsonArray("alpha@example.com", "beta@example.com"),
            };

            PeerTelemetrySnapshot? fromWire = PeerSyncJson.TelemetryFromJson(legacyWire, _laptopId, "Laptop", now, now);
            fromWire.ShouldNotBeNull();
            fromWire.Sides.Single(static s => s.Side == "windows").CanRelease.ShouldBe(false);
            fromWire.Sides.Single(static s => s.Side == "macos").CanRelease.ShouldBe(false);
            fromWire.Sides.Single(static s => s.Side == "linux").CanRelease.ShouldBe(false);
            fromWire.Sides.Single(static s => s.Side == "local").CanRelease.ShouldBe(false);
            fromWire.Sides.Single(static s => s.Side == "wsl").CanRelease.ShouldBe(true);

            JsonObject serializedWire = PeerSyncJson.TelemetryToJson(fromWire);
            JsonArray wireSides = serializedWire["sides"]!.AsArray();
            wireSides.Single(static s => s!["side"]!.GetValue<string>() == "windows")!["canRelease"]!.GetValue<bool>().ShouldBeFalse();
            wireSides.Single(static s => s!["side"]!.GetValue<string>() == "wsl")!["canRelease"]!.GetValue<bool>().ShouldBeTrue();

            using PeerTelemetryCache cache = new(tempRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(cache.CachePath)!);
            JsonObject legacyCacheFile = new()
            {
                ["peers"] = new JsonArray(
                    new JsonObject
                    {
                        ["machineId"] = _laptopId.Value,
                        ["label"] = "Laptop",
                        ["online"] = true,
                        ["sides"] = new JsonArray(
                            new JsonObject { ["side"] = "windows", ["online"] = true, ["liveAccount"] = "alpha@example.com" },
                            new JsonObject { ["side"] = "wsl", ["online"] = true, ["liveAccount"] = "beta@example.com" }),
                    }),
            };
            await File.WriteAllTextAsync(cache.CachePath, legacyCacheFile.ToJsonString(), Token);

            IReadOnlyList<PeerTelemetrySnapshot> loaded = await cache.LoadAsync(Token);
            PeerTelemetrySnapshot cached = loaded.ShouldHaveSingleItem();
            cached.Sides.Single(static s => s.Side == "windows").CanRelease.ShouldBe(false);
            cached.Sides.Single(static s => s.Side == "wsl").CanRelease.ShouldBe(true);

            (await cache.UpsertAsync(cached, Token)).IsSuccess.ShouldBeTrue();
            JsonObject writtenCache = JsonNode.Parse(await File.ReadAllTextAsync(cache.CachePath, Token))!.AsObject();
            JsonArray cachedSides = writtenCache["peers"]![0]!["sides"]!.AsArray();
            cachedSides.Single(static s => s!["side"]!.GetValue<string>() == "windows")!["canRelease"]!.GetValue<bool>().ShouldBeFalse();
            cachedSides.Single(static s => s!["side"]!.GetValue<string>() == "wsl")!["canRelease"]!.GetValue<bool>().ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BuildLocalTelemetrySetsCanReleaseFalseForNativeSideAndTrueForChildPeers()
    {
        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(_desktopId, "Desktop", MachineRole.Peer);
        FakePeerRotationInstance childWsl = new(mailbox: Path.GetTempPath())
        {
            OutgoingEmail = "beta@example.com",
            OutgoingRefreshToken = "refresh-beta-wsl",
        };
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(childWsl, null, factory.ProfilesRoot)])));
        };

        PeerSyncService syncService = factory.Services.GetRequiredService<PeerSyncService>();
        PeerTelemetrySnapshot telemetry = await syncService.BuildLocalTelemetryAsync(Token);

        PeerSideTelemetry nativeSide = telemetry.Sides.Single(s => s.Side == PeerV2ImportHandler.LocalSideName.Value);
        nativeSide.CanRelease.ShouldBe(false);
        PeerSideTelemetry wslSide = telemetry.Sides.Single(static s => s.Side == "wsl");
        wslSide.CanRelease.ShouldBe(true);
    }

    [Fact]
    public async Task RemoteTargetsCoversActiveLocalHandoffNeedsSessionAndDisabledStates()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var workstationKeys = PeerKeyMaterial.Generate();

        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(_desktopId, "Desktop", MachineRole.Peer);

        RemotePeerConfiguration laptopPeer = new(
            _laptopId,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerConfiguration readOnlyPeer = new(
            _workstationId,
            "Workstation",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://workstation.local/"), workstationKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.ReadOnlyTelemetry, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));

        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([readOnlyPeer, laptopPeer])));
        };

        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        _ = await roster.UpdateAsync(_ => new Roster(
        [
            new RosterEntry(AccountEmail.Parse("active-win@example.com").Value),
            new RosterEntry(AccountEmail.Parse("active-wsl@example.com").Value),
            new RosterEntry(AccountEmail.Parse("local-parked@example.com").Value),
            new RosterEntry(AccountEmail.Parse("handoff-ready@example.com").Value),
            new RosterEntry(AccountEmail.Parse("needs-session@example.com").Value),
            new RosterEntry(AccountEmail.Parse("dead-login@example.com").Value),
        ]), Token);

        await factory.ParkedProfileAsync("handoff-ready@example.com", "refresh-handoff", Token);
        await factory.ParkedProfileAsync("dead-login@example.com", "refresh-dead", Token);
        await factory.ParkedProfileAsync("unadopted@example.com", "refresh-unadopted", Token);

        QuotaState quotaState = factory.Services.GetRequiredService<QuotaState>();
        quotaState.RecordLoginDead(
            AccountEmail.Parse("dead-login@example.com").Value,
            CredentialFiles.Pair("refresh-dead").Fingerprint);

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _laptopId,
            "Laptop",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: "active-win@example.com", CanRelease: false),
                new PeerSideTelemetry("wsl", Online: true, LiveAccount: "active-wsl@example.com", CanRelease: true),
            ],
            LoggedInAccounts: ["active-win@example.com", "active-wsl@example.com", "local-parked@example.com"],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: ["local-parked@example.com"]), Token);

        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _workstationId,
            "Workstation",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: "active-win@example.com", CanRelease: false),
            ],
            LoggedInAccounts: ["active-win@example.com"],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: []), Token);

        using HttpClient client = factory.CreateMutatingClient();
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;

        JsonArray remotePeers = dashboard["remotePeers"]!.AsArray();
        remotePeers.Count.ShouldBe(2);
        remotePeers[0]!["machineId"]!.GetValue<string>().ShouldBe("laptop-01");
        remotePeers[0]!["sides"]![0]!["canRelease"]!.GetValue<bool>().ShouldBeFalse();
        remotePeers[0]!["sides"]![1]!["canRelease"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject activeWinCard = FindCard(dashboard, "active-win@example.com");
        JsonArray activeWinTargets = activeWinCard["remoteTargets"]!.AsArray();
        activeWinTargets.Count.ShouldBe(3);
        activeWinTargets[0]!["machineId"]!.GetValue<string>().ShouldBe("laptop-01");
        activeWinTargets[0]!["side"]!.GetValue<string>().ShouldBe("windows");
        activeWinTargets[0]!["state"]!.GetValue<string>().ShouldBe("active");
        activeWinTargets[0]!["canSwitch"]!.GetValue<bool>().ShouldBeFalse();
        activeWinTargets[0]!["canRelease"]!.GetValue<bool>().ShouldBeFalse();
        activeWinTargets[0]!["reason"].ShouldBeNull();

        activeWinTargets[2]!["machineId"]!.GetValue<string>().ShouldBe("workstation-02");
        activeWinTargets[2]!["state"]!.GetValue<string>().ShouldBe("active");
        activeWinTargets[2]!["canRelease"]!.GetValue<bool>().ShouldBeFalse();

        JsonObject activeWslCard = FindCard(dashboard, "active-wsl@example.com");
        JsonObject laptopWslTarget = FindTarget(activeWslCard, "laptop-01", "wsl");
        laptopWslTarget["state"]!.GetValue<string>().ShouldBe("active");
        laptopWslTarget["canSwitch"]!.GetValue<bool>().ShouldBeFalse();
        laptopWslTarget["canRelease"]!.GetValue<bool>().ShouldBeTrue();
        laptopWslTarget["reason"].ShouldBeNull();

        JsonObject localParkedCard = FindCard(dashboard, "local-parked@example.com");
        JsonObject localTarget = FindTarget(localParkedCard, "laptop-01", "windows");
        localTarget["state"]!.GetValue<string>().ShouldBe("local");
        localTarget["canSwitch"]!.GetValue<bool>().ShouldBeTrue();
        localTarget["canRelease"]!.GetValue<bool>().ShouldBeFalse();
        localTarget["reason"]!.GetValue<string>().ShouldBe("Parked on Laptop");

        JsonObject readOnlyTarget = FindTarget(localParkedCard, "workstation-02", "windows");
        readOnlyTarget["state"]!.GetValue<string>().ShouldBe("disabled");
        readOnlyTarget["canSwitch"]!.GetValue<bool>().ShouldBeFalse();
        readOnlyTarget["reason"]!.GetValue<string>().ShouldBe("Workstation is read-only");

        JsonObject handoffCard = FindCard(dashboard, "handoff-ready@example.com");
        JsonObject handoffTarget = FindTarget(handoffCard, "laptop-01", "windows");
        handoffTarget["state"]!.GetValue<string>().ShouldBe("handoff");
        handoffTarget["canSwitch"]!.GetValue<bool>().ShouldBeTrue();
        handoffTarget["canRelease"]!.GetValue<bool>().ShouldBeFalse();
        handoffTarget["reason"]!.GetValue<string>().ShouldBe("Hands off a parked token family from this machine");

        JsonObject needsSessionCard = FindCard(dashboard, "needs-session@example.com");
        JsonObject needsTarget = FindTarget(needsSessionCard, "laptop-01", "windows");
        needsTarget["state"]!.GetValue<string>().ShouldBe("needs-session");
        needsTarget["canSwitch"]!.GetValue<bool>().ShouldBeFalse();
        needsTarget["canRelease"]!.GetValue<bool>().ShouldBeFalse();
        needsTarget["reason"]!.GetValue<string>().ShouldBe("No free parked token family on Laptop or this machine");

        JsonObject deadCard = FindCard(dashboard, "dead-login@example.com");
        FindTarget(deadCard, "laptop-01", "windows")["state"]!.GetValue<string>().ShouldBe("disabled");

        JsonObject unadoptedCard = FindCard(dashboard, "unadopted@example.com");
        FindTarget(unadoptedCard, "laptop-01", "windows")["state"]!.GetValue<string>().ShouldBe("disabled");

        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _laptopId,
            "Laptop",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: null, CanRelease: false),
                new PeerSideTelemetry("wsl", Online: false, LiveAccount: null, CanRelease: true),
            ],
            LoggedInAccounts: [],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: []), Token);

        JsonObject sideOfflineDash = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject sideOfflineTarget = FindTarget(FindCard(sideOfflineDash, "handoff-ready@example.com"), "laptop-01", "wsl");
        sideOfflineTarget["state"]!.GetValue<string>().ShouldBe("disabled");
        sideOfflineTarget["reason"]!.GetValue<string>().ShouldBe("wsl on Laptop is offline");

        (await client.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject pausedDash = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject pausedTarget = FindTarget(FindCard(pausedDash, "handoff-ready@example.com"), "laptop-01", "windows");
        pausedTarget["state"]!.GetValue<string>().ShouldBe("disabled");
        pausedTarget["reason"]!.GetValue<string>().ShouldBe("Sync is paused");

        (await client.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = false }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _laptopId,
            "Laptop",
            Online: false,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: "timed out",
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: false, LiveAccount: null, CanRelease: false),
            ],
            LoggedInAccounts: [],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: []), Token);

        JsonObject offlineDash = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject offlineTarget = FindTarget(FindCard(offlineDash, "handoff-ready@example.com"), "laptop-01", "windows");
        offlineTarget["state"]!.GetValue<string>().ShouldBe("disabled");
        offlineTarget["reason"]!.GetValue<string>().ShouldBe("Laptop is offline");
    }

    [Fact]
    public async Task RemoteHolderTruthfulnessSetsChipRefreshNoteHeldByAndCrossMachineMultiActive()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(_desktopId, "Desktop", MachineRole.Peer);

        RemotePeerConfiguration laptopPeer = new(
            _laptopId,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));

        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
        };

        const string remoteHeldEmail = "remote-held@example.com";
        const string sharedActiveEmail = "shared-active@example.com";

        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        _ = await roster.UpdateAsync(_ => new Roster(
        [
            new RosterEntry(AccountEmail.Parse(remoteHeldEmail).Value),
            new RosterEntry(AccountEmail.Parse(sharedActiveEmail).Value),
        ]), Token);

        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-shared-local", Token);
        await factory.WriteStateFileAsync(sharedActiveEmail, Token);
        string remoteFolder = Path.Combine(factory.ProfilesRoot, remoteHeldEmail);
        Directory.CreateDirectory(remoteFolder);
        await File.WriteAllTextAsync(
            Path.Combine(remoteFolder, ProfileFolderStore.ProfileFileName),
            AppFactory.AccountJson(remoteHeldEmail).ToJsonString(),
            Token);
        await HolderRecordFile.WriteAsync(
            remoteFolder,
            new HolderRecord(
                SideName.Windows,
                CredentialFiles.Pair("refresh-remote-win").Fingerprint,
                factory.Clock.GetUtcNow(),
                _laptopId),
            Token);

        QuotaRefresh refresh = factory.Services.GetRequiredService<QuotaRefresh>();
        await refresh.RunAsync(RefreshRequest.All, Token);

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _laptopId,
            "Laptop",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: sharedActiveEmail, CanRelease: false),
                new PeerSideTelemetry("wsl", Online: true, LiveAccount: null, CanRelease: true),
            ],
            LoggedInAccounts: [remoteHeldEmail, sharedActiveEmail],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: []), Token);

        using HttpClient client = factory.CreateClient();
        JsonObject onlineDash = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;

        JsonObject remoteHeldCard = FindCard(onlineDash, remoteHeldEmail);
        remoteHeldCard["chip"]!.GetValue<string>().ShouldBe("in use by Laptop \u00B7 Win");
        remoteHeldCard["refresh"]!["state"]!.GetValue<string>().ShouldBe("held-elsewhere");
        remoteHeldCard["refresh"]!["message"]!.GetValue<string>().ShouldBe("in use by Laptop \u00B7 Win");
        remoteHeldCard["sessionFamilies"]![0]!["heldBy"]!.GetValue<string>().ShouldBe("Laptop \u00B7 Win");
        remoteHeldCard["activeHolders"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["Laptop \u00B7 Win"]);

        string localSideLabel = SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName);
        JsonObject sharedCard = FindCard(onlineDash, sharedActiveEmail);
        sharedCard["isMultiActive"]!.GetValue<bool>().ShouldBeTrue();
        sharedCard["holders"]!.AsArray().Count.ShouldBe(2);
        sharedCard["activeHolders"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe([localSideLabel, "Laptop \u00B7 Win"]);
        sharedCard["sessionFamilies"]![0]!["heldBy"]!.GetValue<string>().ShouldBe(localSideLabel);

        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _laptopId,
            "Laptop",
            Online: false,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: "peer offline",
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: false, LiveAccount: remoteHeldEmail, CanRelease: false),
            ],
            LoggedInAccounts: [remoteHeldEmail],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: []), Token);

        JsonObject offlineDash = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject offlineHeldCard = FindCard(offlineDash, remoteHeldEmail);
        offlineHeldCard["chip"]!.GetValue<string>().ShouldBe("in use by Laptop \u00B7 Win (offline)");
        offlineHeldCard["refresh"]!["message"]!.GetValue<string>().ShouldBe("in use by Laptop \u00B7 Win");
        offlineHeldCard["sessionFamilies"]![0]!["heldBy"]!.GetValue<string>().ShouldBe("Laptop \u00B7 Win");
    }

    [Fact]
    public async Task EnrichCardWithFleetHandlesNullRemotePeerRegistryWithTelemetryCacheFallbackCleanly()
    {
        await using AppFactory factory = new(sharedStore: true);
        await factory.ParkedProfileAsync("solo@example.com", "refresh-solo", Token);

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _laptopId,
            "Laptop",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: null, CanRelease: null),
                new PeerSideTelemetry("wsl", Online: true, LiveAccount: null, CanRelease: null),
            ],
            LoggedInAccounts: [],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: []), Token);

        DashboardAssembler assembler = new(
            factory.Services.GetRequiredService<ClaudeStateFile>(),
            factory.Services.GetRequiredService<ClaudeCodeAccountRotation.Core.Ports.ICredentialPairStore>(),
            factory.Services.GetRequiredService<ProfileFolderStore>(),
            factory.Services.GetRequiredService<RosterFile>(),
            factory.Services.GetRequiredService<RateLimitsTeeFileReader>(),
            factory.Services.GetRequiredService<LiveDirectorySwitch>(),
            factory.Services.GetRequiredService<DashboardState>(),
            factory.Services.GetRequiredService<QuotaState>(),
            factory.Services.GetRequiredService<RecoveryFiles>(),
            factory.Services.GetRequiredService<SharedStoreSlots>(),
            factory.Services.GetRequiredService<WslSwitch>(),
            factory.Services.GetRequiredService<SwitchOptions>(),
            factory.Clock,
            factory.Services.GetRequiredService<ClaudeCodeAccountRotation.Core.Ports.IClaudeCliAuthStatus>(),
            factory.Services.GetRequiredService<CliLogoutMonitor>(),
            factory.Services.GetRequiredService<LaneCatalogStore>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DashboardAssembler>.Instance,
            peerTelemetryCache: cache,
            remotePeerRegistry: null);

        DashboardView view = await assembler.AssembleAsync(Token);

        view.LocalSide.ShouldBe(PeerV2ImportHandler.LocalSideName.Value);
        RemotePeerDashboardView remote = view.RemotePeers!.ShouldHaveSingleItem();
        remote.Sides.Single(static s => s.Side == "windows").CanRelease.ShouldBeFalse();
        remote.Sides.Single(static s => s.Side == "wsl").CanRelease.ShouldBeTrue();
        view.Accounts.Single(static a => a.Email == "solo@example.com").RemoteTargets.ShouldBeEmpty();
    }

    [Fact]
    public async Task RemoteTargetsEnforcesSideAuthorizationSingleSlotLeasedLoginPausedInTransitAndCliLoggedOut()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var leasedKeys = PeerKeyMaterial.Generate();

        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(_desktopId, "Desktop", MachineRole.Peer);

        RemotePeerConfiguration windowsOnlyPeer = new(
            _laptopId,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerConfiguration leasedPeer = new(
            _workstationId,
            "Workstation",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://workstation.local/"), leasedKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.SingleSlotLeased, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));

        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([windowsOnlyPeer, leasedPeer])));
        };

        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        _ = await roster.UpdateAsync(_ => new Roster(
        [
            new RosterEntry(AccountEmail.Parse("active-wsl@example.com").Value),
            new RosterEntry(AccountEmail.Parse("parked-remote@example.com").Value),
            new RosterEntry(AccountEmail.Parse("handoff-ok@example.com").Value),
            new RosterEntry(AccountEmail.Parse("paused-login@example.com").Value),
            new RosterEntry(AccountEmail.Parse("in-transit@example.com").Value),
        ]), Token);

        await factory.ParkedProfileAsync("handoff-ok@example.com", "refresh-handoff-ok", Token);
        await factory.ParkedProfileAsync("paused-login@example.com", "refresh-paused-login", Token);
        await factory.ParkedProfileAsync("in-transit@example.com", "refresh-in-transit", Token);

        string transitFolder = Path.Combine(factory.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "wsl");
        Directory.CreateDirectory(transitFolder);
        await File.WriteAllTextAsync(
            Path.Combine(transitFolder, FileSystemCredentialPairStore.ClaimedFileName("in-transit@example.com")),
            "{}",
            Token);

        QuotaState quotaState = factory.Services.GetRequiredService<QuotaState>();
        RefreshTokenFingerprint pausedFp = CredentialFiles.Pair("refresh-paused-login").Fingerprint;
        DateTimeOffset now = factory.Clock.GetUtcNow();
        quotaState.RecordLoginDead(AccountEmail.Parse("paused-login@example.com").Value, pausedFp, until: now.AddMinutes(30));

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _laptopId,
            "Laptop",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: null, CanRelease: false),
                new PeerSideTelemetry("wsl", Online: true, LiveAccount: "active-wsl@example.com", CanRelease: true),
            ],
            LoggedInAccounts: ["active-wsl@example.com", "parked-remote@example.com"],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: ["parked-remote@example.com"]), Token);

        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _workstationId,
            "Workstation",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: null, CanRelease: false),
                new PeerSideTelemetry("wsl", Online: true, LiveAccount: "active-wsl@example.com", CanRelease: true),
            ],
            LoggedInAccounts: ["active-wsl@example.com", "parked-remote@example.com"],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: ["parked-remote@example.com"]), Token);

        using HttpClient client = factory.CreateClient();
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;

        JsonObject unauthorizedActiveWsl = FindTarget(FindCard(dashboard, "active-wsl@example.com"), "laptop-01", "wsl");
        unauthorizedActiveWsl["state"]!.GetValue<string>().ShouldBe("active");
        unauthorizedActiveWsl["canRelease"]!.GetValue<bool>().ShouldBeFalse();

        JsonObject unauthorizedSwitchWsl = FindTarget(FindCard(dashboard, "handoff-ok@example.com"), "laptop-01", "wsl");
        unauthorizedSwitchWsl["state"]!.GetValue<string>().ShouldBe("disabled");
        unauthorizedSwitchWsl["canSwitch"]!.GetValue<bool>().ShouldBeFalse();
        unauthorizedSwitchWsl["reason"]!.GetValue<string>().ShouldBe("wsl on Laptop is not authorized");

        JsonObject leasedActiveWsl = FindTarget(FindCard(dashboard, "active-wsl@example.com"), "workstation-02", "wsl");
        leasedActiveWsl["state"]!.GetValue<string>().ShouldBe("active");
        leasedActiveWsl["canRelease"]!.GetValue<bool>().ShouldBeFalse();

        JsonObject leasedParkedRemote = FindTarget(FindCard(dashboard, "parked-remote@example.com"), "workstation-02", "windows");
        leasedParkedRemote["state"]!.GetValue<string>().ShouldBe("needs-session");
        leasedParkedRemote["canSwitch"]!.GetValue<bool>().ShouldBeFalse();

        JsonObject leasedHandoff = FindTarget(FindCard(dashboard, "handoff-ok@example.com"), "workstation-02", "windows");
        leasedHandoff["state"]!.GetValue<string>().ShouldBe("handoff");
        leasedHandoff["canSwitch"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject pausedLoginTarget = FindTarget(FindCard(dashboard, "paused-login@example.com"), "laptop-01", "windows");
        pausedLoginTarget["state"]!.GetValue<string>().ShouldBe("needs-session");
        pausedLoginTarget["canSwitch"]!.GetValue<bool>().ShouldBeFalse();

        JsonObject inTransitTarget = FindTarget(FindCard(dashboard, "in-transit@example.com"), "laptop-01", "windows");
        inTransitTarget["state"]!.GetValue<string>().ShouldBe("disabled");
        inTransitTarget["canSwitch"]!.GetValue<bool>().ShouldBeFalse();

        CliLogoutMonitor logoutMonitor = factory.Services.GetRequiredService<CliLogoutMonitor>();
        logoutMonitor.ObservePair();
        await logoutMonitor.ObserveTokenAbsenceAsync(Token);

        JsonObject loggedOutDash = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject loggedOutTarget = FindTarget(FindCard(loggedOutDash, "handoff-ok@example.com"), "laptop-01", "windows");
        loggedOutTarget["state"]!.GetValue<string>().ShouldBe("disabled");
        loggedOutTarget["canSwitch"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task SecondaryRemoteHeldSlotOverridesPrimaryInTransitForHeldElsewhereRefreshNote()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(_desktopId, "Desktop", MachineRole.Peer);

        RemotePeerConfiguration laptopPeer = new(
            _laptopId,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));

        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
        };

        const string email = "multi-slot@example.com";
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        _ = await roster.UpdateAsync(_ => new Roster([new RosterEntry(AccountEmail.Parse(email).Value)]), Token);

        string accountFolder = Path.Combine(factory.ProfilesRoot, email);
        string secondarySlot = SessionFamilyStore.SlotPathFor(accountFolder, SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(secondarySlot);
        await File.WriteAllTextAsync(
            Path.Combine(accountFolder, ProfileFolderStore.ProfileFileName),
            AppFactory.AccountJson(email).ToJsonString(),
            Token);

        string transitFolder = Path.Combine(factory.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "wsl");
        Directory.CreateDirectory(transitFolder);
        await File.WriteAllTextAsync(
            Path.Combine(transitFolder, FileSystemCredentialPairStore.ClaimedFileName(email)),
            "{}",
            Token);
        await HolderRecordFile.WriteAsync(
            accountFolder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-local-transit").Fingerprint, factory.Clock.GetUtcNow()),
            Token);
        await HolderRecordFile.WriteAsync(
            secondarySlot,
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-remote-s2").Fingerprint, factory.Clock.GetUtcNow(), _laptopId, SessionFamilyId.Parse("s2").Value),
            Token);

        QuotaRefresh refresh = factory.Services.GetRequiredService<QuotaRefresh>();
        await refresh.RunAsync(RefreshRequest.All, Token);

        using HttpClient client = factory.CreateClient();
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject card = FindCard(dashboard, email);

        card["refresh"]!["state"]!.GetValue<string>().ShouldBe("held-elsewhere");
        card["refresh"]!["message"]!.GetValue<string>().ShouldBe("in use by Laptop \u00B7 Win");
        card["activeHolders"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["Laptop \u00B7 Win"]);
    }

    [Fact]
    public async Task RemoteTargetsAllowsHandoffWhenAnotherFamilyIsHeldAwayAndBlocksExpiredParkedFamily()
    {
        using var laptopKeys = PeerKeyMaterial.Generate();
        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(_desktopId, "Desktop", MachineRole.Peer);

        RemotePeerConfiguration laptopPeer = new(
            _laptopId,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), laptopKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl], RemotePeerPolicy.DefaultCommitBudget));

        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([laptopPeer])));
        };

        const string multiFamilyEmail = "held-and-free@example.com";
        const string expiredEmail = "expired-parked@example.com";
        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        _ = await roster.UpdateAsync(_ => new Roster([
            new RosterEntry(AccountEmail.Parse(multiFamilyEmail).Value),
            new RosterEntry(AccountEmail.Parse(expiredEmail).Value),
        ]), Token);

        string multiFolder = Path.Combine(factory.ProfilesRoot, multiFamilyEmail);
        string multiS2 = SessionFamilyStore.SlotPathFor(multiFolder, SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(multiS2);
        await File.WriteAllTextAsync(Path.Combine(multiFolder, ProfileFolderStore.ProfileFileName), AppFactory.AccountJson(multiFamilyEmail).ToJsonString(), Token);
        await HolderRecordFile.WriteAsync(
            multiFolder,
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("held-default").Fingerprint, factory.Clock.GetUtcNow(), _laptopId),
            Token);
        await File.WriteAllTextAsync(
            Path.Combine(multiS2, ".credentials.json"),
            CredentialFiles.Shape("usable-s2", loginExpiresAt: factory.Clock.GetUtcNow().AddDays(7)).ToJsonString(),
            Token);

        string expiredFolder = Path.Combine(factory.ProfilesRoot, expiredEmail);
        Directory.CreateDirectory(expiredFolder);
        await File.WriteAllTextAsync(Path.Combine(expiredFolder, ProfileFolderStore.ProfileFileName), AppFactory.AccountJson(expiredEmail).ToJsonString(), Token);
        await File.WriteAllTextAsync(
            Path.Combine(expiredFolder, ".credentials.json"),
            CredentialFiles.Shape("expired-token", loginExpiresAt: factory.Clock.GetUtcNow().AddHours(-1)).ToJsonString(),
            Token);

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            _laptopId,
            "Laptop",
            Online: true,
            LastSeenAt: factory.Clock.GetUtcNow(),
            LastSyncedAt: factory.Clock.GetUtcNow(),
            LastSyncError: null,
            AppVersion: "3.9.0",
            Sides:
            [
                new PeerSideTelemetry("windows", Online: true, LiveAccount: multiFamilyEmail, CanRelease: false),
                new PeerSideTelemetry("wsl", Online: true, LiveAccount: null, CanRelease: true),
            ],
            LoggedInAccounts: [],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null,
            ParkedPullableAccounts: []), Token);

        using HttpClient client = factory.CreateClient();
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;

        JsonObject multiCard = FindCard(dashboard, multiFamilyEmail);
        JsonObject multiLaptopWsl = FindTarget(multiCard, _laptopId.Value, "wsl");
        multiLaptopWsl["state"]!.GetValue<string>().ShouldBe("handoff");
        multiLaptopWsl["canSwitch"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject expiredCard = FindCard(dashboard, expiredEmail);
        JsonObject expiredLaptopWin = FindTarget(expiredCard, _laptopId.Value, "windows");
        expiredLaptopWin["state"]!.GetValue<string>().ShouldBe("needs-session");
        expiredLaptopWin["canSwitch"]!.GetValue<bool>().ShouldBeFalse();
    }

    private static JsonObject FindCard(JsonObject dashboard, string email) =>
        dashboard["accounts"]!.AsArray()
            .Single(card => string.Equals(card!["email"]!.GetValue<string>(), email, StringComparison.OrdinalIgnoreCase))!
            .AsObject();

    private static JsonObject FindTarget(JsonObject card, string machineId, string side) =>
        card["remoteTargets"]!.AsArray()
            .Single(target =>
                string.Equals(target!["machineId"]!.GetValue<string>(), machineId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(target["side"]!.GetValue<string>(), side, StringComparison.OrdinalIgnoreCase))!
            .AsObject();
}
