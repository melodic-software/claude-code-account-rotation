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

        string apiKeysDisabledValue = "false";
        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", apiKeysDisabledValue));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        reader.OnGet["orgs/octo/actions/secrets/AUTOMATIONS_CLAUDE_API_KEY"] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        reader.OnGet["orgs/octo/actions/secrets/PR_VERIFY_CLAUDE_API_KEY"] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        reader.OnGet["repos/octo/lanes/actions/artifacts?name=key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY&per_page=100"] =
            () => Result<JsonNode, GhApiFailure>.Success(ArtifactsJson(
                ("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T14:30:00Z", 501, 42, 42, false)));
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "CLAUDE_API_KEYS_DISABLED")
            {
                apiKeysDisabledValue = value;
            }
        };

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass1 = await coordinator.RunPassAsync(Token);
        pass1.AccountsExhausted.ShouldBe(1);
        pass1.RolesRotated.ShouldBe(2);
        secretWriter.Writes.Count.ShouldBe(2);
        secretWriter.Writes.Select(static write => write.Secret.Name).ShouldBe(["AUTOMATIONS_CLAUDE_API_KEY", "PR_VERIFY_CLAUDE_API_KEY"]);
        secretWriter.Writes.ShouldAllBe(static write => write.Value == "sk-ant-spare");
        apiKeysDisabledValue.ShouldBe("false");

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
        apiKeysDisabledValue.ShouldBe("true");
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();

        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult pass3 = await coordinator.RunPassAsync(Token);
        pass3.AccountsCleared.ShouldBe(1);
        pass3.RolesRotated.ShouldBe(2);
        pass3.OrganizationsReenabled.ShouldBe(1);
        apiKeysDisabledValue.ShouldBe("false");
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

        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", "true"));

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
            snapshot => snapshot with { DisabledOrganizations = snapshot.DisabledOrganizations.Add("octo") },
            Token);

        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", "true"));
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

        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", "false"));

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
        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", "false"));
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
    public async Task DualWriteCutoverUpdatesCanonicalAndInvertedLegacySwitchesTogether()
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
        string legacyDisabled = "false";
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabled));
        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", legacyDisabled));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        reader.OnGet["orgs/octo/actions/secrets/AUTOMATIONS_CLAUDE_API_KEY"] = () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        reader.OnGet["repos/octo/lanes/actions/artifacts?name=key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY&per_page=100"] =
            () => Result<JsonNode, GhApiFailure>.Success(ArtifactsJson(("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T14:30:00Z", 601, 42, 42, false)));
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "METERED_API_KEYS_ENABLED")
            {
                meteredEnabled = value;
            }
            else if (name == "CLAUDE_API_KEYS_DISABLED")
            {
                legacyDisabled = value;
            }
        };

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult exhaustedPass = await coordinator.RunPassAsync(Token);

        exhaustedPass.OrganizationsDisabled.ShouldBe(1);
        exhaustedPass.Error.ShouldBeNull();
        meteredEnabled.ShouldBe("false");
        legacyDisabled.ShouldBe("true");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("METERED_API_KEYS_ENABLED", "false"));
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("CLAUDE_API_KEYS_DISABLED", "true"));

        variableWriter.Writes.Clear();
        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult resetPass = await coordinator.RunPassAsync(Token);

        resetPass.OrganizationsReenabled.ShouldBe(1);
        resetPass.Error.ShouldBeNull();
        meteredEnabled.ShouldBe("true");
        legacyDisabled.ShouldBe("false");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("METERED_API_KEYS_ENABLED", "true"));
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("CLAUDE_API_KEYS_DISABLED", "false"));
    }

    [Fact]
    public async Task CanonicalCostGateToleratesRetiredLegacySwitchReturning404()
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

        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult resetPass = await coordinator.RunPassAsync(Token);

        resetPass.OrganizationsReenabled.ShouldBe(1);
        resetPass.Error.ShouldBeNull();
        meteredEnabled.ShouldBe("true");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("METERED_API_KEYS_ENABLED", "true"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    public async Task UnsetOrStoppedCostGateStatesFailClosedWithoutRotatingKeys(string? meteredEnabled, string? legacyDisabled)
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

        if (legacyDisabled is not null)
        {
            reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", legacyDisabled));
        }

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.RolesRotated.ShouldBe(0);
        pass.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        if (meteredEnabled is null && legacyDisabled is null)
        {
            pass.Summary.ShouldContain("METERED_API_KEYS_ENABLED is unset (fail-closed)");
        }
    }

    [Fact]
    public async Task PartialDisableFailureRetriesUnfinishedLegacyAliasBeforeWaitingForReset()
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

        string meteredEnabled = "true";
        string legacyDisabled = "false";
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabled));
        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", legacyDisabled));
        variableWriter.FailNames.Add("CLAUDE_API_KEYS_DISABLED");
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "METERED_API_KEYS_ENABLED")
            {
                meteredEnabled = value;
            }
            else if (name == "CLAUDE_API_KEYS_DISABLED")
            {
                legacyDisabled = value;
            }
        };

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass1 = await coordinator.RunPassAsync(Token);

        pass1.OrganizationsDisabled.ShouldBe(0);
        meteredEnabled.ShouldBe("false");
        legacyDisabled.ShouldBe("false");
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();
        coordinator.State.ManagedVariablesFor("octo").ShouldBe(["METERED_API_KEYS_ENABLED", "CLAUDE_API_KEYS_DISABLED"], ignoreOrder: true);

        variableWriter.FailNames.Clear();
        ApiKeyAutoRotationPassResult pass2 = await coordinator.RunPassAsync(Token);

        pass2.OrganizationsDisabled.ShouldBe(1);
        legacyDisabled.ShouldBe("true");
        pass2.Error.ShouldBeNull();
    }

    [Fact]
    public async Task ReenableOnlyFlipsVariablesDisabledByCoordinator()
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
            snapshot => snapshot.WithAutoDisabled("octo", ["CLAUDE_API_KEYS_DISABLED"]),
            Token);

        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", "false"));
        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", "true"));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] =
            () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(1);
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("CLAUDE_API_KEYS_DISABLED", "false"));
        variableWriter.Writes.ShouldNotContain(static write => write.Name == "METERED_API_KEYS_ENABLED");
    }

    [Fact]
    public async Task CoordinatorPreservesPartialOperatorReenableAndReenablesRemainingManagedSwitch()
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
            snapshot => snapshot.WithAutoDisabled("octo", ["METERED_API_KEYS_ENABLED", "CLAUDE_API_KEYS_DISABLED"]),
            Token);

        string meteredEnabled = "false";
        string legacyDisabled = "true";
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabled));
        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", legacyDisabled));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "METERED_API_KEYS_ENABLED")
            {
                meteredEnabled = value;
            }
            else if (name == "CLAUDE_API_KEYS_DISABLED")
            {
                legacyDisabled = value;
            }
        };

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage toggle = await client.PostAsJsonAsync(
            new Uri("/api/kill-switches", UriKind.Relative),
            new { org = "octo", name = "METERED_API_KEYS_ENABLED", value = "true" },
            Token);
        toggle.StatusCode.ShouldBe(HttpStatusCode.OK);
        meteredEnabled.ShouldBe("true");

        variableWriter.Writes.Clear();
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult blockedPass = await coordinator.RunPassAsync(Token);

        blockedPass.OrganizationsDisabled.ShouldBe(0);
        meteredEnabled.ShouldBe("true");
        legacyDisabled.ShouldBe("true");
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.ManagedVariablesFor("octo").ShouldBe(["CLAUDE_API_KEYS_DISABLED"]);

        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult resetPass = await coordinator.RunPassAsync(Token);

        resetPass.OrganizationsReenabled.ShouldBe(1);
        meteredEnabled.ShouldBe("true");
        legacyDisabled.ShouldBe("false");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldContain(("CLAUDE_API_KEYS_DISABLED", "false"));
        variableWriter.Writes.ShouldNotContain(static write => write.Name == "METERED_API_KEYS_ENABLED");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
    }

    [Fact]
    public async Task PartialReenableFailureFinishesReenableOnNextPassWithoutDisablingFirst()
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
            snapshot => snapshot.WithAutoDisabled("octo", ["METERED_API_KEYS_ENABLED", "CLAUDE_API_KEYS_DISABLED"]),
            Token);

        string meteredEnabled = "false";
        string legacyDisabled = "true";
        reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", meteredEnabled));
        reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", legacyDisabled));
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        variableWriter.FailNames.Add("CLAUDE_API_KEYS_DISABLED");
        variableWriter.OnSet = (_, name, value, _) =>
        {
            if (name == "METERED_API_KEYS_ENABLED")
            {
                meteredEnabled = value;
            }
            else if (name == "CLAUDE_API_KEYS_DISABLED")
            {
                legacyDisabled = value;
            }
        };

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass1 = await coordinator.RunPassAsync(Token);

        pass1.OrganizationsReenabled.ShouldBe(0);
        pass1.Error.ShouldNotBeNull().ShouldContain("did not set METERED_API_KEYS_ENABLED=true: CLAUDE_API_KEYS_DISABLED is still true.");
        meteredEnabled.ShouldBe("false");
        legacyDisabled.ShouldBe("true");
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();
        coordinator.State.ManagedVariablesFor("octo").Order(StringComparer.Ordinal).ShouldBe(["CLAUDE_API_KEYS_DISABLED", "METERED_API_KEYS_ENABLED"]);

        variableWriter.FailNames.Clear();
        variableWriter.Writes.Clear();
        ApiKeyAutoRotationPassResult pass2 = await coordinator.RunPassAsync(Token);

        pass2.OrganizationsDisabled.ShouldBe(0);
        pass2.OrganizationsReenabled.ShouldBe(1);
        pass2.Error.ShouldBeNull();
        meteredEnabled.ShouldBe("true");
        legacyDisabled.ShouldBe("false");
        variableWriter.Writes.Where(static write => write.Name != "KEY_CREDIT_RESET_AT").Select(static write => (write.Name, write.Value)).ShouldBe([("CLAUDE_API_KEYS_DISABLED", "false"), ("METERED_API_KEYS_ENABLED", "true")]);
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
    }

    [Fact]
    public async Task AllUnsetCostGateVariablesClearStaleAutoDisabledStateWithoutError()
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
            snapshot => snapshot.WithAutoDisabled("octo", ["METERED_API_KEYS_ENABLED", "CLAUDE_API_KEYS_DISABLED"]),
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
    public async Task LegacyStateRetryAbortsRemoteWriteWhenStatePersistenceFails()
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

        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await stateFile.UpdateAsync(
            snapshot => snapshot with { DisabledOrganizations = snapshot.DisabledOrganizations.Add("octo") },
            Token);

        string stateDirectory = Path.Combine(factory.AppData, "state");
        Directory.Delete(stateDirectory, recursive: true);
        await File.WriteAllBytesAsync(stateDirectory, [], Token);
        try
        {
            reader.OnGet["orgs/octo/actions/variables/METERED_API_KEYS_ENABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("METERED_API_KEYS_ENABLED", "false"));
            reader.OnGet["orgs/octo/actions/variables/CLAUDE_API_KEYS_DISABLED"] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson("CLAUDE_API_KEYS_DISABLED", "false"));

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

    private const string Metered = "METERED_API_KEYS_ENABLED";
    private const string Legacy = "CLAUDE_API_KEYS_DISABLED";
    private const string CreditStops = "repos/octo/lanes/actions/artifacts?name=key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY&per_page=100";

    /// <summary>One holder of the AUTOMATIONS key whose credit resets on the 8th, an optional spare, and the two switches as a live store.</summary>
    private static async Task<(AppFactory Factory, ScriptedReader Reader, ScriptedSecretWriter SecretWriter, ScriptedVariableWriter VariableWriter, Dictionary<string, string> Switches, RecordingDesktopNotifier Notifier, TestClock Clock)> StartWithSwitchesAsync(
        string? metered,
        string? legacy,
        bool creditLeft,
        bool withSpare = false,
        string[]? disabledByTheTool = null)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, MemorySecretStore secretStore, RecordingDesktopNotifier notifier, TestClock clock) = await StartAsync();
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

        if (disabledByTheTool is not null)
        {
            await factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>().UpdateAsync(snapshot => snapshot.WithAutoDisabled("octo", disabledByTheTool), Token);
        }

        Dictionary<string, string> switches = new(StringComparer.Ordinal);
        foreach ((string name, string? value) in ((string, string?)[])[(Metered, metered), (Legacy, legacy)])
        {
            if (value is not null)
            {
                switches[name] = value;
                reader.OnGet["orgs/octo/actions/variables/" + name] = () => Result<JsonNode, GhApiFailure>.Success(VariableJson(name, switches[name]));
            }
        }

        variableWriter.OnSet = (_, name, value, _) => switches[name] = value;
        reader.OnGet["orgs/octo/actions/variables/KEY_CREDIT_RESET_AT"] = static () => Result<JsonNode, GhApiFailure>.Success(VariableJson("KEY_CREDIT_RESET_AT", "2026-12-04T00:00:00Z"));
        reader.OnGet["orgs/octo/actions/secrets/AUTOMATIONS_CLAUDE_API_KEY"] = static () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        reader.OnGet[CreditStops] = () => Result<JsonNode, GhApiFailure>.Success(creditLeft
            ? ArtifactsJson()
            : ArtifactsJson(("key-credit-stop-AUTOMATIONS_CLAUDE_API_KEY", "2026-12-06T14:30:00Z", 801, 42, 42, false)));
        return (factory, reader, secretWriter, variableWriter, switches, notifier, clock);
    }

    private static Task<Roster> MarkHolderExhaustedAsync(AppFactory factory) =>
        factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            static roster => roster.With(roster.Find(Email("holder@example.com"))! with { ApiCreditExhaustedAt = new DateTimeOffset(2026, 12, 6, 14, 30, 0, TimeSpan.Zero) }),
            Token);

    [Theory]
    [InlineData("True", null, Metered)]
    [InlineData("", "false", Metered)]
    [InlineData("1", "true", Metered)]
    [InlineData("true", "False", Legacy)]
    [InlineData(null, "1", Legacy)]
    public async Task AnUnexpectedSwitchValueWithCreditLeftIsCheckedAndReported(string? metered, string? legacy, string unexpected)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, _, _) = await StartWithSwitchesAsync(metered, legacy, creditLeft: true);
        await using AppFactory app = factory;
        int creditChecks = 0;
        Func<Result<JsonNode, GhApiFailure>> stops = reader.OnGet[CreditStops];
        reader.OnGet[CreditStops] = () =>
        {
            creditChecks++;
            return stops();
        };

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.Error.ShouldBe($"octo: {unexpected} holds an unexpected value; use lowercase true or false.");
        creditChecks.ShouldBe(1);
        pass.AccountsExhausted.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("True", "false")]
    [InlineData("1", "true")]
    [InlineData("true", "False")]
    public async Task AnUnexpectedSwitchValueWithNoCreditStopsKeysAndNeverTurnsThemBackOn(string metered, string legacy)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchesAsync(metered, legacy, creditLeft: false);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.AccountsExhausted.ShouldBe(1);
        pass.OrganizationsDisabled.ShouldBe(1);
        pass.Error.ShouldNotBeNull();
        pass.Summary.ShouldEndWith("The tool will not turn API keys back on. Once credit is available, do it by hand.");
        variableWriter.Writes.Select(static write => (write.Name, write.Value)).ShouldBe([(Metered, "false"), (Legacy, "true")]);
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();

        variableWriter.Writes.Clear();
        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult resetPass = await coordinator.RunPassAsync(Token);

        resetPass.AccountsCleared.ShouldBe(1);
        resetPass.OrganizationsReenabled.ShouldBe(0);
        switches[Metered].ShouldBe("false");
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("True", "false")]
    [InlineData("true", "1")]
    public async Task AnUnexpectedSwitchValueNeverRotatesToASpare(string metered, string legacy)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, _, _) = await StartWithSwitchesAsync(metered, legacy, creditLeft: false, withSpare: true);
        await using AppFactory app = factory;

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.AccountsExhausted.ShouldBe(1);
        pass.RolesRotated.ShouldBe(0);
        pass.Summary.ShouldContain("Did not rotate 1 exhausted role(s) in octo");
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("True", "true")]
    [InlineData("false", "1")]
    public async Task AnUnexpectedSwitchValueKeepsTheToolFromUndoingItsOwnDisable(string metered, string legacy)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, _, _) = await StartWithSwitchesAsync(metered, legacy, creditLeft: true, withSpare: true, disabledByTheTool: [Metered, Legacy]);
        await using AppFactory app = factory;

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        pass.RolesRotated.ShouldBe(0);
        pass.Error.ShouldNotBeNull();
        factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().State.IsAutoDisabled("octo").ShouldBeFalse();
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("1")]
    [InlineData("False")]
    [InlineData("")]
    public async Task AnUnexpectedAliasAfterTheToolsOwnDisableIsLeftAloneWithNoSpare(string legacy)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchesAsync("true", "false", creditLeft: false);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();
        switches[Legacy] = legacy;
        variableWriter.Writes.Clear();

        ApiKeyAutoRotationPassResult noSpare = await coordinator.RunPassAsync(Token);
        clock.Advance(new DateTimeOffset(2026, 12, 9, 0, 1, 0, TimeSpan.Zero) - clock.GetUtcNow());
        ApiKeyAutoRotationPassResult afterReset = await coordinator.RunPassAsync(Token);

        noSpare.Error.ShouldNotBeNull();
        noSpare.Summary.ShouldContain("Gave up the record of an earlier disable in octo");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        afterReset.AccountsCleared.ShouldBe(1);
        afterReset.OrganizationsReenabled.ShouldBe(0);
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABlockedRotationNotifiesOncePerOrganizationUntilTheValueIsNormalAgain()
    {
        (AppFactory factory, _, _, _, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchesAsync("true", "1", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        _ = await coordinator.RunPassAsync(Token);
        _ = await coordinator.RunPassAsync(Token);

        (string title, string body) = notifier.Shown.ShouldHaveSingleItem();
        title.ShouldBe("API key switch needs fixing");
        body.ShouldBe("octo: exhausted keys were not rotated. Set each API key switch to lowercase true or false.");
        using (ApiKeyAutoRotationStateFile reloaded = new(factory.Services.GetRequiredService<SwitchOptions>()))
        {
            reloaded.Snapshot.IsUnexpectedValueNotified("octo").ShouldBeTrue();
        }

        switches[Metered] = "false";
        switches[Legacy] = "true";
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.IsUnexpectedValueNotified("octo").ShouldBeFalse();
        switches[Metered] = "True";
        _ = await coordinator.RunPassAsync(Token);

        notifier.Shown.Count(shown => shown.Title == title).ShouldBe(2);
    }

    [Theory]
    [InlineData("True", "false")]
    [InlineData("true", "1")]
    public async Task AHalfWrittenDisableInTheUnexpectedStateNotifiesAndKeepsNoRecord(string metered, string legacy)
    {
        (AppFactory factory, _, _, ScriptedVariableWriter variableWriter, _, RecordingDesktopNotifier notifier, _) = await StartWithSwitchesAsync(metered, legacy, creditLeft: false);
        await using AppFactory app = factory;
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        variableWriter.FailNames.Add(Legacy);

        _ = await coordinator.RunPassAsync(Token);

        (_, string body) = notifier.Shown.ShouldHaveSingleItem();
        body.ShouldBe("octo: only part of the disable was written (METERED_API_KEYS_ENABLED=false). To finish it, set METERED_API_KEYS_ENABLED to false and CLAUDE_API_KEYS_DISABLED to true, in lowercase, where they exist.");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
    }

    [Theory]
    [InlineData("true", "1", true)]
    [InlineData("true", "1", false)]
    [InlineData("True", "false", true)]
    public async Task ADisableInTheUnexpectedStateThatMissesTheMainSwitchIsRetried(string metered, string legacy, bool writeFails)
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, _) = await StartWithSwitchesAsync(metered, legacy, creditLeft: false);
        await using AppFactory app = factory;
        const string path = "orgs/octo/actions/variables/" + Metered;
        Func<Result<JsonNode, GhApiFailure>> read = reader.OnGet[path];
        int reads = 0;
        if (writeFails)
        {
            variableWriter.FailNames.Add(Metered);
        }
        else
        {
            reader.OnGet[path] = () => ++reads == 2
                ? Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 500", RateLimited: false, 500))
                : read();
        }

        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsDisabled.ShouldBe(0);
        switches[Legacy].ShouldBe(legacy);

        variableWriter.FailNames.Clear();
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        nextPass.OrganizationsDisabled.ShouldBe(1);
        switches[Metered].ShouldBe("false");
        switches[Legacy].ShouldBe("true");
    }

    [Theory]
    [InlineData("false", "true", Metered, "false")]
    [InlineData("false", "true", Legacy, "true")]
    [InlineData("True", "true", Metered, "false")]
    [InlineData("True", "true", Legacy, "false")]
    public async Task ASwitchSetOnThePageAfterTheToolDisabledKeysEndsItsOwnership(string metered, string legacy, string name, string value)
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, _, _) = await StartWithSwitchesAsync(metered, legacy, creditLeft: true, withSpare: true, disabledByTheTool: [Metered, Legacy]);
        await using AppFactory app = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage set = await client.PostAsJsonAsync(new Uri("/api/kill-switches", UriKind.Relative), new { org = "octo", name, value }, Token);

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
    [InlineData("true", true)]
    [InlineData("1", false)]
    [InlineData("false", false)]
    public async Task AChangeMadeBeforeKeysAreTurnedBackOnWins(string legacyDuringThePass, bool stoppedOnThePage)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, _) = await StartWithSwitchesAsync("false", "true", creditLeft: true, withSpare: true, disabledByTheTool: [Metered, Legacy]);
        await using AppFactory app = factory;
        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        await MarkHolderExhaustedAsync(factory);
        reader.OnGet["orgs/octo/actions/secrets/AUTOMATIONS_CLAUDE_API_KEY"] = () =>
        {
            switches[Legacy] = legacyDuringThePass;
            if (stoppedOnThePage)
            {
                stateFile.UpdateAsync(static snapshot => snapshot.WithoutAutoDisabled("octo"), Token).GetAwaiter().GetResult();
            }

            return Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        };

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        pass.Error.ShouldNotBeNull().ShouldContain("an API key switch was changed during this check");
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(Legacy, "true", false)]
    [InlineData(Metered, "False", false)]
    [InlineData(Metered, "false", true)]
    public async Task AStopBetweenTheTwoWritesThatTurnKeysBackOnWins(string stopped, string value, bool stoppedOnThePage)
    {
        (AppFactory factory, _, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, _) = await StartWithSwitchesAsync("false", "true", creditLeft: true, disabledByTheTool: [Metered, Legacy]);
        await using AppFactory app = factory;
        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        variableWriter.OnSet = (_, name, written, _) =>
        {
            switches[name] = written;
            if (name == Legacy)
            {
                switches[stopped] = value;
                if (stoppedOnThePage)
                {
                    stateFile.UpdateAsync(static snapshot => snapshot.WithoutAutoDisabled("octo"), Token).GetAwaiter().GetResult();
                }
            }
        };

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        pass.Summary.ShouldContain("after CLAUDE_API_KEYS_DISABLED=false was written");
        pass.Summary.ShouldContain("Once credit is available, do it by hand.");
        nextPass.OrganizationsReenabled.ShouldBe(0);
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        variableWriter.Writes.Count(static write => write.Name == Legacy).ShouldBe(1);
        variableWriter.Writes.ShouldNotContain(static write => write.Name == Metered);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("True")]
    public async Task ASwitchChangedDuringARotationStopsTheRolesStillToCome(string changedTo)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, _, Dictionary<string, string> switches, _, _) = await StartWithSwitchesAsync("true", "false", creditLeft: false, withSpare: true);
        await using AppFactory app = factory;
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            static roster => roster.With(roster.Find(Email("holder@example.com"))!.ClaimingKey(_prVerify, new DateOnly(2026, 12, 4), new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero))),
            Token);
        reader.OnGet["orgs/octo/actions/secrets/PR_VERIFY_CLAUDE_API_KEY"] = static () => Result<JsonNode, GhApiFailure>.Success(SecretAccessJson("all"));
        secretWriter.AfterSet = () => switches[Metered] = changedTo;

        ApiKeyAutoRotationPassResult pass = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        pass.RolesRotated.ShouldBe(1);
        secretWriter.Writes.ShouldHaveSingleItem();
        pass.Error.ShouldNotBeNull().ShouldContain("an API key switch was changed during this check");
    }

    [Fact]
    public async Task AStopMadeDuringThePassIsNotRecordedAsTheToolsOwn()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchesAsync("true", "false", creditLeft: false);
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
        switches[Legacy].ShouldBe("true");
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        await ShouldStayOffAfterTheResetAsync(coordinator, secretWriter, variableWriter, clock);
    }

    [Fact]
    public async Task ADisableAfterAFailedSecondReadThatMissesTheMainSwitchIsRetried()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, _) = await StartWithSwitchesAsync("true", "false", creditLeft: false);
        await using AppFactory app = factory;
        const string path = "orgs/octo/actions/variables/" + Metered;
        Func<Result<JsonNode, GhApiFailure>> read = reader.OnGet[path];
        int reads = 0;
        reader.OnGet[path] = () => ++reads == 3
            ? Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 500", RateLimited: false, 500))
            : read();
        variableWriter.FailNames.Add(Metered);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.Error.ShouldNotBeNull().ShouldContain("could not read METERED_API_KEYS_ENABLED");
        switches[Legacy].ShouldBe("false");

        variableWriter.FailNames.Clear();
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        nextPass.OrganizationsDisabled.ShouldBe(1);
        switches[Metered].ShouldBe("false");
        switches[Legacy].ShouldBe("true");
    }

    [Fact]
    public async Task AHalfWrittenDisableAfterAChangeDuringThePassNotifies()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchesAsync("true", "false", creditLeft: false);
        await using AppFactory app = factory;
        Func<Result<JsonNode, GhApiFailure>> stops = reader.OnGet[CreditStops];
        reader.OnGet[CreditStops] = () =>
        {
            switches[Metered] = "false";
            return stops();
        };
        variableWriter.FailNames.Add(Legacy);

        _ = await factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>().RunPassAsync(Token);

        notifier.Shown.ShouldHaveSingleItem().Body.ShouldStartWith("octo: only part of the disable was written (METERED_API_KEYS_ENABLED=false).");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARateLimitOnTheSecondReadStopsThePassBeforeAnyWrite(bool withSpare)
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, _, _) = await StartWithSwitchesAsync("true", "false", creditLeft: false, withSpare: withSpare);
        await using AppFactory app = factory;
        const string path = "orgs/octo/actions/variables/" + Metered;
        Func<Result<JsonNode, GhApiFailure>> stops = reader.OnGet[CreditStops];
        Func<Result<JsonNode, GhApiFailure>> read = reader.OnGet[path];
        int reads = 0;
        reader.OnGet[CreditStops] = () =>
        {
            reads = 0;
            reader.OnGet[path] = () => ++reads == (withSpare ? 1 : 2)
                ? Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true))
                : read();
            return stops();
        };
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.RateLimited.ShouldBeTrue();
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();

        _ = await coordinator.RunPassAsync(Token);

        secretWriter.Writes.Count.ShouldBe(withSpare ? 1 : 0);
        coordinator.State.IsAutoDisabled("octo").ShouldBe(!withSpare);
    }

    [Fact]
    public async Task AStopDuringTheRetryOfAHalfWrittenDisableIsNotRecordedAsTheToolsOwn()
    {
        (AppFactory factory, ScriptedReader reader, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, _, _, TestClock clock) = await StartWithSwitchesAsync("false", "false", creditLeft: false, disabledByTheTool: []);
        await using AppFactory app = factory;
        ApiKeyAutoRotationStateFile stateFile = factory.Services.GetRequiredService<ApiKeyAutoRotationStateFile>();
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();
        await MarkHolderExhaustedAsync(factory);
        const string path = "orgs/octo/actions/variables/" + Legacy;
        Func<Result<JsonNode, GhApiFailure>> read = reader.OnGet[path];
        int reads = 0;
        reader.OnGet[path] = () =>
        {
            if (++reads == 2)
            {
                stateFile.UpdateAsync(static snapshot => snapshot.WithoutAutoDisabled("octo"), Token).GetAwaiter().GetResult();
            }

            return read();
        };

        _ = await coordinator.RunPassAsync(Token);

        reads.ShouldBeGreaterThan(1);
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        await ShouldStayOffAfterTheResetAsync(coordinator, secretWriter, variableWriter, clock);
    }

    [Fact]
    public async Task ADisableWhoseRecordCouldNotBeSavedIsNotTheToolsOwn()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, TestClock clock) = await StartWithSwitchesAsync("true", "false", creditLeft: false);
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
        switches[Legacy] = "true";
        await ShouldStayOffAfterTheResetAsync(coordinator, secretWriter, variableWriter, clock);
    }

    [Fact]
    public async Task TheMainSwitchStaysOffWhileTheAliasStillStopsKeys()
    {
        (AppFactory factory, _, ScriptedSecretWriter secretWriter, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, _, _) = await StartWithSwitchesAsync("false", "true", creditLeft: true, withSpare: true, disabledByTheTool: [Metered]);
        await using AppFactory app = factory;
        await MarkHolderExhaustedAsync(factory);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsReenabled.ShouldBe(0);
        pass.Summary.ShouldBe("Kept API keys off in octo: CLAUDE_API_KEYS_DISABLED is true, and the tool did not set it.");
        secretWriter.Writes.ShouldBeEmpty();
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.ManagedVariablesFor("octo").ShouldBe([Metered]);

        switches[Legacy] = "false";
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        nextPass.OrganizationsReenabled.ShouldBe(1);
        switches[Metered].ShouldBe("true");
    }

    /// <summary>Fails one read of the main switch in each pass while <paramref name="failingRead"/> gives its number; call the result before each pass.</summary>
    private static Action FailMeteredRead(ScriptedReader reader, Func<int?> failingRead)
    {
        const string path = "orgs/octo/actions/variables/" + Metered;
        Func<Result<JsonNode, GhApiFailure>> read = reader.OnGet[path];
        int reads = 0;
        reader.OnGet[path] = () => ++reads == failingRead()
            ? Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 500", RateLimited: false, 500))
            : read();
        return () => reads = 0;
    }

    [Fact]
    public async Task ADisableThatCannotReadTheMainSwitchWritesAndRecordsNothing()
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchesAsync("true", "false", creditLeft: false);
        await using AppFactory app = factory;
        int? failingRead = 2;
        Action startPass = FailMeteredRead(reader, () => failingRead);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        ApiKeyAutoRotationPassResult pass = await coordinator.RunPassAsync(Token);

        pass.OrganizationsDisabled.ShouldBe(0);
        pass.Summary.ShouldBe("Did not disable API keys in octo: the API key switches could not be read. The next check tries again.");
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.IsAutoDisabled("octo").ShouldBeFalse();
        notifier.Shown.ShouldBeEmpty();

        failingRead = null;
        startPass();
        ApiKeyAutoRotationPassResult nextPass = await coordinator.RunPassAsync(Token);

        nextPass.OrganizationsDisabled.ShouldBe(1);
        switches[Metered].ShouldBe("false");
        switches[Legacy].ShouldBe("true");
        coordinator.State.IsAutoDisabled("octo").ShouldBeTrue();
        coordinator.State.UnreadStopPassesFor("octo").ShouldBe(0);
    }

    [Theory]
    [InlineData("true", "false", false, 2)]
    [InlineData("true", "false", false, 1)]
    [InlineData("True", "false", false, 2)]
    [InlineData("true", "true", true, 2)]
    public async Task ADisableThatCannotReadTheMainSwitchTwiceInARowNotifiesOnce(string metered, string legacy, bool finishesAnEarlierDisable, int laterFailingRead)
    {
        (AppFactory factory, ScriptedReader reader, _, ScriptedVariableWriter variableWriter, _, RecordingDesktopNotifier notifier, _) = await StartWithSwitchesAsync(metered, legacy, creditLeft: false, disabledByTheTool: finishesAnEarlierDisable ? [Metered, Legacy] : null);
        await using AppFactory app = factory;
        await MarkHolderExhaustedAsync(factory);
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
        body.ShouldBe("octo: no credit was left, but the API key switches could not be read in two checks in a row, so the disable is not done. The tool keeps trying. If there is still no credit, set METERED_API_KEYS_ENABLED to false and CLAUDE_API_KEYS_DISABLED to true, in lowercase, where they exist.");
        variableWriter.Writes.ShouldBeEmpty();
        coordinator.State.IsAutoDisabled("octo").ShouldBe(finishesAnEarlierDisable);
        using ApiKeyAutoRotationStateFile reloaded = new(factory.Services.GetRequiredService<SwitchOptions>());
        reloaded.Snapshot.UnreadStopPassesFor("octo").ShouldBe(2);
    }

    [Fact]
    public async Task APassThatReadsTheSwitchesStartsTheCountOfUnreadDisablesAgain()
    {
        (AppFactory factory, ScriptedReader reader, _, _, Dictionary<string, string> switches, RecordingDesktopNotifier notifier, _) = await StartWithSwitchesAsync("true", "false", creditLeft: false);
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
        switches[Legacy] = "false";
        failingRead = 2;
        startPass();
        _ = await coordinator.RunPassAsync(Token);

        notifier.Shown.ShouldHaveSingleItem().Title.ShouldBe("API keys disabled");
        coordinator.State.UnreadStopPassesFor("octo").ShouldBe(1);
    }

    [Fact]
    public async Task OnlyAPendingDisableCountsUnreadChecksAndARateLimitKeepsTheCount()
    {
        (AppFactory factory, ScriptedReader reader, _, _, _, RecordingDesktopNotifier notifier, _) = await StartWithSwitchesAsync("true", "false", creditLeft: false);
        await using AppFactory app = factory;
        int? failingRead = 1;
        Action startPass = FailMeteredRead(reader, () => failingRead);
        ApiKeyAutoRotationCoordinator coordinator = factory.Services.GetRequiredService<ApiKeyAutoRotationCoordinator>();

        startPass();
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.UnreadStopPassesFor("octo").ShouldBe(0);

        failingRead = 2;
        startPass();
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.UnreadStopPassesFor("octo").ShouldBe(1);

        const string path = "orgs/octo/actions/variables/" + Metered;
        Func<Result<JsonNode, GhApiFailure>> read = reader.OnGet[path];
        reader.OnGet[path] = static () => Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true));
        _ = await coordinator.RunPassAsync(Token);
        coordinator.State.UnreadStopPassesFor("octo").ShouldBe(1);
        notifier.Shown.ShouldBeEmpty();

        reader.OnGet[path] = read;
        startPass();
        _ = await coordinator.RunPassAsync(Token);
        notifier.Shown.ShouldHaveSingleItem().Title.ShouldBe("API keys not disabled");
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

    private sealed class ScriptedReader : IGhApiReader
    {
        public Dictionary<string, Func<Result<JsonNode, GhApiFailure>>> OnGet { get; } = new(StringComparer.Ordinal);

        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(OnGet.TryGetValue(path, out Func<Result<JsonNode, GhApiFailure>>? handler)
                ? handler()
                : Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("unexpected path " + path, RateLimited: false, 404)));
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

        public Result<Unit, GhApiFailure>? NextResult { get; set; }

        public HashSet<string> FailNames { get; } = new(StringComparer.Ordinal);

        public Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(
            string organization,
            string name,
            string value,
            VariableVisibility visibility,
            CancellationToken cancellationToken)
        {
            Writes.Add((organization, name, value, visibility));
            if (FailNames.Contains(name))
            {
                return Task.FromResult(Result<Unit, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 500", RateLimited: false, 500)));
            }

            OnSet?.Invoke(organization, name, value, visibility);
            return Task.FromResult(NextResult ?? Result<Unit, GhApiFailure>.Success(Unit.Value));
        }
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        public Dictionary<(SecretKind Kind, AccountEmail Email), string> Stored { get; } = [];

        public void Set(SecretKind kind, AccountEmail email, string value) => Stored[(kind, email)] = value;

        public Task<Result<Unit, string>> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Success(Unit.Value));

        public Task<Result<Unit, string>> WriteAsync(SecretKind kind, AccountEmail email, string value, CancellationToken cancellationToken)
        {
            Stored[(kind, email)] = value;
            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        }

        public Task<Result<string?, string>> ReadAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken) =>
            Task.FromResult(Result<string?, string>.Success(Stored.GetValueOrDefault((kind, email))));

        public Task<Result<Unit, string>> DeleteAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
        {
            Stored.Remove((kind, email));
            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        }
    }
}
