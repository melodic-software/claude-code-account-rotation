using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet.Edge;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class EdgeProxyDegradedModeTests
{
    private static readonly MachineId _primaryMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _edgeMachine = MachineId.Parse("laptop-01").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OnlineProxyUpdatesCacheAndDegradesToReadOnlyCachedSnapshotWhenPrimaryGoesOffline()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        JsonObject sampleDashboard = new()
        {
            ["accounts"] = new JsonArray(new JsonObject { ["email"] = "a@example.com", ["standing"] = "usable" }),
            ["warnings"] = new JsonArray(),
        };
        ScriptedPrimaryTransport transport = new()
        {
            DashboardPayload = sampleDashboard.ToJsonString(),
        };

        await using AppFactory edge = CreateEdgeHost(primaryKeys, transport);
        await edge.WriteStateFileAsync("local-live@example.com", Token);
        using HttpClient client = edge.CreateClient();

        JsonObject online = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/edge/dashboard", UriKind.Relative), Token))!;
        online["edgeStatus"]!["mode"]!.GetValue<string>().ShouldBe("onlineProxied");
        online["edgeStatus"]!["readOnly"]!.GetValue<bool>().ShouldBeFalse();
        online["edgeStatus"]!["localLiveAccount"]!.GetValue<string>().ShouldBe("local-live@example.com");
        online["accounts"]![0]!["email"]!.GetValue<string>().ShouldBe("a@example.com");
        transport.SeenOperations.ShouldContain("GET /api/peer/v2/fleet-dashboard");

        transport.Offline = true;

        JsonObject degraded = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/edge/dashboard", UriKind.Relative), Token))!;
        degraded["edgeStatus"]!["mode"]!.GetValue<string>().ShouldBe("offlineDegraded");
        degraded["edgeStatus"]!["readOnly"]!.GetValue<bool>().ShouldBeTrue();
        degraded["edgeStatus"]!["localLiveAccount"]!.GetValue<string>().ShouldBe("local-live@example.com");
        degraded["accounts"]![0]!["email"]!.GetValue<string>().ShouldBe("a@example.com");

        JsonObject status = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/edge/status", UriKind.Relative), Token))!;
        status["mode"]!.GetValue<string>().ShouldBe("offlineDegraded");
        status["primaryMachine"]!.GetValue<string>().ShouldBe("desktop-01");
    }

    [Fact]
    public async Task EdgeDashboardProxiesOverRealSignedDirectMeshTransportToPrimaryPeerV2Dashboard()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreatePrimaryHost(primaryKeys, edgeKeys);
        await primary.ParkedProfileAsync("pool@example.com", "refresh-pool-alpha", Token);
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        await using AppFactory edge = CreateMeshEdgeHost(edgeKeys, primaryKeys, primaryClient);
        await edge.WriteStateFileAsync("edge-live@example.com", Token);
        using HttpClient edgeClient = edge.CreateClient();

        JsonObject dashboard = (await edgeClient.GetFromJsonAsync<JsonObject>(new Uri("/api/edge/dashboard", UriKind.Relative), Token))!;
        dashboard["edgeStatus"]!["mode"]!.GetValue<string>().ShouldBe("onlineProxied");
        dashboard["edgeStatus"]!["readOnly"]!.GetValue<bool>().ShouldBeFalse();
        dashboard["edgeStatus"]!["localLiveAccount"]!.GetValue<string>().ShouldBe("edge-live@example.com");
        dashboard["accounts"]!.AsArray().Select(static node => node!["email"]!.GetValue<string>()).ShouldContain("pool@example.com");
        dashboard["warnings"]!.AsArray().ShouldNotBeNull();
        dashboard["refresh"]!["inProgress"]!.GetValue<bool>().ShouldBeFalse();
        dashboard["capturedAt"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();

        JsonObject status = (await edgeClient.GetFromJsonAsync<JsonObject>(new Uri("/api/edge/status", UriKind.Relative), Token))!;
        status["mode"]!.GetValue<string>().ShouldBe("onlineProxied");
        status["primaryMachine"]!.GetValue<string>().ShouldBe("desktop-01");
    }

    [Theory]
    [InlineData("GET", "/api/edge/status")]
    [InlineData("GET", "/api/edge/dashboard")]
    [InlineData("GET", "/api/edge/travel-reserve/slots")]
    [InlineData("POST", "/api/edge/assign")]
    [InlineData("POST", "/api/edge/travel-reserve/switch")]
    public async Task EdgeRoutesReturn409ConflictWhenMachineRoleIsNotEdge(string method, string route)
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreatePrimaryHost(primaryKeys, edgeKeys);
        using HttpClient client = primary.CreateMutatingClient();
        using HttpRequestMessage request = new(new HttpMethod(method), new Uri(route, UriKind.Relative));
        if (method == "POST")
        {
            request.Content = new StringContent(new JsonObject().ToJsonString(), Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await client.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("/api/fleet/travel-reserve/checkout")]
    [InlineData("/api/fleet/travel-reserve/checkout/ack")]
    [InlineData("/api/fleet/travel-reserve/checkin")]
    public async Task PrimaryTravelReserveMutationsReturn409ConflictOnEdgeHost(string route)
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        ScriptedPrimaryTransport transport = new();

        await using AppFactory edge = CreateEdgeHost(primaryKeys, transport);
        using HttpClient client = edge.CreateMutatingClient();
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri(route, UriKind.Relative),
            new { email = "a@example.com", machine = "laptop-01" },
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("POST", "/api/edge/assign")]
    [InlineData("PATCH", "/api/edge/accounts/a%40example.com")]
    [InlineData("POST", "/api/edge/roles/check")]
    [InlineData("POST", "/api/edge/kill-switches")]
    [InlineData("POST", "/api/edge/refresh")]
    public async Task ControlPlaneMutationsFailClosedWith503WhenPrimaryIsOffline(string method, string route)
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        ScriptedPrimaryTransport transport = new() { Offline = true };

        await using AppFactory edge = CreateEdgeHost(primaryKeys, transport);
        using HttpClient client = edge.CreateMutatingClient();
        using HttpRequestMessage request = new(new HttpMethod(method), new Uri(route, UriKind.Relative))
        {
            Content = new StringContent(new JsonObject().ToJsonString(), Encoding.UTF8, "application/json"),
        };

        using HttpResponseMessage response = await client.SendAsync(request, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["error"]!.GetValue<string>().ShouldBe(FleetEdgeProxyService.OfflineMutationError);
    }

    [Fact]
    public async Task ControlPlaneMutationProxiesToPrimaryWhenOnline()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        JsonObject appliedBody = new() { ["applied"] = true };
        ScriptedPrimaryTransport transport = new() { MutationPayload = appliedBody.ToJsonString() };

        await using AppFactory edge = CreateEdgeHost(primaryKeys, transport);
        using HttpClient client = edge.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/edge/assign", UriKind.Relative),
            new { rows = Array.Empty<object>() },
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["applied"]!.GetValue<bool>().ShouldBeTrue();
        transport.SeenOperations.ShouldContain("POST /api/peer/v2/assign");
    }

    [Fact]
    public async Task EdgeControlPlaneMutationProxiesOverSignedPeerV2ForFullOperatorAndRejectsSingleSlotLeased()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();
        using var leasedKeys = PeerKeyMaterial.Generate();
        MachineId leasedMachine = MachineId.Parse("leased-01").Value;

        await using AppFactory primary = CreatePrimaryHostWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "fullOperator"), (leasedMachine, leasedKeys, "singleSlotLeased")]);
        AccountEmail account = new("a@example.com");
        await primary.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(account)),
            Token);

        using HttpClient primaryClient = primary.CreateAnonymousClient();
        await using AppFactory fullEdge = CreateMeshEdgeHost(edgeKeys, primaryKeys, primaryClient);
        await using AppFactory leasedEdge = CreateMeshEdgeHostForMachine(leasedMachine, leasedKeys, primaryKeys, primaryClient);

        using HttpClient fullClient = fullEdge.CreateMutatingClient();
        using HttpRequestMessage patchRequest = new(HttpMethod.Patch, new Uri("/api/edge/accounts/a%40example.com", UriKind.Relative))
        {
            Content = new StringContent(new JsonObject { ["alias"] = "Renamed Via Edge" }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage patchResponse = await fullClient.SendAsync(patchRequest, Token);
        patchResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject patchedBody = (await patchResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        patchedBody["alias"]!.GetValue<string>().ShouldBe("Renamed Via Edge");
        RosterEntry? persisted = (await primary.Services.GetRequiredService<RosterFile>().ReadAsync(Token)).Find(account);
        persisted.ShouldNotBeNull();
        persisted.Alias.ShouldBe("Renamed Via Edge");

        using HttpResponseMessage refreshResponse = await fullClient.PostAsync(new Uri("/api/edge/refresh", UriKind.Relative), content: null, Token);
        refreshResponse.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        using HttpClient leasedClient = leasedEdge.CreateMutatingClient();
        using HttpRequestMessage leasedPatch = new(HttpMethod.Patch, new Uri("/api/edge/accounts/a%40example.com", UriKind.Relative))
        {
            Content = new StringContent(new JsonObject { ["alias"] = "Unauthorized" }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage leasedPatchResponse = await leasedClient.SendAsync(leasedPatch, Token);
        leasedPatchResponse.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using HttpResponseMessage leasedAssignResponse = await leasedClient.PostAsJsonAsync(
            new Uri("/api/edge/assign", UriKind.Relative),
            new { rows = Array.Empty<object>() },
            Token);
        leasedAssignResponse.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task StandardDashboardAndMutationRoutesProxyThroughPrimaryOnEdgeAndDegradeOffline()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();

        await using AppFactory primary = CreatePrimaryHost(primaryKeys, edgeKeys);
        AccountEmail account = new("a@example.com");
        await primary.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(account)),
            Token);
        using HttpClient primaryClient = primary.CreateAnonymousClient();

        ToggleableTransport? link = null;
        await using AppFactory edge = new(sharedStore: true);
        WriteFleetConfig(edge.ConfigPath, _edgeMachine, "edge", _primaryMachine, primaryKeys);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                link = new ToggleableTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return link;
            }));
        };
        await edge.WriteStateFileAsync("edge-live@example.com", Token);

        using HttpClient client = edge.CreateMutatingClient();

        JsonObject onlineDashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        onlineDashboard["edgeStatus"]!["mode"]!.GetValue<string>().ShouldBe("onlineProxied");
        onlineDashboard["edgeStatus"]!["readOnly"]!.GetValue<bool>().ShouldBeFalse();
        onlineDashboard["accounts"]!.AsArray().Select(static node => node!["email"]!.GetValue<string>()).ShouldContain("a@example.com");
        onlineDashboard["warnings"]!.AsArray().ShouldNotBeNull();
        onlineDashboard["refresh"]!["inProgress"]!.GetValue<bool>().ShouldBeFalse();
        onlineDashboard["capturedAt"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();

        using HttpRequestMessage patchOnline = new(HttpMethod.Patch, new Uri("/api/accounts/a%40example.com", UriKind.Relative))
        {
            Content = new StringContent(new JsonObject { ["alias"] = "Via Standard Route" }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage patchOnlineResponse = await client.SendAsync(patchOnline, Token);
        patchOnlineResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await primary.Services.GetRequiredService<RosterFile>().ReadAsync(Token)).Find(account)!.Alias.ShouldBe("Via Standard Route");

        using HttpResponseMessage refreshOnline = await client.PostAsync(new Uri("/api/refresh", UriKind.Relative), content: null, Token);
        refreshOnline.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        link!.Offline = true;

        JsonObject offlineDashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        offlineDashboard["edgeStatus"]!["mode"]!.GetValue<string>().ShouldBe("offlineDegraded");
        offlineDashboard["edgeStatus"]!["readOnly"]!.GetValue<bool>().ShouldBeTrue();
        offlineDashboard["accounts"]!.AsArray().Select(static node => node!["email"]!.GetValue<string>()).ShouldContain("a@example.com");
        offlineDashboard["warnings"]!.AsArray().ShouldNotBeNull();
        offlineDashboard["refresh"]!["inProgress"]!.GetValue<bool>().ShouldBeFalse();
        offlineDashboard["capturedAt"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();

        using HttpRequestMessage patchOffline = new(HttpMethod.Patch, new Uri("/api/accounts/a%40example.com", UriKind.Relative))
        {
            Content = new StringContent(new JsonObject { ["alias"] = "Offline Fail" }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage patchOfflineResponse = await client.SendAsync(patchOffline, Token);
        patchOfflineResponse.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);

        using HttpResponseMessage refreshOffline = await client.PostAsync(new Uri("/api/refresh", UriKind.Relative), content: null, Token);
        refreshOffline.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task GetAssignJobIdProxiesThroughSignedPeerV2OnEdgeAndFailsClosed503Offline()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();
        using var leasedKeys = PeerKeyMaterial.Generate();
        MachineId leasedMachine = MachineId.Parse("leased-02").Value;

        await using AppFactory primary = CreatePrimaryHostWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "fullOperator"), (leasedMachine, leasedKeys, "singleSlotLeased")]);
        CiRole role = CiRole.Parse("TRIAGE", null, null, "acme").Value;
        AssignJobView started = primary.Services.GetRequiredService<AssignJobs>()
            .Start([("a@example.com", role)], static job =>
            {
                job.Sent(0, "assigned");
                return Task.CompletedTask;
            })
            .Value;

        using HttpClient primaryClient = primary.CreateAnonymousClient();
        ToggleableTransport? link = null;
        await using AppFactory edge = new(sharedStore: true);
        WriteFleetConfig(edge.ConfigPath, _edgeMachine, "edge", _primaryMachine, primaryKeys);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                link = new ToggleableTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return link;
            }));
        };
        await using AppFactory leasedEdge = CreateMeshEdgeHostForMachine(leasedMachine, leasedKeys, primaryKeys, primaryClient);

        using HttpClient client = edge.CreateClient();
        using HttpResponseMessage onlineResponse = await client.GetAsync(new Uri("/api/assign/" + started.Id, UriKind.Relative), Token);
        onlineResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject jobBody = (await onlineResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        jobBody["id"]!.GetValue<string>().ShouldBe(started.Id);

        using HttpResponseMessage missingResponse = await client.GetAsync(new Uri("/api/assign/missing-job-id", UriKind.Relative), Token);
        missingResponse.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using HttpClient leasedClient = leasedEdge.CreateClient();
        using HttpResponseMessage forbiddenResponse = await leasedClient.GetAsync(new Uri("/api/assign/" + started.Id, UriKind.Relative), Token);
        forbiddenResponse.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        link!.Offline = true;
        using HttpResponseMessage offlineResponse = await client.GetAsync(new Uri("/api/assign/" + started.Id, UriKind.Relative), Token);
        offlineResponse.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task ColdOfflineDashboardWithoutCachedSnapshotReturnsCompleteEmptyDashboardViewContract()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        ScriptedPrimaryTransport transport = new() { Offline = true };

        await using AppFactory edge = CreateEdgeHost(primaryKeys, transport);
        using HttpClient client = edge.CreateClient();

        JsonObject body = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        body["edgeStatus"]!["mode"]!.GetValue<string>().ShouldBe("offlineDegraded");
        body["edgeStatus"]!["readOnly"]!.GetValue<bool>().ShouldBeTrue();
        body["accounts"]!.AsArray().Count.ShouldBe(0);
        body["warnings"]!.AsArray().Count.ShouldBeGreaterThan(0);
        body["alerts"]!.AsArray().Count.ShouldBe(0);
        body["capturedAt"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        body["refresh"]!["inProgress"]!.GetValue<bool>().ShouldBeFalse();
        body["laneCatalog"]!.AsObject()["configured"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task PerAccountRefreshProxiesThroughSignedPeerV2OnEdgeAndFailsClosed503Offline()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();
        using var leasedKeys = PeerKeyMaterial.Generate();
        MachineId leasedMachine = MachineId.Parse("leased-03").Value;

        await using AppFactory primary = CreatePrimaryHostWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "fullOperator"), (leasedMachine, leasedKeys, "singleSlotLeased")]);
        AccountEmail account = new("a@example.com");
        await primary.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(account)),
            Token);

        using HttpClient primaryClient = primary.CreateAnonymousClient();
        ToggleableTransport? link = null;
        await using AppFactory edge = new(sharedStore: true);
        WriteFleetConfig(edge.ConfigPath, _edgeMachine, "edge", _primaryMachine, primaryKeys);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                link = new ToggleableTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return link;
            }));
        };
        await using AppFactory leasedEdge = CreateMeshEdgeHostForMachine(leasedMachine, leasedKeys, primaryKeys, primaryClient);

        using HttpClient client = edge.CreateMutatingClient();
        using HttpResponseMessage okRefresh = await client.PostAsync(
            new Uri("/api/accounts/a%40example.com/refresh", UriKind.Relative), content: null, Token);
        okRefresh.StatusCode.ShouldBe(HttpStatusCode.Accepted);

        using HttpResponseMessage missingRefresh = await client.PostAsync(
            new Uri("/api/accounts/missing%40example.com/refresh", UriKind.Relative), content: null, Token);
        missingRefresh.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using HttpClient leasedClient = leasedEdge.CreateMutatingClient();
        using HttpResponseMessage forbiddenRefresh = await leasedClient.PostAsync(
            new Uri("/api/accounts/a%40example.com/refresh", UriKind.Relative), content: null, Token);
        forbiddenRefresh.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        link!.Offline = true;
        using HttpResponseMessage offlineRefresh = await client.PostAsync(
            new Uri("/api/accounts/a%40example.com/refresh", UriKind.Relative), content: null, Token);
        offlineRefresh.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task SingleAccountAssignProxiesThroughSignedPeerV2OnEdgeAndFailsClosed503Offline()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();
        using var leasedKeys = PeerKeyMaterial.Generate();
        MachineId leasedMachine = MachineId.Parse("leased-04").Value;

        await using AppFactory primary = CreatePrimaryHostWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "fullOperator"), (leasedMachine, leasedKeys, "singleSlotLeased")]);
        AccountEmail account = new("a@example.com");
        await primary.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(account)),
            Token);

        using HttpClient primaryClient = primary.CreateAnonymousClient();
        ToggleableTransport? link = null;
        await using AppFactory edge = new(sharedStore: true);
        WriteFleetConfig(edge.ConfigPath, _edgeMachine, "edge", _primaryMachine, primaryKeys);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                link = new ToggleableTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return link;
            }));
        };
        await using AppFactory leasedEdge = CreateMeshEdgeHostForMachine(leasedMachine, leasedKeys, primaryKeys, primaryClient);

        JsonObject assignBody = new()
        {
            ["role"] = new JsonObject { ["prefix"] = "TRIAGE", ["organization"] = "acme" },
            ["halves"] = "token",
        };

        using HttpClient client = edge.CreateMutatingClient();
        using HttpResponseMessage proxiedAssign = await client.PostAsJsonAsync(
            new Uri("/api/accounts/a%40example.com/assign", UriKind.Relative),
            assignBody,
            Token);
        proxiedAssign.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject refusalBody = (await proxiedAssign.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        refusalBody["refusal"]!.GetValue<string>().ShouldBe("NoStoredToken");

        using HttpClient leasedClient = leasedEdge.CreateMutatingClient();
        using HttpResponseMessage forbiddenAssign = await leasedClient.PostAsJsonAsync(
            new Uri("/api/accounts/a%40example.com/assign", UriKind.Relative),
            assignBody,
            Token);
        forbiddenAssign.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        link!.Offline = true;
        using HttpResponseMessage offlineAssign = await client.PostAsJsonAsync(
            new Uri("/api/accounts/a%40example.com/assign", UriKind.Relative),
            assignBody,
            Token);
        offlineAssign.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task FleetDashboardRejectsSingleSlotLeasedWith403AndAllowsReadOnlyTelemetryAndFullOperator()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var fullKeys = PeerKeyMaterial.Generate();
        using var readOnlyKeys = PeerKeyMaterial.Generate();
        using var leasedKeys = PeerKeyMaterial.Generate();
        MachineId readOnlyMachine = MachineId.Parse("observer-02").Value;
        MachineId leasedMachine = MachineId.Parse("leased-05").Value;

        await using AppFactory primary = CreatePrimaryHostWithPeers(
            primaryKeys,
            [
                (_edgeMachine, fullKeys, "fullOperator"),
                (readOnlyMachine, readOnlyKeys, "readOnlyTelemetry"),
                (leasedMachine, leasedKeys, "singleSlotLeased"),
            ]);
        using HttpClient primaryClient = primary.CreateAnonymousClient();
        await using AppFactory fullEdge = CreateMeshEdgeHostForMachine(_edgeMachine, fullKeys, primaryKeys, primaryClient);
        await using AppFactory readOnlyEdge = CreateMeshEdgeHostForMachine(readOnlyMachine, readOnlyKeys, primaryKeys, primaryClient);
        await using AppFactory leasedEdge = CreateMeshEdgeHostForMachine(leasedMachine, leasedKeys, primaryKeys, primaryClient);

        TargetId primaryTarget = new(_primaryMachine, SideName.Windows);
        PeerTransportRequest req = new(primaryTarget, "GET /api/peer/v2/fleet-dashboard", ReadOnlyMemory<byte>.Empty, primary.Clock.GetUtcNow());

        Result<PeerTransportResponse, string> fullAnswer = await fullEdge.Services.GetRequiredService<IPeerTransport>().SendAsync(req, Token);
        fullAnswer.IsSuccess.ShouldBeTrue();
        fullAnswer.Value.StatusCode.ShouldBe(200);

        Result<PeerTransportResponse, string> readOnlyAnswer = await readOnlyEdge.Services.GetRequiredService<IPeerTransport>().SendAsync(req, Token);
        readOnlyAnswer.IsSuccess.ShouldBeTrue();
        readOnlyAnswer.Value.StatusCode.ShouldBe(200);

        Result<PeerTransportResponse, string> leasedAnswer = await leasedEdge.Services.GetRequiredService<IPeerTransport>().SendAsync(req, Token);
        leasedAnswer.IsSuccess.ShouldBeTrue();
        leasedAnswer.Value.StatusCode.ShouldBe(403);
    }

    [Fact]
    public async Task DeleteAccountProxiesThroughSignedPeerV2OnEdgeRefusesSingleSlotLeasedAndPreservesLocalReserveOffline()
    {
        using var primaryKeys = PeerKeyMaterial.Generate();
        using var edgeKeys = PeerKeyMaterial.Generate();
        using var leasedKeys = PeerKeyMaterial.Generate();
        MachineId leasedMachine = MachineId.Parse("leased-06").Value;

        await using AppFactory primary = CreatePrimaryHostWithPeers(
            primaryKeys,
            [(_edgeMachine, edgeKeys, "fullOperator"), (leasedMachine, leasedKeys, "singleSlotLeased")]);
        AccountEmail removable = new("a@example.com");
        AccountEmail reserved = new("b@example.com");
        await primary.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(removable)).With(new RosterEntry(reserved)),
            Token);

        using HttpClient primaryClient = primary.CreateAnonymousClient();
        ToggleableTransport? link = null;
        await using AppFactory edge = new(sharedStore: true);
        WriteFleetConfig(edge.ConfigPath, _edgeMachine, "edge", _primaryMachine, primaryKeys);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp =>
            {
                link = new ToggleableTransport(new DirectMeshHttpsTransport(
                    sp.GetRequiredService<IPeerCrypto>(),
                    primaryClient,
                    sp.GetRequiredService<RemotePeerRegistry>(),
                    sp.GetRequiredService<TimeProvider>()));
                return link;
            }));
        };
        await edge.ParkedProfileAsync(reserved.Value, "refresh-edge-local-reserve", Token);
        await using AppFactory leasedEdge = CreateMeshEdgeHostForMachine(leasedMachine, leasedKeys, primaryKeys, primaryClient);

        using HttpClient client = edge.CreateMutatingClient();
        using HttpResponseMessage onlineDelete = await client.DeleteAsync(
            new Uri("/api/accounts/a%40example.com?logout=false", UriKind.Relative),
            Token);
        onlineDelete.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await primary.Services.GetRequiredService<RosterFile>().ReadAsync(Token)).Find(removable).ShouldBeNull();

        using HttpClient leasedClient = leasedEdge.CreateMutatingClient();
        using HttpResponseMessage forbiddenDelete = await leasedClient.DeleteAsync(
            new Uri("/api/accounts/b%40example.com?logout=false", UriKind.Relative),
            Token);
        forbiddenDelete.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        link!.Offline = true;
        using HttpResponseMessage offlineDelete = await client.DeleteAsync(
            new Uri("/api/accounts/b%40example.com?logout=false", UriKind.Relative),
            Token);
        offlineDelete.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        File.Exists(Path.Combine(edge.ProfilesRoot, reserved.Value, FileSystemCredentialPairStore.FileName)).ShouldBeTrue();
    }

    private sealed class ToggleableTransport(IPeerTransport inner) : IPeerTransport
    {
        public PeerTransportKind Kind => inner.Kind;

        public bool Offline { get; set; }

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            Offline
                ? Task.FromResult(Result<PeerTransportResponse, string>.Failure("simulated offline"))
                : inner.SendAsync(request, cancellationToken);

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            Offline
                ? Task.FromResult(Result<Unit, string>.Failure("simulated offline"))
                : inner.ProbeAsync(target, cancellationToken);
    }

    private static AppFactory CreateEdgeHost(PeerKeyMaterial primaryKeys, ScriptedPrimaryTransport transport)
    {
        AppFactory edge = new();
        WriteFleetConfig(edge.ConfigPath, _edgeMachine, "edge", _primaryMachine, primaryKeys);
        edge.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(transport));
        return edge;
    }

    private static AppFactory CreatePrimaryHost(PeerKeyMaterial primaryKeys, PeerKeyMaterial edgeKeys)
    {
        AppFactory primary = new(sharedStore: true);
        WriteFleetConfig(primary.ConfigPath, _primaryMachine, "primary", _edgeMachine, edgeKeys);
        primary.Overrides = services => services.Replace(ServiceDescriptor.Singleton(primaryKeys));
        return primary;
    }

    private static AppFactory CreateMeshEdgeHost(PeerKeyMaterial edgeKeys, PeerKeyMaterial primaryKeys, HttpClient primaryClient) =>
        CreateMeshEdgeHostForMachine(_edgeMachine, edgeKeys, primaryKeys, primaryClient);

    private static AppFactory CreateMeshEdgeHostForMachine(
        MachineId edgeMachine,
        PeerKeyMaterial edgeKeys,
        PeerKeyMaterial primaryKeys,
        HttpClient primaryClient)
    {
        AppFactory edge = new(sharedStore: true);
        WriteFleetConfig(edge.ConfigPath, edgeMachine, "edge", _primaryMachine, primaryKeys);
        edge.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(edgeKeys));
            services.Replace(ServiceDescriptor.Singleton<IPeerTransport>(sp => new DirectMeshHttpsTransport(
                sp.GetRequiredService<IPeerCrypto>(),
                primaryClient,
                sp.GetRequiredService<RemotePeerRegistry>(),
                sp.GetRequiredService<TimeProvider>())));
        };
        return edge;
    }

    private static AppFactory CreatePrimaryHostWithPeers(
        PeerKeyMaterial primaryKeys,
        IReadOnlyList<(MachineId Id, PeerKeyMaterial Keys, string Scope)> peers)
    {
        AppFactory primary = new(sharedStore: true);
        JsonObject config = JsonNode.Parse(File.ReadAllText(primary.ConfigPath))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = _primaryMachine.Value,
            ["label"] = _primaryMachine.Value,
            ["role"] = "primary",
            ["travelReserve"] = new JsonObject { ["maxSlots"] = 2 },
        };
        JsonArray remotePeers = [];
        foreach ((MachineId id, PeerKeyMaterial keys, string scope) in peers)
        {
            remotePeers.Add(new JsonObject
            {
                ["machine"] = id.Value,
                ["label"] = id.Value,
                ["transport"] = "directMesh",
                ["baseUrl"] = "https://localhost/",
                ["pinnedPublicKey"] = keys.PublicBundle.ToPinnedString(),
                ["scope"] = scope,
                ["sides"] = new JsonArray("windows", "wsl"),
            });
        }

        config["remotePeers"] = remotePeers;
        File.WriteAllText(primary.ConfigPath, config.ToJsonString());
        primary.Overrides = services => services.Replace(ServiceDescriptor.Singleton(primaryKeys));
        return primary;
    }

    private static void WriteFleetConfig(
        string configPath,
        MachineId ownId,
        string role,
        MachineId peerId,
        PeerKeyMaterial peerKeys)
    {
        JsonObject config = JsonNode.Parse(File.ReadAllText(configPath))!.AsObject();
        config["machine"] = new JsonObject
        {
            ["id"] = ownId.Value,
            ["label"] = ownId.Value,
            ["role"] = role,
            ["travelReserve"] = new JsonObject { ["maxSlots"] = 2 },
        };
        config["remotePeers"] = new JsonArray(new JsonObject
        {
            ["machine"] = peerId.Value,
            ["label"] = peerId.Value,
            ["transport"] = "directMesh",
            ["baseUrl"] = "https://localhost/",
            ["pinnedPublicKey"] = peerKeys.PublicBundle.ToPinnedString(),
            ["scope"] = "fullOperator",
            ["sides"] = new JsonArray("windows", "wsl"),
        });
        File.WriteAllText(configPath, config.ToJsonString());
    }

    private sealed class ScriptedPrimaryTransport : IPeerTransport
    {
        public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

        public bool Offline { get; set; }

        public string DashboardPayload { get; set; } = new JsonObject
        {
            ["accounts"] = new JsonArray(),
            ["warnings"] = new JsonArray(),
        }.ToJsonString();

        public string MutationPayload { get; set; } = new JsonObject { ["ok"] = true }.ToJsonString();

        public List<string> SeenOperations { get; } = [];

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken)
        {
            SeenOperations.Add(request.Operation);
            if (Offline)
            {
                return Task.FromResult(Result<PeerTransportResponse, string>.Failure("connection refused"));
            }

            string payload = request.Operation == "GET /api/peer/v2/fleet-dashboard" ? DashboardPayload : MutationPayload;
            return Task.FromResult(Result<PeerTransportResponse, string>.Success(
                new PeerTransportResponse(200, Encoding.UTF8.GetBytes(payload))));
        }

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            Task.FromResult(Offline
                ? Result<Unit, string>.Failure("offline")
                : Result<Unit, string>.Success(Unit.Value));
    }
}
