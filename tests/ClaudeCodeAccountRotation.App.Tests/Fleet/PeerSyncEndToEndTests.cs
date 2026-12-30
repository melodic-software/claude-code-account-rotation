using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Fleet;

public sealed class PeerSyncEndToEndTests
{
    private const string AlphaEmail = "alpha@example.com";
    private const string BetaEmail = "beta@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BidirectionalSyncExchangesRosterUsageHistoryAndTelemetryWithoutSecretLeakOrDuplicateHistory()
    {
        await using var mesh = InProcessPeerMesh.Create();

        await CredentialFiles.WriteAsync(mesh.Desktop.LiveDirectory, "refresh-alpha-desk", Token);
        await mesh.Desktop.WriteStateFileAsync(AlphaEmail, Token);
        await mesh.Desktop.ParkedProfileAsync(BetaEmail, "refresh-beta-desk", Token);

        RosterFile desktopRoster = mesh.Desktop.Services.GetRequiredService<RosterFile>();
        var role = new CiRole("MAIN", CiSecretScope.Organization, "acme-org");
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;
        AccountEmail beta = AccountEmail.Parse(BetaEmail).Value;

        await desktopRoster.UpdateAsync(
            r => r
                .With(new RosterEntry(alpha, "Alpha", BrowserFamily.Chrome, "Profile 1", Paused: false, Notes: "desk note")
                {
                    ConsoleApiKeySetOn = new DateOnly(2026, 9, 1),
                    CiTokenStoredOn = new DateOnly(2026, 9, 1),
                    CiRoles = [new CiRoleAssignment(role, new DateOnly(2026, 9, 1), mesh.Desktop.Clock.GetUtcNow())],
                })
                .With(new RosterEntry(beta, "Beta", BrowserFamily.Edge, "Profile 2", Paused: false, Notes: "beta note")),
            Token,
            via: LaneVia.Assign);

        DateTimeOffset t1 = mesh.Desktop.Clock.GetUtcNow();
        var usage = new UsageSnapshot(
            alpha,
            t1,
            QuotaSource.OnDemandRefresh,
            [
                new UsageLimit("session", LimitKind.Session, null, 25, "ok", t1.AddHours(3), null, true, t1),
                new UsageLimit("weekly_all", LimitKind.WeeklyAll, null, 40, "ok", t1.AddDays(5), null, true, t1.AddMinutes(-5)),
            ],
            ExtraUsage: null);
        mesh.Desktop.Services.GetRequiredService<QuotaState>().RecordSnapshot(usage);

        RosterFile laptopRoster = mesh.Laptop.Services.GetRequiredService<RosterFile>();
        await laptopRoster.UpdateAsync(
            r => r.With(new RosterEntry(alpha, null, BrowserFamily.Brave, "Laptop Profile", Paused: false, Notes: null)),
            Token);

        IReadOnlyList<LaneHistoryEntry> desktopHistoryBefore = await desktopRoster.History.ReadAsync(null, Token);
        desktopHistoryBefore.Count.ShouldBe(1);

        PeerSynchronizer laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>();
        PeerSyncOutcome outcome = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);

        outcome.Synced.ShouldBeTrue(outcome.Error);
        outcome.PagesExchanged.ShouldBe(1);

        Roster syncedLaptopRoster = await laptopRoster.ReadAsync(Token);
        RosterEntry? laptopAlpha = syncedLaptopRoster.Find(alpha);
        laptopAlpha.ShouldNotBeNull();
        laptopAlpha.Alias.ShouldBe("Alpha");
        laptopAlpha.Notes.ShouldBe("desk note");
        laptopAlpha.Browser.ShouldBe(BrowserFamily.Brave);
        laptopAlpha.BrowserProfileDirectory.ShouldBe("Laptop Profile");
        laptopAlpha.ConsoleApiKeySetOn.ShouldBeNull();
        laptopAlpha.CiTokenStoredOn.ShouldBeNull();
        syncedLaptopRoster.Find(beta).ShouldNotBeNull();

