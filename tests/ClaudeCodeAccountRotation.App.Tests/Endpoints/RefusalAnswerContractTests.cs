using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>The exact status and wording the shared refusal and field-parsing helpers answer with.</summary>
public sealed class RefusalAnswerContractTests
{
    private const string Account = "someone@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonObject> BodyAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;

    [Theory]
    [InlineData("switch", 409, "", HttpStatusCode.Conflict, "SideOffline", "remote peer refused switch")]
    [InlineData("release", 409, "", HttpStatusCode.Conflict, "SideOffline", "remote peer refused release")]
    [InlineData("switch", 409, """{"refusal":"Busy","error":"from error"}""", HttpStatusCode.Conflict, "Busy", "from error")]
    [InlineData("release", 409, """{"refusal":"Busy","message":"from message","error":"from error"}""", HttpStatusCode.Conflict, "Busy", "from message")]
    [InlineData("release", 409, """{"needsCredentials":true}""", HttpStatusCode.Conflict, "SideOffline", "remote peer refused release")]
    [InlineData("switch", 500, "not json", HttpStatusCode.BadGateway, "SideOffline", "remote peer returned HTTP 500")]
    [InlineData("release", 500, "[]", HttpStatusCode.BadGateway, "SideOffline", "remote peer returned HTTP 500")]
    [InlineData("release", 503, """{"error":"from error"}""", HttpStatusCode.BadGateway, "SideOffline", "from error")]
    public async Task ARemotePeersFailureIsAnsweredWithItsOwnWordsOrTheRoutesDefault(
        string operation, int peerStatus, string peerBody, HttpStatusCode expected, string refusal, string message)
    {
        await using var mesh = InProcessPeerMesh.Create();
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/v2/remote-" + operation
            ? new PeerTransportResponse(peerStatus, Encoding.UTF8.GetBytes(peerBody))
            : null;
        using HttpClient client = mesh.Desktop.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/" + InProcessPeerMesh.LocalSide.Value + "/" + operation, new { email = Account }, Token);

        response.StatusCode.ShouldBe(expected);
        JsonObject body = await BodyAsync(response);
        body["refusal"]!.GetValue<string>().ShouldBe(refusal);
        body["message"]!.GetValue<string>().ShouldBe(message);
    }

    [Theory]
    [InlineData("bad%20machine", "wsl", "switch", "not-an-email", HttpStatusCode.BadRequest, null)]
    [InlineData("laptop-01", "bad%20side", "switch", "not-an-email", HttpStatusCode.BadRequest, "invalid side name")]
    [InlineData("laptop-01", "bad%20side", "release", Account, HttpStatusCode.BadRequest, "invalid side name")]
    [InlineData("unknown-99", "wsl", "switch", Account, HttpStatusCode.NotFound, "unknown remote peer 'unknown-99'")]
    [InlineData("unknown-99", "wsl", "release", Account, HttpStatusCode.NotFound, "unknown remote peer 'unknown-99'")]
    [InlineData("laptop-01", "ubuntu", "switch", Account, HttpStatusCode.BadRequest, "side 'ubuntu' is not configured for remote peer 'laptop-01'")]
    [InlineData("laptop-01", "ubuntu", "release", Account, HttpStatusCode.BadRequest, "side 'ubuntu' is not configured for remote peer 'laptop-01'")]
    public async Task ARemoteTargetIsCheckedInTheSameOrderAndWordsOnBothRoutes(
        string machine, string side, string operation, string email, HttpStatusCode expected, string? error)
    {
        await using var mesh = InProcessPeerMesh.Create();
        using HttpClient client = mesh.Desktop.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/machines/" + machine + "/sides/" + side + "/" + operation, new { email }, Token);

        response.StatusCode.ShouldBe(expected);
        (await BodyAsync(response))["error"]!.GetValue<string>().ShouldBe(error ?? MachineId.Parse("bad machine").Error);
    }

