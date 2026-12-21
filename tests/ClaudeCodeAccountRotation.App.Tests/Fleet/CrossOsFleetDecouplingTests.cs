using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class CrossOsFleetDecouplingTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string BetaEmail = "beta@example.com";
    private static readonly string[] _badEscapeSides = ["../escape"];
    private static readonly string[] _upperSides = ["MACOS"];
    private static readonly string[] _macosAndLinuxSides = ["macos", "linux"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void LocalSideNameAndHolderDisplayLabelMatchEveryOperatingSystem()
    {
        SideName expected;
        if (OperatingSystem.IsWindows())
        {
            expected = SideName.Windows;
        }
        else if (OperatingSystem.IsMacOS())
        {
            expected = new SideName("macos");
        }
        else if (OperatingSystem.IsLinux())
        {
            expected = new SideName("linux");
        }
        else
        {
            expected = new SideName("local");
        }

        PeerV2ImportHandler.LocalSideName.ShouldBe(expected);

        SessionFamilyStore.HolderDisplayLabel(SideName.Windows).ShouldBe("Win");
        SessionFamilyStore.HolderDisplayLabel(SideName.Wsl).ShouldBe("WSL");
        SessionFamilyStore.HolderDisplayLabel(new SideName("macos")).ShouldBe("Mac");
        SessionFamilyStore.HolderDisplayLabel(new SideName("linux")).ShouldBe("Linux");
        SessionFamilyStore.HolderDisplayLabel(new SideName("local")).ShouldBe("Local");
        SessionFamilyStore.HolderDisplayLabel(new SideName("ubuntu")).ShouldBe("Ubuntu");
        SessionFamilyStore.HolderDisplayLabel(new SideName("dev")).ShouldBe("DEV");
    }

    [Fact]
    public async Task LocalMachineLabelSsotMatchesAcrossDashboardSidesFleetConfigAndPatch()
    {
        await using AppFactory factory = new(sharedStore: true);
        FakePeerRotationInstance childWsl = new(mailbox: Path.GetTempPath())
        {
            OutgoingEmail = AlphaEmail,
            OutgoingRefreshToken = "refresh-alpha-wsl",
        };
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(childWsl, null, factory.ProfilesRoot)])));
        };

        string expectedDefault = FleetRuntimeConfig.ResolveDisplayLabel(null);
        expectedDefault.ShouldNotBeNullOrWhiteSpace();
        FleetRuntimeConfig.ResolveDisplayLabel(MachineConfiguration.Default.Label).ShouldBe(expectedDefault);
        FleetRuntimeConfig.ResolveDisplayLabel("  LOCAL  ").ShouldBe(expectedDefault);
        FleetRuntimeConfig.ResolveDisplayLabel("  Studio Mac  ").ShouldBe("Studio Mac");

        using HttpClient client = factory.CreateMutatingClient();

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>("/api/dashboard", Token))!;
        JsonArray sides = (await client.GetFromJsonAsync<JsonArray>("/api/sides", Token))!;
        JsonObject fleetConfig = (await client.GetFromJsonAsync<JsonObject>("/api/fleet/config", Token))!;

        dashboard["machineLabel"]!.GetValue<string>().ShouldBe(expectedDefault);
        sides.Single()!["machineLabel"]!.GetValue<string>().ShouldBe(expectedDefault);
        fleetConfig["machineLabel"]!.GetValue<string>().ShouldBe(expectedDefault);
        fleetConfig["pairingBundle"]!["label"]!.GetValue<string>().ShouldBe(expectedDefault);
        fleetConfig["pairingBundle"]!["sides"]!.AsArray()
            .Select(static n => n!.GetValue<string>())
            .ShouldBe([PeerV2ImportHandler.LocalSideName.Value, SideName.Wsl.Value]);

        HttpResponseMessage toggled = await client.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = true }, Token);
        toggled.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject toggledJson = (await toggled.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        toggledJson["machineLabel"]!.GetValue<string>().ShouldBe(expectedDefault);

        HttpResponseMessage renamed = await client.PatchAsJsonAsync("/api/fleet/machine", new { label = "Studio Host" }, Token);
        renamed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await renamed.Content.ReadFromJsonAsync<JsonObject>(Token))!["machineLabel"]!.GetValue<string>().ShouldBe("Studio Host");

        (await client.GetFromJsonAsync<JsonObject>("/api/dashboard", Token))!["machineLabel"]!.GetValue<string>().ShouldBe("Studio Host");
        (await client.GetFromJsonAsync<JsonArray>("/api/sides", Token))!.Single()!["machineLabel"]!.GetValue<string>().ShouldBe("Studio Host");
        JsonObject renamedConfig = (await client.GetFromJsonAsync<JsonObject>("/api/fleet/config", Token))!;
        renamedConfig["machineLabel"]!.GetValue<string>().ShouldBe("Studio Host");
        renamedConfig["pairingBundle"]!["label"]!.GetValue<string>().ShouldBe("Studio Host");

        PeerV2ImportHandler importHandler = factory.Services.GetRequiredService<PeerV2ImportHandler>();
        PeerV2Protocol.PeerV2DashboardView peerDashboard = await importHandler.ReadDashboardAsync(Token);
        peerDashboard.MachineLabel.ShouldBe("Studio Host");
    }

    [Fact]
    public async Task AddPeerBundlePreservesTopLevelOverridesSupportsLegacyEmptySidesAndPatchUpdatesSides()
    {
        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(MachineId.Parse("host-win-01").Value, "Workstation", MachineRole.Peer);
        FakePeerRotationInstance childWsl = new(mailbox: Path.GetTempPath());
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(childWsl, null, factory.ProfilesRoot)])));
        };

        using var macKeys = PeerKeyMaterial.Generate();
        using var legacyKeys = PeerKeyMaterial.Generate();
        using HttpClient client = factory.CreateMutatingClient();

        string macBundleJson = new JsonObject
        {
            ["machine"] = "macbook-01",
            ["label"] = "Original Mac",
            ["baseUrl"] = "https://100.64.0.21:48215",
            ["pinnedPublicKey"] = macKeys.PublicBundle.ToPinnedString(),
            ["sides"] = new JsonArray("macos"),
            ["inboundSides"] = new JsonArray(),
            ["scope"] = "readOnlyTelemetry",
        }.ToJsonString();

        HttpResponseMessage paired = await client.PostAsJsonAsync(
            "/api/fleet/peers",
            new
            {
                bundle = macBundleJson,
                label = "Studio Mac",
                scope = "fullOperator",
                paused = true,
            },
            Token);

        paired.StatusCode.ShouldBe(HttpStatusCode.Created);
        JsonObject pairedJson = (await paired.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        pairedJson["peer"]!["label"]!.GetValue<string>().ShouldBe("Studio Mac");
        pairedJson["peer"]!["scope"]!.GetValue<string>().ShouldBe("fullOperator");
        pairedJson["peer"]!["sides"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["macos"]);

        RemotePeerRegistry registry = factory.Services.GetRequiredService<RemotePeerRegistry>();
        RemotePeerConfiguration macPeer = registry.ForMachine(MachineId.Parse("macbook-01").Value)!;
        macPeer.Policy.Sides.ShouldBe([new SideName("macos")]);
        macPeer.Policy.InboundSides.ShouldBe([PeerV2ImportHandler.LocalSideName, SideName.Wsl]);

        HttpResponseMessage badPatch = await client.PatchAsJsonAsync(
            "/api/fleet/peers/macbook-01",
            new { sides = _badEscapeSides },
            Token);
        badPatch.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        HttpResponseMessage upperPatch = await client.PatchAsJsonAsync(
            "/api/fleet/peers/macbook-01",
            new { sides = _upperSides },
            Token);
        upperPatch.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        HttpResponseMessage patched = await client.PatchAsJsonAsync(
            "/api/fleet/peers/macbook-01",
            new { sides = _macosAndLinuxSides },
            Token);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject patchedJson = (await patched.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        patchedJson["sides"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["macos", "linux"]);
        registry.ForMachine(macPeer.Machine)!.Policy.Sides.ShouldBe([new SideName("macos"), new SideName("linux")]);

        HttpResponseMessage legacyAdded = await client.PostAsJsonAsync(
            "/api/fleet/peers",
            new
            {
                machine = "legacy-linux-01",
                label = "Legacy Linux",
                baseUrl = "https://100.64.0.22:48215",
                pinnedPublicKey = legacyKeys.PublicBundle.ToPinnedString(),
                scope = "fullOperator",
                paused = true,
            },
            Token);
        legacyAdded.StatusCode.ShouldBe(HttpStatusCode.Created);
        RemotePeerConfiguration legacyPeer = registry.ForMachine(MachineId.Parse("legacy-linux-01").Value)!;
        legacyPeer.Policy.Sides.ShouldBeEmpty();
        legacyPeer.Policy.InboundSides.ShouldBe([PeerV2ImportHandler.LocalSideName, SideName.Wsl]);

        JsonObject persistedRaw = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        Result<List<RemotePeerConfiguration>?, string> reparsed = FleetConfigurationParser.ParseRemotePeers(persistedRaw);
        reparsed.IsSuccess.ShouldBeTrue(reparsed.IsFailure ? reparsed.Error : null);
        reparsed.Value!.Count.ShouldBe(2);
        RemotePeerConfiguration reloadedMac = reparsed.Value.Single(static p => p.Machine.Value == "macbook-01");
        reloadedMac.Policy.Sides.ShouldBe([new SideName("macos"), new SideName("linux")]);
        reloadedMac.Policy.InboundSides.ShouldBe([PeerV2ImportHandler.LocalSideName, SideName.Wsl]);
        RemotePeerConfiguration reloadedLegacy = reparsed.Value.Single(static p => p.Machine.Value == "legacy-linux-01");
        reloadedLegacy.Policy.Sides.ShouldBeEmpty();
        reloadedLegacy.Policy.InboundSides.ShouldBe([PeerV2ImportHandler.LocalSideName, SideName.Wsl]);

        ClaudeCodeAccountRotationConfiguration reloadedConfig = ConfigurationDefaults.ForUser(
            factory.Root,
            factory.AppData,
            factory.LiveDirectory) with
        {
            Machine = new MachineConfiguration(MachineId.Parse("host-win-01").Value, "Workstation", MachineRole.Peer),
            RemotePeers = reparsed.Value,
        };
        FleetConfigurationParser.Validate(reloadedConfig).IsSuccess.ShouldBeTrue();

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            macPeer.Machine,
            "Studio Mac",
            Online: true,
            LastSeenAt: factory.Clock.GetUtcNow(),
            LastSyncedAt: factory.Clock.GetUtcNow(),
            LastSyncError: null,
            AppVersion: "3.10.0",
            Sides:
            [
                new PeerSideTelemetry("macos", Online: true, LiveAccount: AlphaEmail, CanRelease: false),
                new PeerSideTelemetry("wsl", Online: true, LiveAccount: BetaEmail, CanRelease: true),
            ],
            LoggedInAccounts: [AlphaEmail, BetaEmail],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null), Token);

        JsonObject configView = (await client.GetFromJsonAsync<JsonObject>("/api/fleet/config", Token))!;
        JsonObject macView = configView["remotePeers"]!.AsArray()
            .Single(static p => p!["machine"]!.GetValue<string>() == "macbook-01")!
            .AsObject();
        JsonArray liveSides = macView["liveSides"]!.AsArray();
        liveSides.Single(static s => s!["side"]!.GetValue<string>() == "macos")!["canRelease"]!.GetValue<bool>().ShouldBeFalse();
        liveSides.Single(static s => s!["side"]!.GetValue<string>() == "wsl")!["canRelease"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task CrossOsBidirectionalSwitchAndReleaseSucceedWithAsymmetricSidesAndInboundAclSplit()
    {
        await using FollowerAppFactory winWslFollower = new();
        SideEndpointTests.PeerLink wslLink = new();
        AppFactory winStyleHost = new(sharedStore: true, profilesRoot: winWslFollower.Roots.Store, peerStorePath: winWslFollower.Roots.Store);
        using HttpClient toWsl = winWslFollower.CreateDefaultClient(wslLink);

        SideName simulatedMacSide = new("macos");
        await using FollowerAppFactory macSideFollower = new();
        string macMailbox = FileSystemCredentialPairStore.MailboxPath(macSideFollower.Roots.Store, simulatedMacSide);
        Directory.CreateDirectory(macMailbox);
        JsonObject macFollowerConfig = JsonNode.Parse(await File.ReadAllTextAsync(macSideFollower.ConfigPath, Token))!.AsObject();
        macFollowerConfig["mailbox"] = macMailbox;
        await File.WriteAllTextAsync(macSideFollower.ConfigPath, macFollowerConfig.ToJsonString(), Token);

        SideEndpointTests.PeerLink macLink = new();
        AppFactory macStyleHost = new(sharedStore: true, profilesRoot: macSideFollower.Roots.Store, peerStorePath: macSideFollower.Roots.Store);
        using HttpClient toMacSide = macSideFollower.CreateDefaultClient(macLink);

        await using var mesh = InProcessPeerMesh.Create(
            desktopOverrides: services => services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toWsl), null, winWslFollower.Roots.Store)]))),
            laptopOverrides: services => services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(new HttpPeerRotationInstance(simulatedMacSide, toMacSide), null, macSideFollower.Roots.Store)]))),
            laptopFactory: macStyleHost,
            desktopFactory: winStyleHost);

        RemotePeerRegistry desktopPeers = mesh.Desktop.Services.GetRequiredService<RemotePeerRegistry>();
        RemotePeerRegistry laptopPeers = mesh.Laptop.Services.GetRequiredService<RemotePeerRegistry>();

        RemotePeerConfiguration existingLaptopOnDesktop = desktopPeers.ForMachine(InProcessPeerMesh.LaptopId)!;
        desktopPeers.Upsert(existingLaptopOnDesktop with
        {
            Policy = new RemotePeerPolicy(
                PeerScope.FullOperator,
                Sides: [simulatedMacSide],
                RemotePeerPolicy.DefaultCommitBudget,
                InboundSides: [PeerV2ImportHandler.LocalSideName, SideName.Wsl]),
        });

        RemotePeerConfiguration existingDesktopOnLaptop = laptopPeers.ForMachine(InProcessPeerMesh.DesktopId)!;
        laptopPeers.Upsert(existingDesktopOnLaptop with
        {
            Policy = new RemotePeerPolicy(
                PeerScope.FullOperator,
                Sides: [PeerV2ImportHandler.LocalSideName, SideName.Wsl],
                RemotePeerPolicy.DefaultCommitBudget,
                InboundSides: [simulatedMacSide]),
        });

        const string macNativeEmail = "mac-native@example.com";
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-mac-live", Token);
        await mesh.Laptop.WriteStateFileAsync(macNativeEmail, Token);
        await mesh.Laptop.ParkedProfileAsync(BetaEmail, "refresh-mac-beta", Token);
        await macSideFollower.Roots.WriteLiveAsync(AlphaEmail, "refresh-mac-side-alpha", Token);
        string macAlphaSlot = Path.Combine(macSideFollower.Roots.Store, AlphaEmail);
        Directory.CreateDirectory(macAlphaSlot);
        await File.WriteAllTextAsync(Path.Combine(macAlphaSlot, ProfileFolderStore.ProfileFileName), AppFactory.AccountJson(AlphaEmail).ToJsonString(), Token);
        await HolderRecordFile.WriteAsync(
            macAlphaSlot,
            new HolderRecord(simulatedMacSide, CredentialFiles.Pair("refresh-mac-side-alpha").Fingerprint, mesh.Laptop.Clock.GetUtcNow()),
            Token);

        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        HttpResponseMessage desktopToMacSwitch = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/macos/switch",
            new { email = BetaEmail },
            Token);
        string desktopToMacBody = await desktopToMacSwitch.Content.ReadAsStringAsync(Token);
        desktopToMacSwitch.StatusCode.ShouldBe(HttpStatusCode.OK, desktopToMacBody);
        JsonNode.Parse(desktopToMacBody)!.AsObject()["now"]!.GetValue<string>().ShouldBe(BetaEmail);

        const string deskNativeEmail = "desk-native@example.com";
        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-desk-alpha", Token);
        await mesh.Desktop.WriteStateFileAsync(deskNativeEmail, Token);
        await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-desk-beta", Token);
        await mesh.Desktop.ParkedProfileAsync("gamma@example.com", "refresh-desk-gamma", Token);
        await winWslFollower.Roots.WriteLiveAsync(AlphaEmail, "refresh-wsl-alpha", Token);
        string wslAlphaSlot = Path.Combine(winWslFollower.Roots.Store, AlphaEmail);
        Directory.CreateDirectory(wslAlphaSlot);
        await File.WriteAllTextAsync(Path.Combine(wslAlphaSlot, ProfileFolderStore.ProfileFileName), AppFactory.AccountJson(AlphaEmail).ToJsonString(), Token);
        await HolderRecordFile.WriteAsync(
            wslAlphaSlot,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-wsl-alpha").Fingerprint, mesh.Desktop.Clock.GetUtcNow()),
            Token);
        mesh.Desktop.Cli.Email = BetaEmail;

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage macToDesktopLocalSwitch = await laptopClient.PostAsJsonAsync(
            "/api/machines/desktop-01/sides/" + PeerV2ImportHandler.LocalSideName.Value + "/switch",
            new { email = BetaEmail },
            Token);
        string macToDeskLocalBody = await macToDesktopLocalSwitch.Content.ReadAsStringAsync(Token);
        macToDesktopLocalSwitch.StatusCode.ShouldBe(HttpStatusCode.OK, macToDeskLocalBody);
        JsonNode.Parse(macToDeskLocalBody)!.AsObject()["now"]!.GetValue<string>().ShouldBe(BetaEmail);

        HttpResponseMessage macToDesktopWslSwitch = await laptopClient.PostAsJsonAsync(
            "/api/machines/desktop-01/sides/wsl/switch",
            new { email = "gamma@example.com" },
            Token);
        string macToDeskWslBody = await macToDesktopWslSwitch.Content.ReadAsStringAsync(Token);
        macToDesktopWslSwitch.StatusCode.ShouldBe(HttpStatusCode.OK, macToDeskWslBody);
        JsonNode.Parse(macToDeskWslBody)!.AsObject()["now"]!.GetValue<string>().ShouldBe("gamma@example.com");

        HttpResponseMessage macToDesktopWslRelease = await laptopClient.PostAsync(
            new Uri("/api/machines/desktop-01/sides/wsl/release", UriKind.Relative),
            content: null,
            Token);
        string macToDeskReleaseBody = await macToDesktopWslRelease.Content.ReadAsStringAsync(Token);
        macToDesktopWslRelease.StatusCode.ShouldBe(HttpStatusCode.OK, macToDeskReleaseBody);
        JsonNode.Parse(macToDeskReleaseBody)!.AsObject()["parkedAs"]!.GetValue<string>().ShouldBe("gamma@example.com");

        HttpResponseMessage desktopToMacRelease = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/sides/macos/release", UriKind.Relative),
            content: null,
            Token);
        desktopToMacRelease.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await desktopToMacRelease.Content.ReadFromJsonAsync<JsonObject>(Token))!["parkedAs"]!.GetValue<string>().ShouldBe(BetaEmail);

        IPeerTransport desktopTransport = mesh.Desktop.Services.GetRequiredService<IPeerTransport>();
        byte[] forbiddenSwitchPayload = Encoding.UTF8.GetBytes(
            new JsonObject { ["side"] = PeerV2ImportHandler.LocalSideName.Value, ["email"] = BetaEmail }.ToJsonString());
        Result<PeerTransportResponse, string> forbiddenResp = await desktopTransport.SendAsync(
            new PeerTransportRequest(
                new TargetId(InProcessPeerMesh.LaptopId, PeerV2ImportHandler.LocalSideName),
                "POST /api/peer/v2/remote-switch",
                forbiddenSwitchPayload,
                mesh.Desktop.Clock.GetUtcNow()),
            Token);
        forbiddenResp.IsSuccess.ShouldBeTrue();
        forbiddenResp.Value.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        desktopPeers.Upsert(desktopPeers.ForMachine(InProcessPeerMesh.LaptopId)! with
        {
            Policy = new RemotePeerPolicy(
                PeerScope.FullOperator,
                Sides: [],
                RemotePeerPolicy.DefaultCommitBudget,
                InboundSides: [PeerV2ImportHandler.LocalSideName, SideName.Wsl]),
        });
        PeerTelemetryCache desktopTelemetry = mesh.Desktop.Services.GetRequiredService<PeerTelemetryCache>();
        _ = await desktopTelemetry.UpsertAsync(new PeerTelemetrySnapshot(
            InProcessPeerMesh.LaptopId,
            "Laptop",
            Online: true,
            LastSeenAt: mesh.Desktop.Clock.GetUtcNow(),
            LastSyncedAt: mesh.Desktop.Clock.GetUtcNow(),
            LastSyncError: null,
            AppVersion: "3.10.0",
            Sides: [new PeerSideTelemetry("macos", Online: true, LiveAccount: null, CanRelease: true)],
            LoggedInAccounts: [BetaEmail],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null), Token);

        HttpResponseMessage dynamicSwitch = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/macos/switch",
            new { email = BetaEmail },
            Token);
        dynamicSwitch.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OfflineAndPausedRemoteHoldersAreExcludedFromActiveHoldersAndMultiActiveAndOfflineTelemetryPreservesSides()
    {
        using var macKeys = PeerKeyMaterial.Generate();
        using var linuxKeys = PeerKeyMaterial.Generate();

        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(MachineId.Parse("desktop-01").Value, "Desktop", MachineRole.Peer);

        MachineId macId = MachineId.Parse("mac-01").Value;
        MachineId linuxId = MachineId.Parse("linux-01").Value;
        RemotePeerConfiguration offlineMac = new(
            macId,
            "MacBook",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://100.64.0.31:48215/"), macKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [new SideName("macos")], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerConfiguration pausedLinux = new(
            linuxId,
            "Build Box",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://100.64.0.32:48215/"), linuxKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [new SideName("linux")], RemotePeerPolicy.DefaultCommitBudget),
            Paused: true);

        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([offlineMac, pausedLinux])));
        };

        RosterFile roster = factory.Services.GetRequiredService<RosterFile>();
        _ = await roster.UpdateAsync(_ => new Roster([new RosterEntry(AccountEmail.Parse(AlphaEmail).Value)]), Token);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-alpha-local", Token);
        await factory.WriteStateFileAsync(AlphaEmail, Token);

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        DateTimeOffset now = factory.Clock.GetUtcNow();

        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            macId,
            "MacBook",
            Online: false,
            LastSeenAt: now.AddMinutes(-10),
            LastSyncedAt: now.AddMinutes(-10),
            LastSyncError: "timed out",
            AppVersion: "3.10.0",
            Sides: [new PeerSideTelemetry("macos", Online: false, LiveAccount: AlphaEmail, CanRelease: false)],
            LoggedInAccounts: [AlphaEmail],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null), Token);

        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            linuxId,
            "Build Box",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.10.0",
            Sides: [new PeerSideTelemetry("linux", Online: true, LiveAccount: AlphaEmail, CanRelease: false)],
            LoggedInAccounts: [AlphaEmail],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null), Token);

        using HttpClient client = factory.CreateClient();
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>("/api/dashboard", Token))!;
        JsonObject alphaCard = dashboard["accounts"]!.AsArray()
            .Single(static c => c!["email"]!.GetValue<string>() == AlphaEmail)!
            .AsObject();

        string localLabel = SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName);
        alphaCard["isMultiActive"]!.GetValue<bool>().ShouldBeFalse();
        alphaCard["activeHolders"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe([localLabel]);

        JsonArray holders = alphaCard["holders"]!.AsArray();
        holders.Count.ShouldBe(3);
        holders.Single(static h => h!["isLocal"]!.GetValue<bool>())!["online"]!.GetValue<bool>().ShouldBeTrue();
        holders.Single(static h => h!["machineId"]!.GetValue<string>() == "mac-01")!["online"]!.GetValue<bool>().ShouldBeFalse();
        holders.Single(static h => h!["machineId"]!.GetValue<string>() == "linux-01")!["online"]!.GetValue<bool>().ShouldBeFalse();

        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            macId,
            "MacBook",
            Online: false,
            LastSeenAt: null,
            LastSyncedAt: null,
            LastSyncError: "unreachable",
            AppVersion: null,
            Sides: [],
            LoggedInAccounts: [],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null), Token);

        JsonObject fallbackDash = (await client.GetFromJsonAsync<JsonObject>("/api/dashboard", Token))!;
        JsonObject macRemote = fallbackDash["remotePeers"]!.AsArray()
            .Single(static p => p!["machineId"]!.GetValue<string>() == "mac-01")!
            .AsObject();
        JsonObject macSide = macRemote["sides"]!.AsArray().ShouldHaveSingleItem()!.AsObject();
        macSide["side"]!.GetValue<string>().ShouldBe("macos");
        macSide["online"]!.GetValue<bool>().ShouldBeFalse();
        macSide["canRelease"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task RecordOfflineTelemetryPreservesCachedSidesMarkedOfflineAndPopulatesPolicySidesWhenUncached()
    {
        await using var mesh = InProcessPeerMesh.Create();
        await StopPeerSyncWorkerAsync(mesh.Desktop);

        PeerSyncService syncService = mesh.Desktop.Services.GetRequiredService<PeerSyncService>();
        PeerTelemetryCache cache = mesh.Desktop.Services.GetRequiredService<PeerTelemetryCache>();

        mesh.Disconnected = true;
        PeerSyncOutcome firstOffline = await syncService.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        firstOffline.Synced.ShouldBeFalse();

        PeerTelemetrySnapshot? uncachedOffline = cache.TryGet(InProcessPeerMesh.LaptopId);
        uncachedOffline.ShouldNotBeNull();
        uncachedOffline.Online.ShouldBeFalse();
        uncachedOffline.Sides.Select(static s => s.Side).ShouldBe([PeerV2ImportHandler.LocalSideName.Value, SideName.Wsl.Value]);
        uncachedOffline.Sides.ShouldAllBe(static s => !s.Online);

        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            InProcessPeerMesh.LaptopId,
            "Laptop",
            Online: true,
            LastSeenAt: mesh.Desktop.Clock.GetUtcNow(),
            LastSyncedAt: mesh.Desktop.Clock.GetUtcNow(),
            LastSyncError: null,
            AppVersion: "3.10.0",
            Sides:
            [
                new PeerSideTelemetry("macos", Online: true, LiveAccount: AlphaEmail, Detail: "online", CanRelease: false),
                new PeerSideTelemetry("wsl", Online: false, LiveAccount: BetaEmail, Detail: "offline: timed out", CanRelease: true),
            ],
            LoggedInAccounts: [AlphaEmail, BetaEmail],
            StoredSecretAccounts: [],
            ApiKeyAutoRotation: null), Token);

        PeerSyncOutcome secondOffline = await syncService.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        secondOffline.Synced.ShouldBeFalse();

        PeerTelemetrySnapshot? preserved = cache.TryGet(InProcessPeerMesh.LaptopId);
        preserved.ShouldNotBeNull();
        preserved.Online.ShouldBeFalse();
        preserved.Sides.Count.ShouldBe(2);
        PeerSideTelemetry macSide = preserved.Sides.Single(static s => s.Side == "macos");
        macSide.Online.ShouldBeFalse();
        macSide.LiveAccount.ShouldBe(AlphaEmail);
        macSide.Detail.ShouldBe("offline");
        PeerSideTelemetry wslSide = preserved.Sides.Single(static s => s.Side == "wsl");
        wslSide.Online.ShouldBeFalse();
        wslSide.LiveAccount.ShouldBe(BetaEmail);
        wslSide.Detail.ShouldBe("offline: timed out");
    }

    [Fact]
    public async Task SyncAllActivePeersRunsInParallelWithoutLinearStallAndReturnsDeterministicMachineOrder()
    {
        using var k1 = PeerKeyMaterial.Generate();
        using var k2 = PeerKeyMaterial.Generate();
        using var k3 = PeerKeyMaterial.Generate();
        using var k4 = PeerKeyMaterial.Generate();

        MachineId zPeer = MachineId.Parse("peer-z").Value;
        MachineId aPeer = MachineId.Parse("peer-a").Value;
        MachineId mPeer = MachineId.Parse("peer-m").Value;
        MachineId bPeer = MachineId.Parse("peer-b").Value;

        RemotePeerConfiguration[] peers =
        [
            MakePeer(zPeer, "Zeta", "https://100.64.0.41:48215/", k1),
            MakePeer(aPeer, "Alpha", "https://100.64.0.42:48215/", k2),
            MakePeer(mPeer, "Mid", "https://100.64.0.43:48215/", k3),
            MakePeer(bPeer, "Beta", "https://100.64.0.44:48215/", k4),
        ];

        using CountdownEvent allFourInFlight = new(4);
        ConcurrentDictionary<string, bool> observedConcurrency = new(StringComparer.Ordinal);
        FakeParallelTransport transport = new(async (request, ct) =>
        {
            allFourInFlight.Signal();
            bool sawConcurrentPeers = allFourInFlight.Wait(TimeSpan.FromSeconds(5), ct);
            observedConcurrency[request.Target.Machine.Value] = sawConcurrentPeers;

            if (request.Target.Machine == zPeer)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                return Result<PeerTransportResponse, string>.Failure("simulated unreachable peer");
            }

            JsonObject syncResponse = new()
            {
                ["protocolVersion"] = ProtocolVersion.Current.Value,
                ["laneHistory"] = new JsonArray(),
                ["laneHistoryHasMore"] = false,
            };
            return Result<PeerTransportResponse, string>.Success(
                new PeerTransportResponse(200, Encoding.UTF8.GetBytes(syncResponse.ToJsonString())));
        });

        await using AppFactory factory = new();
        factory.ConfigureMachine(MachineId.Parse("desktop-01").Value, "Desktop", MachineRole.Peer);
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry(peers)));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(transport));
        };
        await StopPeerSyncWorkerAsync(factory);

        PeerSyncService syncService = factory.Services.GetRequiredService<PeerSyncService>();
        IReadOnlyList<PeerSyncOutcome> outcomes = await syncService.SyncAllActivePeersAsync(Token);

        outcomes.Select(static o => o.Machine.Value).ShouldBe(["peer-a", "peer-b", "peer-m", "peer-z"]);
        outcomes.Single(static o => o.Machine.Value == "peer-a").Synced.ShouldBeTrue();
        outcomes.Single(static o => o.Machine.Value == "peer-b").Synced.ShouldBeTrue();
        outcomes.Single(static o => o.Machine.Value == "peer-m").Synced.ShouldBeTrue();
        outcomes.Single(static o => o.Machine.Value == "peer-z").Synced.ShouldBeFalse();

        observedConcurrency.Count.ShouldBe(4);
        observedConcurrency.Values.ShouldAllBe(static seen => seen);
    }

    [Fact]
    public async Task PeerTelemetryCacheSupportsBothLabelAndMachineLabelAndUtcTimestamps()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using PeerTelemetryCache cache = new(tempRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(cache.CachePath)!);

            JsonObject diskFile = new()
            {
                ["peers"] = new JsonArray(
                    new JsonObject
                    {
                        ["machineId"] = "mac-01",
                        ["machineLabel"] = "Mac Wire Label",
                        ["online"] = true,
                        ["lastSeenAt"] = "2026-12-20T12:00:00+02:00",
                        ["sides"] = new JsonArray(
                            new JsonObject { ["side"] = "macos", ["online"] = true, ["liveAccount"] = AlphaEmail }),
                    }),
            };
            await File.WriteAllTextAsync(cache.CachePath, diskFile.ToJsonString(), Token);

            IReadOnlyList<PeerTelemetrySnapshot> loaded = await cache.LoadAsync(Token);
            PeerTelemetrySnapshot snapshot = loaded.ShouldHaveSingleItem();
            snapshot.Label.ShouldBe("Mac Wire Label");
            snapshot.Sides.ShouldHaveSingleItem().EffectiveCanRelease.ShouldBeFalse();

            (await cache.UpsertAsync(snapshot, Token)).IsSuccess.ShouldBeTrue();
            JsonObject rewritten = JsonNode.Parse(await File.ReadAllTextAsync(cache.CachePath, Token))!.AsObject();
            rewritten["peers"]![0]!["lastSeenAt"]!.GetValue<string>().ShouldEndWith("Z");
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
    public async Task TelemetryOnlyFallbackPopulatesHoldersAndActiveHoldersWithoutFabricatingRemoteTargets()
    {
        await using AppFactory factory = new(sharedStore: true);
        await factory.ParkedProfileAsync(AlphaEmail, "refresh-alpha-parked", Token);

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        _ = await cache.UpsertAsync(new PeerTelemetrySnapshot(
            MachineId.Parse("mac-01").Value,
            "MacBook",
            Online: true,
            LastSeenAt: now,
            LastSyncedAt: now,
            LastSyncError: null,
            AppVersion: "3.10.0",
            Sides: [new PeerSideTelemetry("macos", Online: true, LiveAccount: AlphaEmail, CanRelease: false)],
            LoggedInAccounts: [AlphaEmail],
            StoredSecretAccounts: [new PeerStoredSecretSummary(AlphaEmail, true, false, false)],
            ApiKeyAutoRotation: null), Token);

        DashboardAssembler assembler = new(
            factory.Services.GetRequiredService<ClaudeStateFile>(),
            factory.Services.GetRequiredService<ICredentialPairStore>(),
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
            factory.Services.GetRequiredService<IClaudeCliAuthStatus>(),
            factory.Services.GetRequiredService<CliLogoutMonitor>(),
            factory.Services.GetRequiredService<LaneCatalogStore>(),
            NullLogger<DashboardAssembler>.Instance,
            peerTelemetryCache: cache,
            remotePeerRegistry: null);

        DashboardView view = await assembler.AssembleAsync(Token);
        AccountCardView card = view.Accounts.Single(static a => a.Email == AlphaEmail);

        card.Holders!.ShouldHaveSingleItem().MachineLabel.ShouldBe("MacBook");
        card.ActiveHolders!.ShouldBe(["MacBook \u00B7 Mac"]);
        card.PeerLoggedInMachines!.ShouldBe(["MacBook"]);
        card.PeerStoredSecrets!.ShouldBe(["MacBook"]);
        card.RemoteTargets!.ShouldBeEmpty();
    }

    [Fact]
    public async Task NoFreeSessionFamilyConflictUsesLocalOsHolderDisplayLabel()
    {
        await using AppFactory factory = new(sharedStore: true);
        FakePeerRotationInstance childWsl = new(mailbox: Path.GetTempPath())
        {
            OutgoingEmail = BetaEmail,
            OutgoingRefreshToken = "refresh-beta-wsl",
        };
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(
                new PeerRegistry([new Peer(childWsl, null, factory.ProfilesRoot)])));
        };

        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-alpha-live", Token);
        await factory.WriteStateFileAsync(AlphaEmail, Token);
        string alphaFolder = Path.Combine(factory.ProfilesRoot, AlphaEmail);
        Directory.CreateDirectory(alphaFolder);
        await File.WriteAllTextAsync(Path.Combine(alphaFolder, ProfileFolderStore.ProfileFileName), AppFactory.AccountJson(AlphaEmail).ToJsonString(), Token);

        using HttpClient client = factory.CreateMutatingClient();
        HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/sides/wsl/accounts/" + Uri.EscapeDataString(AlphaEmail) + "/switch", UriKind.Relative),
            content: null,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["refusal"]!.GetValue<string>().ShouldBe(nameof(SwitchRefusal.NoFreeSessionFamily));
        body["activeHolders"]!.AsArray()
            .Select(static node => node!.GetValue<string>())
            .ShouldBe([SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName)]);
    }

    [Fact]
    public async Task LegacyLocalSideTargetAndPendingPatchNormalizeToLocalSideNameAndPatchSidesPreservesInboundAcl()
    {
        PeerV2ImportHandler.ResolveTargetSide("local").ShouldBe(PeerV2ImportHandler.LocalSideName);
        PeerV2ImportHandler.ResolveTargetSide("LOCAL").ShouldBe(PeerV2ImportHandler.LocalSideName);

        MachineId localId = MachineId.Parse("host-01").Value;
        MachineId studioId = MachineId.Parse("studio-01").Value;
        using var peerKeys = PeerKeyMaterial.Generate();
        await using AppFactory factory = new(sharedStore: true);
        factory.ConfigureMachine(localId, "Host", MachineRole.Peer);

        RemotePeerConfiguration legacyPeer = new(
            studioId,
            "Studio",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://studio.local:48212/"), peerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [new SideName("local")], RemotePeerPolicy.DefaultCommitBudget));

        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([legacyPeer])));
        };

        PeerV2PendingPatchStore patchStore = new(factory.Services.GetRequiredService<SwitchOptions>().AppDataDirectory);
        await patchStore.WriteAsync(
            new PeerV2PendingPatch(
                AccountEmail.Parse(AlphaEmail).Value,
                new SideName("local"),
                CredentialFiles.Pair("legacy-in").Fingerprint,
                AppFactory.AccountJson(AlphaEmail),
                Outgoing: null)
            {
                Caller = studioId,
                OutgoingFingerprint = CredentialFiles.Pair("legacy-out").Fingerprint,
                Swapped = false,
            },
            Token);

        PeerV2ImportHandler handler = factory.Services.GetRequiredService<PeerV2ImportHandler>();
        Result<string, string> recovered = await handler.RecoverPendingPatchAsync(Token);
        recovered.IsSuccess.ShouldBeTrue();
        (await patchStore.ReadAsync(Token)).ShouldBeNull();

        using HttpClient client = factory.CreateMutatingClient();
        HttpResponseMessage patchResponse = await client.PatchAsJsonAsync(
            new Uri("/api/fleet/peers/" + studioId.Value, UriKind.Relative),
            new { sides = Array.Empty<string>() },
            Token);
        patchResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        RemotePeerRegistry registry = factory.Services.GetRequiredService<RemotePeerRegistry>();
        RemotePeerConfiguration? updated = registry.ForMachine(studioId);
        updated.ShouldNotBeNull();
        updated.Policy.Sides.ShouldBeEmpty();
        updated.Policy.InboundSides.ShouldBe([new SideName("local")]);
        updated.Policy.IsInboundSideAuthorized(SideName.Wsl, static _ => true).ShouldBeFalse();
    }

    private static RemotePeerConfiguration MakePeer(MachineId id, string label, string url, PeerKeyMaterial keys) => new(
        id,
        label,
        new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri(url), keys.PublicBundle.ToPinnedString()),
        new RemotePeerPolicy(PeerScope.FullOperator, [new SideName("linux")], RemotePeerPolicy.DefaultCommitBudget));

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

    private sealed class FakeParallelTransport(
        Func<PeerTransportRequest, CancellationToken, Task<Result<PeerTransportResponse, string>>> send) : IPeerTransport
    {
        public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }
}