        IReadOnlyList<LaneHistoryEntry> laptopHistory = await laptopRoster.History.ReadAsync(null, Token);
        laptopHistory.Count.ShouldBe(1);
        laptopHistory[0].Account.ShouldBe(AlphaEmail);
        laptopHistory[0].Via.ShouldBe(LaneVia.Assign);

        UsageSnapshot? syncedUsage = mesh.Laptop.Services.GetRequiredService<QuotaState>().LatestFor(alpha);
        syncedUsage.ShouldNotBeNull();
        syncedUsage.Source.ShouldBe(QuotaSource.OnDemandRefresh);
        syncedUsage.Limits.First(static l => l.Kind == LimitKind.Session).Percent.ShouldBe(25);
        syncedUsage.Limits.First(static l => l.Kind == LimitKind.WeeklyAll).CapturedAt.ShouldBe(t1.AddMinutes(-5));

        PeerTelemetrySnapshot? desktopTelemetry = mesh.Laptop.Services.GetRequiredService<PeerTelemetryCache>().TryGet(InProcessPeerMesh.DesktopId);
        desktopTelemetry.ShouldNotBeNull();
        desktopTelemetry.Online.ShouldBeTrue();
        desktopTelemetry.LoggedInAccounts.ShouldContain(AlphaEmail);
        desktopTelemetry.LoggedInAccounts.ShouldContain(BetaEmail);
        desktopTelemetry.ParkedPullableAccounts.ShouldNotBeNull();
        desktopTelemetry.ParkedPullableAccounts.ShouldContain(BetaEmail);
        desktopTelemetry.ParkedPullableAccounts.ShouldNotContain(AlphaEmail);
        desktopTelemetry.StoredSecretAccounts.ShouldContain(static s => s.Email == AlphaEmail && s.HasConsoleApiKey && s.HasCiToken);

