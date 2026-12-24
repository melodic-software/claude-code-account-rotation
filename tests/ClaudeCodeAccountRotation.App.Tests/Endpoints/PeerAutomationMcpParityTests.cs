using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class PeerAutomationMcpParityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task McpToolsListExposesOptionalMachineParameterOnStatusAndDiagnostics()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateClient();
        string token = factory.Services.GetRequiredService<InstanceLock>().Token;
        string baseUrl = client.BaseAddress!.ToString().TrimEnd('/');

        var mcp = new McpStdioServer(client, () => (baseUrl, token));
        JsonObject? response = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}",
            Token);
        response.ShouldNotBeNull();

        JsonArray tools = response["result"]!["tools"]!.AsArray();
        JsonObject statusTool = tools.OfType<JsonObject>().Single(static t => t["name"]!.GetValue<string>() == "get_status");
        statusTool["inputSchema"]!["properties"]!["machine"].ShouldNotBeNull();

        JsonObject diagTool = tools.OfType<JsonObject>().Single(static t => t["name"]!.GetValue<string>() == "get_diagnostics");
        diagTool["inputSchema"]!["properties"]!["machine"].ShouldNotBeNull();
    }

    [Fact]
    public async Task McpAndCliStatusAndDiagnosticsProxyOnDemandToRemotePeer()
    {
        await using var mesh = InProcessPeerMesh.Create();
        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-laptop-only", Token);
        await mesh.Laptop.WriteStateFileAsync("laptop-live@example.com", Token);
        DateTimeOffset laptopNow = mesh.Laptop.Clock.GetUtcNow();
        mesh.Laptop.Services.GetRequiredService<QuotaState>().RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse("laptop-live@example.com").Value,
            laptopNow.AddHours(-2),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("seven_day", LimitKind.WeeklyAll, null, 25.0, null, laptopNow.AddDays(3), null, IsActive: true)],
            null));
        mesh.Laptop.Services.GetRequiredService<DiagnosticsRingBuffer>()
            .RecordRefusal("PeerTest", "LaptopOnlyRefusal", "failed at /srv/host-private-path/profiles");

        mesh.SentRequests.Any(static r => r.Operation.Contains("/api/peer/status", StringComparison.Ordinal)).ShouldBeFalse();
        mesh.SentRequests.Any(static r => r.Operation.Contains("/api/peer/diagnostics", StringComparison.Ordinal)).ShouldBeFalse();

        using HttpClient desktopClient = mesh.Desktop.CreateClient();
        string desktopToken = mesh.Desktop.Services.GetRequiredService<InstanceLock>().Token;
        string desktopUrl = desktopClient.BaseAddress!.ToString().TrimEnd('/');

        var mcp = new McpStdioServer(desktopClient, () => (desktopUrl, desktopToken));

        JsonObject? statusResp = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"get_status\",\"arguments\":{\"machine\":\"laptop-01\"}}}",
            Token);
        statusResp.ShouldNotBeNull();
        statusResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode statusJson = JsonNode.Parse(statusResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        statusJson["machineId"]!.GetValue<string>().ShouldBe("laptop-01");
        statusJson["activeSides"]!.AsArray()
            .Any(static s => s is JsonObject o && o["account"]?.GetValue<string>() == "laptop-live@example.com")
            .ShouldBeTrue();

        using HttpResponseMessage httpStatus = await desktopClient.GetAsync(
            new Uri("/api/status?machine=laptop-01", UriKind.Relative),
            Token);
        httpStatus.StatusCode.ShouldBe(HttpStatusCode.OK);
        string etag = httpStatus.Headers.ETag!.ToString();
        string statusBody = await httpStatus.Content.ReadAsStringAsync(Token);
        statusBody.ShouldNotContain("/srv/host-private-path/profiles");

        mesh.Laptop.Clock.Advance(TimeSpan.FromSeconds(45));
        mesh.Desktop.Clock.Advance(TimeSpan.FromSeconds(45));

        JsonObject? cachedResp = await mcp.HandleLineAsync(
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 3,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "get_status",
                    ["arguments"] = new JsonObject
                    {
                        ["machine"] = "laptop-01",
                        ["ifNoneMatch"] = etag,
                    },
                },
            }.ToJsonString(),
            Token);
        cachedResp.ShouldNotBeNull();
        cachedResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode cachedJson = JsonNode.Parse(cachedResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        cachedJson["notModified"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject? diagResp = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"get_diagnostics\",\"arguments\":{\"machine\":\"laptop-01\",\"limit\":5}}}",
            Token);
        diagResp.ShouldNotBeNull();
        diagResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode diagJson = JsonNode.Parse(diagResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        diagJson["machineId"]!.GetValue<string>().ShouldBe("laptop-01");
        diagJson["health"]!["status"]!.GetValue<string>().ShouldBe("Healthy");
        diagJson["entries"]!.AsArray()
            .Any(static e => e is JsonObject o && o["refusal"]?.GetValue<string>() == "LaptopOnlyRefusal")
            .ShouldBeTrue();
        diagJson["logs"]!["logDirectory"].ShouldBeNull();
        diagJson.ToJsonString().ShouldNotContain("/srv/host-private-path/profiles");

        mesh.SentRequests.Any(static r => r.To == InProcessPeerMesh.LaptopId && r.Operation == "GET /api/peer/status").ShouldBeTrue();
        mesh.SentRequests.Any(static r => r.To == InProcessPeerMesh.LaptopId && r.Operation == "GET /api/peer/diagnostics?limit=5").ShouldBeTrue();

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int cliStatusCode = await CliCommands.ExecuteAsync(
            "status",
            ["--machine", "laptop-01"],
            desktopClient,
            (desktopUrl, desktopToken),
            stdout,
            stderr,
            Token);
        cliStatusCode.ShouldBe(0, stderr.ToString());
        JsonNode.Parse(stdout.ToString())!["machineId"]!.GetValue<string>().ShouldBe("laptop-01");

        using var diagOut = new StringWriter();
        using var diagErr = new StringWriter();
        int cliDiagCode = await CliCommands.ExecuteAsync(
            "diagnostics",
            ["--machine", "laptop-01", "--limit", "5"],
            desktopClient,
            (desktopUrl, desktopToken),
            diagOut,
            diagErr,
            Token);
        cliDiagCode.ShouldBe(0, diagErr.ToString());
        JsonNode.Parse(diagOut.ToString())!["machineId"]!.GetValue<string>().ShouldBe("laptop-01");
    }

    [Fact]
    public async Task StatusAndDiagnosticsHandleLocalAliasesUnknownPausedOfflineAndUnauthorizedPeers()
    {
        await using var mesh = InProcessPeerMesh.Create();
        using HttpClient desktopClient = mesh.Desktop.CreateClient();

        using HttpResponseMessage localResp = await desktopClient.GetAsync(
            new Uri("/api/status?machine=desktop-01", UriKind.Relative),
            Token);
        localResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.SentRequests.ShouldBeEmpty();

        using HttpResponseMessage unknownStatus = await desktopClient.GetAsync(
            new Uri("/api/status?machine=nonexistent-box", UriKind.Relative),
            Token);
        unknownStatus.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using HttpResponseMessage unknownDiag = await desktopClient.GetAsync(
            new Uri("/api/diagnostics?machine=nonexistent-box", UriKind.Relative),
            Token);
        unknownDiag.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        mesh.Disconnected = true;
        using HttpResponseMessage offlineStatus = await desktopClient.GetAsync(
            new Uri("/api/status?machine=laptop-01", UriKind.Relative),
            Token);
        offlineStatus.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        using HttpResponseMessage offlineDiag = await desktopClient.GetAsync(
            new Uri("/api/diagnostics?machine=laptop-01", UriKind.Relative),
            Token);
        offlineDiag.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        await using var pausedMesh = InProcessPeerMesh.Create(laptopPairing: new MeshPairing(Paused: true));
        using HttpClient pausedClient = pausedMesh.Desktop.CreateClient();
        using HttpResponseMessage pausedStatus = await pausedClient.GetAsync(
            new Uri("/api/status?machine=laptop-01", UriKind.Relative),
            Token);
        pausedStatus.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        await using var limitedMesh = InProcessPeerMesh.Create(laptopPairing: new MeshPairing(PeerScope.SingleSlotLeased));
        using HttpClient limitedClient = limitedMesh.Desktop.CreateClient();
        using HttpResponseMessage forbiddenDiag = await limitedClient.GetAsync(
            new Uri("/api/diagnostics?machine=laptop-01", UriKind.Relative),
            Token);
        forbiddenDiag.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task MachineRefreshIsNotSentToAPeerThisMachinePaused()
    {
        await using var mesh = InProcessPeerMesh.Create(desktopPairing: new MeshPairing(Paused: true));
        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();

        using HttpResponseMessage response = await desktopClient.PostAsync(
            new Uri("/api/machines/laptop-01/refresh?wait=true", UriKind.Relative),
            content: null,
            Token);

        string body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, body);
        JsonNode.Parse(body)!["paused"]!.GetValue<bool>().ShouldBeTrue();
        mesh.SentRequests.ShouldNotContain(static r => r.Operation == "POST /api/peer/refresh");
    }

    [Fact]
    public async Task StatusAndDiagnosticsRejectPeerPayloadsWithForbiddenSecretKeys()
    {
        await using var mesh = InProcessPeerMesh.Create();
        mesh.InterceptOperation = static (_, op) =>
            op.StartsWith("GET /api/peer/status", StringComparison.Ordinal)
            || op.StartsWith("GET /api/peer/diagnostics", StringComparison.Ordinal)
                ? new PeerTransportResponse(
                    StatusCodes.Status200OK,
                    Encoding.UTF8.GetBytes("{\"machineId\":\"laptop-01\",\"refreshToken\":\"secret-leak\"}"))
                : null;

        using HttpClient desktopClient = mesh.Desktop.CreateClient();
        using HttpResponseMessage badStatus = await desktopClient.GetAsync(
            new Uri("/api/status?machine=laptop-01", UriKind.Relative),
            Token);
        badStatus.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await badStatus.Content.ReadAsStringAsync(Token)).ShouldNotContain("secret-leak");

        using HttpResponseMessage badDiag = await desktopClient.GetAsync(
            new Uri("/api/diagnostics?machine=laptop-01", UriKind.Relative),
            Token);
        badDiag.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await badDiag.Content.ReadAsStringAsync(Token)).ShouldNotContain("secret-leak");

        mesh.InterceptOperation = static (_, op) =>
            op.StartsWith("GET /api/peer/status", StringComparison.Ordinal)
                ? new PeerTransportResponse(
                    StatusCodes.Status500InternalServerError,
                    Encoding.UTF8.GetBytes("{\"refreshToken\":\"secret-error-leak\"}"))
                : new PeerTransportResponse(
                    StatusCodes.Status404NotFound,
                    ReadOnlyMemory<byte>.Empty);

        using HttpResponseMessage badErrorStatus = await desktopClient.GetAsync(
            new Uri("/api/status?machine=laptop-01", UriKind.Relative),
            Token);
        badErrorStatus.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await badErrorStatus.Content.ReadAsStringAsync(Token)).ShouldNotContain("secret-error-leak");

        using HttpResponseMessage unsupportedDiag = await desktopClient.GetAsync(
            new Uri("/api/diagnostics?machine=laptop-01", UriKind.Relative),
            Token);
        unsupportedDiag.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await unsupportedDiag.Content.ReadAsStringAsync(Token)).ShouldContain("DiagnosticsUnsupported");
    }
}
