using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

public sealed partial class ApiKeyAutoRotationTests
{
    private const string UnheldKeySecretPath = "orgs/octo/actions/secrets/PR_VERIFY_CLAUDE_API_KEY";

    private static readonly CiRole _reviews = new("REVIEWS", CiSecretScope.Organization, "octo");

    [Fact]
    public async Task UnconfiguredInstallFailsClosedOnKeyingAndNeverPushesKeys()
    {
        AppFactory factory = new();
        factory.EditConfiguration(static config =>
        {
            config["laneRepositories"] = new JsonArray("octo/lanes");
            config["tokenOnlyRolePrefixes"] = null;
            config["apiKeyAutoRotation"] = new JsonObject
            {
                ["enabled"] = true,
                ["pollIntervalMinutes"] = 15,
            };
        });
        ScriptedReader reader = new();
        ScriptedSecretWriter secretWriter = new();
        ScriptedVariableWriter variableWriter = new();
        MemorySecretStore secretStore = new();
        TestClock clock = new(new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero));
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ICiSecretWriter>(secretWriter));
            services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(variableWriter));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(secretStore));
            services.Replace(ServiceDescriptor.Singleton<ApiKeyAutoRotationDelay>(static (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));
        };
        await using AppFactory host = factory;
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

        ApiKeyAutoRotationPassResult result = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        result.RolesRotated.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReenableSkipsRolesWithoutARecordedKeyHolderAndNeverCreatesMissingOrgSecrets()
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
                .ClaimingKey(_automations, today, now.AddHours(-2))
                .ClaimingToken(_prVerify, today, now.AddHours(-2)),
            Funded("spare@example.com", resetDay: 20));
        await factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>().UpdateAsync(
            static snapshot => snapshot.WithAutoDisabled("octo"),
            Token);

        reader.OnGet[MeteredPath] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson(Metered, "false"));
        reader.OnGet[KeySecretPath] = () => Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("404 Not Found", RateLimited: false, Status: 404));
        reader.OnGet[UnheldKeySecretPath] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson());
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET", "2026-12-06T00:00:00Z"));

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult missingSecret = await coordinator.RunPassAsync(Token);

        missingSecret.RolesRotated.ShouldBe(0);
        missingSecret.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        reader.RequestedPaths.ShouldNotContain(UnheldKeySecretPath);

        reader.OnGet[KeySecretPath] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson());
        ApiKeyAutoRotationPassResult recovered = await coordinator.RunPassAsync(Token);

        recovered.RolesRotated.ShouldBe(1);
        recovered.OrganizationsReenabled.ShouldBe(1);
        secretWriter.Writes.Select(static s => s.Secret.Name).ShouldBe(["AUTOMATIONS_CLAUDE_API_KEY"]);
    }
}
