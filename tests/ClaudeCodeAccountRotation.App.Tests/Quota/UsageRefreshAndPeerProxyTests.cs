using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

public sealed class UsageRefreshAndPeerProxyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FollowerExpiredLiveReadUsesCliWithoutHttpFallbackAndPreservesCapturedAt()
    {
        await using FollowerAppFactory follower = new();
        const string email = "wsl-live@example.com";
        await File.WriteAllTextAsync(
            follower.Roots.LivePath,
            CredentialFiles.Shape("refresh-wsl", accessTokenExpiresAt: follower.Roots.Clock.GetUtcNow().AddHours(-2)).ToJsonString(),
            Token);
        await follower.Roots.WriteStateFileAsync(email, Token);

        DateTimeOffset anthropicAsOf = follower.Roots.Clock.GetUtcNow().AddSeconds(-17);
        follower.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(anthropicAsOf, percent: 68));

        HttpPeerRotationInstance side = new(SideName.Wsl, follower.CreateClient());
        Result<PeerUsageRead, string> read = await side.ReadUsageAsync(
            AccountEmail.Parse(email).Value,
            RefreshTokenFingerprint.FromRefreshToken("refresh-wsl"),
            Token);

        read.IsSuccess.ShouldBeTrue(read.IsFailure ? read.Error : string.Empty);
        read.Value.Outcome.ShouldBe(PeerUsageOutcome.Read);
        read.Value.CapturedAt.ShouldBe(anthropicAsOf);
        read.Value.Body!["limits"]![0]!["percent"]!.GetValue<double>().ShouldBe(68);
        follower.LiveUsage.Calls.ShouldBe(1);
        follower.Usage.Calls.ShouldBe(0);

        using RefreshHarness leader = new(sharedStore: true, side: side);
        string folder = await leader.ParkAsync(email, "refresh-wsl", leader.Valid, Token);
        File.Delete(Path.Combine(folder, CredentialFiles.FileName));
        await leader.Slots.TakeAsync(folder, RefreshTokenFingerprint.FromRefreshToken("refresh-wsl"), leader.Clock.GetUtcNow(), SideName.Wsl, Token);

        DateTimeOffset secondAsOf = follower.Roots.Clock.GetUtcNow().AddSeconds(-9);
        follower.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(secondAsOf, percent: 71));

        await leader.Engine.RunAsync(RefreshRequest.One(RefreshHarness.Email(email)), Token);

        UsageSnapshot? snapshot = leader.State.LatestFor(RefreshHarness.Email(email));
        snapshot.ShouldNotBeNull();
        snapshot.CapturedAt.ShouldBe(secondAsOf);
        snapshot.Limits.Single().Percent.ShouldBe(71);
        leader.OutcomeFor(email)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task RemoteMeshRefreshProxyRefreshesAccountHeldOnLaptopAndMergesSnapshot()
    {
        const string heldEmail = "laptop-only@example.com";
        await using var mesh = InProcessPeerMesh.Create();

        await File.WriteAllTextAsync(
            Path.Combine(mesh.Laptop.LiveDirectory, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-lap-only", accessTokenExpiresAt: mesh.Laptop.Clock.GetUtcNow().AddHours(2)).ToJsonString(),
            Token);
        await mesh.Laptop.WriteStateFileAsync(heldEmail, Token);
        await mesh.Laptop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(AccountEmail.Parse(heldEmail).Value)),
            Token);

        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(AccountEmail.Parse(heldEmail).Value)),
            Token);

        PeerSyncOutcome synced = await mesh.Desktop.Services.GetRequiredService<PeerSynchronizer>()
            .SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        synced.Synced.ShouldBeTrue(synced.Error ?? string.Empty);

        DateTimeOffset laptopReadAt = mesh.Laptop.Clock.GetUtcNow().AddSeconds(-4);
        mesh.Laptop.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(laptopReadAt, percent: 49));
        mesh.SentRequests.Clear();

        QuotaRefresh desktopRefresh = mesh.Desktop.Services.GetRequiredService<QuotaRefresh>();
        await desktopRefresh.RunAsync(RefreshRequest.One(AccountEmail.Parse(heldEmail).Value), Token);

        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/refresh");
        QuotaState desktopState = mesh.Desktop.Services.GetRequiredService<QuotaState>();
        RefreshOutcome? outcome = desktopState.OutcomeFor(AccountEmail.Parse(heldEmail).Value);
        outcome.ShouldNotBeNull();
        outcome.Kind.ShouldBe(RefreshOutcomeKind.Read);
        outcome.EffectiveFailureReason.ShouldBe(RefreshFailureReason.None);

        UsageSnapshot? desktopSnapshot = desktopState.LatestFor(AccountEmail.Parse(heldEmail).Value);
        desktopSnapshot.ShouldNotBeNull();
        desktopSnapshot.Limits.Single().Percent.ShouldBe(49);
        desktopSnapshot.CapturedAt.ShouldBe(laptopReadAt);
    }

    [Fact]
    public async Task PeerV2RefreshHonorsWaitTrueWhenEmailIsOmitted()
    {
        await using var mesh = InProcessPeerMesh.Create();

        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        using HttpResponseMessage response = await desktopClient.PostAsync(
            new Uri($"/api/machines/{InProcessPeerMesh.LaptopId.Value}/refresh?wait=true", UriKind.Relative),
            content: null,
            Token);
        string body = await response.Content.ReadAsStringAsync(Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK, body);
        JsonNode json = JsonNode.Parse(body)!;
        json["started"]!.GetValue<bool>().ShouldBeTrue();
        json["finished"]!.GetValue<bool>().ShouldBeTrue();
        mesh.SentRequests.ShouldContain(static req => req.Operation == "POST /api/peer/refresh");
    }

    [Fact]
    public async Task DashboardSurfacesStructuredRefreshFailureReasonAndTimestamp()
    {
        await using AppFactory factory = new();
        const string email = "expired-live@example.com";
        await File.WriteAllTextAsync(
            Path.Combine(factory.LiveDirectory, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-exp", accessTokenExpiresAt: factory.Clock.GetUtcNow().AddHours(-1)).ToJsonString(),
            Token);
        await factory.WriteStateFileAsync(email, Token);
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(AccountEmail.Parse(email).Value)),
            Token);

        QuotaRefresh refresh = factory.Services.GetRequiredService<QuotaRefresh>();
        await refresh.RunAsync(RefreshRequest.One(AccountEmail.Parse(email).Value), Token);

        using HttpClient client = factory.CreateClient();
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>("/api/dashboard", Token))!;
        JsonObject card = dashboard["accounts"]!.AsArray()
            .OfType<JsonObject>()
            .Single(c => c["email"]!.GetValue<string>() == email);
        JsonObject refreshView = card["refresh"]!.AsObject();
        refreshView["state"]!.GetValue<string>().ShouldBe("session-will-refresh");
        refreshView["failureReason"]!.GetValue<string>().ShouldBe("session_will_refresh");
        refreshView["recordedAt"]!.GetValue<DateTimeOffset>().ShouldBe(factory.Clock.GetUtcNow());
        refreshView["recoveryHint"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task PeerV2RemoteSwitchRestartsRemoteControlAndPublishesPreSwitchWindows()
    {
        const string outgoing = "alpha@example.com";
        const string incoming = "beta@example.com";
        await using var mesh = InProcessPeerMesh.Create();
        mesh.Laptop.RemoteControl.Running = true;

        await CredentialFiles.WriteAsync(mesh.Laptop.LiveDirectory, "refresh-alpha", Token);
        await mesh.Laptop.WriteStateFileAsync(outgoing, Token);
        await mesh.Laptop.ParkedProfileAsync(incoming, "refresh-beta", Token);
        mesh.Laptop.Cli.Email = incoming;

        string teePath = mesh.Laptop.Services.GetRequiredService<Core.Configuration.ClaudeCodeAccountRotationConfiguration>().StatuslineTeePath;
        Directory.CreateDirectory(Path.GetDirectoryName(teePath)!);
        DateTimeOffset fiveHourReset = mesh.Laptop.Clock.GetUtcNow().AddHours(3);
        DateTimeOffset sevenDayReset = mesh.Laptop.Clock.GetUtcNow().AddDays(4);
        await File.WriteAllTextAsync(
            teePath,
            new JsonObject
            {
                ["captured_at"] = mesh.Laptop.Clock.GetUtcNow().ToString("O"),
                ["account"] = new JsonObject { ["email"] = outgoing },
                ["rate_limits"] = new JsonObject
                {
                    ["five_hour"] = new JsonObject { ["used_percentage"] = 20, ["resets_at"] = fiveHourReset.ToUnixTimeSeconds() },
                    ["seven_day"] = new JsonObject { ["used_percentage"] = 35, ["resets_at"] = sevenDayReset.ToUnixTimeSeconds() },
                },
            }.ToJsonString(),
            Token);

        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        HttpResponseMessage response = await desktopClient.PostAsJsonAsync(
            "/api/machines/laptop-01/sides/" + InProcessPeerMesh.LocalSide.Value + "/switch",
            new { email = incoming },
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        mesh.Laptop.RemoteControl.Restarts.ShouldBe(1);
        DashboardSnapshot laptopSnapshot = mesh.Laptop.Services.GetRequiredService<DashboardState>().Read();
        laptopSnapshot.PreSwitchWindows.ShouldNotBeNull();
        laptopSnapshot.PreSwitchWindows.FiveHourResetsAt.ShouldBe(fiveHourReset);
    }

    [Fact]
    public void RemotePeerHttpClientPoolSeparatesSyncProbeFromLongMutationTimeouts()
    {
        RemotePeerHttpClientPool.SyncProbeTimeout.ShouldBe(TimeSpan.FromSeconds(15));
        RemotePeerHttpClientPool.DefaultOperationTimeout.ShouldBe(TimeSpan.FromSeconds(30));
        RemotePeerHttpClientPool.LongMutationTimeout.ShouldBe(TimeSpan.FromSeconds(90));

        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/sync").ShouldBe(PeerClientTimeoutProfile.SyncProbe);
        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/telemetry").ShouldBe(PeerClientTimeoutProfile.SyncProbe);
        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/dashboard").ShouldBe(PeerClientTimeoutProfile.SyncProbe);

        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/remote-switch").ShouldBe(PeerClientTimeoutProfile.LongMutation);
        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/assign").ShouldBe(PeerClientTimeoutProfile.LongMutation);
        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/refresh").ShouldBe(PeerClientTimeoutProfile.LongMutation);
        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/accounts/a%40example.com/refresh").ShouldBe(PeerClientTimeoutProfile.LongMutation);
        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/accounts/a%40example.com/assign").ShouldBe(PeerClientTimeoutProfile.LongMutation);
        DirectMeshHttpsTransport.TimeoutProfileFor("/api/peer/roster").ShouldBe(PeerClientTimeoutProfile.Standard);

        using var keys = PeerKeyMaterial.Generate();
        MachineId id = MachineId.Parse("peer-90s").Value;
        RemotePeerConfiguration peer = new(
            id,
            "Peer",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://100.64.0.10:48215"), keys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerRegistry registry = new([peer]);
        using RemotePeerHttpClientPool pool = new(registry);

        pool.TryGetClient(peer, PeerClientTimeoutProfile.Standard).Value.Timeout.ShouldBe(TimeSpan.FromSeconds(30));
        pool.TryGetClient(peer, PeerClientTimeoutProfile.LongMutation).Value.Timeout.ShouldBe(TimeSpan.FromSeconds(90));
        pool.TryGetClient(peer, PeerClientTimeoutProfile.SyncProbe).Value.Timeout.ShouldBe(Timeout.InfiniteTimeSpan);
    }

    [Fact]
    public async Task WslReconciliationSchedulerRunsNonBlockinglyAndDebouncesRepeatedTriggers()
    {
        await using AppFactory factory = new();
        WslReconciliationScheduler scheduler = factory.Services.GetRequiredService<WslReconciliationScheduler>();

        scheduler.Trigger().ShouldBeTrue();
        await scheduler.CurrentRun.WaitAsync(Token);

        scheduler.Trigger().ShouldBeFalse();

        factory.Clock.Advance(WslReconciliationScheduler.DefaultDebounceInterval + TimeSpan.FromSeconds(1));
        scheduler.Trigger().ShouldBeTrue();
        await scheduler.CurrentRun.WaitAsync(Token);

        using HttpClient client = factory.CreateClient();
        (await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative), Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync(new Uri("/api/sides", UriKind.Relative), Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WslReconciliationSchedulerCompletesTheCurrentRunWhenDisposedRightAfterATrigger()
    {
        await using AppFactory factory = new();
        WslSwitch coordinator = factory.Services.GetRequiredService<WslSwitch>();
        DashboardState state = factory.Services.GetRequiredService<DashboardState>();

        for (int attempt = 0; attempt < 50; attempt++)
        {
            using WslReconciliationScheduler scheduler = new(coordinator, banner => state.Publish(current => current with { HandOffBanner = banner }), factory.Clock, NullLogger<WslReconciliationScheduler>.Instance);
            scheduler.Trigger().ShouldBeTrue();
            scheduler.Dispose();
            await scheduler.CurrentRun.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }
    }

    [Fact]
    public async Task UsageReadWhileTheRosterCannotBeReadInFullStaysWithTheRoleOfItsAccount()
    {
        await using AppFactory factory = new();
        const string email = "live@example.com";
        await factory.MakeLiveAsync(email, Token);
        AccountEmail live = AccountEmail.Parse(email).Value;
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster.With(new RosterEntry(live).ClaimingToken(new CiRole("REVIEWS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 9, 1), null)),
            Token);
        string rosterPath = Path.Combine(factory.AppData, RosterFile.FileName);
        string whole = await File.ReadAllTextAsync(rosterPath, Token);

        await ReadWeeklyAsync(factory, live, 10);
        await File.WriteAllTextAsync(rosterPath, whole.Replace(email, "live.example.com", StringComparison.Ordinal), Token);
        await ReadWeeklyAsync(factory, live, 20);
        await File.WriteAllTextAsync(rosterPath, whole, Token);
        await ReadWeeklyAsync(factory, live, 30);

        factory.Services.GetRequiredService<CiLaneAttributionStore>()
            .GetSummary(TimeSpan.FromDays(7), factory.Clock.GetUtcNow())
            .ShouldHaveSingleItem().DeltaPercent.ShouldBe(20);
    }

    private static async Task ReadWeeklyAsync(AppFactory factory, AccountEmail live, double percent)
    {
        factory.Clock.Advance(TimeSpan.FromMinutes(10));
        DateTimeOffset now = factory.Clock.GetUtcNow();
        JsonObject body = new()
        {
            ["limits"] = new JsonArray(new JsonObject
            {
                ["kind"] = "weekly_all",
                ["percent"] = percent,
                ["resets_at"] = now.Date.AddDays(3).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
                ["is_active"] = true,
            }),
        };
        factory.LiveUsage.Answers.Enqueue(Result<LiveUsageAnswer, string>.Success(new LiveUsageAnswer(body, now)));
        factory.Services.GetRequiredService<QuotaRefreshWorker>().TryStart(RefreshRequest.One(live)).ShouldBeTrue();
        await factory.Services.GetRequiredService<QuotaState>().CurrentRun.WaitAsync(TimeSpan.FromSeconds(10), Token);
        factory.Services.GetRequiredService<QuotaState>().LatestFor(live)!.CapturedAt.ShouldBe(now);
    }

    [Fact]
    public async Task UsageSnapshotCacheAndRosterFileLogWarningsOnCorruptJsonInsteadOfSwallowing()
    {
        string temp = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(temp, "state"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(temp, "state", UsageSnapshotCache.FileName), "{ corrupt json", Token);
            await File.WriteAllTextAsync(Path.Combine(temp, RosterFile.FileName), "{ corrupt json", Token);

            RecordingLogger<UsageSnapshotCache> cacheLog = new();
            SwitchOptions options = new(Path.Combine(temp, "live"), Path.Combine(temp, ".claude.json"), Path.Combine(temp, "profiles"), temp, TimeSpan.FromSeconds(2), TimeSpan.Zero);
            using UsageSnapshotCache cache = new(options, logger: cacheLog);
            (await cache.LoadAsync(Token)).ShouldBeEmpty();
            cacheLog.Lines.ShouldContain(line => line.Contains("could not be parsed", StringComparison.Ordinal));

            RecordingLogger<RosterFile> rosterLog = new();
            using RosterFile rosterFile = new(temp, logger: rosterLog);
            (await rosterFile.ReadAsync(Token)).Entries.ShouldBeEmpty();
            rosterLog.Lines.ShouldContain(line => line.Contains("could not be parsed", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }
}
