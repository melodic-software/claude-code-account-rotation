using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class TravelReserveProtectionTests
{
    private static readonly MachineId _primaryMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _edgeAMachine = MachineId.Parse("laptop-a").Value;
    private static readonly MachineId _edgeBMachine = MachineId.Parse("laptop-b").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DeleteLoginAndSwitchRefuseFailClosedWhileCheckedOutAsTravelReserveWithSharedStoreFalse()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(
            primaryKeys,
            [(_edgeAMachine, edgeKeys)],
            sharedStore: false);
        await CredentialFiles.WriteAsync(primary.LiveDirectory, "refresh-live-unshared", Token);
        await primary.WriteStateFileAsync("live@example.com", Token);
        primary.Cli.Email = "live@example.com";
        await primary.ParkedProfileAsync("reserve@example.com", "refresh-reserve-unshared", Token);

        using HttpClient primaryClient = primary.CreateMutatingClient();
        using HttpResponseMessage added = await primaryClient.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = "reserve@example.com", browser = "brave", browserProfileDirectory = "Profile 1" },
            Token);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);

        TravelReserveCoordinator primaryReserve = primary.Services.GetRequiredService<TravelReserveCoordinator>();
        AccountEmail reserveEmail = new("reserve@example.com");
        Result<TravelReserveCheckoutPayload, string> checkedOut = await primaryReserve.CheckoutAsync(reserveEmail, _edgeAMachine, Token);
        checkedOut.IsSuccess.ShouldBeTrue(checkedOut.IsFailure ? checkedOut.Error : null);

        using HttpResponseMessage deleteInTransit = await primaryClient.DeleteAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(reserveEmail.Value), UriKind.Relative),
            Token);
        deleteInTransit.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject deleteInTransitBody = (await deleteInTransit.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        deleteInTransitBody["refusal"]!.GetValue<string>().ShouldBe("HeldByOtherSide");

        using HttpResponseMessage loginInTransit = await primaryClient.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(reserveEmail.Value) + "/login?supersede=true", UriKind.Relative),
            content: null,
            Token);
        loginInTransit.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject loginInTransitBody = (await loginInTransit.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        loginInTransitBody["refusal"]!.GetValue<string>().ShouldBe(nameof(SwitchRefusal.SlotInTransit));

        (await primaryReserve.AcknowledgeCheckoutAsync(reserveEmail, _edgeAMachine, Token)).IsSuccess.ShouldBeTrue();
        string slotFolder = Path.Combine(primary.ProfilesRoot, reserveEmail.Value);
        File.Exists(primaryReserve.ReserveClaimedPath(_edgeAMachine, slotFolder)).ShouldBeFalse();

        using HttpResponseMessage deleteHeld = await primaryClient.DeleteAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(reserveEmail.Value), UriKind.Relative),
            Token);
        deleteHeld.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject deleteHeldBody = (await deleteHeld.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        deleteHeldBody["refusal"]!.GetValue<string>().ShouldBe("HeldByOtherSide");
        File.Exists(Path.Combine(slotFolder, HolderRecordFile.FileName)).ShouldBeTrue();
        primary.Cli.LogoutCalls.ShouldBeEmpty();

        using HttpResponseMessage loginHeld = await primaryClient.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(reserveEmail.Value) + "/login", UriKind.Relative),
            content: null,
            Token);
        loginHeld.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject loginHeldBody = (await loginHeld.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        loginHeldBody["refusal"]!.GetValue<string>().ShouldBe("HeldByOtherSide");
        primary.LoginChild.Children.ShouldBeEmpty();

        using HttpResponseMessage switchHeld = await primaryClient.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(reserveEmail.Value) + "/switch", UriKind.Relative),
            content: null,
            Token);
        switchHeld.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject switchHeldBody = (await switchHeld.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        switchHeldBody["refusal"]!.GetValue<string>().ShouldBe(nameof(SwitchRefusal.NoFreeSessionFamily));
    }

    [Fact]
    public async Task DroppedCheckinResponseRetrySucceedsViaReceiptAfterEdgeBChecksOutAccountWithoutTouchingEdgeB()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeAKeys = PeerKeyMaterial.Generate();
        using var edgeBKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = await CreatePrimaryAsync(
            primaryKeys,
            [(_edgeAMachine, edgeAKeys), (_edgeBMachine, edgeBKeys)],
            sharedStore: false);
        AccountEmail reserveEmail = new("r1@example.com");
        await primary.ParkedProfileAsync(reserveEmail.Value, "refresh-edge-a-handoff", Token);
        using HttpClient primaryMeshClient = primary.CreateAnonymousClient();

        DropCheckinOnceTransport? edgeATransport = null;
        await using AppFactory edgeA = await CreateEdgeAsync(
            _edgeAMachine,
            edgeAKeys,
            primaryKeys,
            services => services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                edgeATransport = new DropCheckinOnceTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryMeshClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return edgeATransport;
            })));

        await using AppFactory edgeB = await CreateEdgeAsync(
            _edgeBMachine,
            edgeBKeys,
            primaryKeys,
            services => services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
                new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryMeshClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()))));

        using HttpClient edgeAClient = edgeA.CreateMutatingClient();
        using HttpClient edgeBClient = edgeB.CreateMutatingClient();

        using HttpResponseMessage checkoutA = await edgeAClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email = reserveEmail.Value },
            Token);
        checkoutA.StatusCode.ShouldBe(HttpStatusCode.OK);

        edgeATransport!.DropNextCheckin = true;
        using HttpResponseMessage droppedCheckinA = await edgeAClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email = reserveEmail.Value },
            Token);
        droppedCheckinA.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);

        TravelReserveCoordinator edgeAReserve = edgeA.Services.GetRequiredService<TravelReserveCoordinator>();
        File.Exists(edgeAReserve.LocalCheckinPairPath(reserveEmail)).ShouldBeTrue();

        using HttpResponseMessage checkoutB = await edgeBClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkout", UriKind.Relative),
            new { email = reserveEmail.Value },
            Token);
        checkoutB.StatusCode.ShouldBe(HttpStatusCode.OK);

        string primarySlotFolder = Path.Combine(primary.ProfilesRoot, reserveEmail.Value);
        HolderRecord? edgeBHolderBefore = await HolderRecordFile.ReadAsync(primarySlotFolder, Token);
        edgeBHolderBefore.ShouldNotBeNull();
        edgeBHolderBefore.Side.ShouldBe(TravelReserveRules.ReserveSide);
        edgeBHolderBefore.Machine.ShouldBe(_edgeBMachine);

        using HttpResponseMessage retryCheckinA = await edgeAClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email = reserveEmail.Value },
            Token);
        retryCheckinA.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject retryBody = (await retryCheckinA.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        retryBody["checkedIn"]!.GetValue<bool>().ShouldBeTrue();
        retryBody["cleanedUp"]!.GetValue<bool>().ShouldBeTrue();

        File.Exists(edgeAReserve.LocalCheckinPairPath(reserveEmail)).ShouldBeFalse();
        Directory.Exists(edgeAReserve.LocalCheckinDirectoryPath(reserveEmail)).ShouldBeFalse();
        File.Exists(Path.Combine(edgeA.ProfilesRoot, reserveEmail.Value, TravelReserveCoordinator.EdgeLeaseFileName)).ShouldBeFalse();

        HolderRecord? edgeBHolderAfter = await HolderRecordFile.ReadAsync(primarySlotFolder, Token);
        edgeBHolderAfter.ShouldBe(edgeBHolderBefore);

        using HttpResponseMessage checkinB = await edgeBClient.PostAsJsonAsync(
            new Uri("/api/edge/travel-reserve/checkin", UriKind.Relative),
            new { email = reserveEmail.Value },
            Token);
        checkinB.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await HolderRecordFile.ReadAsync(primarySlotFolder, Token)).ShouldBeNull();
    }

    private static async Task<AppFactory> CreatePrimaryAsync(
        PeerKeyMaterial primaryKeys,
        IReadOnlyList<(MachineId Machine, PeerKeyMaterial Keys)> peers,
        bool sharedStore)
    {
        AppFactory primary = new(sharedStore);
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(primary.ConfigPath, Token))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = _primaryMachine.Value,
            ["label"] = "desktop-01",
            ["role"] = "primary",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = 2 },
        };
        JsonArray remotePeers = [];
        foreach ((MachineId machine, PeerKeyMaterial keys) in peers)
        {
            remotePeers.Add(new JsonObject
            {
                ["machine"] = machine.Value,
                ["label"] = machine.Value,
                ["transport"] = "directMesh",
                ["baseUrl"] = "https://localhost/",
                ["pinnedPublicKey"] = keys.PublicBundle.ToPinnedString(),
                ["scope"] = "singleSlotLeased",
                ["sides"] = new JsonArray("windows", "wsl", "reserve"),
            });
        }

        config["remotePeers"] = remotePeers;
        await File.WriteAllTextAsync(primary.ConfigPath, config.ToJsonString(), Token);
        primary.Overrides = services => services.Replace(ServiceDescriptor.Singleton(primaryKeys));
        return primary;
    }

    private static async Task<AppFactory> CreateEdgeAsync(
        MachineId edgeMachine,
        PeerKeyMaterial edgeKeys,
        PeerKeyMaterial primaryKeys,
        Action<IServiceCollection> configure)
    {
        AppFactory edge = new(sharedStore: false);
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(edge.ConfigPath, Token))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = edgeMachine.Value,
            ["label"] = edgeMachine.Value,
            ["role"] = "edge",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = 2 },
        };
        config["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = _primaryMachine.Value,
            ["label"] = _primaryMachine.Value,
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://localhost/",
            ["pinnedPublicKey"] = primaryKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "fullOperator",
            ["sides"] = new JsonArray("windows", "wsl", "reserve"),
        });
        await File.WriteAllTextAsync(edge.ConfigPath, config.ToJsonString(), Token);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            configure(services);
        };
        return edge;
    }

    private sealed class DropCheckinOnceTransport(IPeerTransport inner) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public bool DropNextCheckin { get; set; }

        public async Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            Result<PeerTransportResponse, string> answer = await inner.SendAsync(request, cancellationToken);
            if (DropNextCheckin && request.Operation == "POST /api/peer/v2/travel-reserve/checkin")
            {
                DropNextCheckin = false;
                return Result<PeerTransportResponse, string>.Failure("simulated dropped HTTP 200");
            }

            return answer;
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            inner.ProbeAsync(target, cancellationToken);
    }
}