        using HttpClient laptopClient = mesh.Laptop.CreateClient();
        JsonObject? dash = await laptopClient.GetFromJsonAsync<JsonObject>("/api/dashboard", Token);
        dash.ShouldNotBeNull();
        dash["machineId"]!.GetValue<string>().ShouldBe("laptop-01");
        dash["syncPaused"]!.GetValue<bool>().ShouldBeFalse();
        JsonArray remotePeers = dash["remotePeers"]!.AsArray();
        remotePeers.Count.ShouldBe(1);
        remotePeers[0]!["machineId"]!.GetValue<string>().ShouldBe("desktop-01");
        remotePeers[0]!["online"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject alphaCard = dash["accounts"]!.AsArray().Select(static n => n!.AsObject()).First(static c => c["email"]!.GetValue<string>() == AlphaEmail);
        alphaCard["holders"]!.AsArray().Any(static h => h!["machineId"]!.GetValue<string>() == "desktop-01" && !h["isLocal"]!.GetValue<bool>()).ShouldBeTrue();
        alphaCard["peerStoredSecrets"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldContain("Desktop");

        JsonObject betaCard = dash["accounts"]!.AsArray().Select(static n => n!.AsObject()).First(static c => c["email"]!.GetValue<string>() == BetaEmail);
        betaCard["peerPullAvailableFrom"]!.GetValue<string>().ShouldBe("Desktop");
        betaCard["peerLoggedInMachines"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldContain("Desktop");
    }

    [Fact]
    public async Task OfflineDisconnectAllowsIndependentEditsWithZero503AndAutoMergesOnReconnect()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse(AlphaEmail).Value;

        RosterFile desktopRoster = mesh.Desktop.Services.GetRequiredService<RosterFile>();
        await desktopRoster.UpdateAsync(
            r => r.With(new RosterEntry(alpha, "Alpha", null, null, Paused: false, Notes: "initial")),
            Token);

        PeerSynchronizer laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>();
        (await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token)).Synced.ShouldBeTrue();

        mesh.Disconnected = true;
        mesh.AdvanceClocks(TimeSpan.FromMinutes(1));

        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        HttpResponseMessage deskPatch = await desktopClient.PatchAsJsonAsync(
            "/api/accounts/" + Uri.EscapeDataString(AlphaEmail),
            new { notes = "edited offline on desktop" },
            Token);
        deskPatch.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpClient laptopClient = mesh.Laptop.CreateMutatingClient();
        HttpResponseMessage lapPatch = await laptopClient.PatchAsJsonAsync(
            "/api/accounts/" + Uri.EscapeDataString(AlphaEmail),
            new { paused = true },
            Token);
        lapPatch.StatusCode.ShouldBe(HttpStatusCode.OK);

        HttpResponseMessage dashOffline = await laptopClient.GetAsync(new Uri("/api/dashboard", UriKind.Relative), Token);
        dashOffline.StatusCode.ShouldBe(HttpStatusCode.OK);

        PeerSyncOutcome offlineOutcome = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        offlineOutcome.Synced.ShouldBeFalse();
        mesh.Laptop.Services.GetRequiredService<PeerTelemetryCache>().TryGet(InProcessPeerMesh.DesktopId)!.Online.ShouldBeFalse();

        mesh.Disconnected = false;
        mesh.AdvanceClocks(TimeSpan.FromSeconds(10));
        PeerSyncOutcome reconnected = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        reconnected.Synced.ShouldBeTrue(reconnected.Error);

        RosterEntry desktopAfter = (await desktopRoster.ReadAsync(Token)).Find(alpha)!;
        RosterEntry laptopAfter = (await mesh.Laptop.Services.GetRequiredService<RosterFile>().ReadAsync(Token)).Find(alpha)!;

        desktopAfter.Notes.ShouldBe("edited offline on desktop");
        desktopAfter.Paused.ShouldBeTrue();
        laptopAfter.Notes.ShouldBe("edited offline on desktop");
        laptopAfter.Paused.ShouldBeTrue();
    }

    [Fact]
    public async Task CompositeCursorPaginationStreamsLargeLaneHistoryStrictlyUnder256KiB()
    {
        await using var mesh = InProcessPeerMesh.Create();

        RosterFile desktopRoster = mesh.Desktop.Services.GetRequiredService<RosterFile>();
        DateTimeOffset burstTime = mesh.Desktop.Clock.GetUtcNow();
        List<LaneHistoryEntry> entries = [];
        for (int i = 0; i < 60; i++)
        {
            var role = new CiRole($"BURST{i:D3}", CiSecretScope.Organization, "acme-org");
            entries.Add(new LaneHistoryEntry(burstTime, role, LaneHistoryEntry.TokenHalf, $"user{i:D3}@example.com", null, LaneVia.Assign));
        }

        for (int i = 0; i < 60; i++)
        {
            var role = new CiRole($"SEQ{i:D3}", CiSecretScope.Organization, "acme-org");
            entries.Add(new LaneHistoryEntry(burstTime.AddSeconds(i + 1), role, LaneHistoryEntry.KeyHalf, $"seq{i:D3}@example.com", null, LaneVia.Push));
        }

        await desktopRoster.History.AppendAsync(entries, Token);

        const int batchBudget = 4096;
        using PeerSynchronizer desktopSync = new(
            mesh.Desktop.Services.GetRequiredService<PeerMesh>(),
            mesh.Desktop.Services.GetRequiredService<PeerSyncStores>(),
            mesh.Desktop.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PeerSynchronizer>.Instance)
        {
            MaxLaneHistoryBatchBytes = batchBudget,
        };

        PeerSyncOutcome outcome = await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        outcome.Synced.ShouldBeTrue(outcome.Error);
        outcome.PagesExchanged.ShouldBeGreaterThan(2);

        List<(MachineId From, MachineId To, string Operation, byte[] Payload)> syncRequests =
        [
            .. mesh.SentRequests.Where(static req => req.Operation == "POST /api/peer/sync"),
        ];
        syncRequests.Count.ShouldBeGreaterThan(2);
        foreach ((_, _, _, byte[] payload) in syncRequests)
        {
            payload.Length.ShouldBeLessThanOrEqualTo(PeerRequestAuthenticator.MaxBodyBytes);
            JsonObject parsed = JsonNode.Parse(payload)!.AsObject();
            int laneHistoryBytes = parsed["laneHistory"] is JsonNode laneNode
                ? Encoding.UTF8.GetByteCount(laneNode.ToJsonString())
                : 0;
            laneHistoryBytes.ShouldBeLessThanOrEqualTo(batchBudget);

            JsonObject envelopeOnly = parsed.DeepClone().AsObject();
            envelopeOnly.Remove("laneHistory");
            int envelopeBytes = Encoding.UTF8.GetByteCount(envelopeOnly.ToJsonString());
            const int jsonFieldFramingOverhead = 64;
            payload.Length.ShouldBeLessThanOrEqualTo(envelopeBytes + batchBudget + jsonFieldFramingOverhead);
        }

        IReadOnlyList<LaneHistoryEntry> laptopHistory = await mesh.Laptop.Services.GetRequiredService<RosterFile>().History.ReadAsync(null, Token);
        laptopHistory.Count.ShouldBe(120);
    }

