using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Sandbox;

public sealed class SandboxEndpointsAndIntegrationTests
{
    [Fact]
    public async Task SandboxHostServesSeededDashboardAlertsKillSwitchesAndControlEndpoints()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);
        var scenario = SandboxScenario.CreateDefault(now);

        await using AppFactory factory = new(sharedStore: true);
        ClaudeCodeAccountRotationConfiguration sandboxConfig = new(
            LiveConfigDirectory: factory.LiveDirectory,
            StateFilePath: factory.StateFilePath,
            ProfilesRoot: factory.ProfilesRoot,
            AppDataDirectory: factory.AppData,
            StatuslineTeePath: Path.Combine(factory.LiveDirectory, "rate-limits", "rate-limits.json"),
            ListenPort: 48211,
            RefreshLockWaitBound: TimeSpan.FromMilliseconds(300),
            ClaudeExecutable: null,
            UserAgentProductToken: "claude-code-account-rotation",
            BrowserExecutables: new Dictionary<string, string>(),
            SharedStore: true,
            LaneRepositories: scenario.LaneRepositories,
            LaneCatalog: new LaneCatalogSource(scenario.Organization + "/lane-catalog", "lane-funding.json", "main"));

        factory.EditConfiguration(raw =>
        {
            raw["laneRepositories"] = new JsonArray([.. scenario.LaneRepositories.Select(static r => (JsonNode)r)]);
            raw["laneCatalog"] = new JsonObject
            {
                ["repository"] = scenario.Organization + "/lane-catalog",
                ["path"] = "lane-funding.json",
                ["ref"] = "main",
            };
        });

        await SandboxComposition.SeedSandboxFilesAsync(sandboxConfig, scenario, ct);

        SandboxRuntime runtime = new(
            new SandboxOptions(factory.Root, SandboxProviderKind.Fake, null, 0),
            sandboxConfig,
            scenario,
            factory.Clock);

        factory.Overrides = services =>
        {
            SandboxComposition.ApplySandboxServices(services, runtime);
        };

        using HttpClient client = factory.CreateMutatingClient();

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>("/api/dashboard", ct))!;
        dashboard["liveAccount"]!["email"]!.GetValue<string>().ShouldBe("live-desktop@sandbox.test");
        JsonArray accounts = dashboard["accounts"]!.AsArray();
        accounts.Count.ShouldBe(scenario.Accounts.Count);

        JsonObject liveCard = accounts.OfType<JsonObject>().Single(static a => a["email"]!.GetValue<string>() == "live-desktop@sandbox.test");
        liveCard["isMultiActive"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject sharedA = accounts.OfType<JsonObject>().Single(static a => a["email"]!.GetValue<string>() == "shared-prof-a@sandbox.test");
        sharedA["browserProfileWarning"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();

        JsonArray alerts = dashboard["alerts"]!.AsArray();
        alerts.OfType<JsonObject>().ShouldContain(static a =>
            a["account"]!.GetValue<string>() == "ci-holder@sandbox.test"
            && a["level"]!.GetValue<string>() == "critical");

        using HttpResponseMessage rolesCheck = await client.PostAsJsonAsync("/api/roles/check", new { organization = scenario.Organization }, ct);
        rolesCheck.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject rolesBody = (await rolesCheck.Content.ReadFromJsonAsync<JsonObject>(ct))!;
        JsonArray switches = rolesBody["killSwitches"]!.AsArray();
        switches.OfType<JsonObject>().Count(static s => s["scope"]!.GetValue<string>() == "organization" && s["writable"]!.GetValue<bool>()).ShouldBe(6);
        switches.OfType<JsonObject>().ShouldContain(static s => s["scope"]!.GetValue<string>() == "repository" && !s["writable"]!.GetValue<bool>() && s["exists"]!.GetValue<bool>());

        using HttpResponseMessage toggleResp = await client.PostAsJsonAsync("/api/kill-switches", new
        {
            org = scenario.Organization,
            name = "AUTOMATION_LANES_ENABLED",
            value = false,
        }, ct);
        toggleResp.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonObject sideEffects = (await client.GetFromJsonAsync<JsonObject>("/api/__sandbox/side-effects", ct))!;
        sideEffects["sideEffects"]!.AsArray().OfType<JsonObject>().ShouldContain(static e =>
            e["kind"]!.GetValue<string>() == "gh.variable.set"
            && e["target"]!.GetValue<string>() == "sandbox-org/AUTOMATION_LANES_ENABLED");

        using HttpResponseMessage inject429 = await client.PostAsJsonAsync("/api/__sandbox/scenario", new
        {
            inject429 = true,
            rateLimitTarget = "usage",
            injectUsageAlert = new { email = "burn-one@sandbox.test", window = "weekly_all", percent = 94.0 },
        }, ct);
        inject429.StatusCode.ShouldBe(HttpStatusCode.OK);
        runtime.Faults.UsageRateLimited.ShouldBeTrue();

        using HttpResponseMessage resetResp = await client.PostAsJsonAsync("/api/__sandbox/scenario", new { reset = true }, ct);
        resetResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        runtime.Faults.UsageRateLimited.ShouldBeFalse();
        runtime.GetSideEffects().Count.ShouldBe(0);
    }
}
