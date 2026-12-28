using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class AutomationSettingsTests
{
    private static readonly Uri _settings = new("/api/settings/automation", UriKind.Relative);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task NestedAndFlatPolicyPatchesRoundTripWithoutExposingWebhook()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();
        const string webhook = "https://hooks.example.test/private";
        var patch = new
        {
            ciAutomation = new
            {
                fiveHourThresholdPercent = 85,
                sevenDayThresholdPercent = 92,
                allowOverlapFallback = true,
                overlapMaxUsedPercent = 95,
                activeRefreshEnabled = true,
                statuslineFailoverEnabled = true,
                activeRefreshIntervalMinutes = 3,
                webhookUrl = webhook,
            },
            localAutomation = new
            {
                enabled = true,
                fiveHourThresholdPercent = 81,
                sevenDayThresholdPercent = 89,
                activeRefreshIntervalMinutes = 6,
                cooldownMinutes = 14,
                includeRemotePeers = false,
                allowMcpLocalSwitch = true,
                allowMcpPolicyUpdates = true,
            },
        };
        using HttpResponseMessage put = await client.PutAsJsonAsync(_settings, patch, Token);
        put.StatusCode.ShouldBe(HttpStatusCode.OK);
        string response = await put.Content.ReadAsStringAsync(Token);
        response.ShouldNotContain(webhook);
        JsonNode saved = JsonNode.Parse(response)!;
        saved["ciAutomation"]!["webhookConfigured"]!.GetValue<bool>().ShouldBeTrue();
        saved["fiveHourThresholdPercent"]!.GetValue<int>().ShouldBe(85);
        saved["ciAutomation"]!["sevenDayThresholdPercent"]!.GetValue<int>().ShouldBe(92);

        using HttpResponseMessage legacy = await client.PutAsJsonAsync(
            _settings,
            new { rotateThresholdPercent = 82, fiveHourThresholdPercent = (int?)null, localAutomation = new { cooldownMinutes = 15 } },
            Token);
        legacy.StatusCode.ShouldBe(HttpStatusCode.OK);
        string json = await client.GetStringAsync(_settings, Token);
        json.ShouldNotContain(webhook);
        JsonNode read = JsonNode.Parse(json)!;
        read["rotateThresholdPercent"]!.GetValue<int>().ShouldBe(82);
        read["ciAutomation"]!["fiveHourThresholdPercent"].ShouldBeNull();
        read["ciAutomation"]!["sevenDayThresholdPercent"]!.GetValue<int>().ShouldBe(92);
        read["localAutomation"]!["cooldownMinutes"]!.GetValue<int>().ShouldBe(15);
        read["localAutomation"]!["includeRemotePeers"]!.GetValue<bool>().ShouldBeFalse();
        read["localAutomation"]!["allowMcpLocalSwitch"]!.GetValue<bool>().ShouldBeTrue();

        ClaudeCodeAccountRotationConfiguration defaults = ConfigurationDefaults.ForUser(factory.AppData, factory.AppData, null);
        ClaudeCodeAccountRotationConfiguration reloaded = (await ConfigurationFile.LoadOrCreateAsync(factory.ConfigPath, defaults, Token)).Value;
        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        reloaded.EffectiveLocalAutomation.ShouldBe(runtime.LocalAutomation);
        reloaded.EffectiveCiAutomation.ShouldBe(runtime.CiAutomation);
        reloaded.EffectiveCiAutomation.EffectiveFiveHourThresholdPercent.ShouldBe(82);
        reloaded.EffectiveCiAutomation.WebhookEndpoint.ShouldBe(webhook);
        reloaded.EffectiveCiAutomation.AllowOverlapFallback.ShouldBeTrue();
        reloaded.EffectiveCiAutomation.ActiveRefreshEnabled.ShouldBeTrue();
        saved["ciAutomation"]!["statuslineFailoverEnabled"]!.GetValue<bool>().ShouldBeTrue();
        reloaded.EffectiveCiAutomation.ActiveRefreshIntervalMinutes.ShouldBe(3);
        reloaded.EffectiveLocalAutomation.ActiveRefreshIntervalMinutes.ShouldBe(6);
        reloaded.EffectiveLocalAutomation.Enabled.ShouldBeTrue();
    }

    [Theory]
    [InlineData("""{"ciAutomation":{"activeRefreshIntervalMinutes":1},"localAutomation":{"enabled":true}}""")]
    [InlineData("""{"ciAutomation":{"allowOverlapFallback":true},"localAutomation":{"fiveHourThresholdPercent":100}}""")]
    [InlineData("""{"localAutomation":{"enabled":"true"}}""")]
    [InlineData("""{"localAutomation":false}""")]
    [InlineData("""{"sevenDayThresholdPercent":101}""")]
    [InlineData("""{"overlapMaxUsedPercent":100}""")]
    public async Task InvalidPatchesLeaveBothPoliciesUntouched(string json)
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();
        string before = await File.ReadAllTextAsync(factory.ConfigPath, Token);
        using HttpResponseMessage response = await client.PutAsJsonAsync(_settings, JsonNode.Parse(json), Token);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await File.ReadAllTextAsync(factory.ConfigPath, Token)).ShouldBe(before);
        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        runtime.CiAutomation.AllowOverlapFallback.ShouldBeFalse();
        runtime.LocalAutomation.Enabled.ShouldBeFalse();
    }

    [Fact]
    public async Task McpCannotEnablePolicyWritesUntilOperatorOptsIn()
    {
        await using var factory = new AppFactory();
        using HttpClient mcp = factory.CreateMutatingClient();
        mcp.DefaultRequestHeaders.Add(AppHeaders.McpClientHeaderName, AppHeaders.McpClientHeaderValue);
        var optIn = new { localAutomation = new { allowMcpPolicyUpdates = true } };
        using HttpResponseMessage denied = await mcp.PutAsJsonAsync(_settings, optIn, Token);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        JsonNode refusal = JsonNode.Parse(await denied.Content.ReadAsStringAsync(Token))!;
        refusal["refusal"]!.GetValue<string>().ShouldBe("McpPolicyUpdatesDisabled");
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage allowed = await client.PutAsJsonAsync(_settings, optIn, Token);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
        var tuning = new
        {
            fiveHourThresholdPercent = 83,
            ciAutomation = new { activeRefreshIntervalMinutes = 7, sevenDayThresholdPercent = (int?)null },
            localAutomation = new { cooldownMinutes = 9, sevenDayThresholdPercent = 90 },
        };
        using HttpResponseMessage write = await mcp.PutAsJsonAsync(_settings, tuning, Token);
        write.StatusCode.ShouldBe(HttpStatusCode.OK);
        AutomationSettings settings = factory.Services.GetRequiredService<FleetRuntimeConfig>().Automation;
        settings.Ci.FiveHourThresholdPercent.ShouldBe(83);
        settings.Ci.ActiveRefreshIntervalMinutes.ShouldBe(7);
        settings.Local.CooldownMinutes.ShouldBe(9);
        settings.Local.SevenDayThresholdPercent.ShouldBe(90);
    }

    [Theory]
    [InlineData("localAutomation", "enabled")]
    [InlineData("localAutomation", "allowMcpLocalSwitch")]
    [InlineData("localAutomation", "allowMcpPolicyUpdates")]
    [InlineData("localAutomation", "includeRemotePeers")]
    [InlineData("ciAutomation", "allowMcpSmartRotate")]
    [InlineData("ciAutomation", "allowOverlapFallback")]
    [InlineData("ciAutomation", "apiKeyAutoRotationEnabled")]
    [InlineData("ciAutomation", "oauthCiAutoRotationEnabled")]
    [InlineData("ciAutomation", "activeRefreshEnabled")]
    [InlineData("ciAutomation", "statuslineFailoverEnabled")]
    [InlineData("ciAutomation", "avoidLocalLiveHolders")]
    [InlineData("ciAutomation", "requeueLimitFailedRuns")]
    [InlineData("ciAutomation", "webhookUrl")]
    [InlineData(null, "allowMcpSmartRotate")]
    [InlineData(null, "apiKeyAutoRotationEnabled")]
    [InlineData(null, "allowMcpFutureGrant")]
    public async Task McpPolicyGrantRejectsEntirePatchOutsideNumericTuning(string? section, string field)
    {
        await using var factory = new AppFactory();
        factory.EditConfiguration(config => config["localAutomation"] = new JsonObject { ["allowMcpPolicyUpdates"] = true });
        using HttpClient mcp = factory.CreateMutatingClient();
        mcp.DefaultRequestHeaders.Add(AppHeaders.McpClientHeaderName, AppHeaders.McpClientHeaderValue);
        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        AutomationSettings before = runtime.Automation;
        string file = await File.ReadAllTextAsync(factory.ConfigPath, Token);
        JsonObject patch = new() { ["rotateThresholdPercent"] = 83 };
        JsonObject fields = section is null ? patch : new JsonObject();
        if (section is not null)
        {
            patch[section] = fields;
        }

        fields[field] = field == "webhookUrl" ? null : field is not ("allowMcpPolicyUpdates" or "avoidLocalLiveHolders" or "requeueLimitFailedRuns");
        using HttpResponseMessage response = await mcp.PutAsJsonAsync(_settings, patch, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        runtime.Automation.ShouldBe(before);
        (await File.ReadAllTextAsync(factory.ConfigPath, Token)).ShouldBe(file);
        factory.Services.GetRequiredService<DiagnosticsRingBuffer>().Snapshot().ShouldContain(entry =>
            entry.Category == "AutomationEndpoints" && entry.StatusCode == 403 && entry.Refusal != null);
    }
}