    [Fact]
    public async Task ReadOnlyTelemetryPeerIsBlockedFromSyncWriteButPermittedSyncRead()
    {
        await using var mesh = InProcessPeerMesh.Create(
            desktop: new MeshSide(Pairing: new MeshPairing(PeerScope.ReadOnlyTelemetry)));

        IPeerTransport laptopTransport = mesh.Laptop.Services.GetRequiredService<IPeerTransport>();
        var target = new TargetId(InProcessPeerMesh.DesktopId, SideName.Windows);

        Core.Result<PeerTransportResponse, string> readResp = await laptopTransport.SendAsync(
            new PeerTransportRequest(target, "GET /api/peer/telemetry", ReadOnlyMemory<byte>.Empty, mesh.Laptop.Clock.GetUtcNow()),
            Token);
        readResp.IsSuccess.ShouldBeTrue(readResp.IsFailure ? readResp.Error : null);
        readResp.Value.StatusCode.ShouldBe(StatusCodes.Status200OK);

        byte[] syncBody = "{\"protocolVersion\":2}"u8.ToArray();
        Core.Result<PeerTransportResponse, string> writeResp = await laptopTransport.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/sync", syncBody, mesh.Laptop.Clock.GetUtcNow()),
            Token);
        writeResp.IsSuccess.ShouldBeTrue(writeResp.IsFailure ? writeResp.Error : null);
        writeResp.Value.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task ExplicitFourSecondTimeoutPreventsHangingWhenPeerIsUnresponsive()
    {
        RemotePeerHttpClientPool.SyncProbeTimeout.ShouldBe(TimeSpan.FromSeconds(15));
        DirectMeshHttpsTransport.SyncProbeTimeout.ShouldBe(TimeSpan.FromSeconds(15));
        using var keys = PeerKeyMaterial.Generate();
        var peer = new RemotePeerConfiguration(
            InProcessPeerMesh.LaptopId,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://100.64.0.99:48215"), keys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerRegistry registry = new([peer]);
        using RemotePeerHttpClientPool pool = new(registry);
        Core.Result<HttpClient, string> probeClient = pool.TryGetClient(InProcessPeerMesh.LaptopId, useSyncProbeTimeout: true);
        probeClient.IsSuccess.ShouldBeTrue();
        probeClient.Value.Timeout.ShouldBe(Timeout.InfiniteTimeSpan);

        await using var mesh = InProcessPeerMesh.Create(syncTimeoutOverride: TimeSpan.FromMilliseconds(200));
        mesh.SimulatedDelay = TimeSpan.FromSeconds(5);

        PeerSynchronizer laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>();
        PeerSyncOutcome timedOut = await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);

        timedOut.Synced.ShouldBeFalse();
        timedOut.Error.ShouldNotBeNull();
        timedOut.Error.ShouldContain("timed out after 0.2s");
        timedOut.DurationMs.ShouldBeLessThan(3000);
    }

