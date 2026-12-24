using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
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

public sealed class CiFailoverReviewRegressionTests
{
    private static readonly string _tokenA = SetupTokenScript.FakeToken('A', 60);
    private static readonly string _tokenB = SetupTokenScript.FakeToken('B', 60);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AutoFailoverApiKeyFlagAloneNeverWritesOAuthTokenAndFailsClosedOnCostGate()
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
        await AddAndStoreTokenAsync(client, "curr@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        AccountEmail curr = AccountEmail.Parse("curr@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(curr)!.ClaimingToken(evals, today, now).ClaimingKey(evals, today, now))
                .With(r.Find(spare)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            Token);
        await store.WriteAsync(SecretKind.ConsoleApiKey, spare, "sk-ant-api03-spare-key", Token);

        ExtraUsageState extraOff = new(IsEnabled: false, DisabledReason: null, SpendLimitReached: false);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(3))], extraOff));

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { ApiKeyAutoRotationEnabled = true, OAuthCiAutoRotationEnabled = false, RequeueLimitFailedRuns = false },
            Token);

        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();

        SmartRotateResult? unsetResult = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now, QuotaSource.OnDemandRefresh, [Weekly(98.0, now.AddDays(2))], extraOff),
            Token);
        unsetResult.ShouldNotBeNull();
        unsetResult.Refusal.ShouldBe("CostGateDisabled");
        factory.Secrets.Sets.ShouldBeEmpty();

        factory.Clock.Advance(CiFailoverCoordinator.AutoRetryBackoff + TimeSpan.FromSeconds(5));
        reader.Respond("orgs/octo/actions/variables/METERED_API_KEYS_ENABLED", new JsonObject { ["name"] = "METERED_API_KEYS_ENABLED", ["value"] = "false" });
        SmartRotateResult? falseResult = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, factory.Clock.GetUtcNow(), QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], extraOff),
            Token);
        falseResult.ShouldNotBeNull();
        falseResult.Refusal.ShouldBe("CostGateDisabled");
        factory.Secrets.Sets.ShouldBeEmpty();

        factory.Clock.Advance(CiFailoverCoordinator.AutoRetryBackoff + TimeSpan.FromSeconds(5));
        reader.Respond("orgs/octo/actions/variables/METERED_API_KEYS_ENABLED", new JsonObject { ["name"] = "METERED_API_KEYS_ENABLED", ["value"] = "true" });
        SmartRotateResult? okResult = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, factory.Clock.GetUtcNow(), QuotaSource.OnDemandRefresh, [Weekly(100.0, now.AddDays(2))], extraOff),
            Token);
        okResult.ShouldNotBeNull();
        okResult.RotatedCount.ShouldBe(1);
        factory.Secrets.Sets.Count.ShouldBe(1);
        factory.Secrets.Sets[0].Secret.Name.ShouldBe("EVALS_CLAUDE_API_KEY");
    }

    [Fact]
    public async Task AutoFailoverOAuthFlagAloneOnKeyedRoleWithTokenOnlyHolderNeverWritesApiKey()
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
        await AddAndStoreTokenAsync(client, "curr@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        AccountEmail curr = AccountEmail.Parse("curr@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(curr)!.ClaimingToken(evals, today, now))
                .With(r.Find(spare)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            Token);
        await store.WriteAsync(SecretKind.ConsoleApiKey, spare, "sk-ant-api03-spare-key", Token);

        ExtraUsageState extraOff = new(IsEnabled: false, DisabledReason: null, SpendLimitReached: false);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(3))], extraOff));

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { ApiKeyAutoRotationEnabled = false, OAuthCiAutoRotationEnabled = true, RequeueLimitFailedRuns = false },
            Token);

        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();
        SmartRotateResult? result = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now, QuotaSource.OnDemandRefresh, [Weekly(98.0, now.AddDays(2))], extraOff),
            Token);

        result.ShouldNotBeNull();
        result.RotatedCount.ShouldBe(1);
        factory.Secrets.Sets.Count.ShouldBe(1);
        factory.Secrets.Sets[0].Secret.Name.ShouldBe("EVALS_CLAUDE_CODE_OAUTH_TOKEN");
    }

    [Fact]
    public async Task AutoFailoverRetriesAfterRefusalAndIsolatesSourceAccountSamePrefixRoles()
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
        reader.Respond("orgs/beta/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "holder-octo@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "holder-beta@example.com", _tokenA);

        AccountEmail holderOcto = AccountEmail.Parse("holder-octo@example.com").Value;
        AccountEmail holderBeta = AccountEmail.Parse("holder-beta@example.com").Value;
        CiRole octoReviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole betaReviews = new("REVIEWS", CiSecretScope.Organization, "beta");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(holderOcto)!.ClaimingToken(octoReviews, today, now))
                .With(r.Find(holderBeta)!.ClaimingToken(betaReviews, today, now)),
            Token);

        await factory.WriteStateFileAsync("holder-beta@example.com", Token);

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { OAuthCiAutoRotationEnabled = true, RequeueLimitFailedRuns = false },
            Token);

        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();
        DateTimeOffset resetAt = now.AddDays(2);

        SmartRotateResult? refused = await failover.EvaluateAccountAsync(
            holderOcto,
            new UsageSnapshot(holderOcto, now, QuotaSource.OnDemandRefresh, [Weekly(100.0, resetAt)], null),
            Token);
        refused.ShouldNotBeNull();
        refused.Refusal.ShouldBe("NoEligibleCiAccount");
        factory.Secrets.Sets.ShouldBeEmpty();

        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, resetAt)], null));
        factory.Clock.Advance(CiFailoverCoordinator.AutoRetryBackoff + TimeSpan.FromSeconds(5));

        SmartRotateResult? retried = await failover.EvaluateAccountAsync(
            holderOcto,
            new UsageSnapshot(holderOcto, factory.Clock.GetUtcNow(), QuotaSource.OnDemandRefresh, [Weekly(100.0, resetAt)], null),
            Token);
        retried.ShouldNotBeNull();
        retried.RotatedCount.ShouldBe(1);
        factory.Secrets.Sets.Count.ShouldBe(1);
        factory.Secrets.Sets[0].Secret.Owner.ShouldBe("octo");

        Roster updated = await rosterFile.ReadAsync(Token);
        updated.Find(holderBeta)!.CiRoles.ShouldContain(r => r.Role == betaReviews);
        updated.Find(spare)!.CiRoles.ShouldContain(r => r.Role == octoReviews);
    }

    [Fact]
    public async Task SmartRotateWritesNothingWhenKeySecretAccessFails()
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
        reader.Fail("orgs/octo/actions/secrets/EVALS_CLAUDE_API_KEY", new GhApiFailure("Forbidden", RateLimited: false, 403));

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "holder@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        AccountEmail holder = AccountEmail.Parse("holder@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(holder)!.ClaimingToken(evals, today, now).ClaimingKey(evals, today, now))
                .With(r.Find(spare)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            Token);
        await store.WriteAsync(SecretKind.ConsoleApiKey, spare, "sk-ant-api03-spare-key", Token);

        ExtraUsageState extraOff = new(IsEnabled: false, DisabledReason: null, SpendLimitReached: false);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(holder, now, QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], extraOff));
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(2))], extraOff));

        using HttpResponseMessage res = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { requeueFailedRuns = false },
            Token);
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode body = JsonNode.Parse(await res.Content.ReadAsStringAsync(Token))!;
        body["rotatedCount"]!.GetValue<int>().ShouldBe(0);
        body["rotatedRoles"]!.AsArray().ShouldBeEmpty();
        body["skippedRoles"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldContain("EVALS");
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public async Task GhActionsRequeueServiceRejectsForksUntrustedEventsFalse429sAndAttemptCapAndAcceptsCreditStopArtifact()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForCurrentUser() with { LaneRepositories = ["octo/repo"] };
        var reader = new ScriptedGhApiReader();
        var rerun = new RecordingRerunClient();
        using var telemetry = new AppTelemetry();

        string recentStamp = clock.GetUtcNow().AddMinutes(-10).UtcDateTime.ToString("O");
        reader.Respond("repos/octo/repo/actions/runs?status=failure&per_page=30", new JsonObject
        {
            ["workflow_runs"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = 101,
                    ["name"] = "Claude Review",
                    ["event"] = "pull_request",
                    ["run_attempt"] = 1,
                    ["repository"] = new JsonObject { ["id"] = 500 },
                    ["head_repository"] = new JsonObject { ["id"] = 999 },
                    ["updated_at"] = recentStamp,
                },
                new JsonObject
                {
                    ["id"] = 102,
                    ["name"] = "Claude Review",
                    ["event"] = "push",
                    ["run_attempt"] = 1,
                    ["repository"] = new JsonObject { ["id"] = 500 },
                    ["updated_at"] = recentStamp,
                },
                new JsonObject
                {
                    ["id"] = 103,
                    ["name"] = "Claude Review",
                    ["event"] = "issue_comment",
                    ["run_attempt"] = 1,
                    ["repository"] = new JsonObject { ["id"] = 500 },
                    ["head_repository"] = new JsonObject { ["id"] = 500 },
                    ["updated_at"] = recentStamp,
                },
                new JsonObject
                {
                    ["id"] = 104,
                    ["name"] = "Claude Review",
                    ["event"] = "push",
                    ["run_attempt"] = GhActionsRequeueService.MaxRunAttempt,
                    ["repository"] = new JsonObject { ["id"] = 500 },
                    ["head_repository"] = new JsonObject { ["id"] = 500 },
                    ["updated_at"] = recentStamp,
                },
                new JsonObject
                {
                    ["id"] = 105,
                    ["name"] = "PR #1429 check",
                    ["event"] = "push",
                    ["run_attempt"] = 1,
                    ["repository"] = new JsonObject { ["id"] = 500 },
                    ["head_repository"] = new JsonObject { ["id"] = 500 },
                    ["updated_at"] = recentStamp,
                },
                new JsonObject
                {
                    ["id"] = 106,
                    ["name"] = "Evals",
                    ["event"] = "schedule",
                    ["run_attempt"] = 2,
                    ["repository"] = new JsonObject { ["id"] = 500 },
                    ["head_repository"] = new JsonObject { ["id"] = 500 },
                    ["updated_at"] = recentStamp,
                }),
        });

        reader.Respond("repos/octo/repo/actions/runs/105/jobs?per_page=50", new JsonObject
        {
            ["jobs"] = new JsonArray(new JsonObject
            {
                ["id"] = 5001,
                ["name"] = "Build PR #1429 at line 429",
                ["conclusion"] = "failure",
                ["steps"] = new JsonArray(),
            }),
        });
        reader.Respond("repos/octo/repo/check-runs/5001/annotations?per_page=50", new JsonArray(
            new JsonObject { ["message"] = "syntax error on line 429" }));

        reader.Respond("repos/octo/repo/actions/runs/106/artifacts?per_page=30", new JsonObject
        {
            ["artifacts"] = new JsonArray(new JsonObject
            {
                ["name"] = "key-credit-stop-EVALS_CLAUDE_API_KEY",
                ["expired"] = false,
            }),
        });

        GhActionsRequeueService.MatchLimitIndicator("PR #1429 failed at line 429").ShouldBeNull();
        GhActionsRequeueService.MatchLimitIndicator("Upstream returned HTTP 429").ShouldNotBeNull();
        GhActionsRequeueService.MatchLimitIndicator("429 Too Many Requests").ShouldNotBeNull();

        var service = new GhActionsRequeueService(config, reader, rerun, clock, telemetry, NullLogger<GhActionsRequeueService>.Instance);
        RequeueSummary summary = await service.RequeueLimitFailedRunsAsync(null, null, Token);

        summary.CandidateRuns.ShouldBe(2);
        summary.RequeuedRuns.Count.ShouldBe(1);
        summary.RequeuedRuns[0].RunId.ShouldBe(106);
        summary.RequeuedRuns[0].MatchedReason.ShouldBe("key-credit-stop");
        rerun.Requeued.ShouldBe([("octo/repo", 106L)]);
    }

    [Fact]
    public async Task FleetRuntimeConfigKeepsLegacyApiKeyOptInSeparateAndPersistsMachineDisableAcrossRestart()
    {
        string root = Path.Combine(Path.GetTempPath(), "ccar-runtime-cfg-" + Guid.NewGuid().ToString("N"));
        try
        {
            string configPath = Path.Combine(root, "config.json");
            Directory.CreateDirectory(root);

            await File.WriteAllTextAsync(configPath, """{"apiKeyAutoRotation":{"enabled":true,"pollIntervalMinutes":15}}""", Token);
            ClaudeCodeAccountRotationConfiguration defaults = ConfigurationDefaults.ForUser(root, root, null);
            Result<ClaudeCodeAccountRotationConfiguration, string> legacyLoaded = await ConfigurationFile.LoadOrCreateAsync(configPath, defaults, Token);
            legacyLoaded.IsSuccess.ShouldBeTrue();
            using (var legacyRuntime = new FleetRuntimeConfig(legacyLoaded.Value, configPath))
            {
                legacyRuntime.ApiKeyAutoRotationEnabled.ShouldBeTrue();
                legacyRuntime.CiAutomation.ApiKeyAutoRotationEnabled.ShouldBeFalse();
            }

            using (var runtime = new FleetRuntimeConfig(legacyLoaded.Value, configPath))
            {
                (await runtime.UpdateCiAutomationAsync(runtime.CiAutomation with { ApiKeyAutoRotationEnabled = true }, Token)).IsSuccess.ShouldBeTrue();
                (await runtime.UpdateMachineAsync(label: null, syncPaused: null, apiKeyAutoRotationEnabled: false, Token)).IsSuccess.ShouldBeTrue();
                runtime.ApiKeyAutoRotationEnabled.ShouldBeFalse();
                runtime.CiAutomation.ApiKeyAutoRotationEnabled.ShouldBeFalse();
            }

            Result<ClaudeCodeAccountRotationConfiguration, string> reloaded = await ConfigurationFile.LoadOrCreateAsync(configPath, defaults, Token);
            reloaded.IsSuccess.ShouldBeTrue();
            using var restarted = new FleetRuntimeConfig(reloaded.Value, configPath);
            restarted.ApiKeyAutoRotationEnabled.ShouldBeFalse();
            restarted.CiAutomation.ApiKeyAutoRotationEnabled.ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AssignEndpointCasChecksBothHalvesForSplitHoldersAndSmartRotateRejectsMalformedJsonAndWrongTypes()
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
        await AddAndStoreTokenAsync(client, "token-holder@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "key-holder@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "target@example.com", _tokenB);

        AccountEmail tokenHolder = AccountEmail.Parse("token-holder@example.com").Value;
        AccountEmail keyHolder = AccountEmail.Parse("key-holder@example.com").Value;
        AccountEmail target = AccountEmail.Parse("target@example.com").Value;
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(tokenHolder)!.ClaimingToken(evals, today, now))
                .With(r.Find(keyHolder)!.ClaimingKey(evals, today, now))
                .With(r.Find(target)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            Token);
        await store.WriteAsync(SecretKind.ConsoleApiKey, target, "sk-ant-api03-target", Token);

        using HttpResponseMessage splitCas = await client.PostAsJsonAsync(
            new Uri("/api/accounts/target%40example.com/assign", UriKind.Relative),
            new
            {
                role = new { prefix = "EVALS", organization = "octo" },
                halves = "both",
                expectedCurrentAccount = "token-holder@example.com",
            },
            Token);
        splitCas.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await splitCas.Content.ReadAsStringAsync(Token))!["refusal"]!.GetValue<string>().ShouldBe("CurrentAccountMismatch");
        factory.Secrets.Sets.ShouldBeEmpty();

        string[] invalidBodies =
        [
            "{ truncated",
            "[\"REVIEWS\"]",
            """{"dryRun":"true"}""",
            """{"roles":"REVIEWS"}""",
            """{"roles":["  "]}""",
            """{"expectedCurrentAccount":123}""",
            """{"conflictPolicy":"unknown"}""",
        ];

        foreach (string raw in invalidBodies)
        {
            using var content = new StringContent(raw, Encoding.UTF8, "application/json");
            using HttpResponseMessage bad = await client.PostAsync(new Uri("/api/ci/smart-rotate", UriKind.Relative), content, Token);
            bad.StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"Expected 400 for body: {raw}");
        }

        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public async Task DelegatedAssignPreservesLiveOverlapOverrideAndCasGuards()
    {
        var desktopStore = new InMemorySecretStore();
        var laptopStore = new InMemorySecretStore();
        var desktopGh = new ScriptedGhApiReader();
        desktopGh.Respond("orgs/acme-org/actions/secrets/MAIN_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });

        await using var mesh = InProcessPeerMesh.Create(
            desktopOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(desktopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(desktopGh));
            },
            laptopOverrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(laptopStore));
                services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(new UnavailableGhApiReader("gh not installed")));
            });

        AccountEmail alpha = AccountEmail.Parse("alpha@example.com").Value;
        await desktopStore.WriteAsync(SecretKind.CiToken, alpha, _tokenA, Token);
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha) { CiTokenStoredOn = new DateOnly(2026, 9, 7) }),
            Token);
        await mesh.Desktop.WriteStateFileAsync("alpha@example.com", Token);

        (await mesh.Laptop.Services.GetRequiredService<PeerSyncService>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token))
            .Synced.ShouldBeTrue();

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();

        using HttpResponseMessage blocked = await laptopClient.PostAsJsonAsync(
            "/api/accounts/" + Uri.EscapeDataString("alpha@example.com") + "/assign",
            new { role = new { prefix = "MAIN", organization = "acme-org" }, halves = "token" },
            Token);
        blocked.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await blocked.Content.ReadAsStringAsync(Token))!["refusal"]!.GetValue<string>().ShouldBe("LiveHolderConflict");

        using HttpResponseMessage casFail = await laptopClient.PostAsJsonAsync(
            "/api/accounts/" + Uri.EscapeDataString("alpha@example.com") + "/assign?allowLiveOverlap=true&expectedCurrentAccount=someone-else%40example.com",
            new { role = new { prefix = "MAIN", organization = "acme-org" }, halves = "token" },
            Token);
        casFail.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await casFail.Content.ReadAsStringAsync(Token))!["refusal"]!.GetValue<string>().ShouldBe("CurrentAccountMismatch");

        using HttpResponseMessage allowed = await laptopClient.PostAsJsonAsync(
            "/api/accounts/" + Uri.EscapeDataString("alpha@example.com") + "/assign?allowLiveOverlap=true&expectedCurrentAccount=",
            new { role = new { prefix = "MAIN", organization = "acme-org" }, halves = "token" },
            Token);
        allowed.StatusCode.ShouldBe(HttpStatusCode.OK, await allowed.Content.ReadAsStringAsync(Token));
        mesh.Desktop.Secrets.Sets.Count.ShouldBe(1);
    }

    [Fact]
    public void CliRotateCiParsesDocumentedOptionsAndRefusesUnknownOrIncompleteFlags()
    {
        Result<CliCommands.CliRequest, string> ok = CliCommands.BuildRequest(
            "rotate-ci",
            ["--account", "ci@example.com", "--roles", "REVIEWS,EVALS", "--dry-run", "--requeue", "--force"]);
        ok.IsSuccess.ShouldBeTrue();
        ok.Value.Body!["sourceAccount"]!.GetValue<string>().ShouldBe("ci@example.com");
        ok.Value.Body["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        ok.Value.Body["requeueFailedRuns"]!.GetValue<bool>().ShouldBeTrue();
        ok.Value.Body["force"]!.GetValue<bool>().ShouldBeTrue();
        ok.Value.Body["roles"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["REVIEWS", "EVALS"]);

        CliCommands.BuildRequest("rotate-ci", ["--dryrun"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("rotate-ci", ["--role"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("rotate-ci", ["--roles", " , "]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("rotate-ci", ["--account"]).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task PeerMergedExhaustedSnapshotPublishesQuotaMergedAndNeverTriggersAutoFailover()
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
        reader.Respond("orgs/octo/actions/variables/METERED_API_KEYS_ENABLED", new JsonObject { ["name"] = "METERED_API_KEYS_ENABLED", ["value"] = "true" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "ci-peer@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare-peer@example.com", _tokenB);

        AccountEmail curr = AccountEmail.Parse("ci-peer@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare-peer@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(curr)!.ClaimingToken(reviews, today, now))
                .With(r.Find(spare)!),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(3))], null));

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with
            {
                OAuthCiAutoRotationEnabled = true,
                ApiKeyAutoRotationEnabled = true,
                RequeueLimitFailedRuns = false,
            },
            Token);

        AppEventBus eventBus = factory.Services.GetRequiredService<AppEventBus>();
        TaskCompletionSource barrierReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        eventBus.RegisterHandler((evt, _) =>
        {
            if (string.Equals(evt.Type, "test_barrier", StringComparison.Ordinal))
            {
                barrierReached.TrySetResult();
            }

            return Task.CompletedTask;
        });

        _ = quota.MergeSnapshot(new UsageSnapshot(
            curr,
            now.AddMinutes(1),
            QuotaSource.OnDemandRefresh,
            [Weekly(100.0, now.AddDays(2))],
            null));

        _ = eventBus.Publish("test_barrier", new JsonObject());
        await barrierReached.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        IReadOnlyList<AppEvent> recent = eventBus.Recent(50);
        recent.ShouldContain(evt =>
            evt.Type == AppEventTypes.QuotaMerged
            && evt.Payload["account"] != null
            && evt.Payload["account"]!.GetValue<string>() == curr.Value);
        recent.ShouldNotContain(static evt => evt.Type == AppEventTypes.QuotaUpdated);
        recent.ShouldNotContain(static evt => evt.Type == AppEventTypes.CiThresholdHit);
        recent.ShouldNotContain(static evt => evt.Type == AppEventTypes.CiExhausted);
        recent.ShouldNotContain(static evt => evt.Type == AppEventTypes.CiRotated);
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public async Task AutoFailoverReassignedBackWithinSameWindowTriggersSecondRotation()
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
        await AddAndStoreTokenAsync(client, "curr@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        AccountEmail curr = AccountEmail.Parse("curr@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        DateTimeOffset resetAt = now.AddDays(2);
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(curr)!.ClaimingToken(reviews, today, now))
                .With(r.Find(spare)!),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, resetAt)], null));

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { OAuthCiAutoRotationEnabled = true, RequeueLimitFailedRuns = false },
            Token);

        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();

        SmartRotateResult? first = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now, QuotaSource.OnDemandRefresh, [Weekly(98.0, resetAt)], null),
            Token);
        first.ShouldNotBeNull();
        first.RotatedCount.ShouldBe(1);
        first.TargetAccount.ShouldBe(spare.Value);
        factory.Secrets.Sets.Count.ShouldBe(1);

        await rosterFile.UpdateAsync(
            r => r.With(r.Find(curr)!.ClaimingToken(reviews, today, now.AddSeconds(1))),
            Token);

        SmartRotateResult? second = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now.AddSeconds(2), QuotaSource.OnDemandRefresh, [Weekly(98.0, resetAt)], null),
            Token);
        second.ShouldNotBeNull();
        second.RotatedCount.ShouldBe(1);
        second.TargetAccount.ShouldBe(spare.Value);
        factory.Secrets.Sets.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AutoFailoverClearsLatchesWhenAccountGainsOrLosesHalfOfExistingRole()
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
        reader.Respond("orgs/octo/actions/variables/METERED_API_KEYS_ENABLED", new JsonObject { ["name"] = "METERED_API_KEYS_ENABLED", ["value"] = "true" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "curr@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        AccountEmail curr = AccountEmail.Parse("curr@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        DateTimeOffset resetAt = now.AddDays(2);
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(curr)!.ClaimingToken(evals, today, now))
                .With(r.Find(spare)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            Token);
        await store.WriteAsync(SecretKind.ConsoleApiKey, spare, "sk-ant-api03-spare-key", Token);

        ExtraUsageState extraOff = new(IsEnabled: false, DisabledReason: null, SpendLimitReached: false);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, resetAt)], extraOff));

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { ApiKeyAutoRotationEnabled = true, OAuthCiAutoRotationEnabled = false, RequeueLimitFailedRuns = false },
            Token);

        AppEventBus eventBus = factory.Services.GetRequiredService<AppEventBus>();
        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();

        SmartRotateResult? initial = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now, QuotaSource.OnDemandRefresh, [Weekly(98.0, resetAt)], extraOff),
            Token);
        initial.ShouldBeNull();
        eventBus.Recent(50).Count(static e => e.Type == AppEventTypes.CiThresholdHit).ShouldBe(1);

        await rosterFile.UpdateAsync(
            r => r.With(r.Find(curr)!.ClaimingKey(evals, today, now.AddSeconds(1))),
            Token);

        SmartRotateResult? afterGainKey = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now.AddSeconds(2), QuotaSource.OnDemandRefresh, [Weekly(98.0, resetAt)], extraOff),
            Token);
        afterGainKey.ShouldNotBeNull();
        afterGainKey.RotatedCount.ShouldBe(1);
        factory.Secrets.Sets.ShouldHaveSingleItem().Secret.Name.ShouldBe("EVALS_CLAUDE_API_KEY");
        eventBus.Recent(50).Count(static e => e.Type == AppEventTypes.CiThresholdHit).ShouldBe(2);
    }

    private static async Task AddAndStoreTokenAsync(HttpClient client, string email, string token)
    {
        using HttpResponseMessage add = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email },
            Token);
        add.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage put = await client.PutAsJsonAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(email) + "/ci-token-value", UriKind.Relative),
            new { token },
            Token);
        put.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("seven_day", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);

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
}