    [Fact]
    public async Task AnInvalidSwitchEmailIsRefusedBeforeAnUnknownPeerIs()
    {
        await using var mesh = InProcessPeerMesh.Create();
        using HttpClient client = mesh.Desktop.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/machines/unknown-99/sides/wsl/switch", new { email = "not-an-email" }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("machine", """{"label":" "}""", "label must be a non-empty string")]
    [InlineData("machine", """{"label":null}""", "label must be a non-empty string")]
    [InlineData("machine", """{"syncPaused":null}""", "syncPaused must be a boolean")]
    [InlineData("machine", """{"apiKeyAutoRotationEnabled":"yes"}""", "apiKeyAutoRotationEnabled must be a boolean")]
    [InlineData("peers/laptop-01", """{"label":7}""", "label must be a non-empty string")]
    [InlineData("peers/laptop-01", """{"paused":null}""", "paused must be a boolean")]
    [InlineData("peers/laptop-01", """{"scope":null}""", "scope must be fullOperator, readOnlyTelemetry, or singleSlotLeased")]
    [InlineData("peers/laptop-01", """{"scope":"localWsl"}""", "scope must be fullOperator, readOnlyTelemetry, or singleSlotLeased")]
    public async Task AFleetPatchRefusesAMalformedFieldAndAnExplicitNull(string route, string body, string error)
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();

        using StringContent content = Json(body);
        using HttpResponseMessage response = await client.PatchAsync(new Uri("/api/fleet/" + route, UriKind.Relative), content, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await BodyAsync(response))["error"]!.GetValue<string>().ShouldBe(error);
    }

    [Theory]
    [InlineData("label", "\" \"", "label must be a non-empty string")]
    [InlineData("scope", "\"localWsl\"", "scope must be fullOperator, readOnlyTelemetry, or singleSlotLeased")]
    [InlineData("scope", "3", "scope must be fullOperator, readOnlyTelemetry, or singleSlotLeased")]
    [InlineData("paused", "\"yes\"", "paused must be a boolean")]
    public async Task APairingRefusesAMalformedField(string field, string value, string error)
    {
        await using AppFactory factory = new();
        using var keys = PeerKeyMaterial.Generate();
        using HttpClient client = factory.CreateMutatingClient();

        using StringContent content = Json(Pairing(keys, field, value).ToJsonString());
        using HttpResponseMessage response = await client.PostAsync(new Uri("/api/fleet/peers", UriKind.Relative), content, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await BodyAsync(response))["error"]!.GetValue<string>().ShouldBe(error);
    }

    [Theory]
    [InlineData("\" Single-Slot-Leased \"", "singleSlotLeased")]
    [InlineData("\"fullOperator\"", "fullOperator")]
    [InlineData("null", "readOnlyTelemetry")]
    public async Task APairingAnswersWithTheScopesWireNameAndReadsNullAsAbsent(string scope, string wire)
    {
        await using AppFactory factory = new();
        using var keys = PeerKeyMaterial.Generate();
        JsonObject bundle = Pairing(keys, "scope", scope);
        bundle["label"] = null;
        using HttpClient client = factory.CreateMutatingClient();

        using StringContent content = Json(bundle.ToJsonString());
        using HttpResponseMessage response = await client.PostAsync(new Uri("/api/fleet/peers", UriKind.Relative), content, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        JsonObject peer = (await BodyAsync(response))["peer"]!.AsObject();
        peer["scope"]!.GetValue<string>().ShouldBe(wire);
        peer["label"]!.GetValue<string>().ShouldBe("laptop-02");
    }

    [Theory]
    [InlineData("standalone", "standalone")]
    [InlineData("primary", "peer")]
    [InlineData("edge", "peer")]
    public async Task APatchedMachineAnswersAndPersistsItsRolesWireName(string configured, string wire)
    {
        await using AppFactory factory = new();
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        config["machine"] = new JsonObject { ["id"] = "desktop-01", ["label"] = "Desktop", ["role"] = configured };
        await File.WriteAllTextAsync(factory.ConfigPath, config.ToJsonString(), Token);
        using HttpClient client = factory.CreateMutatingClient();
        config.Remove("machine");
        await File.WriteAllTextAsync(factory.ConfigPath, config.ToJsonString(), Token);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(
            "/api/fleet/machine", new { label = "Studio", apiKeyAutoRotationEnabled = true }, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await BodyAsync(response))["role"]!.GetValue<string>().ShouldBe(wire);
        JsonNode persisted = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!;
        persisted["machine"]!["role"]!.GetValue<string>().ShouldBe(wire);
        persisted["apiKeyAutoRotation"]!["pollIntervalMinutes"]!.GetValue<int>()
            .ShouldBe(Core.Configuration.ApiKeyAutoRotationConfiguration.DefaultPollIntervalMinutes);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("sessions/login")]
    public async Task ALoginForAnAccountOffTheRosterSaysToAddItFirst(string route)
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/accounts/" + Account + "/" + route, UriKind.Relative), content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = await BodyAsync(response);
        body["refusal"]!.GetValue<string>().ShouldBe("NotOnRoster");
        body["message"]!.GetValue<string>().ShouldBe(Account + " is not on the roster; add it first so its browser mapping is known.");
    }

    [Theory]
    [InlineData("login", null)]
    [InlineData("sessions/login", "s2")]
    public async Task ALoginWithNoMappedBrowserAnswersEveryFieldAndSaysToOpenTheUrl(string route, string? family)
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync("/api/accounts", new { email = Account }, Token);

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/accounts/" + Account + "/" + route, UriKind.Relative), content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = await BodyAsync(response);
        body["email"]!.GetValue<string>().ShouldBe(Account);
        body["signInUrl"]!.GetValue<string>().ShouldStartWith("https://");
        body["sessionFamily"]?.GetValue<string>().ShouldBe(family);
        body["browserError"]!.GetValue<string>()
            .ShouldBe("no browser is mapped to this account; open the sign-in URL yourself, or map one with Edit.");
    }

    [Theory]
    [InlineData("""{"browser":"netscape"}""", "browser must be one of ")]
    [InlineData("""{"browser":5}""", "browser must be one of ")]
    [InlineData("""{"ciTokenGeneratedOn":"October"}""", "ciTokenGeneratedOn must be a date (yyyy-mm-dd)")]
    [InlineData("""{"ciTokenGeneratedOn":5}""", "ciTokenGeneratedOn must be a date (yyyy-mm-dd)")]
    [InlineData("""{"ciRoles":[{"prefix":"A","organization":"octo","tokenSetOn":"2026-10-01","tokenSetAt":"soon"}]}""", "tokenSetAt must be an ISO 8601 instant with its offset")]
    [InlineData("""{"ciRoles":[{"prefix":"A","organization":"octo","tokenSetOn":"2026-10-01","tokenSetAt":5}]}""", "tokenSetAt must be an ISO 8601 instant with its offset")]
    public async Task ARosterPatchNamesTheFieldItCannotRead(string patch, string error)
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync("/api/accounts", new { email = Account }, Token);

        using StringContent content = Json(patch);
        using HttpResponseMessage response = await client.PatchAsync(new Uri("/api/accounts/" + Account, UriKind.Relative), content, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await BodyAsync(response))["error"]!.GetValue<string>().ShouldContain(error);
    }

    private static JsonObject Pairing(PeerKeyMaterial keys, string field, string value) => new()
    {
        ["machine"] = "laptop-02",
        ["baseUrl"] = "https://100.64.0.2:48215",
        ["pinnedPublicKey"] = keys.PublicBundle.ToPinnedString(),
        ["paused"] = true,
        [field] = JsonNode.Parse(value),
    };
}
