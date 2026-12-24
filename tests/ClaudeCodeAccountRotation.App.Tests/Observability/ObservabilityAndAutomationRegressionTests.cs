using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

public sealed class ObservabilityAndAutomationRegressionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task StatusEndpointReturns304WhenClockAdvancesWithStaleAccountAndListsLocalWslSide()
    {
        AccountEmail wslLive = AccountEmail.Parse("wsl-side@example.com").Value;
        await using var factory = new AppFactory();
        factory.Overrides = services =>
        {
            var stubPeer = new Peer(
                new StubPeerInstance(SideName.Wsl, new PeerDashboard(SideName.Wsl, wslLive, LiveFingerprint: null, ImportJournalStep: null, Version: "test")),
                Host: null,
                StorePathFromPeer: "/mnt/c/store");
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([stubPeer])));
        };

        using HttpClient client = factory.CreateMutatingClient();
        await factory.WriteStateFileAsync("win-side@example.com", Token);
        (await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = "stale@example.com" }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse("stale@example.com").Value,
            now.AddHours(-2),
            QuotaSource.OnDemandRefresh,
            [Weekly(15.0, now.AddDays(3))],
            null));

        using HttpResponseMessage first = await client.GetAsync(new Uri("/api/status", UriKind.Relative), Token);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        EntityTagHeaderValue etag = first.Headers.ETag.ShouldNotBeNull();

        JsonNode body = JsonNode.Parse(await first.Content.ReadAsStringAsync(Token))!;
        JsonArray activeSides = body["activeSides"]!.AsArray();
        activeSides.ShouldContain(item => item!["side"]!.GetValue<string>() == "wsl" && item["account"]!.GetValue<string>() == "wsl-side@example.com");
        body["stale"]!.AsArray().Count.ShouldBe(1);
        body["stale"]![0]!["capturedAt"].ShouldNotBeNull();

        factory.Clock.Advance(TimeSpan.FromSeconds(45));
        using var conditional = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/status", UriKind.Relative));
        conditional.Headers.IfNoneMatch.Add(etag);
        using HttpResponseMessage notModified = await client.SendAsync(conditional, Token);
        notModified.StatusCode.ShouldBe(HttpStatusCode.NotModified);
    }

    [Fact]
    public async Task UiSettingsReportsConfiguredFalseUntilSavedAndDefaultsToSystemMode()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage before = await client.GetAsync(new Uri("/api/settings/ui", UriKind.Relative), Token);
        before.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode beforeJson = JsonNode.Parse(await before.Content.ReadAsStringAsync(Token))!;
        beforeJson["configured"]!.GetValue<bool>().ShouldBeFalse();
        beforeJson["mode"]!.GetValue<string>().ShouldBe("system");

        using HttpResponseMessage saved = await client.PutAsJsonAsync(
            new Uri("/api/settings/ui", UriKind.Relative),
            new { mode = "light", shell = "topbar" },
            Token);
        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode savedJson = JsonNode.Parse(await saved.Content.ReadAsStringAsync(Token))!;
        savedJson["configured"]!.GetValue<bool>().ShouldBeTrue();
        savedJson["mode"]!.GetValue<string>().ShouldBe("light");

        using HttpResponseMessage after = await client.GetAsync(new Uri("/api/settings/ui", UriKind.Relative), Token);
        JsonNode afterJson = JsonNode.Parse(await after.Content.ReadAsStringAsync(Token))!;
        afterJson["configured"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task EventsSseTerminatesPromptlyOnApplicationStopping()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/events?replay=5", UriKind.Relative));
        using HttpResponseMessage response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        await using Stream stream = await response.Content.ReadAsStreamAsync(Token);
        using var reader = new StreamReader(stream);
        string? connected = await reader.ReadLineAsync(Token);
        connected.ShouldBe(": connected");

        IHostApplicationLifetime lifetime = factory.Services.GetRequiredService<IHostApplicationLifetime>();
        lifetime.StopApplication();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        string? remainder = await reader.ReadToEndAsync(deadline.Token);
        remainder.ShouldNotBeNull();
    }

    [Fact]
    public async Task AppEventBusEnforcesHttpsForNonLoopbackExcludesQuotaUpdatedAndHashesWebhookEmailsByDefault()
    {
        AppEventBus.ParseWebhookUrl("http://hooks.example.com/events").ShouldBeNull();
        AppEventBus.ParseWebhookUrl("https://user:pass@hooks.example.com/events").ShouldBeNull();
        AppEventBus.ParseWebhookUrl("https://hooks.example.com/events").ShouldNotBeNull();
        AppEventBus.ParseWebhookUrl("http://127.0.0.1:9090/events").ShouldNotBeNull();
        AppEventBus.ParseWebhookUrl("http://localhost:9090/events").ShouldNotBeNull();

        List<string> sentBodies = [];
        using var handler = new RecordingHttpHandler(body => sentBodies.Add(body));
        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var target = new Uri("https://hooks.example.com/events");

        using var hashedBus = new AppEventBus(
            clock,
            NullLogger<AppEventBus>.Instance,
            webhookUrlResolver: static () => null,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false),
            hashWebhookEmailsResolver: static () => true);

        AppEvent internalEvent = hashedBus.Publish("quota_updated", new JsonObject { ["account"] = "alice@example.com" });
        await hashedBus.DispatchWebhookAsync(target, internalEvent, Token);
        sentBodies.ShouldBeEmpty();

        AppEvent rotated = hashedBus.Publish(AppEventTypes.CiRotated, new JsonObject
        {
            ["targetAccount"] = "alice@example.com",
            ["message"] = "rotated from bob@example.com",
        });
        await hashedBus.DispatchWebhookAsync(target, rotated, Token);
        sentBodies.Count.ShouldBe(1);
        sentBodies[0].ShouldNotContain("alice@example.com");
        sentBodies[0].ShouldNotContain("bob@example.com");
        sentBodies[0].ShouldContain("sha256:");

        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage badWebhook = await client.PutAsJsonAsync(
            new Uri("/api/settings/automation", UriKind.Relative),
            new { webhookUrl = "http://remote.example.com/hook" },
            Token);
        badWebhook.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public void RollingJsonLogProviderEnforcesLogMaxFilesOneCapAndLinuxOwnerOnlyPermissions()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-log-cap1-" + Guid.NewGuid().ToString("N"));
        try
        {
            string logDir = Path.Combine(tempRoot, "logs");
            Directory.CreateDirectory(logDir);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    logDir,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero));
            using var provider = new RollingJsonLogProvider(tempRoot, new ObservabilityOptions(LogMaxFileBytes: 1024, LogMaxFiles: 1), clock);
            ILogger logger = provider.CreateLogger("Test");

            for (int index = 0; index < 30; index++)
            {
                logger.Log(LogLevel.Warning, default, $"Entry {index} {new string('a', 120)}", null, static (s, _) => s);
            }

            LogRetentionStats stats = provider.GetRetentionStats();
            stats.FileCount.ShouldBe(1);
            stats.TotalBytes.ShouldBeLessThanOrEqualTo(stats.MaxTotalBytes);

            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode dirMode = File.GetUnixFileMode(stats.LogDirectory);
                dirMode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                string file = Directory.EnumerateFiles(stats.LogDirectory, "leader-*.jsonl").Single();
                UnixFileMode fileMode = File.GetUnixFileMode(file);
                fileMode.ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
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
    public async Task OtlpJsonExporterFlushesPendingSpansOnShutdown()
    {
        List<Uri> posted = [];
        using var handler = new RecordingHttpHandler(_ => { }, uri => posted.Add(uri));
        using var exporter = new OtlpJsonExporter(
            new ObservabilityOptions(OtlpEndpoint: "http://127.0.0.1:4318"),
            NullLogger<OtlpJsonExporter>.Instance,
            environment: static _ => null,
            clientFactory: () => new HttpClient(handler, disposeHandler: false));

        await exporter.StartAsync(Token);
        using (var telemetry = new AppTelemetry())
        {
            using Activity? span = telemetry.StartActivity("shutdown.flush.test");
            span?.SetTag("safe", "yes");
        }

        await exporter.StopAsync(Token);
        posted.ShouldContain(uri => uri.AbsolutePath.EndsWith("/v1/traces", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CiLaneAttributionStorePersistsWatermarksAcrossWindowResetAndNoRoleReading()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-attr-reload-" + Guid.NewGuid().ToString("N"));
        try
        {
            AccountEmail email = AccountEmail.Parse("pool@example.com").Value;
            CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
            Roster withoutRole = Roster.Empty.With(new RosterEntry(email));
            Roster withRole = Roster.Empty.With(new RosterEntry(email).ClaimingToken(reviews, new DateOnly(2026, 12, 1), null));

            DateTimeOffset window1 = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset window2 = new(2027, 1, 3, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset t0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

            using (var store = new CiLaneAttributionStore(tempRoot))
            {
                await store.RecordUsageSnapshotAsync(email, new UsageSnapshot(email, t0, QuotaSource.OnDemandRefresh, [Weekly(10.0, window1)], null), withoutRole, Token);
                await store.RecordUsageSnapshotAsync(email, new UsageSnapshot(email, t0.AddHours(1), QuotaSource.OnDemandRefresh, [Weekly(40.0, window1)], null), withoutRole, Token);
            }

            using (var reloaded = new CiLaneAttributionStore(tempRoot))
            {
                await reloaded.RecordUsageSnapshotAsync(email, new UsageSnapshot(email, t0.AddHours(2), QuotaSource.OnDemandRefresh, [Weekly(50.0, window1)], null), withRole, Token);
                IReadOnlyList<CiLaneAttributionSummary> afterRole = reloaded.GetSummary(TimeSpan.FromDays(7), t0.AddHours(2));
                afterRole.ShouldHaveSingleItem().DeltaPercent.ShouldBe(10.0);

                await reloaded.RecordUsageSnapshotAsync(email, new UsageSnapshot(email, t0.AddDays(8), QuotaSource.OnDemandRefresh, [Weekly(5.0, window2)], null), withRole, Token);
            }

            using var afterResetReload = new CiLaneAttributionStore(tempRoot);
            await afterResetReload.RecordUsageSnapshotAsync(email, new UsageSnapshot(email, t0.AddDays(8).AddHours(1), QuotaSource.OnDemandRefresh, [Weekly(20.0, window2)], null), withRole, Token);
            IReadOnlyList<CiLaneAttributionSummary> afterReset = afterResetReload.GetSummary(TimeSpan.FromDays(2), t0.AddDays(8).AddHours(1));
            afterReset.ShouldHaveSingleItem().DeltaPercent.ShouldBe(15.0);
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
    public async Task LocalSwitchPublishesAccountSwitchedEventOnAppEventBus()
    {
        await using var factory = new AppFactory();
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-live", Token);
        await factory.WriteStateFileAsync("live@example.com", Token);
        await factory.ParkedProfileAsync("parked@example.com", "refresh-parked", Token);
        factory.Cli.Email = "parked@example.com";

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage switched = await client.PostAsync(
            new Uri("/api/accounts/parked%40example.com/switch", UriKind.Relative),
            content: null,
            Token);
        switched.StatusCode.ShouldBe(HttpStatusCode.OK, await switched.Content.ReadAsStringAsync(Token));

        AppEventBus eventBus = factory.Services.GetRequiredService<AppEventBus>();
        eventBus.Recent().ShouldContain(evt =>
            evt.Type == AppEventTypes.AccountSwitched
            && evt.Payload["account"]!.GetValue<string>() == "parked@example.com"
            && evt.Payload["previousAccount"]!.GetValue<string>() == "live@example.com");
    }

    [Fact]
    public async Task QuotaRefreshBestSpareExcludesLocalWslSideLiveHolder()
    {
        AccountEmail ciAccount = AccountEmail.Parse("ci-busy@example.com").Value;
        AccountEmail wslLiveSpare = AccountEmail.Parse("wsl-live-spare@example.com").Value;
        AccountEmail freeSpare = AccountEmail.Parse("free-spare@example.com").Value;

        await using var factory = new AppFactory();
        factory.Overrides = services =>
        {
            var stubPeer = new Peer(
                new StubPeerInstance(SideName.Wsl, new PeerDashboard(SideName.Wsl, wslLiveSpare, LiveFingerprint: null, ImportJournalStep: null, Version: "test")),
                Host: null,
                StorePathFromPeer: "/mnt/c/store");
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([stubPeer])));
        };

        DateTimeOffset now = factory.Clock.GetUtcNow();
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-win", Token);
        await factory.WriteStateFileAsync("win-live@example.com", Token);
        string ciFolder = await factory.ParkedProfileAsync(ciAccount.Value, "refresh-ci", Token);
        await File.WriteAllTextAsync(
            Path.Combine(ciFolder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-ci", now.AddHours(1), now.AddDays(28)).ToJsonString(),
            Token);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        await rosterFile.UpdateAsync(
            roster => roster
                .With(new RosterEntry(ciAccount).ClaimingToken(reviews, new DateOnly(2026, 9, 1), now))
                .With(new RosterEntry(wslLiveSpare))
                .With(new RosterEntry(freeSpare)),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(wslLiveSpare, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(3))], null));
        quota.RecordSnapshot(new UsageSnapshot(freeSpare, now, QuotaSource.OnDemandRefresh, [Weekly(25.0, now.AddDays(3))], null));

        string usageJson = new JsonObject
        {
            ["limits"] = new JsonArray(
                new JsonObject
                {
                    ["kind"] = "weekly_all",
                    ["group"] = "weekly",
                    ["percent"] = 92,
                    ["severity"] = "critical",
                    ["resets_at"] = now.AddDays(2).UtcDateTime.ToString("O"),
                    ["scope"] = null,
                    ["is_active"] = true,
                }),
        }.ToJsonString();
        factory.Outbound.EnqueueJson(HttpStatusCode.OK, usageJson);

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage refresh = await client.PostAsync(new Uri("/api/refresh/ci-roles?wait=true", UriKind.Relative), content: null, Token);
        refresh.StatusCode.ShouldBe(HttpStatusCode.OK, await refresh.Content.ReadAsStringAsync(Token));

        (_, string body) = factory.Desktop.Shown.ShouldHaveSingleItem();
        body.ShouldContain(freeSpare.Value);
        body.ShouldNotContain(wslLiveSpare.Value);
    }

    private static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("seven_day", LimitKind.WeeklyAll, null, percent, null, resetsAt, null, IsActive: true);

    private sealed class RecordingHttpHandler(Action<string> onBody, Action<Uri>? onUri = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onUri?.Invoke(request.RequestUri!);
            string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            onBody(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class StubPeerInstance(SideName side, PeerDashboard dashboard) : IPeerRotationInstance
    {
        public SideName Side => side;

        public Task<Result<PeerDashboard, string>> ReadDashboardAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result<PeerDashboard, string>.Success(dashboard));

        public Task<Result<ImportAnswer, string>> ImportAsync(ImportRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(Result<ImportAnswer, string>.Failure("stub"));

        public Task<Result<ImportResult, string>> CommitImportAsync(AccountEmail email, CancellationToken cancellationToken) =>
            Task.FromResult(Result<ImportResult, string>.Failure("stub"));

        public Task<Result<Unit, string>> AbortImportAsync(AccountEmail email, CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Failure("stub"));

        public Task<Result<ImportStatus, string>> ImportStatusAsync(AccountEmail email, CancellationToken cancellationToken) =>
            Task.FromResult(Result<ImportStatus, string>.Failure("stub"));

        public Task<Result<string, string>> ShutdownAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Result<string, string>.Success("ok"));

        public Task<Result<LogOutAnswer, string>> LogOutAsync(AccountEmail email, CancellationToken cancellationToken) =>
            Task.FromResult(Result<LogOutAnswer, string>.Failure("stub"));

        public Task<Result<PeerUsageRead, string>> ReadUsageAsync(AccountEmail email, RefreshTokenFingerprint? expected, CancellationToken cancellationToken) =>
            Task.FromResult(Result<PeerUsageRead, string>.Failure("stub"));
    }
}
