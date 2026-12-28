using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.DependencyInjection;
using static ClaudeCodeAccountRotation.App.Tests.Quota.WeeklyUsage;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class AutomationApiAndCliMcpTests
{
    [Fact]
    public async Task StatusEndpointReturnsStrongEtagAnd304WhenUnchanged()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage first = await client.GetAsync(new Uri("/api/status", UriKind.Relative), TestContext.Current.CancellationToken);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        EntityTagHeaderValue? etag = first.Headers.ETag;
        etag.ShouldNotBeNull();
        etag.IsWeak.ShouldBeFalse();

        using var conditional = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/status", UriKind.Relative));
        conditional.Headers.IfNoneMatch.Add(etag);
        using HttpResponseMessage notModified = await client.SendAsync(conditional, TestContext.Current.CancellationToken);
        notModified.StatusCode.ShouldBe(HttpStatusCode.NotModified);

        using HttpResponseMessage added = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = "new@example.com" },
            TestContext.Current.CancellationToken);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        AccountEmail email = AccountEmail.Parse("new@example.com").Value;
        DateTimeOffset now = factory.Clock.GetUtcNow();
        quota.RecordSnapshot(WeeklySnapshot(email, now.AddHours(-2), 20.0, now.AddHours(18)));

        using var afterChange = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/status", UriKind.Relative));
        afterChange.Headers.IfNoneMatch.Add(etag);
        using HttpResponseMessage refreshed = await client.SendAsync(afterChange, TestContext.Current.CancellationToken);
        refreshed.StatusCode.ShouldBe(HttpStatusCode.OK);
        refreshed.Headers.ETag.ShouldNotBe(etag);

        JsonNode json = JsonNode.Parse(await refreshed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        json["burnNow"]!.AsArray().Count.ShouldBe(1);
        json["stale"]!.AsArray().Count.ShouldBe(1);
    }

    [Fact]
    public async Task RecommendationsEndpointReturnsBurnOrderAndDisjointPicks()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();
        foreach (string addr in new[] { "early@example.com", "second@example.com" })
        {
            using HttpResponseMessage res = await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = addr }, TestContext.Current.CancellationToken);
            res.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        quota.RecordSnapshot(WeeklySnapshot(AccountEmail.Parse("early@example.com").Value, now, 30.0, now.AddHours(20)));
        quota.RecordSnapshot(WeeklySnapshot(AccountEmail.Parse("second@example.com").Value, now, 10.0, now.AddDays(4)));

        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/recommendations", UriKind.Relative), TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode json = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        json["nextLocalPick"]!.GetValue<string>().ShouldBe("early@example.com");
        json["nextCiPick"]!.GetValue<string>().ShouldBe("second@example.com");
        json["ranked"]!.AsArray().Count.ShouldBe(2);
    }

    [Fact]
    public async Task DiagnosticsAndRichHealthzExposeRingBufferAndLogRetention()
    {
        await using var factory = new AppFactory();
        DiagnosticsRingBuffer ring = factory.Services.GetRequiredService<DiagnosticsRingBuffer>();
        ring.RecordRefusal("Test", "SampleRefusal", "refused for test");

        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage diag = await client.GetAsync(new Uri("/api/diagnostics", UriKind.Relative), TestContext.Current.CancellationToken);
        diag.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode diagJson = JsonNode.Parse(await diag.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        diagJson["health"]!["status"]!.GetValue<string>().ShouldBe("Healthy");
        diagJson["logs"]!["maxTotalBytes"]!.GetValue<long>().ShouldBeGreaterThan(0);
        diagJson["entries"]!.AsArray().Any(static item => item is JsonObject obj && obj["refusal"] is JsonValue v && v.GetValue<string>() == "SampleRefusal").ShouldBeTrue();

        using HttpResponseMessage jsonHealth = await client.GetAsync(new Uri("/healthz?format=json", UriKind.Relative), TestContext.Current.CancellationToken);
        jsonHealth.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode healthJson = JsonNode.Parse(await jsonHealth.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        healthJson["status"]!.GetValue<string>().ShouldBe("Healthy");
        healthJson["checks"]!["diagnostics"].ShouldNotBeNull();
    }

    [Fact]
    public async Task SettingsEndpointsPersistUiAndAutomationUpdatesToConfigJson()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage putUi = await client.PutAsJsonAsync(
            new Uri("/api/settings/ui", UriKind.Relative),
            new { preset = "forest", mode = "light", accentHue = 145, shell = "topbar", density = "compact", typography = "sans", radiusLg = 8 },
            TestContext.Current.CancellationToken);
        putUi.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage getUi = await client.GetAsync(new Uri("/api/settings/ui", UriKind.Relative), TestContext.Current.CancellationToken);
        JsonNode uiJson = JsonNode.Parse(await getUi.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        uiJson["preset"]!.GetValue<string>().ShouldBe("forest");
        uiJson["shell"]!.GetValue<string>().ShouldBe("topbar");

        using HttpResponseMessage badUi = await client.PutAsJsonAsync(
            new Uri("/api/settings/ui", UriKind.Relative),
            new { preset = "invalid-preset" },
            TestContext.Current.CancellationToken);
        badUi.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpResponseMessage putAuto = await client.PutAsJsonAsync(
            new Uri("/api/settings/automation", UriKind.Relative),
            new { rotateThresholdPercent = 88, oauthCiAutoRotationEnabled = true, staleThresholdMinutes = 20, burnNowWindowHours = 24 },
            TestContext.Current.CancellationToken);
        putAuto.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage getAuto = await client.GetAsync(new Uri("/api/settings/automation", UriKind.Relative), TestContext.Current.CancellationToken);
        JsonNode autoJson = JsonNode.Parse(await getAuto.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        autoJson["rotateThresholdPercent"]!.GetValue<int>().ShouldBe(88);
        autoJson["oauthCiAutoRotationEnabled"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject persisted = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, TestContext.Current.CancellationToken))!.AsObject();
        persisted["ui"]!["preset"]!.GetValue<string>().ShouldBe("forest");
        persisted["ciAutomation"]!["rotateThresholdPercent"]!.GetValue<int>().ShouldBe(88);
    }

    [Fact]
    public async Task RefreshWaitAndMachineRefreshRoutesRespondCleanly()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage addAccount = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = "wait-target@example.com" },
            TestContext.Current.CancellationToken);
        addAccount.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage refreshAll = await client.PostAsync(
            new Uri("/api/refresh?wait=true", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);
        refreshAll.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode allJson = JsonNode.Parse(await refreshAll.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        allJson["finished"]!.GetValue<bool>().ShouldBeTrue();
        allJson["elapsedMs"]!.GetValue<long>().ShouldBeGreaterThanOrEqualTo(0);
        allJson["waitLimitSeconds"]!.GetValue<int>().ShouldBe(45);

        using HttpResponseMessage refreshOne = await client.PostAsync(
            new Uri("/api/accounts/wait-target%40example.com/refresh?wait=true", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);
        refreshOne.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode oneJson = JsonNode.Parse(await refreshOne.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        oneJson["finished"]!.GetValue<bool>().ShouldBeTrue();
        oneJson["elapsedMs"]!.GetValue<long>().ShouldBeGreaterThanOrEqualTo(0);
        oneJson["waitLimitSeconds"]!.GetValue<int>().ShouldBe(45);

        using HttpResponseMessage refreshCiRoles = await client.PostAsync(
            new Uri("/api/refresh/ci-roles?wait=true", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);
        refreshCiRoles.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode ciRolesJson = JsonNode.Parse(await refreshCiRoles.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        ciRolesJson["finished"]!.GetValue<bool>().ShouldBeTrue();
        ciRolesJson["elapsedMs"]!.GetValue<long>().ShouldBeGreaterThanOrEqualTo(0);
        ciRolesJson["waitLimitSeconds"]!.GetValue<int>().ShouldBe(180);

        using HttpResponseMessage unknownMachine = await client.PostAsync(
            new Uri("/api/machines/nonexistent-peer/refresh", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);
        unknownMachine.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using HttpResponseMessage localMachine = await client.PostAsync(
            new Uri("/api/machines/local/refresh?wait=true", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);
        localMachine.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode localJson = JsonNode.Parse(await localMachine.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        localJson["elapsedMs"]!.GetValue<long>().ShouldBeGreaterThanOrEqualTo(0);
        localJson["waitLimitSeconds"]!.GetValue<int>().ShouldBe(45);
    }

    [Fact]
    public async Task CliCommandsAndMcpStdioServerExecuteAgainstRunningLeader()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateClient();
        string token = factory.Services.GetRequiredService<InstanceLock>().Token;
        string baseUrl = client.BaseAddress!.ToString().TrimEnd('/');

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exitCode = await CliCommands.ExecuteAsync(
            "status",
            [],
            client,
            (baseUrl, token),
            stdout,
            stderr,
            TestContext.Current.CancellationToken);
        exitCode.ShouldBe(0, stderr.ToString());
        JsonNode.Parse(stdout.ToString())!["activeSides"].ShouldNotBeNull();

        using var rotateOut = new StringWriter();
        int rotateExitCode = await CliCommands.ExecuteAsync(
            "rotate-ci",
            ["--dry-run"],
            client,
            (baseUrl, token),
            rotateOut,
            stderr,
            TestContext.Current.CancellationToken);
        rotateExitCode.ShouldBe(0, stderr.ToString());

        McpStdioServer mcp = McpToolCalls.ServerFor(factory, client);
        string inputScript = string.Join(
            '\n',
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"get_status\",\"arguments\":{}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"get_burn_plan\",\"arguments\":{}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"get_telemetry\",\"arguments\":{\"stream\":\"diagnostics\",\"limit\":5}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"smart_rotate_ci\",\"arguments\":{\"dryRun\":true}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"get_telemetry\",\"arguments\":{\"stream\":\"actions\",\"limit\":10}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"get_telemetry\",\"arguments\":{\"stream\":\"traces\",\"limit\":5}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{\"name\":\"get_telemetry\",\"arguments\":{\"stream\":\"logs\",\"limit\":5}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/call\",\"params\":{\"name\":\"get_telemetry\",\"arguments\":{\"stream\":\"events\",\"limit\":5}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"tools/call\",\"params\":{\"name\":\"get_telemetry\",\"arguments\":{\"stream\":\"ui_snapshot\"}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":12,\"method\":\"unknown/method\"}");

        using var reader = new StringReader(inputScript);
        using var writer = new StringWriter();
        await mcp.RunAsync(reader, writer, TestContext.Current.CancellationToken);

        string[] responses = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        responses.Length.ShouldBe(12);

        JsonNode initResp = JsonNode.Parse(responses[0])!;
        initResp["result"]!["protocolVersion"]!.GetValue<string>().ShouldBe(McpStdioServer.ProtocolVersion);

        JsonNode listResp = JsonNode.Parse(responses[1])!;
        JsonArray tools = listResp["result"]!["tools"]!.AsArray();
        tools.Count.ShouldBe(8);
        tools.OfType<JsonObject>()
            .Select(static t => t["name"]!.GetValue<string>())
            .ShouldBe(["get_status", "get_burn_plan", "get_telemetry", "refresh_account", "smart_rotate_ci",
                "switch_side", "get_automation_policy", "update_automation_policy"]);

        foreach (string readOnlyTool in new[] { "get_status", "get_burn_plan", "get_telemetry", "get_automation_policy" })
        {
            JsonObject toolDef = tools.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == readOnlyTool);
            toolDef["annotations"]!["readOnlyHint"]!.GetValue<bool>().ShouldBeTrue();
            toolDef["annotations"]!["destructiveHint"]!.GetValue<bool>().ShouldBeFalse();
        }

        JsonObject refreshDef = tools.OfType<JsonObject>().Single(static t => t["name"]!.GetValue<string>() == "refresh_account");
        refreshDef["annotations"]!["readOnlyHint"]!.GetValue<bool>().ShouldBeFalse();
        refreshDef["annotations"]!["destructiveHint"]!.GetValue<bool>().ShouldBeFalse();
        refreshDef["annotations"]!["idempotentHint"]!.GetValue<bool>().ShouldBeFalse();
        refreshDef["annotations"]!["openWorldHint"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject rotateDef = tools.OfType<JsonObject>().Single(static t => t["name"]!.GetValue<string>() == "smart_rotate_ci");
        rotateDef["annotations"]!["destructiveHint"]!.GetValue<bool>().ShouldBeTrue();
        rotateDef["annotations"]!["readOnlyHint"]!.GetValue<bool>().ShouldBeFalse();
        rotateDef["_meta"]!["anthropic/requiresUserInteraction"]!.GetValue<bool>().ShouldBeTrue();

        McpToolCalls.ToolBody(JsonNode.Parse(responses[2]))["activeSides"].ShouldNotBeNull();

        JsonNode planResp = JsonNode.Parse(responses[3])!;
        planResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();

        JsonNode diagResp = JsonNode.Parse(responses[4])!;
        diagResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();

        JsonNode rotateResp = JsonNode.Parse(responses[5])!;
        rotateResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();

        JsonArray actionEntries = McpToolCalls.ToolBody(JsonNode.Parse(responses[6]))["entries"]!.AsArray();
        actionEntries.OfType<JsonObject>().ShouldContain(static e =>
            e["path"]!.GetValue<string>() == "/api/ci/smart-rotate" && e["actor"]!.GetValue<string>() == "mcp");
        actionEntries.OfType<JsonObject>().ShouldContain(static e =>
            e["path"]!.GetValue<string>() == "/api/ci/smart-rotate" && e["actor"]!.GetValue<string>() == "cli");

        McpToolCalls.ToolBody(JsonNode.Parse(responses[7]))["spans"].ShouldNotBeNull();

        McpToolCalls.ToolBody(JsonNode.Parse(responses[8]))["entries"].ShouldNotBeNull();

        McpToolCalls.ToolBody(JsonNode.Parse(responses[9]))["events"].ShouldNotBeNull();

        McpToolCalls.ToolBody(JsonNode.Parse(responses[10])).AsObject().ShouldNotBeNull();

        JsonNode unknownResp = JsonNode.Parse(responses[11])!;
        unknownResp["error"]!["code"]!.GetValue<int>().ShouldBe(-32601);
    }

    [Fact]
    public async Task McpNegotiatesProtocolVersionsAndRejectsLegacyTelemetryAliases()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateClient();
        McpStdioServer mcp = McpToolCalls.ServerFor(factory, client);

        JsonObject? legacyClient = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2024-11-05\"}}",
            TestContext.Current.CancellationToken);
        legacyClient!["result"]!["protocolVersion"]!.GetValue<string>().ShouldBe("2024-11-05");

        JsonObject? midClient = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}",
            TestContext.Current.CancellationToken);
        midClient!["result"]!["protocolVersion"]!.GetValue<string>().ShouldBe("2025-06-18");

        JsonObject? unknownClient = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2099-01-01\"}}",
            TestContext.Current.CancellationToken);
        unknownClient!["result"]!["protocolVersion"]!.GetValue<string>().ShouldBe(McpStdioServer.ProtocolVersion);

        foreach (string removedTool in new[]
        {
            "get_diagnostics",
            "get_recent_actions",
            "get_traces",
            "get_recent_logs",
            "get_recent_events",
            "get_ui_snapshot",
        })
        {
            JsonObject? removed = await mcp.HandleLineAsync(
                "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"" + removedTool + "\",\"arguments\":{}}}",
                TestContext.Current.CancellationToken);
            removed!["error"]!["code"]!.GetValue<int>().ShouldBe(-32602);
        }

        JsonObject? missingStream = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"get_telemetry\",\"arguments\":{}}}",
            TestContext.Current.CancellationToken);
        missingStream!["error"]!["code"]!.GetValue<int>().ShouldBe(-32602);

        JsonObject? invalidStream = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"get_telemetry\",\"arguments\":{\"stream\":\"bogus\"}}}",
            TestContext.Current.CancellationToken);
        invalidStream!["error"]!["code"]!.GetValue<int>().ShouldBe(-32602);
    }
}
