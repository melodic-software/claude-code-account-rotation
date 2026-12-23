using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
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

public sealed class ApiKeyAutoRotationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly CiRole _prVerify = new("PR_VERIFY", CiSecretScope.Organization, "octo");
    private static readonly CiRole _automations = new("AUTOMATIONS", CiSecretScope.Organization, "octo");
    private static readonly ExtraUsageState _extraOff = new(IsEnabled: false, "disabled_by_user", SpendLimitReached: false);
    private static readonly ExtraUsageState _extraOn = new(IsEnabled: true, null, SpendLimitReached: false);

    private static AccountEmail Email(string address) => AccountEmail.Parse(address).Value;

    private static JsonObject VariableJson(string name, string value, string visibility = "all") => new()
    {
        ["name"] = name,
        ["value"] = value,
        ["visibility"] = visibility,
    };

    private static JsonObject SecretAccessJson(string visibility = "all") => new()
    {
        ["visibility"] = visibility,
    };

    private static JsonObject ArtifactsJson(params (string Name, string CreatedAt, long RunId, long RepoId, long HeadRepoId, bool Expired)[] items)
    {
        JsonArray list = [];
        foreach ((string name, string createdAt, long runId, long repoId, long headRepoId, bool expired) in items)
        {
            list.Add(new JsonObject
            {
                ["name"] = name,
                ["expired"] = expired,
                ["created_at"] = createdAt,
                ["workflow_run"] = new JsonObject
                {
                    ["id"] = runId,
                    ["repository_id"] = repoId,
                    ["head_repository_id"] = headRepoId,
                },
            });
        }

        return new JsonObject { ["artifacts"] = list };
    }

    private static async Task<(AppFactory Factory, ScriptedReader Reader, ScriptedSecretWriter SecretWriter, ScriptedVariableWriter VariableWriter, MemorySecretStore SecretStore, RecordingDesktopNotifier Notifier, TestClock Clock)> StartAsync(
        bool enabled = true,
        int pollMinutes = 15,
        string[]? laneRepositories = null,
        bool withCatalog = false)
    {
        AppFactory factory = new();
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        config["laneRepositories"] = new JsonArray([.. (laneRepositories ?? ["octo/lanes"]).Select(static repo => (JsonNode)repo)]);
        config["apiKeyAutoRotation"] = new JsonObject
        {
            ["enabled"] = enabled,
            ["pollIntervalMinutes"] = pollMinutes,
        };
        if (withCatalog)
        {
            config["laneCatalog"] = new JsonObject { ["repository"] = "octo/lanes", ["path"] = "lane-funding.json" };
        }

        await File.WriteAllTextAsync(factory.ConfigPath, config.ToJsonString(), Token);

        ScriptedReader reader = new();
        ScriptedSecretWriter secretWriter = new();
        ScriptedVariableWriter variableWriter = new();
        MemorySecretStore secretStore = new();
        RecordingDesktopNotifier notifier = new();
        TestClock clock = new(new DateTimeOffset(2026, 12, 6, 15, 0, 0, TimeSpan.Zero));

        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ICiSecretWriter>(secretWriter));
            services.Replace(ServiceDescriptor.Singleton<IGhVariableWriter>(variableWriter));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(secretStore));
            services.Replace(ServiceDescriptor.Singleton<IDesktopNotifier>(notifier));
            services.Replace(ServiceDescriptor.Singleton<ApiKeyAutoRotationDelay>(static (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct)));
        };

        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-live", Token);
        await factory.WriteStateFileAsync("live@example.com", Token);
        factory.Cli.Email = "live@example.com";
        return (factory, reader, secretWriter, variableWriter, secretStore, notifier, clock);
    }

    private static void RecordExtraUsage(AppFactory factory, string email, ExtraUsageState extra, DateTimeOffset at)
    {
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordObservation(new UsageSnapshot(Email(email), at, QuotaSource.OnDemandRefresh, [], extra));
    }

    [Fact]
    public async Task ListRepositoryCreditStopArtifactsFiltersExpiredAndForkRuns()
    {
        ScriptedReader reader = new();
        reader.OnGet["repos/octo/lanes/actions/artifacts?name=key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY&per_page=100"] =
            () => Result<JsonNode, GhApiFailure>.Success(ArtifactsJson(
                ("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T14:00:00Z", 101, 55, 99, false),
                ("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T13:00:00Z", 102, 55, 55, true),
                ("key-credit-stop-OTHER", "2026-12-06T14:30:00Z", 103, 55, 55, false),
                ("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T14:20:00Z", 104, 55, 55, false),
                ("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T13:45:00Z", 105, 55, 55, false)));

        Result<IReadOnlyList<CreditStopArtifact>, GhApiFailure> found =
            await reader.ListRepositoryCreditStopArtifactsAsync("octo/lanes", "AUTOMATIONS_CLAUDE_API_KEY", Token);

        found.IsSuccess.ShouldBeTrue();
        found.Value.Select(static artifact => artifact.RunId).ShouldBe([105, 104]);
    }

    [Fact]
    public async Task FullLifecycleRotatesExhaustedAccountDisablesOnZeroPoolAndReenablesOnReset()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, RecordingDesktopNotifier notifier, TestClock clock) = await StartAsync();
        await using AppFactory _ = factory;

        AccountEmail holder = Email("holder@example.com");
        AccountEmail spare = Email("spare@example.com");
        AccountEmail unsafeAccount = Email("unsafe@example.com");

        DateTimeOffset keySetAt = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster
                .With(new RosterEntry(holder)
                {
                    ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                    CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                    ApiCreditResetDay = 8,
                }.ClaimingKey(_automations, new DateOnly(2026, 12, 4), keySetAt)
                 .ClaimingKey(_prVerify, new DateOnly(2026, 12, 4), keySetAt))
                .With(new RosterEntry(spare)
                {
                    ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                    CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                    ApiCreditResetDay = 12,
                })
                .With(new RosterEntry(unsafeAccount)
                {
                    ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                    CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                    ApiCreditResetDay = 7,
                }),
            Token);

        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        secretStore.Set(SecretKind.ConsoleApiKey, spare, "sk-ant-spare");
        secretStore.Set(SecretKind.ConsoleApiKey, unsafeAccount, "sk-ant-unsafe");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());
        RecordExtraUsage(factory, spare.Value, _extraOff, clock.GetUtcNow());
        RecordExtraUsage(factory, unsafeAccount.Value, _extraOn, clock.GetUtcNow());

        string meteredEnabledValue = "true";
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabledValue));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        reader.OnGet["orgs/octo/actions/secrets/AUTOMATIONS_CLAUDE_API_KEY"] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        reader.OnGet["orgs/octo/actions/secrets/PR_VERIFY_CLAUDE_API_KEY"] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        reader.OnGet["repos/octo/lanes/actions/artifacts?name=key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY&per_page=100"] =
            () => Result<JsonNode, GhApiFailure>.Success(ArtifactsJson(
                ("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T14:30:00Z", 501, 42, 42, false)));
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "METERED_API_KEYS_ENABLED")
            {
                meteredEnabledValue = value;
            }
        };

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass1 = await coordinator.RunPassAsync(Token);
        pass1.AccountsExhausted.ShouldBe(1);
        pass1.RolesRotated.ShouldBe(2);
        secretWriter.Writes.Count.ShouldBe(2);
        secretWriter.Writes.Select(static write => write.Secret.Name).ShouldBe(["AUTOMATIONS_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_API_KEY"]);
        secretWriter.Writes.ShouldAllBe(static write => write.Value == "sk-ant-spare");
        meteredEnabledValue.ShouldBe("true");

        Roster afterPass1 = await rosterFile.ReadAsync(Token);
        afterPass1.Find(holder)!.ApiCreditExhaustedAt.ShouldBe(new DateTimeOffset(2026, 12, 6, 14, 30, 0, TimeSpan.Zero));
        afterPass1.Find(spare)!.CiRoles.Any(r => r.Role.Equals(_automations) && r.HasKey).ShouldBeTrue();
        afterPass1.Find(spare)!.CiRoles.Any(r => r.Role.Equals(_prVerify) && r.HasKey).ShouldBeTrue();
        (await rosterFile.History.ReadAsync(since: null, Token)).ShouldContain(entry => entry.Via == LaneVia.AutoRotate && entry.Account == spare.Value);

        clock.Advance(TimeSpan.FromHours(1));
        reader.OnGet["repos/octo/lanes/actions/artifacts?name=key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY&per_page=100"] =
            () => Result<JsonNode, GhApiFailure>.Success(ArtifactsJson(
                ("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T15:45:00Z", 502, 42, 42, false)));

        ApiKeyAutoRotationPassResult pass2 = await coordinator.RunPassAsync(Token);
        pass2.AccountsExhausted.ShouldBe(1);
        pass2.RolesRotated.ShouldBe(0);
        pass2.OrganizationsDisabled.ShouldBe(1);
        meteredEnabledValue.ShouldBe("false");
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();

        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult pass3 = await coordinator.RunPassAsync(Token);
        pass3.AccountsCleared.ShouldBe(1);
        pass3.RolesRotated.ShouldBe(2);
        pass3.OrganizationsReenabled.ShouldBe(1);
        meteredEnabledValue.ShouldBe("true");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        secretWriter.Writes[^1].Value.ShouldBe("sk-ant-holder");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("KEY_CREDIT_RESET_AT", "2026-12-09T00:01:00Z"));
        notifier.Shown.Count.ShouldBeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task ManualDisableIsNeverOverriddenByAutoRotation()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail spare = Email("spare@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(spare)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 10,
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, spare, "sk-ant-spare");
        RecordExtraUsage(factory, spare.Value, _extraOff, clock.GetUtcNow());

        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", "false"));

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task CheckEndpointRefusesWhenDisabledAndRosterPatchUpdatesResetDayAndExhaustion()
    {
        (AppFactory factory, _, _, _, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync(enabled: false);
        await using AppFactory app = factory;
        using HttpClient client = factory.CreateMutatingClient();

        AccountEmail account = Email("a@example.com");
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(account)),
            Token);
        RecordExtraUsage(factory, account.Value, _extraOff, clock.GetUtcNow());

        using HttpResponseMessage check = await client.PostAsync(new Uri("/api/key-credit/check", UriKind.Relative), content: null, Token);
        check.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        using HttpResponseMessage badDay = await client.PatchAsJsonAsync(new Uri("/api/accounts/a@example.com", UriKind.Relative), new { apiCreditResetDay = 32 }, Token);
        badDay.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpResponseMessage patched = await client.PatchAsJsonAsync(
            new Uri("/api/accounts/a@example.com", UriKind.Relative),
            new { apiCreditResetDay = 14, apiCreditExhausted = true },
            Token);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject view = (await patched.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        view["apiCreditResetDay"]!.GetValue<int>().ShouldBe(14);
        view["apiCreditExhausted"]!.GetValue<bool>().ShouldBeTrue();

        using HttpResponseMessage savedKey = await client.PutAsJsonAsync(
            new Uri("/api/accounts/a@example.com/api-key", UriKind.Relative),
            new { key = "sk-ant-api03-test", costSettings = new { autoReload = "off", extraUsage = "off" } },
            Token);
        savedKey.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject stored = (await savedKey.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        stored["roster"]!["costSettingsConfirmedOn"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
        secretStore.Stored.ContainsKey((SecretKind.ConsoleApiKey, account)).ShouldBeTrue();
    }

    [Fact]
    public void ConfigurationValidatorRejectsOutOfRangePollInterval()
    {
        string root = Path.Combine(Path.GetTempPath(), "ccar-val-" + Guid.NewGuid().ToString("N"));
        ClaudeCodeAccountRotationConfiguration bad = new(
            Path.Combine(root, "live"),
            Path.Combine(root, "state.json"),
            Path.Combine(root, "profiles"),
            Path.Combine(root, "appdata"),
            Path.Combine(root, "tee.json"),
            48211,
            TimeSpan.FromSeconds(10),
            ClaudeExecutable: null,
            "claude-code-account-rotation",
            new Dictionary<string, string>(),
            ApiKeyAutoRotation: new ApiKeyAutoRotationConfiguration(Enabled: true, PollIntervalMinutes: 2));

        Result<Unit, string> result = ConfigurationValidator.Validate(bad, root, static _ => "/", static _ => null);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldContain("pollIntervalMinutes");
    }

    [Fact]
    public async Task ReenableStopsImmediatelyWhenKeyCreditResetStampHitsRateLimit()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 5,
                ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero),
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());

        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await stateFile.UpdateAsync(
            snapshot => snapshot.WithAutoDisabled("octo"),
            Token);

        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", "false"));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] =
            () => Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, 403));

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.RateLimited.ShouldBeTrue();
        pass.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();
    }

    [Fact]
    public async Task DisablePersistsOwnershipBeforeRemoteWriteAndRollsBackOnFailure()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 20,
                ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        bool persistedBeforeRemoteWrite = false;
        variableWriter.NextResult = Result<Unit, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 500", RateLimited: false, 500));
        variableWriter.OnSet = (_, _, _, _) => persistedBeforeRemoteWrite = coordinator.State.IsAutoDisabled("octo");

        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", "true"));

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        persistedBeforeRemoteWrite.ShouldBeTrue();
        pass.OrganizationsDisabled.ShouldBe(0);
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
    }

    [Fact]
    public async Task APassSkipsWhenAStaleCatalogCannotBeReReadEvenThoughAnOlderOneIsHeld()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync(withCatalog: true);
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 20,
                ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", "true"));
        const string catalogPath = "repos/octo/lanes/contents/lane-funding.json";
        reader.OnGet[catalogPath] = () => Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["type"] = "file",
            ["encoding"] = "base64",
            ["content"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""
                { "version": 1, "org": "octo", "roles": [
                  { "id": "automations", "secretPrefix": "AUTOMATIONS", "tokenSecret": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "keySecret": "AUTOMATIONS_CLAUDE_API_KEY",
                    "keyed": true, "category": "maintenance", "lanes": [ { "id": "judge", "workflow": "j.yml", "launcher": "run-claude-cli", "currentSecrets": [] } ] } ] }
                """)),
        });
        LaneCatalogStore catalog = factory.Services.GetRequiredService<LaneCatalogStore>();
        (await catalog.RefreshAsync(Token)).IsSuccess.ShouldBeTrue();
        clock.Advance(TimeSpan.FromMinutes(11));
        reader.OnGet[catalogPath] = () => Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 502", RateLimited: false, 502));

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.Summary.ShouldBe("Skipped: lane catalog unreadable.");
        pass.Error.ShouldNotBeNull().ShouldContain("HTTP 502");
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task CanonicalCostGateReadsAndWritesOnlyMeteredApiKeysEnabled()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 8,
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 4), new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());

        string meteredEnabled = "true";
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabled));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        reader.OnGet["orgs/octo/actions/secrets/AUTOMATIONS_CLAUDE_API_KEY"] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        reader.OnGet["repos/octo/lanes/actions/artifacts?name=key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY&per_page=100"] =
            () => Result<JsonNode, GhApiFailure>.Success(ArtifactsJson(("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T14:30:00Z", 701, 42, 42, false)));
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "METERED_API_KEYS_ENABLED")
            {
                meteredEnabled = value;
            }
        };

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult exhaustedPass = await coordinator.RunPassAsync(Token);

        exhaustedPass.OrganizationsDisabled.ShouldBe(1);
        exhaustedPass.Error.ShouldBeNull();
        meteredEnabled.ShouldBe("false");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldBe([("METERED_API_KEYS_ENABLED", "false")]);

        variableWriter.Writes.Clear();
        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult resetPass = await coordinator.RunPassAsync(Token);

        resetPass.OrganizationsReenabled.ShouldBe(1);
        resetPass.Error.ShouldBeNull();
        meteredEnabled.ShouldBe("true");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("METERED_API_KEYS_ENABLED", "true"));
        variableWriter.Writes.ShouldAllBe(static write => write.Name == "METERED_API_KEYS_ENABLED" || write.Name == "KEY_CREDIT_RESET_AT");
        reader.RequestedPaths.ShouldContain("orgs/octo/actions/variables/METERED_API_KEYS_ENABLED");
        reader.RequestedPaths
            .Where(static path => path.Contains("/actions/variables/", StringComparison.Ordinal))
            .ShouldAllBe(static path => path.EndsWith("/METERED_API_KEYS_ENABLED", StringComparison.Ordinal) || path.EndsWith("/KEY_CREDIT_RESET_AT", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("TRUE")]
    public async Task UnsetOrStoppedCostGateStatesFailClosedWithoutRotatingKeys(string? meteredEnabled)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        AccountEmail spare = Email("spare@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster
                .With(new RosterEntry(holder)
                {
                    ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                    CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                    ApiCreditResetDay = 20,
                    ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
                }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)))
                .With(new RosterEntry(spare)
                {
                    ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                    CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                    ApiCreditResetDay = 21,
                }),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        secretStore.Set(SecretKind.ConsoleApiKey, spare, "sk-ant-spare");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());
        RecordExtraUsage(factory, spare.Value, _extraOff, clock.GetUtcNow());

        if (meteredEnabled is not null)
        {
            reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabled));
        }

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.RolesRotated.ShouldBe(0);
        pass.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        if (meteredEnabled is null)
        {
            pass.Summary.ShouldContain("METERED_API_KEYS_ENABLED is unset (fail-closed)");
        }
    }

    [Fact]
    public async Task OperatorReenableViaKillSwitchesClearsAutoDisabledState()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 8,
                ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());

        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await stateFile.UpdateAsync(
            snapshot => snapshot.WithAutoDisabled("octo"),
            Token);

        string meteredEnabled = "false";
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabled));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "METERED_API_KEYS_ENABLED")
            {
                meteredEnabled = value;
            }
        };

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage toggle = await client.PostAsJsonAsync(
            new Uri("/api/kill-switches", UriKind.Relative),
            new { org = "octo", name = "METERED_API_KEYS_ENABLED", value = "true" },
            Token);
        toggle.StatusCode.ShouldBe(HttpStatusCode.OK);
        meteredEnabled.ShouldBe("true");

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();

        variableWriter.Writes.Clear();
        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult resetPass = await coordinator.RunPassAsync(Token);

        resetPass.OrganizationsReenabled.ShouldBe(0);
        variableWriter.Writes.ShouldNotContain(static write => write.Name == "METERED_API_KEYS_ENABLED");
    }

    [Fact]
    public async Task ReenableFailureRetriesOnNextPassWithoutDisablingFirst()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 5,
                ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero),
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());

        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await stateFile.UpdateAsync(
            snapshot => snapshot.WithAutoDisabled("octo"),
            Token);

        string meteredEnabled = "false";
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabled));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        variableWriter.FailNames.Add("METERED_API_KEYS_ENABLED");
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "METERED_API_KEYS_ENABLED")
            {
                meteredEnabled = value;
            }
        };

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass1 = await coordinator.RunPassAsync(Token);

        pass1.OrganizationsReenabled.ShouldBe(0);
        meteredEnabled.ShouldBe("false");
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();

        variableWriter.FailNames.Clear();
        variableWriter.Writes.Clear();
        ApiKeyAutoRotationPassResult pass2 = await coordinator.RunPassAsync(Token);

        pass2.OrganizationsDisabled.ShouldBe(0);
        pass2.OrganizationsReenabled.ShouldBe(1);
        pass2.Error.ShouldBeNull();
        meteredEnabled.ShouldBe("true");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("METERED_API_KEYS_ENABLED", "true"));
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
    }

    [Fact]
    public async Task UnsetCostGateVariableClearsStaleAutoDisabledStateWithoutError()
    {
        (AppFactory factory, _, _, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 5,
                ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero),
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());

        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await stateFile.UpdateAsync(
            snapshot => snapshot.WithAutoDisabled("octo"),
            Token);

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.Error.ShouldBeNull();
        pass.OrganizationsReenabled.ShouldBe(0);
        pass.Summary.ShouldContain("METERED_API_KEYS_ENABLED is unset (fail-closed)");
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
    }

    [Fact]
    public async Task DisableAbortsRemoteWriteWhenStatePersistenceFails()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 20,
                ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());

        Directory.CreateDirectory(factory.AppData);
        string stateDirectory = Path.Combine(factory.AppData, "state");
        if (Directory.Exists(stateDirectory))
        {
            Directory.Delete(stateDirectory, recursive: true);
        }
        await File.WriteAllBytesAsync(stateDirectory, [], Token);
        try
        {
            reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", "true"));

            ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
            ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

            pass.OrganizationsDisabled.ShouldBe(0);
            pass.Error.ShouldNotBeNull().ShouldContain("could not persist auto-rotation state");
            variableWriter.Writes.ShouldBeEmpty();
        }
        finally
        {
            File.Delete(stateDirectory);
        }
    }

    [Fact]
    public async Task LegacyStateWithoutCanonicalCostGateDoesNotOverrideManualDisable()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, _, TestClock clock) = await StartAsync();
        await using AppFactory app = factory;

        string stateDirectory = Path.Combine(factory.AppData, "state");
        Directory.CreateDirectory(stateDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(stateDirectory, ApiKeyAutoRotationStateFile.FileName),
            """
            {
              "disabledOrganizations": ["octo"],
              "disabledVariables": {
                "octo": ["PRIOR_SWITCH"]
              }
            }
            """,
            Token);

        AccountEmail holder = Email("holder@example.com");
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(holder)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 5,
                ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero),
            }.ClaimingKey(_automations, new DateOnly(2026, 12, 1), new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero))),
            Token);
        secretStore.Set(SecretKind.ConsoleApiKey, holder, "sk-ant-holder");
        RecordExtraUsage(factory, holder.Value, _extraOff, clock.GetUtcNow());

        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", "false"));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        pass.OrganizationsReenabled.ShouldBe(0);
        variableWriter.Writes.ShouldNotContain(static write => write.Name == "METERED_API_KEYS_ENABLED");
    }

    [Fact]
    public async Task StateFileMigrationRetainsOnlyCanonicalCostGateOwnershipAndRoundTripsCanonicalFormat()
    {
        string root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        string stateDir = Path.Combine(root, "state");
        Directory.CreateDirectory(stateDir);
        string statePath = Path.Combine(stateDir, ApiKeyAutoRotationStateFile.FileName);
        SwitchOptions options = new(
            Path.Combine(root, "live"),
            Path.Combine(root, ".claude.json"),
            Path.Combine(root, "profiles"),
            root,
            TimeSpan.FromSeconds(2),
            MutationGateTimeout: TimeSpan.Zero);

        try
        {
            await File.WriteAllTextAsync(
                statePath,
                """
                {
                  "disabledOrganizations": ["octo", "Beta", "gamma", "delta"],
                  "disabledVariables": {
                    "octo": ["PRIOR_SWITCH"],
                    "beta": ["METERED_API_KEYS_ENABLED", "PRIOR_SWITCH"],
                    "gamma": []
                  }
                }
                """,
                Token);
            using (ApiKeyAutoRotationStateFile migrated = new(options))
            {
                migrated.Snapshot.IsAutoDisabled("octo").ShouldBeFalse();
                migrated.Snapshot.IsAutoDisabled("Beta").ShouldBeTrue();
                migrated.Snapshot.IsAutoDisabled("gamma").ShouldBeFalse();
                migrated.Snapshot.IsAutoDisabled("delta").ShouldBeFalse();

                await migrated.UpdateAsync(static snapshot => snapshot.WithAutoDisabled("octo"), Token);
            }

            JsonObject written = JsonNode.Parse(await File.ReadAllTextAsync(statePath, Token))!.AsObject();
            written["costGate"]?.GetValue<string>().ShouldBe("METERED_API_KEYS_ENABLED");
            written.ContainsKey("disabledVariables").ShouldBeFalse();

            using (ApiKeyAutoRotationStateFile reloaded = new(options))
            {
                reloaded.Snapshot.IsAutoDisabled("octo").ShouldBeTrue();
                reloaded.Snapshot.IsAutoDisabled("Beta").ShouldBeTrue();
            }

            await File.WriteAllTextAsync(statePath, """{ "disabledOrganizations": ["octo"] }""", Token);
            using ApiKeyAutoRotationStateFile legacyUnversioned = new(options);
            legacyUnversioned.Snapshot.IsAutoDisabled("octo").ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private const string Metered = "METERED_API_KEYS_ENABLED";
    private const string MeteredPath = "orgs/octo/actions/variables/" + Metered;
    private const string KeySecretPath = "orgs/octo/actions/secrets/AUTOMATIONS_CLAUDE_API_KEY";
    private const string CreditStops = "repos/octo/lanes/actions/artifacts?name=key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY&per_page=100";

    /// <summary>One holder of the AUTOMATIONS key whose credit resets on the 8th, an optional spare, and the metered switch as a live store.</summary>
    private static async Task<(AppFactory Factory, ScriptedReader Reader, ScriptedSecretWriter SecretWriter, ScriptedVariableWriter VariableWriter, Dictionary<string, string> Switches, RecordingDesktopNotifier Notifier, TestClock Clock)> StartWithSwitchAsync(
        string metered,
        bool creditLeft,
        bool withSpare = false,
        bool disabledByTheTool = false,
        string? stateFile = null)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, RecordingDesktopNotifier notifier, TestClock clock) = await StartAsync();
        if (stateFile is not null)
        {
            string stateDirectory = Path.Combine(factory.AppData, "state");
            Directory.CreateDirectory(stateDirectory);
            await File.WriteAllTextAsync(Path.Combine(stateDirectory, ApiKeyAutoRotationStateFile.FileName), stateFile, Token);
        }

        AccountEmail holder = Email("holder@example.com");
        AccountEmail spare = Email("spare@example.com");
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster =>
            {
                Roster with = roster.With(new RosterEntry(holder)
                {
                    ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                    CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                    ApiCreditResetDay = 8,
                }.ClaimingKey(_automations, new DateOnly(2026, 12, 4), new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)));
                return withSpare
                    ? with.With(new RosterEntry(spare)
                    {
                        ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                        CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                        ApiCreditResetDay = 21,
                    })
                    : with;
            },
            Token);
        foreach (AccountEmail email in (AccountEmail[])[holder, spare])
        {
            secretStore.Set(SecretKind.ConsoleApiKey, email, "sk-ant-" + email.Value);
            RecordExtraUsage(factory, email.Value, _extraOff, clock.GetUtcNow());
        }

        if (disabledByTheTool)
        {
            await factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>().UpdateAsync(static snapshot => snapshot.WithAutoDisabled("octo"), Token);
        }

        Dictionary<string, string> switches = new(StringComparer.Ordinal) { [Metered] = metered };
        reader.OnGet[MeteredPath] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson(Metered, switches[Metered]));
        variableWriter.OnSet = (_, name, value, _) => switches[name] = value;
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = static () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        reader.OnGet[KeySecretPath] = static () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        reader.OnGet[CreditStops] = () => Result<JsonNode, GhApiFailure>.Success(creditLeft
            ? ArtifactsJson()
            : ArtifactsJson(("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T14:30:00Z", 801, 42, 42, false)));
        return (factory, reader, secretWriter, variableWriter, switches, notifier, clock);
    }

    private static Task<Roster> MarkHolderExhaustedAsync(AppFactory factory) =>
        factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            static roster => roster.With(roster.Find(Email("holder@example.com"))! with { ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 6, 14, 30, 0, TimeSpan.Zero) }),
            Token);

    /// <summary>Fails one read of the metered switch in each pass while <paramref name="failingRead"/> gives its number; call the result before each pass.</summary>
    private static Action FailMeteredRead(ScriptedReader reader, Func<int?> failingRead, bool rateLimited = false)
    {
        Func<Result<JsonNode, GhApiFailure>> read = reader.OnGet[MeteredPath];
        int reads = 0;
        reader.OnGet[MeteredPath] = () =>
        {
            if (++reads != failingRead())
            {
                return read();
            }

            GhApiFailure failure = rateLimited
                ? new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true)
                : new GhApiFailure("GitHub answered HTTP 500", RateLimited: false, 500);
            return Result<JsonNode, GhApiFailure>.Failure(failure);
        };
        return () => reads = 0;
    }

    private static async Task ShouldStayOffAfterTheResetAsync(
        ApiKeyAutoRotationCoordinator coordinator,
        ScriptedSecretWriter secretWriter,
        ScriptedVariableWriter variableWriter,
        TestClock clock)
    {
        variableWriter.Writes.Clear();
        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult resetPass = await coordinator.RunPassAsync(Token);

        resetPass.AccountsCleared.ShouldBe(1);
        resetPass.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("True")]
    [InlineData("False")]
    [InlineData("1")]
    [InlineData("")]
    [InlineData(" false")]
    public async Task AnUnexpectedSwitchValueWithCreditLeftIsCheckedAndReported(string metered)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync(metered, creditLeft: true);
        await using AppFactory app = factory;
        int creditChecks = 0;
        Func<Result<JsonNode, GhApiFailure>> stops = reader.OnGet[CreditStops];
        reader.OnGet[CreditStops] = () =>
        {
            creditChecks++;
            return stops();
        };

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.Error.ShouldBe("octo: METERED_API_KEYS_ENABLED holds an unexpected value; use lowercase true or false.");
        creditChecks.ShouldBe(1);
        pass.AccountsExhausted.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        notifier.Shown.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnexpectedSwitchValueWithNoCreditStopsKeysOnceAndNeverTurnsThemBackOn()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, TestClock clock) = await StartWithSwitchAsync("True", creditLeft: false);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);
        _ = await coordinator.RunPassAsync(Token);

        pass.AccountsExhausted.ShouldBe(1);
        pass.OrganizationsDisabled.ShouldBe(1);
        pass.Error.ShouldNotBeNull();
        pass.Summary.ShouldEndWith("The tool will not turn API keys back on. Once credit is available, do it by hand.");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldBe([(Metered, "false")]);
        (string title, string body) = notifier.Shown.ShouldHaveSingleItem();
        title.ShouldBe("API keys disabled");
        body.ShouldBe(pass.Summary);
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        await ShouldStayOffAfterTheResetAsync(coordinator, secretWriter, variableWriter, clock);
        switches[Metered].ShouldBe("false");
    }

    [Fact]
    public async Task ABlockedRotationNotifiesOncePerOrganizationUntilTheValueIsNormalAgain()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync("True", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);
        _ = await coordinator.RunPassAsync(Token);

        pass.AccountsExhausted.ShouldBe(1);
        pass.RolesRotated.ShouldBe(0);
        pass.Summary.ShouldBe("Did not rotate 1 exhausted role(s) in octo: METERED_API_KEYS_ENABLED holds an unexpected value.");
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        (string title, string body) = notifier.Shown.ShouldHaveSingleItem();
        title.ShouldBe("API key switch needs fixing");
        body.ShouldBe("octo: exhausted keys were not rotated. Set METERED_API_KEYS_ENABLED to lowercase true or false.");
        using (ApiKeyAutoRotationStateFile reloaded = new(factory.Services.GetRequiredService<SwitchOptions>()))
        {
            reloaded.Snapshot.IsUnexpectedValueNotified("octo").ShouldBeTrue();
        }

        switches[Metered] = "false";
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.IsUnexpectedValueNotified("octo").ShouldBeFalse();
        switches[Metered] = "1";
        _ = await coordinator.RunPassAsync(Token);

        notifier.Shown.Count(shown => shown.Title == title).ShouldBe(2);
    }

    [Theory]
    [InlineData("True")]
    [InlineData("False")]
    [InlineData("")]
    public async Task AnUnexpectedValueAfterTheToolsOwnDisableEndsItsRecordAndNotifiesOnce(string metered)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync(metered, creditLeft: true, withSpare: true, disabledByTheTool: true);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);
        switches[Metered] = "false";
        ApiKeyAutoRotationPassResult corrected = await coordinator.RunPassAsync(Token);

        pass.Error.ShouldNotBeNull();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        pass.OrganizationsReenabled.ShouldBe(0);
        corrected.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        (string title, string body) = notifier.Shown.ShouldHaveSingleItem();
        title.ShouldBe("API keys need a manual start");
        body.ShouldBe("octo: the record of an earlier disable can't be used, so the tool will not turn API keys back on. If they should be on once credit is available, do it by hand.");
        pass.Summary.ShouldBe(body);
    }

    [Theory]
    [InlineData("false", 1)]
    [InlineData("true", 0)]
    public async Task ARecordDroppedOnLoadNotifiesOnceWhileKeysAreOff(string metered, int notifications)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync(
            metered,
            creditLeft: true,
            stateFile: """{ "disabledOrganizations": ["octo"], "disabledVariables": { "octo": ["PRIOR_SWITCH"] } }""");
        await using AppFactory app = factory;
        SwitchOptions options = factory.Services.GetRequiredService<SwitchOptions>();
        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await stateFile.UpdateAsync(static snapshot => snapshot with { LastSummary = "Skipped." }, Token);
        using (ApiKeyAutoRotationStateFile beforeThePass = new(options))
        {
            beforeThePass.Snapshot.IsRecordDropped("octo").ShouldBeTrue();
        }

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        _ = await coordinator.RunPassAsync(Token);
        _ = await coordinator.RunPassAsync(Token);

        notifier.Shown.Count(static shown => shown.Title == "API keys need a manual start").ShouldBe(notifications);
        notifier.Shown.Count.ShouldBe(notifications);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        using ApiKeyAutoRotationStateFile reloaded = new(options);
        reloaded.Snapshot.IsRecordDropped("octo").ShouldBeFalse();
    }

    [Theory]
    [InlineData("True")]
    [InlineData("true")]
    public async Task ADisableWhoseWriteFailsIsRetried(string metered)
    {
        (AppFactory factory, _, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, _) = await StartWithSwitchAsync(metered, creditLeft: false);
        await using AppFactory app = factory;
        variableWriter.FailNames.Add(Metered);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsDisabled.ShouldBe(0);
        pass.Error.ShouldNotBeNull().ShouldContain("could not set METERED_API_KEYS_ENABLED=false");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();

        variableWriter.FailNames.Clear();
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        nextPass.OrganizationsDisabled.ShouldBe(1);
        switches[Metered].ShouldBe("false");
    }

    [Fact]
    public async Task ASwitchSetOnThePageAfterTheToolDisabledKeysEndsItsOwnership()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, _, _) = await StartWithSwitchAsync("false", creditLeft: true, withSpare: true, disabledByTheTool: true);
        await using AppFactory app = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage set = await client.PostAsJsonAsync(new Uri("/api/kill-switches", UriKind.Relative), new { org = "octo", name = Metered, value = "false" }, Token);

        set.StatusCode.ShouldBe(HttpStatusCode.OK);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();

        variableWriter.Writes.Clear();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData("False", false)]
    [InlineData("true", false)]
    public async Task AChangeMadeBeforeAKeyIsPushedToTurnKeysBackOnWins(string duringThePass, bool stoppedOnThePage)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync("false", creditLeft: true, withSpare: true, disabledByTheTool: true);
        await using AppFactory app = factory;
        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await MarkHolderExhaustedAsync(factory);
        reader.OnGetAsync[KeySecretPath] = async () =>
        {
            switches[Metered] = duringThePass;
            if (stoppedOnThePage)
            {
                await stateFile.UpdateAsync(static snapshot => snapshot.WithoutAutoDisabled("octo"), Token);
            }

            return Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        };

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        pass.Error.ShouldNotBeNull().ShouldContain("METERED_API_KEYS_ENABLED was changed during this check");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();

        reader.OnGetAsync.Remove(KeySecretPath);
        reader.OnGet[KeySecretPath] = static () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        switches[Metered] = "false";
        ApiKeyAutoRotationPassResult correctedPass = await coordinator.RunPassAsync(Token);

        correctedPass.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        notifier.Shown.Select(static shown => shown.Title).ShouldBe(duringThePass == "False" ? ["API keys need a manual start"] : []);
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData("False", false)]
    public async Task AStopMadeBeforeTheSwitchIsTurnedOnWins(string duringThePass, bool stoppedOnThePage)
    {
        (AppFactory factory, _, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, _) = await StartWithSwitchAsync("false", creditLeft: true, disabledByTheTool: true);
        await using AppFactory app = factory;
        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        variableWriter.OnSet = null;
        variableWriter.OnSetAsync = async (_, name, written, _) =>
        {
            switches[name] = written;
            if (name == "KEY_CREDIT_RESET_AT")
            {
                switches[Metered] = duringThePass;
                if (stoppedOnThePage)
                {
                    await stateFile.UpdateAsync(static snapshot => snapshot.WithoutAutoDisabled("octo"), Token);
                }
            }
        };

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        pass.Error.ShouldNotBeNull().ShouldContain("did not set METERED_API_KEYS_ENABLED=true");
        nextPass.OrganizationsReenabled.ShouldBe(0);
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        variableWriter.Writes.ShouldContain(static write => write.Name == "KEY_CREDIT_RESET_AT");
        variableWriter.Writes.ShouldNotContain(static write => write.Name == Metered);
    }

    [Fact]
    public async Task KeysStayOffWhenTheSwitchCannotBeReadAgainBeforeTurningThemOn()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, _) = await StartWithSwitchAsync("false", creditLeft: true, disabledByTheTool: true);
        await using AppFactory app = factory;
        int? failingRead = 3;
        Action startPass = FailMeteredRead(reader, () => failingRead);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        pass.Error.ShouldNotBeNull().ShouldContain("METERED_API_KEYS_ENABLED could not be read again");
        variableWriter.Writes.ShouldNotContain(static write => write.Name == Metered);
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();

        failingRead = null;
        startPass();
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        nextPass.OrganizationsReenabled.ShouldBe(1);
        switches[Metered].ShouldBe("true");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task ATopRankedSpareWithoutAUsableStoredKeyGivesWayToTheNextOne(string? storedKey)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, _, _, _, TestClock clock) = await StartWithSwitchAsync("true", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        AccountEmail first = Email("first@example.com");
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(first)
            {
                ConsoleApiKeySetOn = new DateOnly(2026, 12, 1),
                CostSettingsConfirmedOn = new DateOnly(2026, 12, 1),
                ApiCreditResetDay = 10,
            }),
            Token);
        RecordExtraUsage(factory, first.Value, _extraOff, clock.GetUtcNow());
        if (storedKey is not null)
        {
            await factory.Services.GetRequiredService<ISecretStore>().WriteAsync(SecretKind.ConsoleApiKey, first, storedKey, Token);
        }

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.RolesRotated.ShouldBe(1);
        secretWriter.Writes.ShouldHaveSingleItem().Value.ShouldBe("sk-ant-spare@example.com");
    }

    [Fact]
    public async Task ASpareWhoseExtraUsageTurnsOnWhileItsKeyIsReadIsNotUsed()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, _, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchAsync("true", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        MemorySecretStore secretStore = factory.Services.GetRequiredService<ISecretStore>().ShouldBeOfType<MemorySecretStore>();
        List<AccountEmail> keysRead = [];
        secretStore.OnRead = email =>
        {
            keysRead.Add(email);
            RecordExtraUsage(factory, email.Value, _extraOn, clock.GetUtcNow().AddSeconds(1));
        };

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        keysRead.ShouldHaveSingleItem().ShouldBe(Email("spare@example.com"));
        pass.RolesRotated.ShouldBe(0);
        pass.OrganizationsDisabled.ShouldBe(1);
        secretWriter.Writes.ShouldBeEmpty();
        switches[Metered].ShouldBe("false");
    }

    [Theory]
    [InlineData("false")]
    [InlineData("True")]
    public async Task ASwitchChangedDuringARotationStopsTheRolesStillToCome(string changedTo)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, _, Dictionary<string, string> switches, _, _) = await StartWithSwitchAsync("true", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            static roster => roster.With(roster.Find(Email("holder@example.com"))!.ClaimingKey(_prVerify, new DateOnly(2026, 12, 4), new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero))),
            Token);
        reader.OnGet["orgs/octo/actions/secrets/PR_VERIFY_CLAUDE_API_KEY"] = static () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        secretWriter.AfterSet = () => switches[Metered] = changedTo;

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.RolesRotated.ShouldBe(1);
        secretWriter.Writes.ShouldHaveSingleItem();
        pass.Error.ShouldNotBeNull().ShouldContain("METERED_API_KEYS_ENABLED was changed during this check");
    }

    [Fact]
    public async Task AStopMadeDuringThePassIsNotRecordedAsTheToolsOwn()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchAsync("true", creditLeft: false);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        Func<Result<JsonNode, GhApiFailure>> stops = reader.OnGet[CreditStops];
        reader.OnGet[CreditStops] = () =>
        {
            switches[Metered] = "false";
            return stops();
        };

        _ = await coordinator.RunPassAsync(Token);

        switches[Metered].ShouldBe("false");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        await ShouldStayOffAfterTheResetAsync(coordinator, secretWriter, variableWriter, clock);
    }

    [Fact]
    public async Task ADisableAfterAFailedSecondReadIsWrittenButNotRecorded()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchAsync("true", creditLeft: false);
        await using AppFactory app = factory;
        int? failingRead = 3;
        Action startPass = FailMeteredRead(reader, () => failingRead);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsDisabled.ShouldBe(1);
        pass.Summary.ShouldEndWith("The tool will not turn API keys back on. Once credit is available, do it by hand.");
        switches[Metered].ShouldBe("false");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        failingRead = null;
        await ShouldStayOffAfterTheResetAsync(coordinator, secretWriter, variableWriter, clock);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARateLimitOnTheSecondReadStopsThePassBeforeAnyWrite(bool withSpare)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, _, _) = await StartWithSwitchAsync("true", creditLeft: false, withSpare: withSpare);
        await using AppFactory app = factory;
        int? failingRead = withSpare ? 2 : 3;
        Action startPass = FailMeteredRead(reader, () => failingRead, rateLimited: true);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.RateLimited.ShouldBeTrue();
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();

        failingRead = null;
        startPass();
        _ = await coordinator.RunPassAsync(Token);

        secretWriter.Writes.Count.ShouldBe(withSpare ? 1 : 0);
        coordinator.State.IsAutoDisabled("octo").ShouldBe(!withSpare);
    }

    [Fact]
    public async Task ADisableWhoseRecordCouldNotBeSavedIsNotTheToolsOwn()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchAsync("true", creditLeft: false);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        string stateDirectory = Path.Combine(factory.AppData, "state");
        if (Directory.Exists(stateDirectory))
        {
            Directory.Delete(stateDirectory, recursive: true);
        }

        await File.WriteAllBytesAsync(stateDirectory, [], Token);
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);
        File.Delete(stateDirectory);

        pass.Error.ShouldNotBeNull().ShouldContain("could not persist auto-rotation state");
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();

        switches[Metered] = "false";
        await ShouldStayOffAfterTheResetAsync(coordinator, secretWriter, variableWriter, clock);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    public async Task ADisableThatCannotReadTheVisibilityWritesAndRecordsNothing(string metered)
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync(metered, creditLeft: false);
        await using AppFactory app = factory;
        int? failingRead = 2;
        Action startPass = FailMeteredRead(reader, () => failingRead);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsDisabled.ShouldBe(0);
        pass.Summary.ShouldBe("Did not disable API keys in octo: see the error. The next check tries again.");
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        notifier.Shown.ShouldBeEmpty();

        failingRead = null;
        startPass();
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        nextPass.OrganizationsDisabled.ShouldBe(1);
        switches[Metered].ShouldBe("false");
        coordinator.State.FailedStopPassesFor("octo").ShouldBe(0);
    }

    [Theory]
    [InlineData("true", 2)]
    [InlineData("true", 1)]
    [InlineData("True", 2)]
    public async Task ADisableThatCannotReadTheSwitchTwiceInARowNotifiesOnce(string metered, int laterFailingRead)
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, _, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync(metered, creditLeft: false);
        await using AppFactory app = factory;
        int? failingRead = 2;
        Action startPass = FailMeteredRead(reader, () => failingRead);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        _ = await coordinator.RunPassAsync(Token);
        notifier.Shown.ShouldBeEmpty();

        failingRead = laterFailingRead;
        startPass();
        _ = await coordinator.RunPassAsync(Token);
        startPass();
        _ = await coordinator.RunPassAsync(Token);

        (string title, string body) = notifier.Shown.ShouldHaveSingleItem();
        title.ShouldBe("API keys not disabled");
        body.ShouldBe("octo: no credit was left, but METERED_API_KEYS_ENABLED could not be turned off in two checks in a row. The tool keeps trying. If there is still no credit, set it to lowercase false by hand.");
        variableWriter.Writes.ShouldBeEmpty();
        using ApiKeyAutoRotationStateFile reloaded = new(factory.Services.GetRequiredService<SwitchOptions>());
        reloaded.Snapshot.FailedStopPassesFor("octo").ShouldBe(2);
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("True", false)]
    [InlineData("true", true)]
    public async Task ADisableThatCannotBeWrittenTwiceInARowNotifiesOnce(string metered, bool recordCannotBeSaved)
    {
        (AppFactory factory, _, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync(metered, creditLeft: false);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        if (recordCannotBeSaved)
        {
            string stateDirectory = Path.Combine(factory.AppData, "state");
            if (Directory.Exists(stateDirectory))
            {
                Directory.Delete(stateDirectory, recursive: true);
            }

            await File.WriteAllBytesAsync(stateDirectory, [], Token);
        }
        else
        {
            variableWriter.FailNames.Add(Metered);
        }

        _ = await coordinator.RunPassAsync(Token);
        notifier.Shown.ShouldBeEmpty();
        _ = await coordinator.RunPassAsync(Token);
        _ = await coordinator.RunPassAsync(Token);

        notifier.Shown.ShouldHaveSingleItem().Title.ShouldBe("API keys not disabled");
        switches[Metered].ShouldBe(metered);
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
    }

    [Fact]
    public async Task AStateFileThatRepeatsAKeyLoadsAsEmpty()
    {
        (AppFactory factory, _, _, _, _, _, _) = await StartWithSwitchAsync(
            "false",
            creditLeft: true,
            stateFile: """{ "costGate": "METERED_API_KEYS_ENABLED", "disabledOrganizations": ["octo"], "disabledOrganizations": ["octo"] }""");
        await using AppFactory app = factory;

        using ApiKeyAutoRotationStateFile stateFile = new(factory.Services.GetRequiredService<SwitchOptions>());

        stateFile.Snapshot.IsAutoDisabled("octo").ShouldBeFalse();
    }

    [Fact]
    public async Task APassThatDisablesStartsTheCountOfFailedDisablesAgain()
    {
        (AppFactory factory, ScriptedReader reader, _, _, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync("true", creditLeft: false);
        await using AppFactory app = factory;
        int? failingRead = 2;
        Action startPass = FailMeteredRead(reader, () => failingRead);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        _ = await coordinator.RunPassAsync(Token);
        failingRead = null;
        startPass();
        _ = await coordinator.RunPassAsync(Token);
        switches[Metered] = "true";
        failingRead = 2;
        startPass();
        _ = await coordinator.RunPassAsync(Token);

        notifier.Shown.ShouldHaveSingleItem().Title.ShouldBe("API keys disabled");
        coordinator.State.FailedStopPassesFor("octo").ShouldBe(1);
    }

    [Fact]
    public async Task OnlyAPendingDisableCountsFailedChecksAndARateLimitKeepsTheCount()
    {
        (AppFactory factory, ScriptedReader reader, _, _, _, RecordingDesktopNotifier notifier, _) = await StartWithSwitchAsync("true", creditLeft: false);
        await using AppFactory app = factory;
        int? failingRead = 1;
        Action startPass = FailMeteredRead(reader, () => failingRead);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.FailedStopPassesFor("octo").ShouldBe(0);

        failingRead = 2;
        startPass();
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.FailedStopPassesFor("octo").ShouldBe(1);

        Func<Result<JsonNode, GhApiFailure>> read = reader.OnGet[MeteredPath];
        reader.OnGet[MeteredPath] = static () => Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true));
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.FailedStopPassesFor("octo").ShouldBe(1);
        notifier.Shown.ShouldBeEmpty();

        reader.OnGet[MeteredPath] = read;
        startPass();
        _ = await coordinator.RunPassAsync(Token);
        notifier.Shown.ShouldHaveSingleItem().Title.ShouldBe("API keys not disabled");
    }

    private sealed class ScriptedReader : IGhApiReader
    {
        public Dictionary<string, Func<Result<JsonNode, GhApiFailure>>> OnGet { get; } = new(StringComparer.Ordinal);

        /// <summary>Awaited handlers, consulted before <see cref="OnGet"/>.</summary>
        public Dictionary<string, Func<Task<Result<JsonNode, GhApiFailure>>>> OnGetAsync { get; } = new(StringComparer.Ordinal);
        public List<string> RequestedPaths { get; } = [];

        public async Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
        {
            RequestedPaths.Add(path);
            if (OnGetAsync.TryGetValue(path, out Func<Task<Result<JsonNode, GhApiFailure>>>? asyncHandler))
            {
                return await asyncHandler();
            }

            return OnGet.TryGetValue(path, out Func<Result<JsonNode, GhApiFailure>>? handler)
                ? handler()
                : Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("unexpected path " + path, RateLimited: false, 404));
        }
    }

    private sealed class ScriptedSecretWriter : ICiSecretWriter
    {
        public List<(CiTokenSecret Secret, OrgSecretVisibility? Visibility, string Value)> Writes { get; } = [];

        public Action? AfterSet { get; set; }

        public Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Success(Unit.Value));

        public Task<Result<Unit, string>> SetAsync(
            CiTokenSecret secret,
            OrgSecretVisibility? visibility,
            IReadOnlyList<string> repositories,
            string value,
            CancellationToken cancellationToken)
        {
            Writes.Add((secret, visibility, value));
            AfterSet?.Invoke();
            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        }
    }

    private sealed class ScriptedVariableWriter : IGhVariableWriter
    {
        public List<(string Organization, string Name, string Value, VariableVisibility Visibility)> Writes { get; } = [];

        public Action<string, string, string, VariableVisibility>? OnSet { get; set; }

        /// <summary>The awaited form of <see cref="OnSet"/>, run after it.</summary>
        public Func<string, string, string, VariableVisibility, Task>? OnSetAsync { get; set; }

        public Result<Unit, GhApiFailure>? NextResult { get; set; }

        public HashSet<string> FailNames { get; } = new(StringComparer.Ordinal);

        public async Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(
            string organization,
            string name,
            string value,
            VariableVisibility visibility,
            CancellationToken cancellationToken)
        {
            Writes.Add((organization, name, value, visibility));
            if (FailNames.Contains(name))
            {
                return Result<Unit, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 500", RateLimited: false, 500));
            }

            OnSet?.Invoke(organization, name, value, visibility);
            if (OnSetAsync is not null)
            {
                await OnSetAsync(organization, name, value, visibility);
            }

            return NextResult ?? Result<Unit, GhApiFailure>.Success(Unit.Value);
        }
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        public Dictionary<(SecretKind Kind, AccountEmail Email), string> Stored { get; } = [];

        public Action<AccountEmail>? OnRead { get; set; }

        public void Set(SecretKind kind, AccountEmail email, string value) => Stored[(kind, email)] = value;

        public Task<Result<Unit, string>> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Success(Unit.Value));

        public Task<Result<Unit, string>> WriteAsync(SecretKind kind, AccountEmail email, string value, CancellationToken cancellationToken)
        {
            Stored[(kind, email)] = value;
            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        }

        public Task<Result<string?, string>> ReadAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
        {
            OnRead?.Invoke(email);
            return Task.FromResult(Result<string?, string>.Success(Stored.GetValueOrDefault((kind, email))));
        }

        public Task<Result<Unit, string>> DeleteAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
        {
            Stored.Remove((kind, email));
            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        }
    }
}
