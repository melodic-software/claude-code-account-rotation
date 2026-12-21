using System.Text.Json;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class FleetConfigurationTests : IDisposable
{
    private static readonly string[] _windowsAndWsl = ["windows", "wsl"];
    private static readonly string[] _windowsOnly = ["windows"];
    private static readonly string[] _wslOnly = ["wsl"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly string _home;

    public FleetConfigurationTests()
    {
        _home = Path.Combine(_root, "home");
        Directory.CreateDirectory(_home);
    }

    [Fact]
    public async Task FleetMachineAndRemotePeersLoadRoundTripAndValidateCleanly()
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string pinned = peerKeys.PublicBundle.ToPinnedString();
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(new
        {
            machine = new
            {
                id = "desktop-01",
                label = "Desktop",
                role = "primary",
                meshListenAddress = "100.64.0.10:48211",
            },
            remotePeers = new object[]
            {
                new
                {
                    machine = "laptop-01",
                    label = "Laptop",
                    transport = "directMesh",
                    baseUrl = "https://laptop-01.tail.ts.net:48211/",
                    pinnedPublicKey = pinned,
                    scope = "singleSlotLeased",
                    sides = _windowsAndWsl,
                    commitBudgetSeconds = 25,
                },
                new
                {
                    machine = "tunnel-01",
                    label = "SSH Tunnel",
                    transport = "directMesh",
                    baseUrl = "http://127.0.0.1:49211/",
                    pinnedPublicKey = pinned,
                    scope = "readOnlyTelemetry",
                    sides = _windowsOnly,
                },
            },
        });
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = ConfigurationValidator.Validate(loaded.Value, _home, static _ => "vol-1", static _ => null);

        validated.IsSuccess.ShouldBeTrue(validated.IsFailure ? validated.Error : "");
        loaded.Value.Machine!.Id.Value.ShouldBe("desktop-01");
        loaded.Value.Machine.Role.ShouldBe(MachineRole.Peer);
        loaded.Value.Machine.SyncPaused.ShouldBeFalse();
        loaded.Value.RemotePeers!.Count.ShouldBe(2);
        loaded.Value.RemotePeers[0].Policy.CommitBudget.ShouldBe(TimeSpan.FromSeconds(25));
        loaded.Value.RemotePeers[0].Paused.ShouldBeFalse();
    }

    [Theory]
    [InlineData("peer", MachineRole.Peer)]
    [InlineData("primary", MachineRole.Peer)]
    [InlineData("edge", MachineRole.Peer)]
    [InlineData("standalone", MachineRole.Standalone)]
    public async Task LegacyPrimaryAndEdgeRolesMapCleanlyToPeer(string wireRole, MachineRole expected)
    {
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(new
        {
            machine = new
            {
                id = "laptop-01",
                label = "Laptop",
                role = wireRole,
            },
        });
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : string.Empty);
        loaded.Value.Machine!.Role.ShouldBe(expected);
    }

    [Fact]
    public async Task LegacyTravelReserveBlockIsSafelyIgnoredWithNotice()
    {
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(new
        {
            machine = new
            {
                id = "desktop-01",
                label = "Desktop",
                role = "primary",
                travelReserve = new { maxSlots = 2 },
            },
        });
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        List<string> notices = [];
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(
            path,
            Defaults(),
            TestContext.Current.CancellationToken,
            notices.Add);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : string.Empty);
        loaded.Value.Machine!.Role.ShouldBe(MachineRole.Peer);
        notices.ShouldHaveSingleItem().ShouldContain("travelReserve");
        ConfigurationValidator.Validate(loaded.Value, _home, static _ => "vol-1", static _ => null).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void MachineSyncPausedAndPeerPausedRoundTripThroughParser()
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string pinned = peerKeys.PublicBundle.ToPinnedString();
        MachineConfiguration machine = new(
            MachineId.Parse("laptop-01").Value,
            "Laptop",
            MachineRole.Peer,
            "100.64.0.20:48215",
            SyncPaused: true);
        RemotePeerConfiguration peer = new(
            MachineId.Parse("desktop-01").Value,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://100.64.0.10:48215/"), pinned),
            new RemotePeerPolicy(PeerScope.FullOperator, [Core.Switching.SideName.Windows, Core.Switching.SideName.Wsl], TimeSpan.FromSeconds(20)),
            Paused: true);

        System.Text.Json.Nodes.JsonObject root = new()
        {
            ["machine"] = FleetConfigurationParser.ToJson(machine),
            ["remotePeers"] = FleetConfigurationParser.ToJson([peer]),
        };

        Result<MachineConfiguration?, string> reparsedMachine = FleetConfigurationParser.ParseMachine(root);
        Result<List<RemotePeerConfiguration>?, string> reparsedPeers = FleetConfigurationParser.ParseRemotePeers(root);

        reparsedMachine.IsSuccess.ShouldBeTrue();
        reparsedMachine.Value.ShouldBe(machine);
        root["machine"]!["role"]!.GetValue<string>().ShouldBe("peer");
        root["machine"]!["syncPaused"]!.GetValue<bool>().ShouldBeTrue();

        reparsedPeers.IsSuccess.ShouldBeTrue();
        reparsedPeers.Value!.ShouldHaveSingleItem().Paused.ShouldBeTrue();
        root["remotePeers"]![0]!["paused"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public void NonBooleanPauseFlagsFailClosedInParser()
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        System.Text.Json.Nodes.JsonObject badMachine = new()
        {
            ["machine"] = new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = "laptop-01",
                ["role"] = "peer",
                ["syncPaused"] = "yes",
            },
        };
        FleetConfigurationParser.ParseMachine(badMachine).IsFailure.ShouldBeTrue();

        System.Text.Json.Nodes.JsonObject badPeer = new()
        {
            ["remotePeers"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
            {
                ["machine"] = "desktop-01",
                ["baseUrl"] = "https://100.64.0.10:48215/",
                ["pinnedPublicKey"] = peerKeys.PublicBundle.ToPinnedString(),
                ["sides"] = new System.Text.Json.Nodes.JsonArray("windows"),
                ["paused"] = "yes",
            }),
        };
        FleetConfigurationParser.ParseRemotePeers(badPeer).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("http://laptop-01.tail.ts.net:48211/", "valid", "laptop-01", 20, "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/prefix/", "valid", "laptop-01", 20, "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/api", "valid", "laptop-01", 20, "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/?token=abc", "valid", "laptop-01", 20, "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/#frag", "valid", "laptop-01", 20, "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/", "not-a-valid-key", "laptop-01", 20, "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/", "valid", "desktop-01", 20, "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/", "valid", "laptop-01", 20, "../wsl")]
    public async Task InvalidRemotePeerConfigurationFailsClosedInValidation(
        string endpointAddress,
        string keyMode,
        string peerId,
        double commitBudgetSeconds,
        string side)
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string pinned = keyMode == "valid" ? peerKeys.PublicBundle.ToPinnedString() : keyMode;
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(new
        {
            machine = new { id = "desktop-01", label = "Desktop", role = "primary" },
            remotePeers = new[]
            {
                new
                {
                    machine = peerId,
                    label = "Peer",
                    transport = "directMesh",
                    baseUrl = endpointAddress,
                    pinnedPublicKey = pinned,
                    scope = "singleSlotLeased",
                    sides = new[] { side },
                    commitBudgetSeconds,
                },
            },
        });
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = ConfigurationValidator.Validate(loaded.Value, _home, static _ => "vol-1", static _ => null);

        validated.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-5d)]
    [InlineData(301d)]
    [InlineData(1e20d)]
    public async Task InvalidCommitBudgetSecondsReturnsCleanResultFailureWithoutOverflow(double commitBudgetSeconds)
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(new
        {
            machine = new { id = "desktop-01", label = "Desktop", role = "primary" },
            remotePeers = new[]
            {
                new
                {
                    machine = "laptop-01",
                    label = "Peer",
                    transport = "directMesh",
                    baseUrl = "https://laptop-01.tail.ts.net:48211/",
                    pinnedPublicKey = peerKeys.PublicBundle.ToPinnedString(),
                    scope = "singleSlotLeased",
                    sides = _windowsOnly,
                    commitBudgetSeconds,
                },
            },
        });
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);

        loaded.IsFailure.ShouldBeTrue();
        loaded.Error.ShouldContain("commitBudgetSeconds");
    }

    [Fact]
    public async Task DuplicateRemotePeerMachineIdsFailClosedInValidation()
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string pinned = peerKeys.PublicBundle.ToPinnedString();
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(new
        {
            remotePeers = new[]
            {
                new
                {
                    machine = "laptop-01",
                    label = "One",
                    baseUrl = "https://a.example/",
                    pinnedPublicKey = pinned,
                    sides = _windowsOnly,
                },
                new
                {
                    machine = "laptop-01",
                    label = "Two",
                    baseUrl = "https://b.example/",
                    pinnedPublicKey = pinned,
                    sides = _wslOnly,
                },
            },
        });
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = ConfigurationValidator.Validate(loaded.Value, _home, static _ => "vol-1", static _ => null);

        validated.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("0.0.0.0:48211")]
    [InlineData("[::]:48211")]
    [InlineData("*:48211")]
    [InlineData("not-a-port")]
    [InlineData("100.64.0.10:0")]
    [InlineData("100.64.0.10:99999")]
    [InlineData("fd7a:115c:a1e0::1:48212")]
    [InlineData("https://100.64.0.10:48212")]
    public async Task InvalidMeshListenAddressFailsClosedInValidation(string meshListenAddress)
    {
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(new
        {
            machine = new
            {
                id = "desktop-01",
                label = "Desktop",
                role = "primary",
                meshListenAddress,
            },
        });
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = ConfigurationValidator.Validate(loaded.Value, _home, static _ => "vol-1", static _ => null);

        validated.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("100.64.0.10:48212")]
    [InlineData("[fd7a:115c:a1e0::1]:48212")]
    [InlineData("desktop-01.tail.ts.net:48212")]
    public async Task ValidMeshListenAddressShapesValidateCleanly(string meshListenAddress)
    {
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string json = JsonSerializer.Serialize(new
        {
            machine = new
            {
                id = "desktop-01",
                label = "Desktop",
                role = "primary",
                meshListenAddress,
            },
        });
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = ConfigurationValidator.Validate(loaded.Value, _home, static _ => "vol-1", static _ => null);

        validated.IsSuccess.ShouldBeTrue(validated.IsFailure ? validated.Error : "");
        loaded.Value.Machine!.MeshListenAddress.ShouldBe(meshListenAddress);
    }

    public void Dispose()
    {
        WindowsJunction.DeleteTree(_root);
    }

    private ClaudeCodeAccountRotationConfiguration Defaults() =>
        ConfigurationDefaults.ForUser(_home, Path.Combine(_home, "AppData", "Local"), claudeConfigDirectory: null);
}
