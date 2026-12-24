using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class FleetConfigurationTests : IDisposable
{
    private static readonly string[] _windowsAndWsl = ["windows", "wsl"];
    private static readonly string[] _windowsOnly = ["windows"];
    private static readonly string[] _wslOnly = ["wsl"];

    private readonly ConfigurationWorkspace _workspace = new();

    [Fact]
    public async Task FleetMachineAndRemotePeersLoadRoundTripAndValidateCleanly()
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string pinned = peerKeys.PublicBundle.ToPinnedString();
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
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = _workspace.Validate(loaded.Value);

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
        string json = JsonSerializer.Serialize(new
        {
            machine = new
            {
                id = "laptop-01",
                label = "Laptop",
                role = wireRole,
            },
        });
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : string.Empty);
        loaded.Value.Machine!.Role.ShouldBe(expected);
    }

    [Fact]
    public async Task LegacyTravelReserveBlockIsSafelyIgnoredWithNotice()
    {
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

        List<string> notices = [];
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json, notices.Add);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : string.Empty);
        loaded.Value.Machine!.Role.ShouldBe(MachineRole.Peer);
        notices.ShouldHaveSingleItem().ShouldContain("travelReserve");
        _workspace.Validate(loaded.Value).IsSuccess.ShouldBeTrue();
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
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows, SideName.Wsl], TimeSpan.FromSeconds(20)),
            Paused: true);

        JsonObject root = new()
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
        JsonObject badMachine = new()
        {
            ["machine"] = new JsonObject
            {
                ["id"] = "laptop-01",
                ["role"] = "peer",
                ["syncPaused"] = "yes",
            },
        };
        FleetConfigurationParser.ParseMachine(badMachine).IsFailure.ShouldBeTrue();

        JsonObject badPeer = new()
        {
            ["remotePeers"] = new JsonArray(new JsonObject
            {
                ["machine"] = "desktop-01",
                ["baseUrl"] = "https://100.64.0.10:48215/",
                ["pinnedPublicKey"] = peerKeys.PublicBundle.ToPinnedString(),
                ["sides"] = new JsonArray("windows"),
                ["paused"] = "yes",
            }),
        };
        FleetConfigurationParser.ParseRemotePeers(badPeer).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("http://laptop-01.tail.ts.net:48211/", "valid", "laptop-01", "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/prefix/", "valid", "laptop-01", "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/api", "valid", "laptop-01", "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/?token=abc", "valid", "laptop-01", "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/#frag", "valid", "laptop-01", "windows")]
    [InlineData("https://marker@laptop-01.tail.ts.net:48211/", "valid", "laptop-01", "windows")]
    [InlineData("https://user:marker@laptop-01.tail.ts.net:48211/", "valid", "laptop-01", "windows")]
    [InlineData("http://user:marker@laptop-01.tail.ts.net:48211/", "valid", "laptop-01", "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/", "not-a-valid-key", "laptop-01", "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/", "valid", "desktop-01", "windows")]
    [InlineData("https://laptop-01.tail.ts.net:48211/", "valid", "laptop-01", "../wsl")]
    public async Task InvalidRemotePeerConfigurationFailsClosedInValidation(
        string endpointAddress,
        string keyMode,
        string peerId,
        string side)
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string pinned = keyMode == "valid" ? peerKeys.PublicBundle.ToPinnedString() : keyMode;
        string json = PeerJson(peerId, endpointAddress, pinned, side, commitBudgetSeconds: 20);
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = _workspace.Validate(loaded.Value);

        validated.IsFailure.ShouldBeTrue();
        validated.Error.ShouldNotContain("marker");
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-5d)]
    [InlineData(301d)]
    [InlineData(1e20d)]
    public async Task InvalidCommitBudgetSecondsReturnsCleanResultFailureWithoutOverflow(double commitBudgetSeconds)
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string json = PeerJson("laptop-01", "https://laptop-01.tail.ts.net:48211/", peerKeys.PublicBundle.ToPinnedString(), "windows", commitBudgetSeconds);
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);

        loaded.IsFailure.ShouldBeTrue();
        loaded.Error.ShouldContain("commitBudgetSeconds");
    }

    [Fact]
    public async Task DuplicateRemotePeerMachineIdsFailClosedInValidation()
    {
        using var peerKeys = PeerKeyMaterial.Generate();
        string pinned = peerKeys.PublicBundle.ToPinnedString();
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
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = _workspace.Validate(loaded.Value);

        validated.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("0.0.0.0:48211")]
    [InlineData("[::]:48211")]
    [InlineData("[::%1]:48211")]
    [InlineData("[::ffff:0.0.0.0]:48211")]
    [InlineData("[::ffff:0:0]:48211")]
    [InlineData("*:48211")]
    [InlineData("not-a-port")]
    [InlineData("100.64.0.10:0")]
    [InlineData("100.64.0.10:99999")]
    [InlineData("fd7a:115c:a1e0::1:48212")]
    [InlineData("https://100.64.0.10:48212")]
    public async Task InvalidMeshListenAddressFailsClosedInValidation(string meshListenAddress)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(MeshListenJson(meshListenAddress));
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = _workspace.Validate(loaded.Value);

        validated.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("100.64.0.10:48212")]
    [InlineData("[fd7a:115c:a1e0::1]:48212")]
    [InlineData("[::ffff:100.64.0.10]:48212")]
    [InlineData("desktop-01.tail.ts.net:48212")]
    public async Task ValidMeshListenAddressShapesValidateCleanly(string meshListenAddress)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(MeshListenJson(meshListenAddress));
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        Result<Unit, string> validated = _workspace.Validate(loaded.Value);

        validated.IsSuccess.ShouldBeTrue(validated.IsFailure ? validated.Error : "");
        loaded.Value.Machine!.MeshListenAddress.ShouldBe(meshListenAddress);
    }

    public void Dispose() => _workspace.Dispose();

    private static string PeerJson(string machine, string baseUrl, string pinnedPublicKey, string side, double commitBudgetSeconds) =>
        JsonSerializer.Serialize(new
        {
            machine = new { id = "desktop-01", label = "Desktop", role = "primary" },
            remotePeers = new[]
            {
                new
                {
                    machine,
                    label = "Peer",
                    transport = "directMesh",
                    baseUrl,
                    pinnedPublicKey,
                    scope = "singleSlotLeased",
                    sides = new[] { side },
                    commitBudgetSeconds,
                },
            },
        });

    private static string MeshListenJson(string meshListenAddress) =>
        JsonSerializer.Serialize(new
        {
            machine = new { id = "desktop-01", label = "Desktop", role = "primary", meshListenAddress },
        });
}
