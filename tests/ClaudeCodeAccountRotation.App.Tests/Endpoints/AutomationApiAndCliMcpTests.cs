using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;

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
        quota.RecordSnapshot(new UsageSnapshot(email, now.AddHours(-2), QuotaSource.OnDemandRefresh, [Weekly(20.0, now.AddHours(18))], null));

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
        quota.RecordSnapshot(new UsageSnapshot(AccountEmail.Parse("early@example.com").Value, now, QuotaSource.OnDemandRefresh, [Weekly(30.0, now.AddHours(20))], null));
        quota.RecordSnapshot(new UsageSnapshot(AccountEmail.Parse("second@example.com").Value, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(4))], null));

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
    public async Task StopFailureEndpointPublishesSseEventAndRecordsDiagnostic()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage posted = await client.PostAsJsonAsync(
            new Uri("/api/events/stop-failure", UriKind.Relative),
            new
            {
                @event = "stop_failure",
                session_id = "sess-42",
                error_type = "rate_limit",
                timestamp = "2026-09-07T12:00:00Z",
                interrupted_subagents = 2,
            },
            TestContext.Current.CancellationToken);
        posted.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        using var sseRequest = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/events?replay=5", UriKind.Relative));
        using HttpResponseMessage sseResponse = await client.SendAsync(sseRequest, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        sseResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        sseResponse.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");

        await using Stream stream = await sseResponse.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream);
        List<string> lines = [];
        for (int index = 0; index < 8; index++)
        {
            string? line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            lines.Add(line);
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                break;
            }
        }

        string joined = string.Join('\n', lines);
        joined.ShouldContain("event: stop_failure");
        joined.ShouldContain("\"session_id\":\"sess-42\"");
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

        using HttpResponseMessage refreshAll = await client.PostAsync(
            new Uri("/api/refresh?wait=true", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);
        refreshAll.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode allJson = JsonNode.Parse(await refreshAll.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        allJson["finished"]!.GetValue<bool>().ShouldBeTrue();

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

        var mcp = new McpStdioServer(client, () => (baseUrl, token));
        string inputScript = string.Join(
            '\n',
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"get_status\",\"arguments\":{}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\",\"params\":{\"name\":\"get_burn_plan\",\"arguments\":{}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"get_diagnostics\",\"arguments\":{\"limit\":5}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":{\"name\":\"smart_rotate_ci\",\"arguments\":{\"dryRun\":true}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{\"name\":\"get_recent_actions\",\"arguments\":{\"limit\":10}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"get_traces\",\"arguments\":{\"limit\":5}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{\"name\":\"get_recent_logs\",\"arguments\":{\"limit\":5}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/call\",\"params\":{\"name\":\"get_recent_events\",\"arguments\":{\"limit\":5}}}",
            "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"tools/call\",\"params\":{\"name\":\"get_ui_snapshot\",\"arguments\":{}}}",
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
        tools.Count.ShouldBe(10);
        foreach (string obsTool in new[] { "get_recent_actions", "get_traces", "get_recent_logs", "get_recent_events", "get_ui_snapshot" })
        {
            JsonObject toolDef = tools.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == obsTool);
            toolDef["annotations"]!["readOnlyHint"]!.GetValue<bool>().ShouldBeTrue();
            toolDef["annotations"]!["destructiveHint"]!.GetValue<bool>().ShouldBeFalse();
        }

        JsonNode statusResp = JsonNode.Parse(responses[2])!;
        statusResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(statusResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!["activeSides"].ShouldNotBeNull();

        JsonNode planResp = JsonNode.Parse(responses[3])!;
        planResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();

        JsonNode diagResp = JsonNode.Parse(responses[4])!;
        diagResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();

        JsonNode rotateResp = JsonNode.Parse(responses[5])!;
        rotateResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();

        JsonNode actionsResp = JsonNode.Parse(responses[6])!;
        actionsResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonArray actionEntries = JsonNode.Parse(actionsResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!["entries"]!.AsArray();
        actionEntries.OfType<JsonObject>().ShouldContain(static e =>
            e["path"]!.GetValue<string>() == "/api/ci/smart-rotate" && e["actor"]!.GetValue<string>() == "mcp");
        actionEntries.OfType<JsonObject>().ShouldContain(static e =>
            e["path"]!.GetValue<string>() == "/api/ci/smart-rotate" && e["actor"]!.GetValue<string>() == "cli");

        JsonNode tracesResp = JsonNode.Parse(responses[7])!;
        tracesResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(tracesResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!["spans"].ShouldNotBeNull();

        JsonNode logsResp = JsonNode.Parse(responses[8])!;
        logsResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(logsResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!["entries"].ShouldNotBeNull();

        JsonNode eventsResp = JsonNode.Parse(responses[9])!;
        eventsResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(eventsResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!["events"].ShouldNotBeNull();

        JsonNode uiResp = JsonNode.Parse(responses[10])!;
        uiResp["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode.Parse(uiResp["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject().ShouldNotBeNull();

        JsonNode unknownResp = JsonNode.Parse(responses[11])!;
        unknownResp["error"]!["code"]!.GetValue<int>().ShouldBe(-32601);
    }

    private static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("seven_day", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);
}