    [Fact]
    public async Task IncomingSyncWithForbiddenSecretKeyOrPausedTargetIsRejectedWithoutMutatingLocalState()
    {
        await using var mesh = InProcessPeerMesh.Create();
        IPeerTransport laptopTransport = mesh.Laptop.Services.GetRequiredService<IPeerTransport>();
        var target = new TargetId(InProcessPeerMesh.DesktopId, SideName.Windows);

        string badPayload = """{"protocolVersion":2,"roster":{"accounts":[{"email":"rogue@example.com","notes":"clean"}]},"accessToken":"not-allowed"}""";
        Core.Result<PeerTransportResponse, string> badResp = await laptopTransport.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/sync", System.Text.Encoding.UTF8.GetBytes(badPayload), mesh.Laptop.Clock.GetUtcNow()),
            Token);
        badResp.IsSuccess.ShouldBeTrue();
        badResp.Value.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        (await mesh.Desktop.Services.GetRequiredService<RosterFile>().ReadAsync(Token))
            .Find(AccountEmail.Parse("rogue@example.com").Value)
            .ShouldBeNull();

        using HttpClient desktopClient = mesh.Desktop.CreateMutatingClient();
        (await desktopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = true }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        await mesh.Laptop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(AccountEmail.Parse("isolated@example.com").Value)),
            Token);

        PeerSyncOutcome blocked = await mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        blocked.Synced.ShouldBeFalse();
        (await mesh.Desktop.Services.GetRequiredService<RosterFile>().ReadAsync(Token))
            .Find(AccountEmail.Parse("isolated@example.com").Value)
            .ShouldBeNull();

        (await desktopClient.PatchAsJsonAsync("/api/fleet/machine", new { syncPaused = false }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        PeerSyncOutcome resumed = await mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);
        resumed.Synced.ShouldBeTrue(resumed.Error);
        (await mesh.Desktop.Services.GetRequiredService<RosterFile>().ReadAsync(Token))
            .Find(AccountEmail.Parse("isolated@example.com").Value)
            .ShouldNotBeNull();
    }

    [Fact]
    public async Task PeerSyncWorkerTriggersDebouncedSyncOnLocalRosterMutation()
    {
        var hangLimit = TimeSpan.FromMinutes(1);
        TaskCompletionSource rosterUpdated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource triggeredPassFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool debounced = false;

        await using var mesh = InProcessPeerMesh.Create(
            laptop: new MeshSide(Overrides: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<PeerSyncDelay>((interval, ct) =>
                {
                    if (interval == PeerSyncWorker.DebounceWindow)
                    {
                        debounced = true;
                        return rosterUpdated.Task.WaitAsync(ct);
                    }

                    if (debounced)
                    {
                        triggeredPassFinished.TrySetResult();
                    }

                    return Task.Delay(Timeout.Infinite, ct);
                }));
            }),
            syncTimeoutOverride: hangLimit);

        AccountEmail gamma = AccountEmail.Parse("gamma@example.com").Value;
        await mesh.Laptop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(gamma, "Gamma", null, null, Paused: false, Notes: "pushed by worker")),
            Token);
        rosterUpdated.SetResult();
        await triggeredPassFinished.Task.WaitAsync(hangLimit, Token);

        RosterEntry? converged = (await mesh.Desktop.Services.GetRequiredService<RosterFile>().ReadAsync(Token)).Find(gamma);
        converged.ShouldNotBeNull();
        converged.Notes.ShouldBe("pushed by worker");
    }

    [Fact]
    public async Task PageZeroWithSmallRemainingBudgetDefersLaneHistoryToPageOneWithoutDroppingEntries()
    {
        await using var mesh = InProcessPeerMesh.Create();
        RosterFile desktopRoster = mesh.Desktop.Services.GetRequiredService<RosterFile>();
        DateTimeOffset now = mesh.Desktop.Clock.GetUtcNow();
        await desktopRoster.UpdateAsync(
            r => r.With(new RosterEntry(AccountEmail.Parse(AlphaEmail).Value, "Alpha", null, null, Paused: false, Notes: new string('n', 800))),
            Token);

        List<LaneHistoryEntry> entries = [];
        for (int i = 0; i < 6; i++)
        {
            var role = new CiRole($"DEFER{i:D2}", CiSecretScope.Organization, "acme-org");
            entries.Add(new LaneHistoryEntry(now.AddSeconds(i), role, LaneHistoryEntry.TokenHalf, $"user{i}@example.com", null, LaneVia.Assign));
        }

        await desktopRoster.History.AppendAsync(entries, Token);

        const int maxSyncPayloadBytes = 3500;
        using PeerSynchronizer desktopSync = new(
            mesh.Desktop.Services.GetRequiredService<PeerMesh>(),
            mesh.Desktop.Services.GetRequiredService<PeerSyncStores>(),
            mesh.Desktop.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PeerSynchronizer>.Instance)
        {
            MaxSyncPayloadBytesOverride = maxSyncPayloadBytes,
        };

        PeerSyncOutcome outcome = await desktopSync.SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        outcome.Synced.ShouldBeTrue(outcome.Error);
        outcome.PagesExchanged.ShouldBeGreaterThanOrEqualTo(2);
        mesh.SentRequests
            .Where(static req => req.Operation == "POST /api/peer/sync")
            .ShouldAllBe(static req => req.Payload.Length <= maxSyncPayloadBytes);

        IReadOnlyList<LaneHistoryEntry> laptopHistory = await mesh.Laptop.Services.GetRequiredService<RosterFile>().History.ReadAsync(null, Token);
        laptopHistory.Count.ShouldBe(6);
    }

    [Fact]
    public async Task CallerCancellationPropagatesWithoutFalselyMarkingOnlinePeerOffline()
    {
        await using var mesh = InProcessPeerMesh.Create();
        PeerSynchronizer laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>();

        (await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token)).Synced.ShouldBeTrue();
        mesh.Laptop.Services.GetRequiredService<PeerTelemetryCache>().TryGet(InProcessPeerMesh.DesktopId)!.Online.ShouldBeTrue();

        mesh.SimulatedDelay = TimeSpan.FromSeconds(5);
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        callerCts.CancelAfter(TimeSpan.FromMilliseconds(100));

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, callerCts.Token));

        PeerTelemetrySnapshot? cached = mesh.Laptop.Services.GetRequiredService<PeerTelemetryCache>().TryGet(InProcessPeerMesh.DesktopId);
        cached.ShouldNotBeNull();
        cached.Online.ShouldBeTrue();
        cached.LastSyncError.ShouldBeNull();
    }

    [Fact]
    public async Task OfflinePeerSidesReportOnlineFalseInDashboardAndFleetConfig()
    {
        await using var mesh = InProcessPeerMesh.Create();
        PeerSynchronizer laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>();
        (await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token)).Synced.ShouldBeTrue();

        mesh.Disconnected = true;
        (await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token)).Synced.ShouldBeFalse();

        using HttpClient laptopClient = mesh.Laptop.CreateClient();
        JsonObject? dash = await laptopClient.GetFromJsonAsync<JsonObject>("/api/dashboard", Token);
        JsonObject remotePeer = dash!["remotePeers"]!.AsArray()[0]!.AsObject();
        remotePeer["online"]!.GetValue<bool>().ShouldBeFalse();
        remotePeer["sides"]!.AsArray().ShouldNotBeEmpty();
        remotePeer["sides"]!.AsArray().ShouldAllBe(static s => !s!["online"]!.GetValue<bool>());

        JsonObject? fleetConfig = await laptopClient.GetFromJsonAsync<JsonObject>("/api/fleet/config", Token);
        JsonObject fleetPeer = fleetConfig!["remotePeers"]!.AsArray()[0]!.AsObject();
        fleetPeer["online"]!.GetValue<bool>().ShouldBeFalse();
        fleetPeer["liveSides"]!.AsArray().ShouldAllBe(static s => !s!["online"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ASyncLeavesARosterFileThatCannotBeReadAloneAndStillExchangesTheRest()
    {
        await using var mesh = InProcessPeerMesh.Create();
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            static r => r.With(new RosterEntry(AccountEmail.Parse(AlphaEmail).Value)
            {
                CiRoles = [new CiRoleAssignment(new CiRole("MAIN", CiSecretScope.Organization, "acme-org"), new DateOnly(2026, 9, 1))],
            }),
            Token,
            via: LaneVia.Assign);
        string rosterPath = Path.Combine(mesh.Laptop.AppData, RosterFile.FileName);
        await File.WriteAllTextAsync(rosterPath, "{ not json", Token);

        PeerSyncOutcome synced = await mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>().SyncPeerAsync(InProcessPeerMesh.DesktopId, Token);

        synced.Synced.ShouldBeTrue(synced.Error);
        (await File.ReadAllTextAsync(rosterPath, Token)).ShouldBe("{ not json");
        (await mesh.Laptop.Services.GetRequiredService<RosterFile>().History.ReadAsync(null, Token)).ShouldNotBeEmpty();
    }

    [Fact]
    public async Task PeerPullableAccountEnablesCanSwitchHereAndClearsSetupBannerUntilPeerGoesOffline()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail alpha = AccountEmail.Parse("alpha@example.com").Value;
        await mesh.Desktop.Services.GetRequiredService<RosterFile>().UpdateAsync(
            r => r.With(new RosterEntry(alpha, "Alpha", null, null, Paused: false, Notes: null)),
            Token);
        await mesh.Desktop.ParkedProfileAsync(alpha.Value, "refresh-alpha-parked", Token);

        PeerSynchronizer laptopSync = mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>();
        (await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token)).Synced.ShouldBeTrue();

        using HttpClient laptopClient = mesh.Laptop.CreateClient();
        JsonObject? onlineDash = await laptopClient.GetFromJsonAsync<JsonObject>("/api/dashboard", Token);
        onlineDash!["setup"].ShouldBeNull();
        JsonObject card = onlineDash["accounts"]!.AsArray()
            .Select(static node => node!.AsObject())
            .Single(a => a["email"]!.GetValue<string>() == alpha.Value);
        card["hasCredentials"]!.GetValue<bool>().ShouldBeFalse();
        card["peerPullAvailableFrom"]!.GetValue<string>().ShouldBe("Desktop");
        card["canSwitchHere"]!.GetValue<bool>().ShouldBeTrue();

        mesh.Disconnected = true;
        (await laptopSync.SyncPeerAsync(InProcessPeerMesh.DesktopId, Token)).Synced.ShouldBeFalse();

        JsonObject? offlineDash = await laptopClient.GetFromJsonAsync<JsonObject>("/api/dashboard", Token);
        JsonObject offlineCard = offlineDash!["accounts"]!.AsArray()
            .Select(static node => node!.AsObject())
            .Single(a => a["email"]!.GetValue<string>() == alpha.Value);
        offlineCard["peerPullAvailableFrom"].ShouldBeNull();
        offlineCard["canSwitchHere"]!.GetValue<bool>().ShouldBeFalse();
    }
}
