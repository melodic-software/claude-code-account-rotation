using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

public sealed partial class ApiKeyAutoRotationTests
{
    private const string CatalogContentsPath = "repos/octo/lanes/contents/lane-funding.json";

    private static readonly CiRole _reviews = new("REVIEWS", CiSecretScope.Organization, "octo");

    private static JsonObject CatalogFileJson(string json) => new()
    {
        ["type"] = "file",
        ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)),
        ["encoding"] = "base64",
    };

    private static AppFactory BuildFailClosedFactory(
        ScriptedReader reader,
        ScriptedSecretWriter secretWriter,
        ScriptedVariableWriter variableWriter,
        MemorySecretStore secretStore,
        TestClock clock)
    {
        AppFactory factory = new();
        factory.EditConfiguration(config =>
        {
            config["laneRepositories"] = new JsonArray("octo/lanes");
            config["tokenOnlyRolePrefixes"] = null;
            config["apiKeyAutoRotation"] = new JsonObject
            {
                ["enabled"] = true,
                ["pollIntervalMinutes"] = 15,
            };
        });
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ICiSecretWriter>(secretWriter));
            services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(variableWriter));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(secretStore));
            services.Replace(ServiceDescriptor.Singleton<ApiKeyAutoRotationDelay>(static (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));
        };
        return factory;
    }

    [Fact]
    public async Task UnconfiguredInstallFailsClosedOnKeyingAndNeverPushesKeys()
    {
        ScriptedReader reader = new();
        ScriptedSecretWriter secretWriter = new();
        ScriptedVariableWriter variableWriter = new();
        MemorySecretStore secretStore = new();
        TestClock clock = new(new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero));
        await using AppFactory factory = BuildFailClosedFactory(reader, secretWriter, variableWriter, secretStore, clock);
        await factory.MakeLiveAsync("live@example.com", Token);

        LaneCatalogStore catalogStore = factory.Services.GetRequiredService<LaneCatalogStore>();
        catalogStore.IsKeyedNow(_reviews).ShouldBeFalse();
        catalogStore.IsKeyedNow(_automations).ShouldBeFalse();
        catalogStore.IsKeyedNow(_prVerify).ShouldBeFalse();

        DateTimeOffset now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await SeedAsync(
            factory,
            secretStore,
            clock,
            Funded("holder@example.com", resetDay: 15, exhaustedAt: now.AddMinutes(-10))
                .ClaimingToken(_reviews, today, now.AddHours(-2))
                .ClaimingKey(_automations, today, now.AddHours(-2)),
            Funded("spare@example.com", resetDay: 20));
        reader.OnGet[MeteredPath] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson(Metered, "true"));

        ApiKeyAutoRotationPassResult result = await factory.Services.GetRequiredService<ApiKeyAutoRotator>().RunPassAsync(Token);

        result.RolesRotated.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARosterDamagedDuringThePassNeverTurnsTheMeteredKeysOff()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) =
            await StartAsync();
        await using AppFactory host = factory;
        DateTimeOffset now = clock.GetUtcNow();
        await SeedAsync(
            factory,
            secretStore,
            clock,
            Funded("holder@example.com", resetDay: 15, exhaustedAt: now.AddMinutes(-10))
                .ClaimingKey(_automations, DateOnly.FromDateTime(now.UtcDateTime), now.AddHours(-2)),
            Funded("spare@example.com", resetDay: 20));
        string rosterPath = Path.Combine(factory.AppData, RosterFile.FileName);
        reader.OnGet[MeteredPath] = () =>
        {
            File.WriteAllText(rosterPath, File.ReadAllText(rosterPath).Replace("spare@example.com", "spare.example.com", StringComparison.Ordinal));
            return Result<JsonNode, GhApiFailure>.Success(VariableJson(Metered, "true"));
        };

        Exception? refused = await Record.ExceptionAsync(() => factory.Services.GetRequiredService<ApiKeyAutoRotator>().RunPassAsync(Token));

        variableWriter.Writes.ShouldBeEmpty();
        secretWriter.Writes.ShouldBeEmpty();
        refused.ShouldBeAssignableTo<IOException>();
    }

    [Fact]
    public async Task ReenableRefusesToOpenGateWhenExhaustedHolderWasRemovedAfterAutoDisable()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) =
            await StartAsync(withCatalog: true);
        await using AppFactory host = factory;

        const string catalogJson = """
            {
              "version": 1,
              "org": "octo",
              "roles": [
                {
                  "id": "automations",
                  "secretPrefix": "AUTOMATIONS",
                  "tokenSecret": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
                  "keySecret": "AUTOMATIONS_CLAUDE_API_KEY",
                  "keyed": true,
                  "category": "maintenance",
                  "lanes": []
                }
              ]
            }
            """;
        reader.OnGet[CatalogContentsPath] = () => Result<JsonNode, GhApiFailure>.Success(CatalogFileJson(catalogJson));
        reader.OnGet[MeteredPath] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson(Metered, "true"));

        DateTimeOffset now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await SeedAsync(
            factory,
            secretStore,
            clock,
            Funded("holder@example.com", resetDay: 15, exhaustedAt: now.AddMinutes(-10))
                .ClaimingToken(_automations, today, now.AddHours(-2))
                .ClaimingKey(_automations, today, now.AddHours(-2)));

        ApiKeyAutoRotator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotator>();
        ApiKeyAutoRotationPassResult disabledPass = await coordinator.RunPassAsync(Token);
        disabledPass.OrganizationsDisabled.ShouldBe(1);
        variableWriter.Writes.ShouldHaveSingleItem().Value.ShouldBe("false");

        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.Without(Email("holder@example.com")),
            Token);
        await SeedAsync(factory, secretStore, clock, Funded("spare@example.com", resetDay: 20));
        reader.OnGet[MeteredPath] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson(Metered, "false"));
        variableWriter.Writes.Clear();

        ApiKeyAutoRotationPassResult reenablePass = await coordinator.RunPassAsync(Token);

        reenablePass.OrganizationsReenabled.ShouldBe(0);
        reenablePass.RolesRotated.ShouldBe(0);
        reenablePass.Summary.ShouldContain("assigned manually");
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReenableNeverCreatesMissingOrgSecretsAndRotatesOnceSecretExists()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, _, MemorySecretStore secretStore, _, TestClock clock) =
            await StartAsync();
        await using AppFactory host = factory;

        DateTimeOffset now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await SeedAsync(
            factory,
            secretStore,
            clock,
            Funded("holder@example.com", resetDay: 15, exhaustedAt: now.AddMinutes(-10))
                .ClaimingToken(_automations, today, now.AddHours(-2))
                .ClaimingKey(_automations, today, now.AddHours(-2)),
            Funded("spare@example.com", resetDay: 20));
        await factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>().UpdateAsync(
            static snapshot => snapshot.WithAutoDisabled("octo"),
            Token);

        reader.OnGet[MeteredPath] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson(Metered, "false"));
        reader.OnGet[KeySecretPath] = () => Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("404 Not Found", RateLimited: false, Status: 404));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET", "2026-12-06T00:00:00Z"));

        ApiKeyAutoRotator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotator>();
        ApiKeyAutoRotationPassResult missingSecret = await coordinator.RunPassAsync(Token);

        missingSecret.RolesRotated.ShouldBe(0);
        missingSecret.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();

        reader.OnGet[KeySecretPath] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson());
        ApiKeyAutoRotationPassResult recovered = await coordinator.RunPassAsync(Token);

        recovered.RolesRotated.ShouldBe(1);
        recovered.OrganizationsReenabled.ShouldBe(1);
        secretWriter.Writes.Select(static s => s.Secret.Name).ShouldBe(["AUTOMATIONS_CLAUDE_API_KEY"]);
    }

    [Fact]
    public async Task KeyOnlyFailoverLoadsConfiguredLaneCatalogBeforeEvaluatingEligibility()
    {
        ScriptedReader reader = new();
        ScriptedSecretWriter secretWriter = new();
        ScriptedVariableWriter variableWriter = new();
        MemorySecretStore secretStore = new();
        TestClock clock = new(new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero));
        await using AppFactory factory = BuildFailClosedFactory(reader, secretWriter, variableWriter, secretStore, clock);
        factory.EditConfiguration(static config => config["laneCatalog"] = new JsonObject
        {
            ["repository"] = "octo/lanes",
            ["path"] = "lane-funding.json",
        });
        await factory.MakeLiveAsync("live@example.com", Token);

        const string catalogJson = """
            {
              "version": 1,
              "org": "octo",
              "roles": [
                {
                  "id": "automations",
                  "secretPrefix": "AUTOMATIONS",
                  "tokenSecret": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
                  "keySecret": "AUTOMATIONS_CLAUDE_API_KEY",
                  "keyed": true,
                  "category": "maintenance",
                  "lanes": []
                }
              ]
            }
            """;
        reader.OnGet[CatalogContentsPath] = () => Result<JsonNode, GhApiFailure>.Success(CatalogFileJson(catalogJson));
        reader.OnGet[MeteredPath] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson(Metered, "true"));
        reader.OnGet[KeySecretPath] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson());

        LaneCatalogStore catalogStore = factory.Services.GetRequiredService<LaneCatalogStore>();
        catalogStore.Snapshot.Catalog.ShouldBeNull();

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        await runtimeConfig.UpdateCiAutomationAsync(
            CiAutomationOptions.Default with
            {
                ApiKeyAutoRotationEnabled = true,
                OAuthCiAutoRotationEnabled = false,
                RotateThresholdPercent = 95,
                RequeueLimitFailedRuns = false,
            },
            Token);

        DateTimeOffset now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await SeedAsync(
            factory,
            secretStore,
            clock,
            Funded("holder@example.com", resetDay: 15)
                .ClaimingToken(_automations, today, now.AddHours(-2))
                .ClaimingKey(_automations, today, now.AddHours(-2)),
            Funded("spare@example.com", resetDay: 20));
        factory.Services.GetRequiredService<QuotaState>().RecordSnapshot(new UsageSnapshot(
            Email("spare@example.com"),
            now,
            QuotaSource.OnDemandRefresh,
            [
                new UsageLimit("session", LimitKind.Session, "5h", 10, "ok", now.AddHours(3), null, IsActive: true),
                new UsageLimit("weekly_all", LimitKind.WeeklyAll, "7d", 10, "ok", now.AddDays(3), null, IsActive: true),
            ],
            _extraOff));

        UsageSnapshot hittingThreshold = new(
            Email("holder@example.com"),
            now,
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "7d", 98, "critical", now.AddDays(2), null, IsActive: true)],
            _extraOff);

        SmartRotateResult? failover = await factory.Services.GetRequiredService<CiFailoverRunner>()
            .EvaluateAccountAsync(Email("holder@example.com"), hittingThreshold, Token);

        failover.ShouldNotBeNull();
        failover.RotatedCount.ShouldBe(1, failover.Refusal ?? string.Empty);
        secretWriter.Writes.Select(static s => s.Secret.Name).ShouldBe(["AUTOMATIONS_CLAUDE_API_KEY"]);
    }
}
