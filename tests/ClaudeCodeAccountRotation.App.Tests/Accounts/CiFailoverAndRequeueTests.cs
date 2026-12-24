using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

public sealed class CiFailoverAndRequeueTests
{
    private static readonly string _tokenA = SetupTokenScript.FakeToken('A', 60);
    private static readonly string _tokenB = SetupTokenScript.FakeToken('B', 60);
    private static readonly string[] _reviewsOnly = ["REVIEWS"];
    private static readonly string[] _evalsOnly = ["EVALS"];

    [Fact]
    public async Task AssignEndpointEnforcesLiveHolderConflictGuardUnlessOverlapAllowed()
    {
        await using var factory = new AppFactory();
        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        };

        await factory.WriteStateFileAsync("live@example.com", TestContext.Current.CancellationToken);
        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "live@example.com", _tokenA);

        using HttpResponseMessage blocked = await client.PostAsJsonAsync(
            new Uri("/api/accounts/live%40example.com/assign", UriKind.Relative),
            new { role = new { prefix = "REVIEWS", organization = "octo" }, halves = "token" },
            TestContext.Current.CancellationToken);
        string blockedBody = await blocked.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        blocked.StatusCode.ShouldBe(HttpStatusCode.Conflict, blockedBody);
        JsonNode.Parse(blockedBody)!["refusal"]!.GetValue<string>().ShouldBe("LiveHolderConflict");
        factory.Secrets.Sets.ShouldBeEmpty();

        using HttpResponseMessage allowed = await client.PostAsJsonAsync(
            new Uri("/api/accounts/live%40example.com/assign?allowLiveOverlap=true", UriKind.Relative),
            new { role = new { prefix = "REVIEWS", organization = "octo" }, halves = "token" },
            TestContext.Current.CancellationToken);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.Secrets.Sets.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AssignEndpointSupportsDryRunAndCasExpectedCurrentAccount()
    {
        await using var factory = new AppFactory();
        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        };

        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "first@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "second@example.com", _tokenB);

        using HttpResponseMessage dry = await client.PostAsJsonAsync(
            new Uri("/api/accounts/first%40example.com/assign?dryRun=true", UriKind.Relative),
            new { role = new { prefix = "REVIEWS", organization = "octo" }, halves = "token" },
            TestContext.Current.CancellationToken);
        string dryBody = await dry.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        dry.StatusCode.ShouldBe(HttpStatusCode.OK, dryBody);
        JsonNode dryJson = JsonNode.Parse(dryBody)!;
        dryJson["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        factory.Secrets.Sets.ShouldBeEmpty();

        using HttpResponseMessage assigned = await client.PostAsJsonAsync(
            new Uri("/api/accounts/first%40example.com/assign", UriKind.Relative),
            new { role = new { prefix = "REVIEWS", organization = "octo" }, halves = "token", expectedCurrentAccount = string.Empty },
            TestContext.Current.CancellationToken);
        assigned.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage casFail = await client.PostAsJsonAsync(
            new Uri("/api/accounts/second%40example.com/assign", UriKind.Relative),
            new { role = new { prefix = "REVIEWS", organization = "octo" }, halves = "token", expectedCurrentAccount = "wrong@example.com" },
            TestContext.Current.CancellationToken);
        casFail.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await casFail.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("CurrentAccountMismatch");

        using HttpResponseMessage casOk = await client.PostAsJsonAsync(
            new Uri("/api/accounts/second%40example.com/assign", UriKind.Relative),
            new { role = new { prefix = "REVIEWS", organization = "octo" }, halves = "token", expectedCurrentAccount = "first@example.com" },
            TestContext.Current.CancellationToken);
        casOk.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SmartRotateCiRotatesExhaustedRoleToNextNonLocalAccountAndRequeuesFailedRuns()
    {
        await using var factory = new AppFactory();
        JsonObject cfg = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, TestContext.Current.CancellationToken))!.AsObject();
        cfg["laneRepositories"] = new JsonArray("octo/repo");
        cfg["laneCatalog"] = new JsonObject { ["repository"] = "octo/lanes", ["path"] = "lane-funding.json" };
        await File.WriteAllTextAsync(factory.ConfigPath, cfg.ToJsonString(), TestContext.Current.CancellationToken);

        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        var rerunClient = new RecordingRerunClient();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
            services.Replace(ServiceDescriptor.Singleton<IGhActionsRerunClient>(rerunClient));
        };

        reader.Respond("repos/octo/lanes/contents/lane-funding.json", new JsonObject
        {
            ["type"] = "file",
            ["encoding"] = "base64",
            ["content"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""
                { "version": 1, "org": "octo", "roles": [
                  { "id": "reviews", "secretPrefix": "REVIEWS", "tokenSecret": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "keySecret": "REVIEWS_CLAUDE_API_KEY",
                    "keyed": false, "category": "review", "lanes": [ { "id": "pr", "workflow": "claude-review.yml", "launcher": "claude-code-action", "currentSecrets": [] } ] }
                ] }
                """)),
        });
        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        reader.Respond("repos/octo/repo/actions/runs?status=failure&per_page=30", new JsonObject
        {
            ["workflow_runs"] = new JsonArray(new JsonObject
            {
                ["id"] = 4242,
                ["name"] = "Claude Code Review",
                ["path"] = ".github/workflows/claude-review.yml",
                ["event"] = "push",
                ["run_attempt"] = 1,
                ["repository"] = new JsonObject { ["id"] = 1001 },
                ["head_repository"] = new JsonObject { ["id"] = 1001 },
                ["updated_at"] = factory.Clock.GetUtcNow().AddMinutes(-15).UtcDateTime.ToString("O"),
            }),
        });
        reader.Respond("repos/octo/repo/actions/runs/4242/jobs?per_page=50", new JsonObject
        {
            ["jobs"] = new JsonArray(new JsonObject
            {
                ["id"] = 9001,
                ["name"] = "review",
                ["conclusion"] = "failure",
                ["steps"] = new JsonArray(),
            }),
        });
        reader.Respond("repos/octo/repo/check-runs/9001/annotations?per_page=50", new JsonArray(
            new JsonObject { ["message"] = "Claude hit usage limit (429 rate_limit)" }));

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "exhausted@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "live-local@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare-best@example.com", _tokenB);

        await factory.WriteStateFileAsync("live-local@example.com", TestContext.Current.CancellationToken);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        AccountEmail exhausted = AccountEmail.Parse("exhausted@example.com").Value;
        AccountEmail liveLocal = AccountEmail.Parse("live-local@example.com").Value;
        AccountEmail spareBest = AccountEmail.Parse("spare-best@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        await rosterFile.UpdateAsync(
            r => r.With(r.Find(exhausted)!.ClaimingToken(reviews, new DateOnly(2026, 9, 1), factory.Clock.GetUtcNow())),
            TestContext.Current.CancellationToken);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        quota.RecordSnapshot(new UsageSnapshot(exhausted, now, QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], null));
        quota.RecordSnapshot(new UsageSnapshot(liveLocal, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(1))], null));
        quota.RecordSnapshot(new UsageSnapshot(spareBest, now, QuotaSource.OnDemandRefresh, [Weekly(12.0, now.AddDays(2))], null));

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { avoidLiveHolders = true, requeueFailedRuns = true },
            TestContext.Current.CancellationToken);
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        JsonNode json = JsonNode.Parse(body)!;
        json["targetAccount"]!.GetValue<string>().ShouldBe("spare-best@example.com");
        json["rotatedCount"]!.GetValue<int>().ShouldBe(1);
        json["requeuedRuns"]!.GetValue<int>().ShouldBe(1);
        rerunClient.Requeued.ShouldBe([("octo/repo", 4242L)]);
    }

    [Fact]
    public async Task SmartRotateCiSupportsSourceAccountEvenBelowThresholdWithoutTouchingOtherAccounts()
    {
        await using var factory = new AppFactory();
        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        };

        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        reader.Respond("orgs/octo/actions/secrets/EVALS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "source@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "other-high@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        AccountEmail source = AccountEmail.Parse("source@example.com").Value;
        AccountEmail otherHigh = AccountEmail.Parse("other-high@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(source)!.ClaimingToken(reviews, new DateOnly(2026, 9, 1), now))
                .With(r.Find(otherHigh)!.ClaimingToken(evals, new DateOnly(2026, 9, 1), now)),
            TestContext.Current.CancellationToken);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(source, now, QuotaSource.OnDemandRefresh, [Weekly(25.0, now.AddDays(3))], null));
        quota.RecordSnapshot(new UsageSnapshot(otherHigh, now, QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(4))], null));
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(1))], null));

        using HttpResponseMessage invalid = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { sourceAccount = "not-an-email" },
            TestContext.Current.CancellationToken);
        invalid.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpResponseMessage mismatch = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { sourceAccount = "source@example.com", expectedCurrentAccount = "other-high@example.com", requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        mismatch.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await mismatch.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("CurrentAccountMismatch");

        using HttpResponseMessage rotated = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { sourceAccount = "source@example.com", expectedCurrentAccount = "source@example.com", requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        string body = await rotated.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        rotated.StatusCode.ShouldBe(HttpStatusCode.OK, body);

        JsonNode json = JsonNode.Parse(body)!;
        json["targetAccount"]!.GetValue<string>().ShouldBe("spare@example.com");
        json["rotatedCount"]!.GetValue<int>().ShouldBe(1);
        json["rotatedRoles"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["REVIEWS"]);

        Roster updated = await rosterFile.ReadAsync(TestContext.Current.CancellationToken);
        updated.Find(otherHigh)!.CiRoles.Select(static r => r.Role.Prefix).ShouldBe(["EVALS"]);
        updated.Find(spare)!.CiRoles.Select(static r => r.Role.Prefix).ShouldBe(["REVIEWS"]);
    }

    [Fact]
    public async Task CiFailoverCoordinatorAlwaysEmitsEventAndRespectsOptInAutoRotationGates()
    {
        await using var factory = new AppFactory();
        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        };

        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "ci-curr@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "ci-next@example.com", _tokenB);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        AccountEmail curr = AccountEmail.Parse("ci-curr@example.com").Value;
        AccountEmail next = AccountEmail.Parse("ci-next@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();

        await rosterFile.UpdateAsync(
            r => r.With(r.Find(curr)!.ClaimingToken(reviews, new DateOnly(2026, 9, 1), now)),
            TestContext.Current.CancellationToken);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(next, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(3))], null));

        AppEventBus eventBus = factory.Services.GetRequiredService<AppEventBus>();
        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();

        UsageSnapshot thresholdHit = new(curr, now, QuotaSource.OnDemandRefresh, [Weekly(96.0, now.AddDays(2))], null);
        SmartRotateResult? offResult = await failover.EvaluateAccountAsync(curr, thresholdHit, TestContext.Current.CancellationToken);
        offResult.ShouldBeNull();
        factory.Secrets.Sets.ShouldBeEmpty();
        eventBus.Recent().ShouldContain(evt =>
            evt.Type == AppEventTypes.CiThresholdHit
            && evt.Payload["nextCiPick"]!.GetValue<string>() == "ci-next@example.com");

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { OAuthCiAutoRotationEnabled = true },
            TestContext.Current.CancellationToken);

        UsageSnapshot exhaustedSnap = new(curr, now.AddMinutes(5), QuotaSource.OnDemandRefresh, [Weekly(100.0, now.AddDays(2))], null);
        SmartRotateResult? onResult = await failover.EvaluateAccountAsync(curr, exhaustedSnap, TestContext.Current.CancellationToken);
        onResult.ShouldNotBeNull();
        onResult.TargetAccount.ShouldBe("ci-next@example.com");
        onResult.RotatedCount.ShouldBe(1);
        factory.Secrets.Sets.Count.ShouldBe(1);
        eventBus.Recent().ShouldContain(evt => evt.Type == AppEventTypes.CiExhausted);
        eventBus.Recent().ShouldContain(evt => evt.Type == AppEventTypes.CiRotated);
    }

    [Fact]
    public async Task SmartRotateCiEnforcesBillingSafeguardsForKeyedRolesOnAutoAndExplicitTargets()
    {
        await using var factory = new AppFactory();
        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        };

        reader.Respond("orgs/octo/actions/secrets/EVALS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        reader.Respond("orgs/octo/actions/secrets/EVALS_CLAUDE_API_KEY", new JsonObject { ["visibility"] = "all" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "exhausted@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "unconfirmed@example.com", _tokenB);
        await AddAndStoreTokenAsync(client, "extra-on@example.com", _tokenB);
        await AddAndStoreTokenAsync(client, "unverified@example.com", _tokenB);
        await AddAndStoreTokenAsync(client, "safe-confirmed@example.com", _tokenB);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        AccountEmail exhausted = AccountEmail.Parse("exhausted@example.com").Value;
        AccountEmail unconfirmed = AccountEmail.Parse("unconfirmed@example.com").Value;
        AccountEmail extraOn = AccountEmail.Parse("extra-on@example.com").Value;
        AccountEmail unverified = AccountEmail.Parse("unverified@example.com").Value;
        AccountEmail safeConfirmed = AccountEmail.Parse("safe-confirmed@example.com").Value;
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(exhausted)!.ClaimingToken(evals, today, now).ClaimingKey(evals, today, now))
                .With(r.Find(unconfirmed)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = null })
                .With(r.Find(extraOn)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today })
                .With(r.Find(unverified)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today })
                .With(r.Find(safeConfirmed)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            TestContext.Current.CancellationToken);

        await store.WriteAsync(SecretKind.ConsoleApiKey, unconfirmed, "sk-ant-api03-unconfirmed", TestContext.Current.CancellationToken);
        await store.WriteAsync(SecretKind.ConsoleApiKey, extraOn, "sk-ant-api03-extra-on", TestContext.Current.CancellationToken);
        await store.WriteAsync(SecretKind.ConsoleApiKey, unverified, "sk-ant-api03-unverified", TestContext.Current.CancellationToken);
        await store.WriteAsync(SecretKind.ConsoleApiKey, safeConfirmed, "sk-ant-api03-safe", TestContext.Current.CancellationToken);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        ExtraUsageState extraOff = new(IsEnabled: false, DisabledReason: null, SpendLimitReached: false);
        ExtraUsageState extraEnabled = new(IsEnabled: true, DisabledReason: null, SpendLimitReached: false);
        quota.RecordSnapshot(new UsageSnapshot(exhausted, now, QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], extraOff));
        quota.RecordSnapshot(new UsageSnapshot(unconfirmed, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(1))], extraOff));
        quota.RecordSnapshot(new UsageSnapshot(extraOn, now, QuotaSource.OnDemandRefresh, [Weekly(6.0, now.AddDays(1))], extraEnabled));
        quota.RecordSnapshot(new UsageSnapshot(unverified, now, QuotaSource.OnDemandRefresh, [Weekly(7.0, now.AddDays(1))], null));
        quota.RecordSnapshot(new UsageSnapshot(safeConfirmed, now, QuotaSource.OnDemandRefresh, [Weekly(20.0, now.AddDays(2))], extraOff));

        using HttpResponseMessage unconfirmedRes = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { targetAccount = "unconfirmed@example.com", requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        unconfirmedRes.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await unconfirmedRes.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>()
            .ShouldBe(CostGate.Unconfirmed);

        using HttpResponseMessage extraOnRes = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { targetAccount = "extra-on@example.com", requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        extraOnRes.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await extraOnRes.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>()
            .ShouldBe(CostGate.ExtraUsageRead);

        using HttpResponseMessage unverifiedRes = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { targetAccount = "unverified@example.com", requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        unverifiedRes.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await unverifiedRes.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>()
            .ShouldBe(CostGate.Unconfirmed);

        factory.Secrets.Sets.ShouldBeEmpty();

        using HttpResponseMessage autoRes = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        string autoBody = await autoRes.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        autoRes.StatusCode.ShouldBe(HttpStatusCode.OK, autoBody);
        JsonNode autoJson = JsonNode.Parse(autoBody)!;
        autoJson["targetAccount"]!.GetValue<string>().ShouldBe("safe-confirmed@example.com");
        autoJson["rotatedCount"]!.GetValue<int>().ShouldBe(1);
        factory.Secrets.Sets.Count.ShouldBe(2);
    }

    [Fact]
    public async Task SmartRotateCiRefusesWhenLaneCatalogUnreadableOrKeyHalfRefusalSet()
    {
        await using var factory = new AppFactory();
        JsonObject cfg = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, TestContext.Current.CancellationToken))!.AsObject();
        cfg["laneCatalog"] = new JsonObject { ["repository"] = "octo/lanes", ["path"] = "lane-funding.json" };
        await File.WriteAllTextAsync(factory.ConfigPath, cfg.ToJsonString(), TestContext.Current.CancellationToken);

        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        };

        const string catalogPath = "repos/octo/lanes/contents/lane-funding.json";
        reader.Fail(catalogPath, new GhApiFailure("GitHub answered HTTP 502", RateLimited: false, 502));
        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        reader.Respond("orgs/octo/actions/secrets/EVALS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        reader.Respond("orgs/octo/actions/secrets/EVALS_CLAUDE_API_KEY", new JsonObject { ["visibility"] = "all" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "holder@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        AccountEmail holder = AccountEmail.Parse("holder@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(holder)!.ClaimingToken(reviews, today, now).ClaimingToken(evals, today, now).ClaimingKey(evals, today, now))
                .With(r.Find(spare)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            TestContext.Current.CancellationToken);
        await store.WriteAsync(SecretKind.ConsoleApiKey, spare, "sk-ant-api03-spare", TestContext.Current.CancellationToken);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        ExtraUsageState extraOff = new(IsEnabled: false, DisabledReason: null, SpendLimitReached: false);
        quota.RecordSnapshot(new UsageSnapshot(holder, now, QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], extraOff));
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(2))], extraOff));

        using HttpResponseMessage unreadRes = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { roles = _reviewsOnly, requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        unreadRes.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode unreadJson = JsonNode.Parse(await unreadRes.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        unreadJson["refusal"]!.GetValue<string>().ShouldBe("CatalogUnreadable");
        unreadJson["message"]!.GetValue<string>().ShouldContain("HTTP 502");
        factory.Secrets.Sets.ShouldBeEmpty();

        reader.Respond(catalogPath, new JsonObject
        {
            ["type"] = "file",
            ["encoding"] = "base64",
            ["content"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""
                { "version": 1, "org": "octo", "roles": [
                  { "id": "reviews", "secretPrefix": "REVIEWS", "tokenSecret": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "keySecret": "REVIEWS_CLAUDE_API_KEY",
                    "keyed": false, "category": "review", "lanes": [ { "id": "pr", "workflow": "r.yml", "launcher": "claude-code-action", "currentSecrets": [] } ] },
                  { "id": "evals", "secretPrefix": "EVALS", "tokenSecret": "EVALS_CLAUDE_CODE_OAUTH_TOKEN", "keySecret": "EVALS_CLAUDE_API_KEY",
                    "keyed": true, "category": "maintenance", "lanes": [ { "id": "judge", "workflow": "e.yml", "launcher": "run-claude-cli", "currentSecrets": [] } ] }
                ] }
                """)),
        });
        LaneCatalogStore catalogStore = factory.Services.GetRequiredService<LaneCatalogStore>();
        (await catalogStore.RefreshAsync(TestContext.Current.CancellationToken)).IsSuccess.ShouldBeTrue();

        factory.Clock.Advance(TimeSpan.FromMinutes(11));
        reader.Fail(catalogPath, new GhApiFailure("GitHub answered HTTP 503", RateLimited: false, 503));

        using HttpResponseMessage keyedRefused = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { roles = _evalsOnly, requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        keyedRefused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode keyedJson = JsonNode.Parse(await keyedRefused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        keyedJson["refusal"]!.GetValue<string>().ShouldBe("CatalogUnreadable");
        keyedJson["message"]!.GetValue<string>().ShouldContain("HTTP 503");
        factory.Secrets.Sets.ShouldBeEmpty();

        using HttpResponseMessage tokenAllowed = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { roles = _reviewsOnly, requeueFailedRuns = false },
            TestContext.Current.CancellationToken);
        string tokenBody = await tokenAllowed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        tokenAllowed.StatusCode.ShouldBe(HttpStatusCode.OK, tokenBody);
        JsonNode.Parse(tokenBody)!["rotatedCount"]!.GetValue<int>().ShouldBe(1);
        factory.Secrets.Sets.Count.ShouldBe(1);
    }

    [Fact]
    public async Task GhActionsRequeueServiceStopsImmediatelyOnRateLimit()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        ClaudeCodeAccountRotationConfiguration config = App.Configuration.ConfigurationDefaults.ForCurrentUser() with { LaneRepositories = ["octo/one", "octo/two"] };
        var reader = new ScriptedGhApiReader();
        reader.Fail("repos/octo/one/actions/runs?status=failure&per_page=30", new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, 429));
        var rerun = new RecordingRerunClient();
        using var telemetry = new AppTelemetry();

        var service = new GhActionsRequeueService(config, reader, rerun, clock, telemetry, NullLogger<GhActionsRequeueService>.Instance);
        RequeueSummary summary = await service.RequeueLimitFailedRunsAsync(null, null, TestContext.Current.CancellationToken);

        summary.RateLimited.ShouldBeTrue();
        summary.ScannedRepositories.ShouldBe(1);
        summary.RequeuedRuns.ShouldBeEmpty();
        rerun.Requeued.ShouldBeEmpty();
    }

    private static async Task AddAndStoreTokenAsync(HttpClient client, string email, string token)
    {
        using HttpResponseMessage add = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email },
            TestContext.Current.CancellationToken);
        add.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage put = await client.PutAsJsonAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(email) + "/ci-token-value", UriKind.Relative),
            new { token },
            TestContext.Current.CancellationToken);
        put.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private sealed class ScriptedGhApiReader : IGhApiReader
    {
        private readonly Dictionary<string, Result<JsonNode, GhApiFailure>> _responses = new(StringComparer.Ordinal);

        public void Respond(string path, JsonNode node) =>
            _responses[path] = Result<JsonNode, GhApiFailure>.Success(node);

        public void Fail(string path, GhApiFailure failure) =>
            _responses[path] = Result<JsonNode, GhApiFailure>.Failure(failure);

        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken) =>
            Task.FromResult(_responses.TryGetValue(path, out Result<JsonNode, GhApiFailure> res)
                ? res
                : Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("not scripted: " + path, RateLimited: false, 404)));
    }

    private sealed class RecordingRerunClient : IGhActionsRerunClient
    {
        public List<(string Repo, long RunId)> Requeued { get; } = [];

        public Task<Result<Unit, GhApiFailure>> RerunFailedJobsAsync(string repository, long runId, CancellationToken cancellationToken)
        {
            Requeued.Add((repository, runId));
            return Task.FromResult(Result<Unit, GhApiFailure>.Success(Unit.Value));
        }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<(SecretKind Kind, string Email), string> _values = [];

        public Task<Result<Unit, string>> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Success(Unit.Value));

        public Task<Result<Unit, string>> WriteAsync(SecretKind kind, AccountEmail email, string value, CancellationToken cancellationToken)
        {
            _values[(kind, email.Value)] = value;
            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        }

        public Task<Result<string?, string>> ReadAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken) =>
            Task.FromResult(Result<string?, string>.Success(_values.GetValueOrDefault((kind, email.Value))));

        public Task<Result<Unit, string>> DeleteAsync(SecretKind kind, AccountEmail email, CancellationToken cancellationToken)
        {
            _values.Remove((kind, email.Value));
            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        }
    }

    private static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("seven_day", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);
}
