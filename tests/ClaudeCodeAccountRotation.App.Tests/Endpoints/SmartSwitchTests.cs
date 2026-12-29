using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static ClaudeCodeAccountRotation.App.Tests.Quota.WeeklyUsage;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class SmartSwitchTests
{
    private static readonly Uri _switch = new("/api/local/smart-switch", UriKind.Relative);
    private static readonly Uri _policy = new("/api/settings/automation", UriKind.Relative);
    private const string Spare = "spare@example.com";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void CliRecognizesSwitchOptionsAndAutomation()
    {
        string[] args = ["--machine", "desktop", "--side", "wsl", "--account", Spare, "--dry-run"];
        StartupArguments.Parse(["switch", .. args]).Value.SubcommandArgs.ShouldBe(args);
        CliCommands.CliRequest request = CliCommands.BuildRequest("switch", args).Value;
        request.Method.ShouldBe(HttpMethod.Post);
        request.PathAndQuery.ShouldBe(_switch.OriginalString);
        request.Body!["machine"]!.GetValue<string>().ShouldBe("desktop");
        request.Body["side"]!.GetValue<string>().ShouldBe("wsl");
        request.Body["targetAccount"]!.GetValue<string>().ShouldBe(Spare);
        request.Body["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        CliCommands.BuildRequest("switch", ["--account", "--dry-run"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("switch", ["--unknown"]).IsFailure.ShouldBeTrue();
        CliCommands.IsSubcommand("automation").ShouldBeTrue();
        CliCommands.BuildRequest("automation", ["--json"]).Value.PathAndQuery.ShouldBe(_policy.OriginalString);
        CliCommands.BuildRequest("automation", ["--unexpected"]).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task McpDryRunPreviewsWithoutMutationAndEachWriteRequiresItsOwnGrant()
    {
        await using var factory = new AppFactory();
        await factory.MakeLiveAsync("live@example.com", Token);
        await factory.ParkedProfileAsync(Spare, "refresh-spare", Token);
        factory.Cli.Email = Spare;
        using HttpClient client = factory.CreateMutatingClient();
        AccountEmail email = new(Spare);
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(roster => roster.With(new RosterEntry(email)), Token);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        factory.Services.GetRequiredService<QuotaState>().RecordSnapshot(WeeklySnapshot(email, now, 20, now.AddDays(1)));
        McpStdioServer mcp = McpToolCalls.ServerFor(factory, client);

        JsonNode preview = await CallAsync(mcp, "switch_side", new { email = Spare });
        preview["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        preview["targetAccount"]!.GetValue<string>().ShouldBe(Spare);
        JsonNode policy = await CallAsync(mcp, "get_automation_policy", new { });
        policy["localAutomation"]!["enabled"]!.GetValue<bool>().ShouldBeFalse();
        var update = new { localAutomation = new { cooldownMinutes = 7 }, ciAutomation = new { fiveHourThresholdPercent = 85 } };
        (await CallAsync(mcp, "update_automation_policy", update, true))["refusal"]!.GetValue<string>().ShouldBe("McpPolicyUpdatesDisabled");
        (await CallAsync(mcp, "switch_side", new { dryRun = false }, true))["refusal"]!.GetValue<string>().ShouldBe("McpLocalSwitchDisabled");
        factory.Services.GetRequiredService<AppEventBus>().Recent().ShouldNotContain(evt => evt.Type == AppEventTypes.AccountSwitched);

        using HttpResponseMessage granted = await client.PutAsJsonAsync(_policy,
            new { localAutomation = new { allowMcpPolicyUpdates = true, allowMcpLocalSwitch = true } }, Token);
        granted.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode changed = await CallAsync(mcp, "update_automation_policy", update);
        changed["ciAutomation"]!["fiveHourThresholdPercent"]!.GetValue<int>().ShouldBe(85);
        changed["localAutomation"]!["cooldownMinutes"]!.GetValue<int>().ShouldBe(7);
        JsonNode switched = await CallAsync(mcp, "switch_side", new { machine = "local", dryRun = false });
        switched["targetAccount"]!.GetValue<string>().ShouldBe(Spare);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, Token)).ShouldBe(CredentialFiles.Pair("refresh-spare").Fingerprint);
    }

    [Fact]
    public async Task RevokedGrantDuringSelectionRecordsTheLateSwitchRefusal()
    {
        await using var factory = new AppFactory();
        factory.EditConfiguration(config => config["localAutomation"] = new JsonObject { ["allowMcpLocalSwitch"] = true });
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<ISideSwitch>(provider =>
            new RevokingSwitch(provider.GetRequiredService<PeerSynchronizer>(), provider.GetRequiredService<FleetRuntimeConfig>())));
        await factory.MakeLiveAsync("live@example.com", Token);
        await factory.ParkedProfileAsync(Spare, "refresh-spare", Token);
        using HttpClient client = factory.CreateMutatingClient();
        client.DefaultRequestHeaders.Add(AppHeaders.McpClientHeaderName, AppHeaders.McpClientHeaderValue);
        AccountEmail email = new(Spare);
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(roster => roster.With(new RosterEntry(email)), Token);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        factory.Services.GetRequiredService<QuotaState>().RecordSnapshot(WeeklySnapshot(email, now, 20, now.AddDays(1)));

        using HttpResponseMessage denied = await client.PostAsJsonAsync(_switch, new { dryRun = false }, Token);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        AssertSwitchRefusal(factory);
    }

    private sealed class RevokingSwitch(PeerSynchronizer sync, FleetRuntimeConfig runtime) : ISideSwitch
    {
        public async Task<PeerTelemetrySnapshot> ReadLocalAsync(CancellationToken cancellationToken)
        {
            (await runtime.UpdateLocalAutomationAsync(runtime.LocalAutomation with { AllowMcpLocalSwitch = false }, cancellationToken))
                .IsSuccess.ShouldBeTrue();
            return await sync.BuildLocalTelemetryAsync(cancellationToken);
        }

        public Task<SideSwitchFailure?> ApplyAsync(SideSwitchPlan plan, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A revoked grant must prevent the switch.");
    }

    [Fact]
    public async Task HeadersEnforce403AndMalformedTargetsDoNotImplicitlySwitch()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();
        client.DefaultRequestHeaders.Add("X-Ccar-Client", "mcp");
        using HttpResponseMessage denied = await client.PostAsJsonAsync(_switch, new { dryRun = false }, Token);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        AssertSwitchRefusal(factory);
        using HttpResponseMessage policy = await client.PutAsJsonAsync(_policy, new { localAutomation = new { allowMcpPolicyUpdates = true } }, Token);
        policy.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using HttpResponseMessage invalid = await client.PostAsJsonAsync(_switch, new { dryRun = true, side = "a/b" }, Token);
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using HttpResponseMessage wrongFlag = await client.PostAsJsonAsync(_switch, new { dryRun = "true" }, Token);
        wrongFlag.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task McpAdvertisesUserInteractionForWritesAndRejectsInvalidDryRun()
    {
        using HttpClient client = new();
        McpStdioServer mcp = new(client, static () => ("http://127.0.0.1", "test"));
        JsonObject? list = await mcp.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Token);
        JsonArray tools = list!["result"]!["tools"]!.AsArray();
        foreach (string name in new[] { "switch_side", "update_automation_policy" })
        {
            JsonNode write = tools.Single(node => node!["name"]!.GetValue<string>() == name)!;
            write["annotations"]!["destructiveHint"]!.GetValue<bool>().ShouldBeTrue();
            write["_meta"]!["anthropic/requiresUserInteraction"]!.GetValue<bool>().ShouldBeTrue();
        }

        JsonNode read = tools.Single(node => node!["name"]!.GetValue<string>() == "get_automation_policy")!;
        read["annotations"]!["readOnlyHint"]!.GetValue<bool>().ShouldBeTrue();
        JsonNode policy = tools.Single(node => node!["name"]!.GetValue<string>() == "update_automation_policy")!;
        JsonObject sections = policy["inputSchema"]!["properties"]!.AsObject();
        sections["ciAutomation"]!["properties"]!.AsObject().Select(field => field.Key).Order(StringComparer.Ordinal)
            .ShouldBe(["activeRefreshIntervalMinutes", "burnNowWindowHours", "fiveHourThresholdPercent", "overlapMaxUsedPercent",
                "rotateThresholdPercent", "sevenDayThresholdPercent", "staleThresholdMinutes"]);
        sections["localAutomation"]!["properties"]!.AsObject().Select(field => field.Key).Order(StringComparer.Ordinal)
            .ShouldBe(["activeRefreshIntervalMinutes", "admitFiveHourMaxPercent", "admitSevenDayMaxPercent",
                "cooldownMinutes", "fiveHourThresholdPercent", "sevenDayThresholdPercent"]);
        JsonObject? invalid = await mcp.HandleLineAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"switch_side","arguments":{"dryRun":"false"}}}""", Token);
        invalid!["error"]!["code"]!.GetValue<int>().ShouldBe(-32602);
        JsonObject? undeclared = await mcp.HandleLineAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"update_automation_policy","arguments":{"ciAutomation":{"webhookUrl":null}}}}""", Token);
        undeclared!["error"]!["code"]!.GetValue<int>().ShouldBe(-32602);
    }

    [Fact]
    public async Task SmartSwitchSkipsFailedQuotaReadsAndCanceledSubscriptions()
    {
        await using var factory = new AppFactory();
        AccountEmail live = AccountEmail.Parse("live@example.com").Value;
        AccountEmail failedRead = AccountEmail.Parse("failed@example.com").Value;
        AccountEmail canceled = AccountEmail.Parse("canceled@example.com").Value;
        AccountEmail healthy = AccountEmail.Parse("healthy@example.com").Value;
        await factory.MakeLiveAsync(live.Value, Token);
        await factory.ParkedProfileAsync(failedRead.Value, "refresh-failed", Token);
        await factory.ParkedProfileAsync(canceled.Value, "refresh-canceled", Token);
        await factory.ParkedProfileAsync(healthy.Value, "refresh-healthy", Token);

        DateTimeOffset now = factory.Clock.GetUtcNow();
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster
                .With(new RosterEntry(live))
                .With(new RosterEntry(failedRead))
                .With(new RosterEntry(canceled) { SubscriptionStatus = SubscriptionStatus.Canceled })
                .With(new RosterEntry(healthy)),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(WeeklySnapshot(failedRead, now, 0, now.AddHours(1)));
        quota.RecordOutcome(failedRead, new RefreshOutcome(RefreshOutcomeKind.ReadFailed, "403", null, now, RefreshFailureReason.ReadFailed));
        quota.RecordOutcome(failedRead, new RefreshOutcome(RefreshOutcomeKind.BudgetRefused, "cooldown", null, now.AddSeconds(5), RefreshFailureReason.BudgetRefused));
        quota.RecordSnapshot(WeeklySnapshot(canceled, now, 0, now.AddHours(2)));
        quota.RecordSnapshot(WeeklySnapshot(healthy, now, 40, now.AddDays(3)));

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage response = await client.PostAsJsonAsync(_switch, new { dryRun = true }, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode body = JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!;
        body["targetAccount"]!.GetValue<string>().ShouldBe(healthy.Value);

        quota.RecordOutcome(failedRead, new RefreshOutcome(RefreshOutcomeKind.Read, "read just now", null, now.AddMinutes(2), RefreshFailureReason.None));
        using HttpResponseMessage recovered = await client.PostAsJsonAsync(_switch, new { dryRun = true }, Token);
        recovered.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode recoveredBody = JsonNode.Parse(await recovered.Content.ReadAsStringAsync(Token))!;
        recoveredBody["targetAccount"]!.GetValue<string>().ShouldBe(failedRead.Value);

        using HttpResponseMessage patch = await client.PatchAsJsonAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(healthy.Value), UriKind.Relative),
            new { subscriptionStatus = "on_hold" },
            Token);
        patch.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode patched = JsonNode.Parse(await patch.Content.ReadAsStringAsync(Token))!;
        patched["subscriptionStatus"]!.GetValue<string>().ShouldBe("on_hold");

        using HttpResponseMessage badPatch = await client.PatchAsJsonAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(healthy.Value), UriKind.Relative),
            new { subscriptionStatus = "not_a_status" },
            Token);
        badPatch.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    private static void AssertSwitchRefusal(AppFactory factory) =>
        factory.Services.GetRequiredService<DiagnosticsRingBuffer>().Snapshot().Count(entry =>
            entry.Category == "SwitchEndpoints" && entry.Refusal == "McpLocalSwitchDisabled" && entry.StatusCode == 403).ShouldBe(1);

    private static async Task<JsonNode> CallAsync(McpStdioServer server, string name, object arguments, bool error = false)
    {
        string request = System.Text.Json.JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name, arguments },
        });
        return McpToolCalls.ToolBody(await server.HandleLineAsync(request, Token), error);
    }
}
