using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

public sealed class BackendDxObservabilityRegressionTests
{
    private const int TestSpanRingCapacity = 500;
    private const int OversizedStopFailureBytes = 17 * 1024;
    private const int BareLaneHistoryOverflowCount = 220;
    private const int ExpectedBareLaneHistoryCap = 200;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SingleEnrichedServerSpanPerHttpRequestMatchesTraceIdSetsRouteAndHonorsOtelStatusSemConv()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-span-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 14, 0, 0, TimeSpan.Zero));
            var spanRing = new LocalSpanRingBuffer(TestSpanRingCapacity);
            using var telemetry = new AppTelemetry(new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"), spanRing);
            var actionRing = new OperatorActionRing();
            List<(Uri Uri, string Body)> posted = [];
            using var handler = new StubHttpHandler((uri, body) => posted.Add((uri, body)));
            using var exporter = new OtlpJsonExporter(
                new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"),
                NullLogger<OtlpJsonExporter>.Instance,
                environment: static _ => null,
                clientFactory: () => new HttpClient(handler, disposeHandler: false));
            exporter.StartListeners();

            using var logProvider = new RollingJsonLogProvider(tempRoot, new ObservabilityOptions(), clock);
            using var eventBus = new AppEventBus(clock, NullLogger<AppEventBus>.Instance);
            var uiStore = new UiTelemetryStore(clock, actionRing, spanRing);

            WebApplicationBuilder builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton(spanRing);
            builder.Services.AddSingleton(telemetry);
            builder.Services.AddSingleton(actionRing);
            builder.Services.AddSingleton(logProvider);
            builder.Services.AddSingleton(eventBus);
            builder.Services.AddSingleton(uiStore);
            builder.Services.AddSingleton(new LoopbackOrigins(48211));

            await using WebApplication app = builder.Build();
            app.UseMiddleware<RequestTelemetryMiddleware>();
            RouteGroupBuilder api = app.MapGroup("/api");
            ObservabilityEndpoints.Map(api);
            api.MapGet("/items/{id}", (string id) => Results.Ok(new { id }));
            api.MapGet("/missing", () => Results.NotFound(new { error = "missing" }));
            api.MapGet("/boom", () => Results.StatusCode(StatusCodes.Status500InternalServerError));

            await app.StartAsync(Token);
            using HttpClient client = app.GetTestClient();

            using HttpResponseMessage okResp = await client.GetAsync(new Uri("/api/items/42", UriKind.Relative), Token);
            okResp.StatusCode.ShouldBe(HttpStatusCode.OK);
            string okTraceId = okResp.Headers.GetValues(RequestTelemetryMiddleware.TraceIdHeaderName).Single();

            using HttpResponseMessage notFoundResp = await client.GetAsync(new Uri("/api/missing", UriKind.Relative), Token);
            notFoundResp.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            string notFoundTraceId = notFoundResp.Headers.GetValues(RequestTelemetryMiddleware.TraceIdHeaderName).Single();

            using HttpResponseMessage errResp = await client.GetAsync(new Uri("/api/boom", UriKind.Relative), Token);
            errResp.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
            string errTraceId = errResp.Headers.GetValues(RequestTelemetryMiddleware.TraceIdHeaderName).Single();

            JsonNode okTraces = JsonNode.Parse(await client.GetStringAsync(new Uri($"/api/traces?limit=20&traceId={okTraceId}", UriKind.Relative), Token))!;
            JsonObject okSpan = okTraces["spans"]!.AsArray().OfType<JsonObject>().ShouldHaveSingleItem();
            okSpan["traceId"]!.GetValue<string>().ShouldBe(okTraceId);
            okSpan["kind"]!.GetValue<string>().ShouldBe("server");
            okSpan["name"]!.GetValue<string>().ShouldBe("GET /api/items/{id}");
            okSpan["status"]!.GetValue<string>().ShouldBe("unset");
            okSpan["attributes"]!["http.route"]!.GetValue<string>().ShouldBe("/api/items/{id}");
            okSpan["attributes"]!["url.path"]!.GetValue<string>().ShouldBe("/api/items/42");
            okSpan["attributes"]!["http.response.status_code"]!.GetValue<string>().ShouldBe("200");

            JsonNode notFoundTraces = JsonNode.Parse(await client.GetStringAsync(new Uri($"/api/traces?limit=20&traceId={notFoundTraceId}", UriKind.Relative), Token))!;
            JsonObject notFoundSpan = notFoundTraces["spans"]!.AsArray().OfType<JsonObject>().ShouldHaveSingleItem();
            notFoundSpan["status"]!.GetValue<string>().ShouldBe("unset");

            JsonNode errTraces = JsonNode.Parse(await client.GetStringAsync(new Uri($"/api/traces?limit=20&traceId={errTraceId}", UriKind.Relative), Token))!;
            JsonObject errSpan = errTraces["spans"]!.AsArray().OfType<JsonObject>().ShouldHaveSingleItem();
            errSpan["status"]!.GetValue<string>().ShouldBe("error");

            await app.StopAsync(Token);
            await exporter.FlushOnceAsync(Token);

            string otlpTracesBody = posted.Single(p => p.Uri.AbsolutePath.EndsWith("/v1/traces", StringComparison.Ordinal)).Body;
            JsonArray otlpSpans = JsonNode.Parse(otlpTracesBody)!["resourceSpans"]![0]!["scopeSpans"]![0]!["spans"]!.AsArray();
            otlpSpans.OfType<JsonObject>().Count(s => s["traceId"]!.GetValue<string>() == okTraceId).ShouldBe(1);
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
    public async Task RepeatedIdenticalPeerSyncEmitsZeroSpuriousRosterChangedOrPeerSyncedEvents()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alice = AccountEmail.Parse("alice@example.com").Value;

        const string legacyRosterJson = """{"accounts":[{"email":"alice@example.com","alias":"Legacy","paused":false}]}""";
        await File.WriteAllTextAsync(Path.Combine(mesh.Desktop.AppData, RosterFile.FileName), legacyRosterJson, Token);
        await File.WriteAllTextAsync(Path.Combine(mesh.Laptop.AppData, RosterFile.FileName), legacyRosterJson, Token);

        PeerSyncService laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSyncService>();
        AppEventBus laptopBus = mesh.Laptop.Services.GetRequiredService<AppEventBus>();
        AppEventBus desktopBus = mesh.Desktop.Services.GetRequiredService<AppEventBus>();

        PeerSyncOutcome first = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        first.Synced.ShouldBeTrue(first.Error);

        long laptopSeqAfterFirst = laptopBus.Since(0).LatestSequence;
        long desktopSeqAfterFirst = desktopBus.Since(0).LatestSequence;

        mesh.AdvanceClocks(TimeSpan.FromSeconds(15));
        PeerSyncOutcome second = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        second.Synced.ShouldBeTrue(second.Error);

        mesh.AdvanceClocks(TimeSpan.FromSeconds(15));
        PeerSyncOutcome third = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        third.Synced.ShouldBeTrue(third.Error);

        IReadOnlyList<AppEvent> laptopNewEvents = laptopBus.Since(laptopSeqAfterFirst).Events;
        IReadOnlyList<AppEvent> desktopNewEvents = desktopBus.Since(desktopSeqAfterFirst).Events;
        laptopNewEvents.Where(static e => e.Type is AppEventTypes.RosterChanged or AppEventTypes.PeerSynced).ShouldBeEmpty();
        desktopNewEvents.Where(static e => e.Type is AppEventTypes.RosterChanged or AppEventTypes.PeerSynced).ShouldBeEmpty();

        RosterFile desktopRoster = mesh.Desktop.Services.GetRequiredService<RosterFile>();
        RosterSnapshot identicalSnapshot = await desktopRoster.ReadSnapshotAsync(Token);
        RosterMergeResult noOpMerge = await desktopRoster.MergeFromPeerAsync(identicalSnapshot, Token);
        noOpMerge.Changed.ShouldBeFalse();

        RosterSnapshot metadataOnlyRemote = new(
            identicalSnapshot.Roster,
            new RosterSyncMetadata(
                System.Collections.Immutable.ImmutableDictionary<AccountEmail, RosterEntrySyncMetadata>.Empty.Add(
                    alice,
                    RosterEntrySyncMetadata.Empty with { Alias = new FieldStamp(mesh.Desktop.Clock.GetUtcNow(), InProcessPeerMesh.LaptopId) }),
                System.Collections.Immutable.ImmutableDictionary<AccountEmail, AccountTombstone>.Empty));
        long seqBeforeMetaMerge = desktopBus.Since(0).LatestSequence;
        RosterMergeResult metaMerge = await desktopRoster.MergeFromPeerAsync(metadataOnlyRemote, Token);
        metaMerge.Changed.ShouldBeTrue();
        desktopBus.Since(seqBeforeMetaMerge).Events.Where(static e => e.Type == AppEventTypes.RosterChanged).ShouldBeEmpty();
    }

    [Fact]
    public async Task CliProcessPreservesNonZeroExitCodesAndKeepsStdoutCleanOfConfigNotices()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ccar-cli-exit-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string freshConfig = Path.Combine(tempDir, "config.json");
            Dictionary<string, string> env = new()
            {
                ["XDG_DATA_HOME"] = tempDir,
                ["LOCALAPPDATA"] = tempDir,
            };

            (int missingLeaderExit, string missingLeaderOut, string missingLeaderErr) =
                await RunCliProcessAsync(["status", "--config", freshConfig], Token, env);
            missingLeaderExit.ShouldBe(1);
            missingLeaderOut.Trim().ShouldBeEmpty();
            missingLeaderErr.ShouldContain("Created configuration at");
            missingLeaderErr.ShouldContain("No running leader instance found");

            (int badTopFlagExit, string badTopFlagOut, string badTopFlagErr) =
                await RunCliProcessAsync(["--bogus"], Token, env);
            badTopFlagExit.ShouldBe(2);
            badTopFlagOut.Trim().ShouldBeEmpty();
            badTopFlagErr.ShouldContain("unknown option");

            (int badSubFlagExit, string badSubFlagOut, string badSubFlagErr) =
                await RunCliProcessAsync(["status", "--bogus", "--config", freshConfig], Token, env);
            badSubFlagExit.ShouldBe(2);
            badSubFlagOut.Trim().ShouldBeEmpty();
            badSubFlagErr.ShouldContain("unknown status option");

            (int badMcpFlagExit, string badMcpFlagOut, string badMcpFlagErr) =
                await RunCliProcessAsync(["mcp", "--bogus", "--config", freshConfig], Token, env);
            badMcpFlagExit.ShouldBe(2);
            badMcpFlagOut.Trim().ShouldBeEmpty();
            badMcpFlagErr.ShouldContain("mcp: unknown argument");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CliCommandsWritesHttpErrorsToStderrAcceptsJsonAndRejectsUnknownFlags()
    {
        CliCommands.BuildRequest("status", ["--json"]).IsSuccess.ShouldBeTrue();
        CliCommands.BuildRequest("plan", ["--json"]).IsSuccess.ShouldBeTrue();
        CliCommands.BuildRequest("diagnostics", ["--json", "--limit", "10"]).IsSuccess.ShouldBeTrue();

        CliCommands.BuildRequest("status", ["--bogus"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("status", ["--machine"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("plan", ["--bogus"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("diagnostics", ["--limit", "0"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("diagnostics", ["--bogus"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("refresh", ["--bogus"]).IsFailure.ShouldBeTrue();
        CliCommands.BuildRequest("refresh", ["--account"]).IsFailure.ShouldBeTrue();

        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateClient();
        string token = factory.Services.GetRequiredService<InstanceLock>().Token;
        string baseUrl = client.BaseAddress!.ToString().TrimEnd('/');

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exitCode = await CliCommands.ExecuteAsync(
            "status",
            ["--machine", "nonexistent-peer", "--json"],
            client,
            (baseUrl, token),
            stdout,
            stderr,
            Token);

        exitCode.ShouldBe(1);
        stdout.ToString().Trim().ShouldBeEmpty();
        stderr.ToString().ShouldContain("nonexistent-peer");
    }

    [Fact]
    public async Task BackgroundPeerSyncAndUiTelemetryDoNotPolluteActionsOrInfoLogsUnlessFailedOrAborted()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 14, 15, 0, TimeSpan.Zero));
        var spanRing = new LocalSpanRingBuffer(TestSpanRingCapacity);
        using var telemetry = new AppTelemetry(spanRingBuffer: spanRing);
        var actionRing = new OperatorActionRing();
        var logs = new RecordingLogger<RequestTelemetryMiddleware>();

        RequestTelemetryMiddleware okMiddleware = new(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var syncOk = new DefaultHttpContext();
        syncOk.Request.Method = HttpMethods.Post;
        syncOk.Request.Path = "/api/peer/sync";
        await okMiddleware.InvokeAsync(syncOk);

        var uiOk = new DefaultHttpContext();
        uiOk.Request.Method = HttpMethods.Post;
        uiOk.Request.Path = "/api/telemetry/ui";
        await okMiddleware.InvokeAsync(uiOk);

        actionRing.Snapshot().ShouldBeEmpty();
        logs.Entries.ShouldBeEmpty();

        RequestTelemetryMiddleware failMiddleware = new(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                return Task.CompletedTask;
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var syncFail = new DefaultHttpContext();
        syncFail.Request.Method = HttpMethods.Post;
        syncFail.Request.Path = "/api/peer/sync";
        await failMiddleware.InvokeAsync(syncFail);

        var uiFail = new DefaultHttpContext();
        uiFail.Request.Method = HttpMethods.Post;
        uiFail.Request.Path = "/api/telemetry/ui";
        await failMiddleware.InvokeAsync(uiFail);

        using var abortCts = new CancellationTokenSource();
        RequestTelemetryMiddleware abortMiddleware = new(
            async ctx =>
            {
                await abortCts.CancelAsync();
                throw new OperationCanceledException(ctx.RequestAborted);
            },
            logs,
            telemetry,
            actionRing,
            clock);

        var syncAbort = new DefaultHttpContext { RequestAborted = abortCts.Token };
        syncAbort.Request.Method = HttpMethods.Post;
        syncAbort.Request.Path = "/api/peer/sync";
        _ = await Should.ThrowAsync<OperationCanceledException>(() => abortMiddleware.InvokeAsync(syncAbort));

        IReadOnlyList<OperatorActionEntry> actions = actionRing.Snapshot(limit: 10);
        actions.Count.ShouldBe(3);
        actions.ShouldContain(static a => a.Path == "/api/peer/sync" && a.Outcome == "refused");
        actions.ShouldContain(static a => a.Path == "/api/telemetry/ui" && a.Outcome == "refused");
        actions.ShouldContain(static a => a.Path == "/api/peer/sync" && a.Outcome == "cancelled");
        logs.Warnings.Count.ShouldBe(2);
    }

    [Fact]
    public async Task CiLaneAttributionStorePreservesLegacyUnprefixedAndOverrideRolesAcrossReload()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-legacy-attr-" + Guid.NewGuid().ToString("N"));
        try
        {
            AccountEmail legacyEmail = AccountEmail.Parse("legacy-holder@example.com").Value;
            AccountEmail overrideEmail = AccountEmail.Parse("override-holder@example.com").Value;
            CiRole legacyRole = new(string.Empty, CiSecretScope.Organization, "octo");
            CiRole overrideRole = new(string.Empty, CiSecretScope.Organization, "octo", "CUSTOM_TOKEN");

            Roster roster = Roster.Empty
                .With(new RosterEntry(legacyEmail).ClaimingToken(legacyRole, new DateOnly(2026, 12, 1), null))
                .With(new RosterEntry(overrideEmail).ClaimingToken(overrideRole, new DateOnly(2026, 12, 1), null));

            DateTimeOffset resetAt = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset t0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            DateTimeOffset t1 = t0.AddHours(2);

            using (var store = new CiLaneAttributionStore(tempRoot))
            {
                await store.RecordUsageSnapshotAsync(
                    legacyEmail,
                    new UsageSnapshot(legacyEmail, t0, QuotaSource.OnDemandRefresh, [Weekly(10.0, resetAt)], null),
                    roster,
                    Token);
                await store.RecordUsageSnapshotAsync(
                    legacyEmail,
                    new UsageSnapshot(legacyEmail, t1, QuotaSource.OnDemandRefresh, [Weekly(35.0, resetAt)], null),
                    roster,
                    Token);
                await store.RecordUsageSnapshotAsync(
                    overrideEmail,
                    new UsageSnapshot(overrideEmail, t0, QuotaSource.OnDemandRefresh, [Weekly(5.0, resetAt)], null),
                    roster,
                    Token);
                await store.RecordUsageSnapshotAsync(
                    overrideEmail,
                    new UsageSnapshot(overrideEmail, t1, QuotaSource.OnDemandRefresh, [Weekly(15.0, resetAt)], null),
                    roster,
                    Token);
            }

            using var reloaded = new CiLaneAttributionStore(tempRoot);
            IReadOnlyList<CiLaneAttributionSummary> summary = reloaded.GetSummary(TimeSpan.FromDays(7), t1);
            summary.ShouldNotContain(static item => string.IsNullOrWhiteSpace(item.Role));
            summary.ShouldContain(static item => item.Role == "legacy" && Math.Abs(item.DeltaPercent - 25.0) < 0.01);
            summary.ShouldContain(static item => item.Role == "custom_token" && Math.Abs(item.DeltaPercent - 10.0) < 0.01);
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
    public async Task QuotaStateAndUsageSnapshotCacheBatchAndSkipNoOpRewrites()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-cache-batch-" + Guid.NewGuid().ToString("N"));
        try
        {
            AccountEmail alice = AccountEmail.Parse("alice@example.com").Value;
            AccountEmail bob = AccountEmail.Parse("bob@example.com").Value;
            DateTimeOffset t0 = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
            UsageSnapshot snapAlice = new(alice, t0, QuotaSource.OnDemandRefresh, [Weekly(25.0, t0.AddDays(3))], null);
            UsageSnapshot snapBob = new(bob, t0, QuotaSource.OnDemandRefresh, [Weekly(40.0, t0.AddDays(3))], null);

            var quota = new QuotaState();
            (_, bool updatedFirst) = quota.MergeSnapshotWithStatus(snapAlice);
            (_, bool updatedRepeat) = quota.MergeSnapshotWithStatus(snapAlice);
            updatedFirst.ShouldBeTrue();
            updatedRepeat.ShouldBeFalse();

            using var cache = new UsageSnapshotCache(new SwitchOptions(
                Path.Combine(tempRoot, "live"),
                Path.Combine(tempRoot, ".claude.json"),
                Path.Combine(tempRoot, "profiles"),
                tempRoot,
                TimeSpan.FromSeconds(2),
                MutationGateTimeout: TimeSpan.Zero));

            IReadOnlyList<UsageSnapshot> firstBatch = await cache.MergeBatchAsync([snapAlice, snapBob], Token);
            firstBatch.Count.ShouldBe(2);

            string cacheFile = Path.Combine(tempRoot, "state", UsageSnapshotCache.FileName);
            DateTime sentinelWriteTime = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(cacheFile, sentinelWriteTime);

            IReadOnlyList<UsageSnapshot> noOpBatch = await cache.MergeBatchAsync([snapAlice, snapBob], Token);
            noOpBatch.Count.ShouldBe(2);
            File.GetLastWriteTimeUtc(cacheFile).ShouldBe(sentinelWriteTime);

            UsageSnapshot newerAlice = new(alice, t0.AddMinutes(5), QuotaSource.OnDemandRefresh, [Weekly(30.0, t0.AddDays(3))], null);
            _ = await cache.MergeBatchAsync([newerAlice], Token);
            File.GetLastWriteTimeUtc(cacheFile).ShouldBeGreaterThan(sentinelWriteTime);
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
    public async Task RecentLogsMinLevelAndBoundsAndCatalogRefusalAndMcpAnnotationsWorkEndToEnd()
    {
        await using var factory = new AppFactory();
        SpyReader catalogReader = new();
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(catalogReader));
        factory.EditConfiguration(static cfg => cfg["laneCatalog"] = new JsonObject { ["repository"] = "octo/lanes", ["path"] = "lane-funding.json" });

        using HttpClient client = factory.CreateMutatingClient();
        string token = factory.Services.GetRequiredService<InstanceLock>().Token;
        string baseUrl = client.BaseAddress!.ToString().TrimEnd('/');

        RollingJsonLogProvider logProvider = factory.Services.GetRequiredService<RollingJsonLogProvider>();
        ILogger logger = logProvider.CreateLogger("MinLevelFilterTest");
        logger.Log(LogLevel.Debug, default, "debug-entry", null, static (s, _) => s);
        logger.Log(LogLevel.Information, default, "info-entry", null, static (s, _) => s);
        logger.Log(LogLevel.Warning, default, "warn-entry", null, static (s, _) => s);
        logger.Log(LogLevel.Error, default, "error-entry", null, static (s, _) => s);
        logger.Log(LogLevel.Critical, default, "critical-entry", null, static (s, _) => s);

        JsonNode minWarn = JsonNode.Parse(await client.GetStringAsync(
            new Uri("/api/logs/recent?limit=20&minLevel=Warning&category=MinLevelFilterTest", UriKind.Relative),
            Token))!;
        List<string> minWarnLevels = [.. minWarn["entries"]!.AsArray().Select(static e => e!["level"]!.GetValue<string>())];
        minWarnLevels.ShouldBe(["critical", "error", "warning"]);

        JsonNode exactWarn = JsonNode.Parse(await client.GetStringAsync(
            new Uri("/api/logs/recent?limit=20&level=warning&category=MinLevelFilterTest", UriKind.Relative),
            Token))!;
        exactWarn["entries"]!.AsArray().Select(static e => e!["level"]!.GetValue<string>()).ShouldBe(["warning"]);

        using HttpResponseMessage badLevel = await client.GetAsync(new Uri("/api/logs/recent?level=nonsense", UriKind.Relative), Token);
        badLevel.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using HttpResponseMessage badMinLevel = await client.GetAsync(new Uri("/api/logs/recent?minLevel=nonsense", UriKind.Relative), Token);
        badMinLevel.StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        DateTimeOffset t0 = factory.Clock.GetUtcNow();
        CiRole role = new("REVIEWS", CiSecretScope.Organization, "octo");
        List<LaneHistoryEntry> manyEntries =
        [
            .. Enumerable.Range(0, BareLaneHistoryOverflowCount).Select(i =>
                new LaneHistoryEntry(t0.AddSeconds(i), role, LaneHistoryEntry.TokenHalf, $"u{i}@example.com", null, LaneVia.Edit)),
        ];
        await rosterFile.History.AppendAsync(manyEntries, Token);

        using HttpResponseMessage bareHistoryResp = await client.GetAsync(new Uri("/api/lane-history", UriKind.Relative), Token);
        bareHistoryResp.StatusCode.ShouldBe(HttpStatusCode.OK);
        bareHistoryResp.Headers.TryGetValues("X-Truncated", out IEnumerable<string>? truncatedValues).ShouldBeTrue();
        truncatedValues.Single().ShouldBe("true");
        JsonArray bareHistory = JsonNode.Parse(await bareHistoryResp.Content.ReadAsStringAsync(Token))!.AsArray();
        bareHistory.Count.ShouldBe(ExpectedBareLaneHistoryCap);
        bareHistory[0]!["account"]!.GetValue<string>().ShouldBe("u20@example.com");
        bareHistory[^1]!["account"]!.GetValue<string>().ShouldBe("u219@example.com");

        string hugeSession = new('x', OversizedStopFailureBytes);
        using HttpResponseMessage oversizedStop = await client.PostAsJsonAsync(
            new Uri("/api/events/stop-failure", UriKind.Relative),
            new { session_id = hugeSession, error_type = "rate_limit" },
            Token);
        oversizedStop.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);

        catalogReader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("catalog unreachable", RateLimited: false, Status: 502)));
        using HttpResponseMessage catalogFail = await client.PostAsync(
            new Uri("/api/lane-catalog/refresh", UriKind.Relative),
            content: null,
            Token);
        catalogFail.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject catalogFailBody = JsonNode.Parse(await catalogFail.Content.ReadAsStringAsync(Token))!.AsObject();
        catalogFailBody["refusal"]!.GetValue<string>().ShouldBe("CatalogUnreadable");
        catalogFailBody["message"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        catalogFailBody["error"].ShouldBeNull();

        var mcp = new McpStdioServer(client, () => (baseUrl, token));
        JsonObject? listResp = await mcp.HandleLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Token);
        JsonArray tools = listResp!["result"]!["tools"]!.AsArray();
        foreach (string readOnlyTool in new[] { "get_status", "get_diagnostics", "get_burn_plan" })
        {
            JsonObject def = tools.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == readOnlyTool);
            def["annotations"]!["readOnlyHint"]!.GetValue<bool>().ShouldBeTrue();
            def["annotations"]!["destructiveHint"]!.GetValue<bool>().ShouldBeFalse();
        }

        JsonObject logsTool = tools.OfType<JsonObject>().Single(static t => t["name"]!.GetValue<string>() == "get_recent_logs");
        logsTool["inputSchema"]!["properties"]!["minLevel"].ShouldNotBeNull();

        JsonObject? logsCall = await mcp.HandleLineAsync(
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"get_recent_logs\",\"arguments\":{\"minLevel\":\"Warning\",\"category\":\"MinLevelFilterTest\",\"limit\":10}}}",
            Token);
        logsCall!["result"]!["isError"]!.GetValue<bool>().ShouldBeFalse();
        JsonNode mcpLogs = JsonNode.Parse(logsCall["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        mcpLogs["entries"]!.AsArray().Select(static e => e!["level"]!.GetValue<string>()).ShouldBe(["critical", "error", "warning"]);
    }

    [Fact]
    public async Task BareLaneHistoryOrdersChronologicallyBeforeTruncatingWhenOlderPeerEntriesAreMergedAfterNewerLocalOnes()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateClient();
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        DateTimeOffset t0 = factory.Clock.GetUtcNow();
        CiRole role = new("REVIEWS", CiSecretScope.Organization, "octo");

        List<LaneHistoryEntry> newerLocalEntries =
        [
            .. Enumerable.Range(0, BareLaneHistoryOverflowCount).Select(i =>
                new LaneHistoryEntry(t0.AddMinutes(i), role, LaneHistoryEntry.TokenHalf, $"local{i}@example.com", null, LaneVia.Edit)),
        ];
        await rosterFile.History.AppendAsync(newerLocalEntries, Token);

        List<LaneHistoryEntry> olderPeerEntries =
        [
            .. Enumerable.Range(1, 25).Select(i =>
                new LaneHistoryEntry(t0.AddHours(-i), role, LaneHistoryEntry.TokenHalf, $"peer-old-{i}@example.com", null, LaneVia.Assign)),
        ];
        int merged = await rosterFile.History.MergeEntriesAsync(olderPeerEntries, Token);
        merged.ShouldBe(25);

        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/lane-history", UriKind.Relative), Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.TryGetValues("X-Truncated", out IEnumerable<string>? truncatedValues).ShouldBeTrue();
        truncatedValues.Single().ShouldBe("true");

        JsonArray entries = JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!.AsArray();
        entries.Count.ShouldBe(ExpectedBareLaneHistoryCap);
        List<string> accounts = [.. entries.Select(static e => e!["account"]!.GetValue<string>())];
        accounts.ShouldNotContain(static account => account.StartsWith("peer-old-", StringComparison.Ordinal));
        accounts[0].ShouldBe("local20@example.com");
        accounts[^1].ShouldBe("local219@example.com");
    }

    [Fact]
    public async Task PeerSyncSelfHealsUsageCachePersistenceOnIdenticalRetryAfterCacheWriteFailure()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alice = AccountEmail.Parse("alice@example.com").Value;
        DateTimeOffset capturedAt = mesh.Desktop.Clock.GetUtcNow();
        UsageSnapshot snapshot = new(alice, capturedAt, QuotaSource.OnDemandRefresh, [Weekly(42.0, capturedAt.AddDays(3))], null);
        mesh.Desktop.Services.GetRequiredService<QuotaState>().RecordSnapshot(snapshot);

        string laptopCacheFile = Path.Combine(mesh.Laptop.AppData, "state", UsageSnapshotCache.FileName);
        Directory.CreateDirectory(laptopCacheFile);

        PeerSyncService laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSyncService>();
        AppEventBus laptopBus = mesh.Laptop.Services.GetRequiredService<AppEventBus>();

        PeerSyncOutcome first = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        first.Synced.ShouldBeTrue(first.Error);
        mesh.Laptop.Services.GetRequiredService<QuotaState>().LatestFor(alice).ShouldNotBeNull();
        File.Exists(laptopCacheFile).ShouldBeFalse();

        Directory.Delete(laptopCacheFile);

        long seqBeforeRetry = laptopBus.Since(0).LatestSequence;
        mesh.AdvanceClocks(TimeSpan.FromSeconds(15));
        PeerSyncOutcome second = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        second.Synced.ShouldBeTrue(second.Error);

        File.Exists(laptopCacheFile).ShouldBeTrue();
        IReadOnlyList<UsageSnapshot> persisted = await mesh.Laptop.Services.GetRequiredService<UsageSnapshotCache>().LoadAsync(Token);
        UsageSnapshot persistedAlice = persisted.ShouldHaveSingleItem();
        persistedAlice.Account.ShouldBe(alice);
        persistedAlice.Limits.ShouldHaveSingleItem().Percent.ShouldBe(42.0);
        laptopBus.Since(seqBeforeRetry).Events.Where(static e => e.Type == AppEventTypes.PeerSynced).ShouldBeEmpty();
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliProcessAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo(FollowerProcess.ExecutablePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string arg in arguments)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        if (environment is not null)
        {
            foreach ((string key, string value) in environment)
            {
                process.StartInfo.Environment[key] = value;
            }
        }

        process.Start().ShouldBeTrue();
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        bool exited = true;
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!process.HasExited)
        {
            exited = false;
            process.Kill(entireProcessTree: true);
        }

        exited.ShouldBeTrue("CLI process did not exit within the 20s timeout for arguments: " + string.Join(' ', arguments));
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("seven_day", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);

    private sealed class StubHttpHandler(Action<Uri, string> onPost) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            onPost(request.RequestUri!, body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
