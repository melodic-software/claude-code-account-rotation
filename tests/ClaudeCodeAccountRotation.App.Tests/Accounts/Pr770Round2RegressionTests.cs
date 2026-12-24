using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

public sealed class Pr770Round2RegressionTests
{
    private static readonly string _tokenA = SetupTokenScript.FakeToken('A', 60);
    private static readonly string _tokenB = SetupTokenScript.FakeToken('B', 60);
    private static readonly string[] _evalsOnly = ["EVALS"];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AutoFailoverDoesNotLatchPartialSkipAndRetriesAfterBackoff()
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
        reader.Fail("orgs/octo/actions/secrets/TRIAGE_CLAUDE_CODE_OAUTH_TOKEN", new GhApiFailure("transient 502", RateLimited: false, 502));

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "curr@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        AccountEmail curr = AccountEmail.Parse("curr@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole triage = new("TRIAGE", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r.With(r.Find(curr)!.ClaimingToken(reviews, today, now).ClaimingToken(triage, today, now)),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(3))], null));

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { OAuthCiAutoRotationEnabled = true, RequeueLimitFailedRuns = false },
            Token);

        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();
        UsageSnapshot hot = new(curr, now, QuotaSource.OnDemandRefresh, [Weekly(98.0, now.AddDays(2))], null);

        SmartRotateResult? first = await failover.EvaluateAccountAsync(curr, hot, Token);
        first.ShouldNotBeNull();
        first.RotatedRoles.ShouldBe(["REVIEWS"]);
        first.SkippedRoles.ShouldBe(["TRIAGE"]);

        SmartRotateResult? duringBackoff = await failover.EvaluateAccountAsync(curr, hot, Token);
        duringBackoff.ShouldBeNull();

        factory.Clock.Advance(CiFailoverCoordinator.AutoRetryBackoff + TimeSpan.FromSeconds(1));
        reader.Respond("orgs/octo/actions/secrets/TRIAGE_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });

        SmartRotateResult? retry = await failover.EvaluateAccountAsync(curr, hot, Token);
        retry.ShouldNotBeNull();
        retry.RotatedRoles.ShouldBe(["TRIAGE"]);
        retry.SkippedRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task UnrelatedAutomationPutPreservesLegacyApiKeyOptInAndFleetToggleEnableDoesNotArmCiAutomationAcrossRestart()
    {
        await using var factory = new AppFactory();
        JsonObject cfg = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        cfg["apiKeyAutoRotation"] = new JsonObject { ["enabled"] = true, ["pollIntervalMinutes"] = 15 };
        cfg.Remove("ciAutomation");
        await File.WriteAllTextAsync(factory.ConfigPath, cfg.ToJsonString(), Token);

        using HttpClient client = factory.CreateMutatingClient();
        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        runtime.ApiKeyAutoRotationEnabled.ShouldBeTrue();
        runtime.CiAutomation.ApiKeyAutoRotationEnabled.ShouldBeFalse();

        using HttpResponseMessage putRes = await client.PutAsJsonAsync(
            new Uri("/api/settings/automation", UriKind.Relative),
            new { staleThresholdMinutes = 60 },
            Token);
        putRes.StatusCode.ShouldBe(HttpStatusCode.OK);
        runtime.ApiKeyAutoRotationEnabled.ShouldBeTrue();
        runtime.CiAutomation.ApiKeyAutoRotationEnabled.ShouldBeFalse();
        runtime.CiAutomation.StaleThresholdMinutes.ShouldBe(60);

        ClaudeCodeAccountRotationConfiguration defaults = ConfigurationDefaults.ForUser(factory.AppData, factory.AppData, null);
        Result<ClaudeCodeAccountRotationConfiguration, string> reloadedAfterPut =
            await ConfigurationFile.LoadOrCreateAsync(factory.ConfigPath, defaults, Token);
        reloadedAfterPut.IsSuccess.ShouldBeTrue();
        using (var afterPut = new FleetRuntimeConfig(reloadedAfterPut.Value, factory.ConfigPath))
        {
            afterPut.ApiKeyAutoRotationEnabled.ShouldBeTrue();
            afterPut.CiAutomation.ApiKeyAutoRotationEnabled.ShouldBeFalse();
        }

        (await runtime.UpdateMachineAsync(label: null, syncPaused: null, apiKeyAutoRotationEnabled: false, Token)).IsSuccess.ShouldBeTrue();
        (await runtime.UpdateMachineAsync(label: null, syncPaused: null, apiKeyAutoRotationEnabled: true, Token)).IsSuccess.ShouldBeTrue();
        runtime.ApiKeyAutoRotationEnabled.ShouldBeTrue();
        runtime.CiAutomation.ApiKeyAutoRotationEnabled.ShouldBeFalse();

        Result<ClaudeCodeAccountRotationConfiguration, string> reloadedAfterToggle =
            await ConfigurationFile.LoadOrCreateAsync(factory.ConfigPath, defaults, Token);
        reloadedAfterToggle.IsSuccess.ShouldBeTrue();
        using var restarted = new FleetRuntimeConfig(reloadedAfterToggle.Value, factory.ConfigPath);
        restarted.ApiKeyAutoRotationEnabled.ShouldBeTrue();
        restarted.CiAutomation.ApiKeyAutoRotationEnabled.ShouldBeFalse();
    }

    [Fact]
    public async Task SmartRotateSkipsUnlistedRosterRoleAndAutoFailoverRefusesToCreateMissingOrgSecret()
    {
        await using var factory = new AppFactory();
        JsonObject cfg = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, Token))!.AsObject();
        cfg["laneCatalog"] = new JsonObject { ["repository"] = "octo/lanes", ["path"] = "lane-funding.json" };
        await File.WriteAllTextAsync(factory.ConfigPath, cfg.ToJsonString(), Token);

        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        };

        reader.Respond("repos/octo/lanes/contents/lane-funding.json", new JsonObject
        {
            ["type"] = "file",
            ["encoding"] = "base64",
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("""
                { "version": 1, "org": "octo", "roles": [
                  { "id": "reviews", "secretPrefix": "REVIEWS", "tokenSecret": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "keySecret": "REVIEWS_CLAUDE_API_KEY",
                    "keyed": false, "category": "review", "lanes": [ { "id": "pr", "workflow": "claude-review.yml", "launcher": "claude-code-action", "currentSecrets": [] } ] }
                ] }
                """)),
        });
        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });

        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "holder@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);

        AccountEmail holder = AccountEmail.Parse("holder@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole listed = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole unlisted = new("RETIRED", CiSecretScope.Organization, "octo");
        CiRole foreignOrg = new("REVIEWS", CiSecretScope.Organization, "evil-org");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r.With(r.Find(holder)!
                .ClaimingToken(listed, today, now)
                .ClaimingToken(unlisted, today, now)
                .ClaimingToken(foreignOrg, today, now)),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(holder, now, QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], null));
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(2))], null));

        using HttpResponseMessage res = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { requeueFailedRuns = false },
            Token);
        string body = await res.Content.ReadAsStringAsync(Token);
        res.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        JsonNode json = JsonNode.Parse(body)!;
        json["rotatedRoles"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["REVIEWS"]);
        List<string> skipped = [.. json["skippedRoles"]!.AsArray().Select(static n => n!.GetValue<string>())];
        skipped.ShouldContain("RETIRED");
        factory.Secrets.Sets.Select(static s => s.Secret.Name).ShouldBe(["REVIEWS_CLAUDE_CODE_OAUTH_TOKEN"]);

        reader.Fail("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new GhApiFailure("Not Found", RateLimited: false, 404));
        Result<SecretTarget, GhApiFailure> missingAuto = await reader.ReadAccessAsync(
            listed.TokenSecret,
            Token,
            allowCreateOrgSecret: false);
        missingAuto.IsFailure.ShouldBeTrue();
        missingAuto.Error.Status.ShouldBe(404);
    }

    [Fact]
    public async Task RequeueFailsClosedWithoutCatalogAndMatchesCatalogByWorkflowPathOnly()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        string recentStamp = clock.GetUtcNow().AddMinutes(-10).UtcDateTime.ToString("O");
        ClaudeCodeAccountRotationConfiguration config = ConfigurationDefaults.ForCurrentUser() with
        {
            LaneRepositories = ["octo/repo"],
        };
        var reader = new ScriptedGhApiReader();
        var rerun = new RecordingRerunClient();
        using var telemetry = new AppTelemetry();

        reader.Respond("repos/octo/repo/actions/runs?status=failure&per_page=30", new JsonObject
        {
            ["workflow_runs"] = new JsonArray(
                new JsonObject
                {
                    ["id"] = 201,
                    ["name"] = "claude-review.yml",
                    ["path"] = ".github/workflows/deploy.yml",
                    ["event"] = "push",
                    ["run_attempt"] = 1,
                    ["repository"] = new JsonObject { ["id"] = 500 },
                    ["head_repository"] = new JsonObject { ["id"] = 500 },
                    ["updated_at"] = recentStamp,
                },
                new JsonObject
                {
                    ["id"] = 202,
                    ["name"] = "Release",
                    ["path"] = ".github/workflows/release.yml",
                    ["event"] = "push",
                    ["run_attempt"] = 1,
                    ["repository"] = new JsonObject { ["id"] = 500 },
                    ["head_repository"] = new JsonObject { ["id"] = 500 },
                    ["updated_at"] = recentStamp,
                }),
        });
        reader.Respond("repos/octo/repo/actions/runs/201/jobs?per_page=50", new JsonObject
        {
            ["jobs"] = new JsonArray(new JsonObject
            {
                ["id"] = 9001,
                ["name"] = "rate limit failure",
                ["conclusion"] = "failure",
                ["steps"] = new JsonArray(),
            }),
        });
        reader.Respond("repos/octo/repo/actions/runs/202/artifacts?per_page=30", new JsonObject
        {
            ["artifacts"] = new JsonArray(new JsonObject
            {
                ["name"] = "key-credit-stop-EVALS_CLAUDE_API_KEY",
                ["expired"] = false,
            }),
        });

        var noCatalogService = new GhActionsRequeueService(config, reader, rerun, clock, telemetry, NullLogger<GhActionsRequeueService>.Instance);
        RequeueSummary noCatSummary = await noCatalogService.RequeueLimitFailedRunsAsync(null, null, Token);
        noCatSummary.RequeuedRuns.Select(static r => r.RunId).ShouldBe([202L]);

        ClaudeCodeAccountRotationConfiguration catConfig = config with
        {
            LaneCatalog = new LaneCatalogSource("octo/lanes", "lane-funding.json", null),
        };
        reader.Respond("repos/octo/lanes/contents/lane-funding.json", new JsonObject
        {
            ["type"] = "file",
            ["encoding"] = "base64",
            ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("""
                { "version": 1, "org": "octo", "roles": [
                  { "id": "reviews", "secretPrefix": "REVIEWS", "tokenSecret": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "keySecret": "REVIEWS_CLAUDE_API_KEY",
                    "keyed": false, "category": "review", "lanes": [ { "id": "pr", "workflow": "claude-review.yml", "launcher": "claude-code-action", "currentSecrets": [] } ] }
                ] }
                """)),
        });
        using var catalogStore = new LaneCatalogStore(catConfig, reader, clock);
        (await catalogStore.RefreshAsync(Token)).IsSuccess.ShouldBeTrue();

        var rerunWithCatalog = new RecordingRerunClient();
        var catService = new GhActionsRequeueService(catConfig, reader, rerunWithCatalog, clock, telemetry, NullLogger<GhActionsRequeueService>.Instance, catalogStore);
        RequeueSummary catSummary = await catService.RequeueLimitFailedRunsAsync(null, null, Token);
        catSummary.RequeuedRuns.ShouldBeEmpty();
    }

    [Fact]
    public async Task AssignEndpointsRejectMalformedDryRunAndDelegationGuardsPeerDryRunSupport()
    {
        await using var factory = new AppFactory();
        var store = new InMemorySecretStore();
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, "a@example.com", _tokenA);

        using HttpResponseMessage badQuery = await client.PostAsJsonAsync(
            new Uri("/api/accounts/a%40example.com/assign?dryRun=1", UriKind.Relative),
            new { role = new { prefix = "REVIEWS", organization = "octo" }, halves = "token" },
            Token);
        badQuery.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        using HttpResponseMessage badBody = await client.PostAsJsonAsync(
            new Uri("/api/assign", UriKind.Relative),
            new
            {
                dryRun = "true",
                rows = new[]
                {
                    new { account = "a@example.com", role = new { prefix = "REVIEWS", organization = "octo" }, halves = "token" },
                },
            },
            Token);
        badBody.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        factory.Secrets.Sets.ShouldBeEmpty();

        FleetCiDelegationService.SupportsDryRun(null).ShouldBeFalse();
        FleetCiDelegationService.SupportsDryRun("unknown").ShouldBeFalse();
        FleetCiDelegationService.SupportsDryRun("0.1.0").ShouldBeFalse();
        FleetCiDelegationService.SupportsDryRun(AppComposition.Version).ShouldBeTrue();

        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail acct = AccountEmail.Parse("delegated@example.com").Value;
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(r => r.With(new RosterEntry(acct)), Token);
        PeerTelemetryCache desktopTelemetry = mesh.Desktop.Services.GetRequiredService<PeerTelemetryCache>();
        await desktopTelemetry.UpsertAsync(
            new PeerTelemetrySnapshot(
                InProcessPeerMesh.LaptopId,
                "Laptop",
                Online: true,
                mesh.Desktop.Clock.GetUtcNow(),
                mesh.Desktop.Clock.GetUtcNow(),
                LastSyncError: null,
                AppVersion: "0.1.0",
                Sides: [],
                LoggedInAccounts: [],
                StoredSecretAccounts: [new PeerStoredSecretSummary(acct.Value, HasConsoleApiKey: false, HasAdminKey: false, HasCiToken: true)],
                ApiKeyAutoRotation: null),
            Token);

        FleetCiDelegationService delegation = mesh.Desktop.Services.GetRequiredService<FleetCiDelegationService>();
        IResult? unsupported = await delegation.TryDelegateSingleAssignAsync(
            acct,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["dryRun"] = true, ["halves"] = "token", ["role"] = new JsonObject { ["prefix"] = "REVIEWS", ["organization"] = "octo" } },
            mesh.Desktop.Services.GetRequiredService<RosterFile>(),
            mesh.Desktop.Services.GetRequiredService<ISecretStore>(),
            mesh.Desktop.Services.GetRequiredService<ICiSecretWriter>(),
            mesh.Desktop.Services.GetRequiredService<IGhApiReader>(),
            Token);
        unsupported.ShouldNotBeNull();
        (unsupported as IStatusCodeHttpResult)!.StatusCode.ShouldBe(StatusCodes.Status409Conflict);
        mesh.SentRequests.ShouldNotContain(static req => req.Operation.Contains("/assign", StringComparison.Ordinal));

        await desktopTelemetry.UpsertAsync(
            new PeerTelemetrySnapshot(
                InProcessPeerMesh.LaptopId,
                "Laptop",
                Online: true,
                mesh.Desktop.Clock.GetUtcNow(),
                mesh.Desktop.Clock.GetUtcNow(),
                LastSyncError: null,
                AppVersion: AppComposition.Version,
                Sides: [],
                LoggedInAccounts: [],
                StoredSecretAccounts: [new PeerStoredSecretSummary(acct.Value, HasConsoleApiKey: false, HasAdminKey: false, HasCiToken: true)],
                ApiKeyAutoRotation: null),
            Token);
        mesh.InterceptOperation = (_, op) => op.Contains("/assign", StringComparison.Ordinal)
            ? new PeerTransportResponse(200, Encoding.UTF8.GetBytes("""{"message":"wrote secrets"}"""))
            : null;
        IResult? unconfirmed = await delegation.TryDelegateSingleAssignAsync(
            acct,
            wantToken: true,
            wantKey: false,
            new JsonObject { ["dryRun"] = true, ["halves"] = "token", ["role"] = new JsonObject { ["prefix"] = "REVIEWS", ["organization"] = "octo" } },
            mesh.Desktop.Services.GetRequiredService<RosterFile>(),
            mesh.Desktop.Services.GetRequiredService<ISecretStore>(),
            mesh.Desktop.Services.GetRequiredService<ICiSecretWriter>(),
            mesh.Desktop.Services.GetRequiredService<IGhApiReader>(),
            Token);
        unconfirmed.ShouldNotBeNull();
        (unconfirmed as IStatusCodeHttpResult)!.StatusCode.ShouldBe(StatusCodes.Status502BadGateway);
    }

    [Fact]
    public async Task TransitivePullRefusesUnpairedOriginatingPeerAndPermitsPairedFullOperator()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail beta = AccountEmail.Parse("beta@example.com").Value;
        await mesh.Desktop.ParkedProfileAsync(beta.Value, "refresh-beta-transitive", Token);

        ParkedFamilyHandoffService handoff = mesh.Desktop.Services.GetRequiredService<ParkedFamilyHandoffService>();
        RemotePeerConfiguration laptopPeer = mesh.Desktop.Services.GetRequiredService<RemotePeerRegistry>().All
            .Single(p => p.Machine == InProcessPeerMesh.LaptopId);
        AuthenticatedPeerContext caller = new(laptopPeer, "test-key");

        HandoffEndpointResult unpaired = await handoff.HandlePullRequestAsync(
            caller,
            new JsonObject { ["email"] = beta.Value, ["originatingPeer"] = "unpaired-peer-01" },
            Token);
        unpaired.StatusCode.ShouldBe(403);

        HandoffEndpointResult pairedFullOp = await handoff.HandlePullRequestAsync(
            caller,
            new JsonObject { ["email"] = beta.Value, ["originatingPeer"] = InProcessPeerMesh.LaptopId.Value },
            Token);
        pairedFullOp.StatusCode.ShouldBe(200);
    }

    [Fact]
    public async Task McpSmartRotateDefaultsToDryRunAllowlistsFieldsMarksDestructiveAndGatesMutations()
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
        await AddAndStoreTokenAsync(client, "hot@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare@example.com", _tokenB);
        await AddAndStoreTokenAsync(client, "sneaky@example.com", _tokenB);

        AccountEmail hot = AccountEmail.Parse("hot@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(r.Find(hot)!.ClaimingToken(reviews, new DateOnly(2026, 9, 1), now)),
            Token);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(hot, now, QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], null));
        quota.RecordSnapshot(new UsageSnapshot(spare, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(2))], null));

        string baseUrl = client.BaseAddress!.ToString().TrimEnd('/');
        string loopbackToken = factory.Services.GetRequiredService<InstanceLock>().Token;
        var mcp = new McpStdioServer(client, () => (baseUrl, loopbackToken));

        JsonObject? listResp = await mcp.HandleLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Token);
        JsonObject smartRotateDef = listResp!["result"]!["tools"]!.AsArray()
            .Select(static n => n!.AsObject())
            .Single(static t => t["name"]!.GetValue<string>() == "smart_rotate_ci");
        smartRotateDef["annotations"]!["destructiveHint"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject? defaultCall = await mcp.HandleLineAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"smart_rotate_ci","arguments":{"targetAccount":"sneaky@example.com","allowLiveOverlap":true,"sourceAccount":"hot@example.com"}}}""",
            Token);
        defaultCall!["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode defaultBody = JsonNode.Parse(defaultCall["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        defaultBody["dryRun"]!.GetValue<bool>().ShouldBeTrue();
        defaultBody["targetAccount"]!.GetValue<string>().ShouldNotBe("sneaky@example.com");
        factory.Secrets.Sets.ShouldBeEmpty();

        JsonObject? blockedWrite = await mcp.HandleLineAsync(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"smart_rotate_ci","arguments":{"dryRun":false,"requeueFailedRuns":false}}}""",
            Token);
        blockedWrite!["result"]!["isError"]!.GetValue<bool>().ShouldBeTrue();
        JsonNode blockedBody = JsonNode.Parse(blockedWrite["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        blockedBody["refusal"]!.GetValue<string>().ShouldBe("McpSmartRotateDisabled");
        factory.Secrets.Sets.ShouldBeEmpty();

        using HttpResponseMessage optIn = await client.PutAsJsonAsync(
            new Uri("/api/settings/automation", UriKind.Relative),
            new { allowMcpSmartRotate = true },
            Token);
        optIn.StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonObject? allowedWrite = await mcp.HandleLineAsync(
            """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"smart_rotate_ci","arguments":{"dryRun":false,"requeueFailedRuns":false}}}""",
            Token);
        allowedWrite!["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        factory.Secrets.Sets.Count.ShouldBe(1);
    }

    [Fact]
    public async Task WebhookPayloadRecursivelyHashesEmailsInPeerOfflineErrorText()
    {
        List<string> webhookBodies = [];
        using var handler = new CapturingHttpHandler(body => webhookBodies.Add(body));
        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        using var bus = new AppEventBus(
            clock,
            NullLogger<AppEventBus>.Instance,
            webhookUrlResolver: static () => new Uri("http://127.0.0.1:49999/hook"),
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false),
            hashWebhookEmailsResolver: static () => true);

        AppEvent evt = new(
            1,
            AppEventTypes.PeerOffline,
            clock.GetUtcNow(),
            new JsonObject
            {
                ["machine"] = "laptop-01",
                ["error"] = "peer rejected alice@example.com during sync",
                ["nested"] = new JsonObject
                {
                    ["detail"] = "fallback bob@example.org failed",
                    ["items"] = new JsonArray("carol@example.net"),
                },
            });

        await bus.DispatchWebhookAsync(new Uri("http://127.0.0.1:49999/hook"), evt, Token);
        webhookBodies.Count.ShouldBe(1);
        string body = webhookBodies[0];
        body.ShouldNotContain("alice@example.com");
        body.ShouldNotContain("bob@example.org");
        body.ShouldNotContain("carol@example.net");
        body.ShouldContain(AppTelemetry.FormatAccountTag("alice@example.com", hashAccountEmails: true));
        body.ShouldContain(AppTelemetry.FormatAccountTag("bob@example.org", hashAccountEmails: true));
        body.ShouldContain(AppTelemetry.FormatAccountTag("carol@example.net", hashAccountEmails: true));
    }

    [Fact]
    public void DiagnosticsRingExcludesClaudeCliProcessAuthStatusAndRedactsGitHubAndJsonTokens()
    {
        var ring = new DiagnosticsRingBuffer(ObservabilityOptions.Default);
        ring.RecordLog(
            LogLevel.Warning,
            typeof(ClaudeCliProcessAuthStatus).FullName!,
            "raw child stdout: {\"access_token\":\"secret\"}");
        ring.Snapshot().ShouldBeEmpty();

        ring.RecordLog(
            LogLevel.Warning,
            "ClaudeCodeAccountRotation.App.TestCategory",
            "ghp_1234567890abcdef gho_abcdef1234567890 ghu_1234567890abcdef ghs_1234567890abcdef github_pat_11AAAAAA_BBBBBBBB {\"access_token\":\"tok-a\",\"refresh_token\":\"tok-r\",\"accessToken\":\"tok-a2\",\"refreshToken\":\"tok-r2\"}");

        DiagnosticEntry entry = ring.Snapshot().ShouldHaveSingleItem();
        entry.Message.ShouldNotContain("ghp_1234567890abcdef");
        entry.Message.ShouldNotContain("gho_abcdef1234567890");
        entry.Message.ShouldNotContain("ghu_1234567890abcdef");
        entry.Message.ShouldNotContain("ghs_1234567890abcdef");
        entry.Message.ShouldNotContain("github_pat_11AAAAAA_BBBBBBBB");
        entry.Message.ShouldNotContain("tok-a");
        entry.Message.ShouldNotContain("tok-r");
        entry.Message.ShouldNotContain("tok-a2");
        entry.Message.ShouldNotContain("tok-r2");
    }

    [Fact]
    public void OtlpIgnoresAmbientOtelVarRequiresHttpsOffLoopbackAndReportsResolvedSource()
    {
        Func<string, string?> ambientOnly = key =>
            key == "OTEL_EXPORTER_OTLP_ENDPOINT" ? "https://ambient.example.com:4318" : null;
        OtlpJsonExporter.ResolveEndpoint(new ObservabilityOptions(OtlpEndpoint: null), ambientOnly).ShouldBeNull();

        Func<string, string?> appEnvHttps = key =>
            key == OtlpJsonExporter.EnvironmentVariableName ? "https://otel.example.com:4318" : null;
        (Uri? envUri, string? envSource) = OtlpJsonExporter.ResolveEndpointWithSource(new ObservabilityOptions(OtlpEndpoint: null), appEnvHttps);
        envUri.ShouldBe(new Uri("https://otel.example.com:4318"));
        envSource.ShouldBe("env:" + OtlpJsonExporter.EnvironmentVariableName);

        Func<string, string?> appEnvInsecureHttp = key =>
            key == OtlpJsonExporter.EnvironmentVariableName ? "http://otel.example.com:4318" : null;
        OtlpJsonExporter.ResolveEndpoint(new ObservabilityOptions(OtlpEndpoint: null), appEnvInsecureHttp).ShouldBeNull();
        OtlpJsonExporter.ResolveEndpoint(new ObservabilityOptions(OtlpEndpoint: "http://otel.example.com:4318"), static _ => null).ShouldBeNull();
        OtlpJsonExporter.ResolveEndpoint(new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"), static _ => null)
            .ShouldBe(new Uri("http://127.0.0.1:4318"));

        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-otlp-stats-" + Guid.NewGuid().ToString("N"));
        try
        {
            ClaudeCodeAccountRotationConfiguration badConfig = ConfigurationDefaults.ForUser(tempRoot, tempRoot, null) with
            {
                Observability = new ObservabilityOptions(OtlpEndpoint: "http://collector.example.com:4318"),
            };
            ConfigurationValidator.Validate(badConfig, tempRoot, static _ => null, static _ => null).IsFailure.ShouldBeTrue();

            using var logProvider = new RollingJsonLogProvider(tempRoot, ObservabilityOptions.Default, environment: appEnvHttps);
            LogRetentionStats stats = logProvider.GetRetentionStats();
            stats.OtlpEndpoint.ShouldBe("https://otel.example.com:4318/");
            stats.OtlpEndpointSource.ShouldBe("env:" + OtlpJsonExporter.EnvironmentVariableName);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PeerSuppliedRetryAtAndHugeRetryAfterSecondsAreClampedToMaximumRetryAfter()
    {
        await using var mesh = InProcessPeerMesh.Create();
        const string heldEmail = "peer-rl@example.com";
        AccountEmail email = AccountEmail.Parse(heldEmail).Value;
        DateTimeOffset now = mesh.Desktop.Clock.GetUtcNow();

        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(r => r.With(new RosterEntry(email)), Token);
        await mesh.Desktop.Services.GetRequiredService<PeerTelemetryCache>().UpsertAsync(
            new PeerTelemetrySnapshot(
                InProcessPeerMesh.LaptopId,
                "Laptop",
                Online: true,
                now,
                now,
                LastSyncError: null,
                AppVersion: AppComposition.Version,
                Sides: [new PeerSideTelemetry("windows", Online: true, LiveAccount: heldEmail)],
                LoggedInAccounts: [heldEmail],
                StoredSecretAccounts: [],
                ApiKeyAutoRotation: null),
            Token);

        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/v2/refresh"
            ? new PeerTransportResponse(
                409,
                Encoding.UTF8.GetBytes("""{"refusal":"RateLimited","retryAfterSeconds":1e300}"""))
            : null;

        QuotaRefresh desktopRefresh = mesh.Desktop.Services.GetRequiredService<QuotaRefresh>();
        QuotaState desktopQuota = mesh.Desktop.Services.GetRequiredService<QuotaState>();
        await desktopRefresh.RunAsync(RefreshRequest.One(email), Token);

        DateTimeOffset? lockedAfterHuge = desktopQuota.LockedUntil(now);
        lockedAfterHuge.ShouldNotBeNull();
        lockedAfterHuge.Value.ShouldBeLessThanOrEqualTo(now + AnthropicEndpoints.MaximumRetryAfter);

        DateTimeOffset later = now + AnthropicEndpoints.MaximumRetryAfter + TimeSpan.FromMinutes(2);
        mesh.Desktop.Clock.Advance(AnthropicEndpoints.MaximumRetryAfter + TimeSpan.FromMinutes(2));
        string farFutureRetryAt = later.AddDays(30).UtcDateTime.ToString("O");
        mesh.InterceptOperation = (_, op) => op == "POST /api/peer/v2/refresh"
            ? new PeerTransportResponse(
                200,
                Encoding.UTF8.GetBytes(new JsonObject
                {
                    ["outcome"] = "RateLimited",
                    ["retryAt"] = farFutureRetryAt,
                }.ToJsonString()))
            : null;

        await desktopRefresh.RunAsync(RefreshRequest.One(email), Token);
        DateTimeOffset? lockedAfterFarFuture = desktopQuota.LockedUntil(later);
        lockedAfterFarFuture.ShouldNotBeNull();
        lockedAfterFarFuture.Value.ShouldBeLessThanOrEqualTo(later + AnthropicEndpoints.MaximumRetryAfter);
    }

    [Fact]
    public async Task AutoFailoverEnforcesSplitRoleHalvesForKeyOnlyAndTokenOnlySourcesWithBothFlagsEnabled()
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
        await AddAndStoreTokenAsync(client, "token-holder@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "key-holder@example.com", _tokenA);
        await AddAndStoreTokenAsync(client, "spare-key@example.com", _tokenB);
        await AddAndStoreTokenAsync(client, "spare-token@example.com", _tokenB);

        AccountEmail tokenHolder = AccountEmail.Parse("token-holder@example.com").Value;
        AccountEmail keyHolder = AccountEmail.Parse("key-holder@example.com").Value;
        AccountEmail spareKey = AccountEmail.Parse("spare-key@example.com").Value;
        AccountEmail spareToken = AccountEmail.Parse("spare-token@example.com").Value;
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = new DateOnly(2026, 9, 1);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            r => r
                .With(r.Find(tokenHolder)!.ClaimingToken(evals, today, now))
                .With(r.Find(keyHolder)!.ClaimingKey(evals, today, now))
                .With(r.Find(spareKey)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today })
                .With(r.Find(spareToken)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            Token);
        await store.WriteAsync(SecretKind.ConsoleApiKey, spareKey, "sk-ant-api03-spare-key", Token);
        await store.WriteAsync(SecretKind.ConsoleApiKey, spareToken, "sk-ant-api03-spare-token", Token);

        ExtraUsageState extraOff = new(IsEnabled: false, DisabledReason: null, SpendLimitReached: false);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(tokenHolder, now, QuotaSource.OnDemandRefresh, [Weekly(15.0, now.AddDays(4))], extraOff));
        quota.RecordSnapshot(new UsageSnapshot(spareKey, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(2))], extraOff));
        quota.RecordSnapshot(new UsageSnapshot(spareToken, now, QuotaSource.OnDemandRefresh, [Weekly(10.0, now.AddDays(3))], extraOff));

        FleetRuntimeConfig runtimeConfig = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { ApiKeyAutoRotationEnabled = false, OAuthCiAutoRotationEnabled = true, RequeueLimitFailedRuns = false },
            Token);

        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();

        SmartRotateResult? oauthOnlyForKeyHolder = await failover.EvaluateAccountAsync(
            keyHolder,
            new UsageSnapshot(keyHolder, now, QuotaSource.OnDemandRefresh, [Weekly(98.0, now.AddDays(2))], extraOff),
            Token);
        oauthOnlyForKeyHolder.ShouldBeNull();
        factory.Secrets.Sets.ShouldBeEmpty();

        _ = await runtimeConfig.UpdateCiAutomationAsync(
            runtimeConfig.CiAutomation with { ApiKeyAutoRotationEnabled = true, OAuthCiAutoRotationEnabled = true, RequeueLimitFailedRuns = false },
            Token);

        SmartRotateResult? keyOnlyResult = await failover.EvaluateAccountAsync(
            keyHolder,
            new UsageSnapshot(keyHolder, now.AddMinutes(1), QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], extraOff),
            Token);
        keyOnlyResult.ShouldNotBeNull();
        keyOnlyResult.RotatedRoles.ShouldBe(["EVALS"]);
        keyOnlyResult.TargetAccount.ShouldBe(spareKey.Value);
        factory.Secrets.Sets.Select(static s => s.Secret.Name).ShouldBe(["EVALS_CLAUDE_API_KEY"]);

        Roster afterKeyRotate = await rosterFile.ReadAsync(Token);
        afterKeyRotate.Find(tokenHolder)!.CiRoles.Single(r => r.Role == evals).HasToken.ShouldBeTrue();
        afterKeyRotate.Find(tokenHolder)!.CiRoles.Single(r => r.Role == evals).HasKey.ShouldBeFalse();
        afterKeyRotate.Find(spareKey)!.CiRoles.Single(r => r.Role == evals).HasKey.ShouldBeTrue();
        afterKeyRotate.Find(spareKey)!.CiRoles.Single(r => r.Role == evals).HasToken.ShouldBeFalse();

        factory.Secrets.Sets.Clear();
        quota.RecordSnapshot(new UsageSnapshot(spareKey, now.AddMinutes(2), QuotaSource.OnDemandRefresh, [Weekly(20.0, now.AddDays(4))], extraOff));
        quota.RecordSnapshot(new UsageSnapshot(spareToken, now.AddMinutes(2), QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(2))], extraOff));

        SmartRotateResult? tokenOnlyResult = await failover.EvaluateAccountAsync(
            tokenHolder,
            new UsageSnapshot(tokenHolder, now.AddMinutes(2), QuotaSource.OnDemandRefresh, [Weekly(99.0, now.AddDays(2))], extraOff),
            Token);
        tokenOnlyResult.ShouldNotBeNull();
        tokenOnlyResult.RotatedRoles.ShouldBe(["EVALS"]);
        tokenOnlyResult.TargetAccount.ShouldBe(spareToken.Value);
        factory.Secrets.Sets.Select(static s => s.Secret.Name).ShouldBe(["EVALS_CLAUDE_CODE_OAUTH_TOKEN"]);

        Roster afterTokenRotate = await rosterFile.ReadAsync(Token);
        afterTokenRotate.Find(spareKey)!.CiRoles.Single(r => r.Role == evals).HasKey.ShouldBeTrue();
        afterTokenRotate.Find(spareKey)!.CiRoles.Single(r => r.Role == evals).HasToken.ShouldBeFalse();
        afterTokenRotate.Find(spareToken)!.CiRoles.Single(r => r.Role == evals).HasToken.ShouldBeTrue();
        afterTokenRotate.Find(spareToken)!.CiRoles.Single(r => r.Role == evals).HasKey.ShouldBeFalse();

        factory.Secrets.Sets.Clear();
        await AddAndStoreTokenAsync(client, "combined-target@example.com", _tokenB);
        AccountEmail combinedTarget = AccountEmail.Parse("combined-target@example.com").Value;
        await rosterFile.UpdateAsync(
            r => r.With(r.Find(combinedTarget)! with { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            Token);
        await store.WriteAsync(SecretKind.ConsoleApiKey, combinedTarget, "sk-ant-api03-combined", Token);
        quota.RecordSnapshot(new UsageSnapshot(combinedTarget, now.AddMinutes(3), QuotaSource.OnDemandRefresh, [Weekly(1.0, now.AddDays(1))], extraOff));

        using HttpResponseMessage splitDedup = await client.PostAsJsonAsync(
            new Uri("/api/ci/smart-rotate", UriKind.Relative),
            new { roles = _evalsOnly, force = true, requeueFailedRuns = false },
            Token);
        string splitBody = await splitDedup.Content.ReadAsStringAsync(Token);
        splitDedup.StatusCode.ShouldBe(HttpStatusCode.OK, splitBody);
        JsonNode splitJson = JsonNode.Parse(splitBody)!;
        splitJson["rotatedRoles"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["EVALS"]);
        splitJson["rotatedCount"]!.GetValue<int>().ShouldBe(1);
        factory.Secrets.Sets.Select(static s => s.Secret.Name).ShouldBe(["EVALS_CLAUDE_CODE_OAUTH_TOKEN", "EVALS_CLAUDE_API_KEY"]);
    }

    [Fact]
    public async Task WebhookSourceReportsConfigAndEnvPrecedenceInDiagnosticsWithoutExposingUrl()
    {
        Func<string, string?> envSet = key =>
            key == AppEventBus.WebhookEnvVariable ? "https://env-hooks.example.com/secret/token" : null;
        Func<string, string?> envInsecure = key =>
            key == AppEventBus.WebhookEnvVariable ? "http://env-hooks.example.com/secret/token" : null;

        (Uri? fromEnv, string? envSource) = AppEventBus.ResolveWebhookWithSource(new CiAutomationOptions(WebhookEndpoint: null), envSet);
        fromEnv.ShouldBe(new Uri("https://env-hooks.example.com/secret/token"));
        envSource.ShouldBe("env:" + AppEventBus.WebhookEnvVariable);

        (Uri? fromConfig, string? configSource) = AppEventBus.ResolveWebhookWithSource(
            new CiAutomationOptions(WebhookEndpoint: "https://config-hooks.example.com/path"),
            envSet);
        fromConfig.ShouldBe(new Uri("https://config-hooks.example.com/path"));
        configSource.ShouldBe("config");

        (Uri? insecureEnv, string? insecureSource) = AppEventBus.ResolveWebhookWithSource(new CiAutomationOptions(WebhookEndpoint: null), envInsecure);
        insecureEnv.ShouldBeNull();
        insecureSource.ShouldBeNull();

        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage putWebhook = await client.PutAsJsonAsync(
            new Uri("/api/settings/automation", UriKind.Relative),
            new { webhookUrl = "https://hooks.example.com/services/T1/B2/super-secret" },
            Token);
        putWebhook.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage diagRes = await client.GetAsync(new Uri("/api/diagnostics", UriKind.Relative), Token);
        string diagBody = await diagRes.Content.ReadAsStringAsync(Token);
        diagRes.StatusCode.ShouldBe(HttpStatusCode.OK, diagBody);
        JsonNode diagJson = JsonNode.Parse(diagBody)!;
        diagJson["webhookConfigured"]!.GetValue<bool>().ShouldBeTrue();
        diagJson["webhookSource"]!.GetValue<string>().ShouldBe("config");
        diagBody.ShouldNotContain("super-secret");
    }

    private static async Task AddAndStoreTokenAsync(HttpClient client, string email, string token)
    {
        using HttpResponseMessage add = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email },
            Token);
        add.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage store = await client.PutAsJsonAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(email) + "/ci-token-value", UriKind.Relative),
            new { token },
            Token);
        store.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("seven_day", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);

    private sealed class RecordingRerunClient : IGhActionsRerunClient
    {
        public List<(string Repo, long RunId)> Requeued { get; } = [];

        public Task<Result<Unit, GhApiFailure>> RerunFailedJobsAsync(string repository, long runId, CancellationToken cancellationToken)
        {
            Requeued.Add((repository, runId));
            return Task.FromResult(Result<Unit, GhApiFailure>.Success(Unit.Value));
        }
    }

    private sealed class CapturingHttpHandler(Action<string> onPost) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            onPost(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class ScriptedGhApiReader : IGhApiReader
    {
        private readonly Dictionary<string, Result<JsonNode, GhApiFailure>> _responses = new(StringComparer.Ordinal);

        public void Respond(string path, JsonNode body) =>
            _responses[path] = Result<JsonNode, GhApiFailure>.Success(body);

        public void Fail(string path, GhApiFailure failure) =>
            _responses[path] = Result<JsonNode, GhApiFailure>.Failure(failure);

        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
        {
            if (_responses.TryGetValue(path, out Result<JsonNode, GhApiFailure> result))
            {
                return Task.FromResult(result.IsSuccess
                    ? Result<JsonNode, GhApiFailure>.Success(result.Value.DeepClone())
                    : result);
            }

            return Task.FromResult(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("Not Found: " + path, RateLimited: false, 404)));
        }
    }
}
