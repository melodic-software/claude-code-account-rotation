using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

public sealed class LiveAlertsAndSseTests
{
    private static readonly string _tokenA = SetupTokenScript.FakeToken('A', 60);
    private static readonly string _tokenB = SetupTokenScript.FakeToken('B', 60);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DashboardAlertBestSpareMatchesStatusNextCiPickAndRequiresStoredToken()
    {
        await using var factory = new AppFactory();
        var store = new InMemorySecretStore();
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));

        using HttpClient client = factory.CreateMutatingClient();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        AccountEmail ci = AccountEmail.Parse("ci@example.com").Value;
        AccountEmail noToken = AccountEmail.Parse("notoken@example.com").Value;
        AccountEmail withToken = AccountEmail.Parse("withtoken@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster
                .With(new RosterEntry(ci) { CiTokenStoredOn = today }.ClaimingToken(reviews, today, now))
                .With(new RosterEntry(noToken))
                .With(new RosterEntry(withToken) { CiTokenStoredOn = today }),
            Token);
        await store.WriteAsync(SecretKind.CiToken, withToken, _tokenB, Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(ci, now, QuotaSource.OnDemandRefresh, [Weekly(95.0, now.AddDays(2))], null));
        quota.RecordSnapshot(new UsageSnapshot(noToken, now, QuotaSource.OnDemandRefresh, [Weekly(5.0, now.AddDays(2))], null));
        quota.RecordSnapshot(new UsageSnapshot(withToken, now, QuotaSource.OnDemandRefresh, [Weekly(25.0, now.AddDays(2))], null));

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject status = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/status", UriKind.Relative), Token))!;

        JsonObject alert = dashboard["alerts"]!.AsArray().Single()!.AsObject();
        string? bestSpare = alert["bestSpare"]?.GetValue<string>();
        string? nextCiPick = status["nextCiPick"]?.GetValue<string>();

        bestSpare.ShouldBe(withToken.Value);
        nextCiPick.ShouldBe(withToken.Value);
    }

    [Fact]
    public async Task QuotaRefreshRereadsFreshRosterBeforeRecordingAlertsAfterMidPassRotation()
    {
        await using var factory = new AppFactory();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        AccountEmail ci = AccountEmail.Parse("ci-midpass@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare-midpass@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");

        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-live", Token);
        await factory.WriteStateFileAsync("live@example.com", Token);
        string ciFolder = await factory.ParkedProfileAsync(ci.Value, "refresh-ci", Token);
        await File.WriteAllTextAsync(
            Path.Combine(ciFolder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-ci", now.AddHours(1), now.AddDays(28)).ToJsonString(),
            Token);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster
                .With(new RosterEntry(ci).ClaimingToken(reviews, today, now))
                .With(new RosterEntry(spare)),
            Token);

        TaskCompletionSource requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Outbound.RequestReceived = requestStarted;
        factory.Outbound.Hold = hold.Task;
        factory.Outbound.EnqueueJson(
            HttpStatusCode.OK,
            new JsonObject
            {
                ["five_hour"] = new JsonObject { ["utilization"] = 10, ["resets_at"] = now.AddHours(4).UtcDateTime.ToString("O") },
                ["seven_day"] = new JsonObject { ["utilization"] = 95, ["resets_at"] = now.AddDays(2).UtcDateTime.ToString("O") },
            }.ToJsonString());

        QuotaRefresh refresh = factory.Services.GetRequiredService<QuotaRefresh>();
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();
        Task run = refresh.RunAsync(RefreshRequest.CiRoleAccounts, Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        await rosterFile.UpdateAsync(
            roster => roster.With(roster.Find(spare)!.ClaimingToken(reviews, today, now.AddSeconds(1))),
            Token);

        hold.SetResult();
        await run;

        factory.Outbound.Requests.Count.ShouldBe(1);
        state.Alerts.ShouldNotBeNull();
        state.Alerts.Alerts.ShouldBeEmpty();
        factory.Desktop.Shown.ShouldBeEmpty();
    }

    [Fact]
    public async Task CiFailoverLatchesKeyByAccountAndWindowAndClearWhenRolesRotateAway()
    {
        await using var factory = new AppFactory();
        var store = new InMemorySecretStore();
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));

        AccountEmail curr = AccountEmail.Parse("ci-latch@example.com").Value;
        AccountEmail spare = AccountEmail.Parse("spare-latch@example.com").Value;
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            roster => roster
                .With(new RosterEntry(curr) { CiTokenStoredOn = today }.ClaimingToken(reviews, today, now))
                .With(new RosterEntry(spare) { CiTokenStoredOn = today }),
            Token);
        await store.WriteAsync(SecretKind.CiToken, curr, _tokenA, Token);
        await store.WriteAsync(SecretKind.CiToken, spare, _tokenB, Token);

        AppEventBus eventBus = factory.Services.GetRequiredService<AppEventBus>();
        CiFailoverCoordinator failover = factory.Services.GetRequiredService<CiFailoverCoordinator>();

        DateTimeOffset sessionReset = now.AddHours(3);
        DateTimeOffset weeklyReset = now.AddDays(2);

        _ = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now, QuotaSource.OnDemandRefresh, [Session(96.0, sessionReset), Weekly(20.0, weeklyReset)], null),
            Token);
        _ = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now.AddMinutes(1), QuotaSource.OnDemandRefresh, [Session(10.0, sessionReset), Weekly(96.0, weeklyReset)], null),
            Token);

        List<AppEvent> thresholdEvents = [.. eventBus.Recent(50).Where(static evt => evt.Type == AppEventTypes.CiThresholdHit)];
        thresholdEvents.Count.ShouldBe(2);
        thresholdEvents.Select(static evt => evt.Payload["window"]!.GetValue<string>()).ShouldBe(["5-hour", "7-day"]);

        await rosterFile.UpdateAsync(
            roster => roster.With(roster.Find(spare)!.ClaimingToken(reviews, today, now.AddMinutes(2))),
            Token);
        await rosterFile.UpdateAsync(
            roster => roster.With(roster.Find(curr)!.ClaimingToken(reviews, today, now.AddMinutes(3))),
            Token);

        _ = await failover.EvaluateAccountAsync(
            curr,
            new UsageSnapshot(curr, now.AddMinutes(4), QuotaSource.OnDemandRefresh, [Session(10.0, sessionReset), Weekly(96.0, weeklyReset)], null),
            Token);

        List<AppEvent> afterReturn = [.. eventBus.Recent(50).Where(static evt => evt.Type == AppEventTypes.CiThresholdHit)];
        afterReturn.Count.ShouldBe(3);
    }

    [Fact]
    public async Task CiLaneAttributionStoreAdvancesWatermarksOnRoleTransitionWithoutMisattributingPreRotationBurn()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "ccar-attr-transition-" + Guid.NewGuid().ToString("N"));
        try
        {
            AccountEmail oldHolder = AccountEmail.Parse("old@example.com").Value;
            AccountEmail newHolder = AccountEmail.Parse("new@example.com").Value;
            CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
            DateOnly day = new(2026, 12, 1);
            DateTimeOffset resetAt = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
            DateTimeOffset t0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

            Roster before = Roster.Empty
                .With(new RosterEntry(oldHolder).ClaimingToken(reviews, day, t0))
                .With(new RosterEntry(newHolder));
            Roster after = Roster.Empty
                .With(new RosterEntry(oldHolder))
                .With(new RosterEntry(newHolder).ClaimingToken(reviews, day, t0.AddHours(1)));

            using var store = new CiLaneAttributionStore(tempRoot);
            await store.RecordUsageSnapshotAsync(
                oldHolder,
                new UsageSnapshot(oldHolder, t0, QuotaSource.OnDemandRefresh, [Weekly(50.0, resetAt)], null),
                before,
                Token);
            await store.RecordUsageSnapshotAsync(
                newHolder,
                new UsageSnapshot(newHolder, t0, QuotaSource.OnDemandRefresh, [Weekly(10.0, resetAt)], null),
                before,
                Token);

            await store.HandleRoleTransitionAsync(
                before,
                after,
                email => email == oldHolder
                    ? new UsageSnapshot(oldHolder, t0.AddHours(1), QuotaSource.StatuslineSnapshot, [Weekly(65.0, resetAt)], null)
                    : new UsageSnapshot(newHolder, t0.AddHours(1), QuotaSource.StatuslineSnapshot, [Weekly(40.0, resetAt)], null),
                Token);

            await store.RecordUsageSnapshotAsync(
                newHolder,
                new UsageSnapshot(newHolder, t0.AddHours(2), QuotaSource.OnDemandRefresh, [Weekly(45.0, resetAt)], null),
                after,
                Token);

            CiLaneAttributionSummary summary = store.GetSummary(TimeSpan.FromDays(7), t0.AddHours(2)).ShouldHaveSingleItem();
            summary.Role.ShouldBe("reviews");
            summary.DeltaPercent.ShouldBe(20.0);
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
    public async Task AppEventBusDispatchesInOrderReplaysSinceLastIdAndExcludesInternalTypesFromWebhooks()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        List<string> webhookBodies = [];
        using var handler = new RecordingHttpHandler(body => webhookBodies.Add(body));
        var target = new Uri("https://hooks.example.com/events");

        using var bus = new AppEventBus(
            clock,
            NullLogger<AppEventBus>.Instance,
            webhookUrlResolver: static () => null,
            httpClientFactory: () => new HttpClient(handler, disposeHandler: false),
            hashWebhookEmailsResolver: static () => true);

        string[] internalTypes =
        [
            AppEventTypes.RosterChanged,
            AppEventTypes.QuotaUpdated,
            AppEventTypes.QuotaMerged,
            AppEventTypes.RefreshState,
            AppEventTypes.AlertsChanged,
            AppEventTypes.PeerSynced,
            AppEventTypes.PeerOnline,
            AppEventTypes.SideChanged,
            AppEventTypes.SettingsChanged,
            AppEventTypes.CredentialsChanged,
        ];

        foreach (string internalType in internalTypes)
        {
            AppEventTypes.IsWebhookAllowed(internalType).ShouldBeFalse();
            AppEvent evt = bus.Publish(internalType, new JsonObject { ["k"] = internalType });
            await bus.DispatchWebhookAsync(target, evt, Token);
        }

        webhookBodies.ShouldBeEmpty();

        List<long> received = [];
        TaskCompletionSource allReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.RegisterHandler(async (evt, ct) =>
        {
            if (evt.Type != "ordered_test")
            {
                return;
            }

            if (evt.Payload["index"]!.GetValue<int>() == 0)
            {
                await Task.Delay(30, ct);
            }

            received.Add(evt.Sequence);
            if (received.Count == 5)
            {
                allReceived.TrySetResult();
            }
        });

        List<long> publishedSequences = [];
        for (int index = 0; index < 5; index++)
        {
            publishedSequences.Add(bus.Publish("ordered_test", new JsonObject { ["index"] = index }).Sequence);
        }

        await allReceived.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        received.ShouldBe(publishedSequences);

        AppEventBus.EventReplayResult sinceThird = bus.Since(publishedSequences[2]);
        sinceThird.ResyncRequired.ShouldBeFalse();
        sinceThird.Events.Select(static e => e.Sequence).ShouldBe([publishedSequences[3], publishedSequences[4]]);

        AppEventBus.EventReplayResult ahead = bus.Since(publishedSequences[^1] + 50);
        ahead.ResyncRequired.ShouldBeTrue();
        ahead.Events.ShouldBeEmpty();

        for (int index = 0; index < 110; index++)
        {
            _ = bus.Publish("overflow_test", new JsonObject { ["i"] = index });
        }

        AppEventBus.EventReplayResult fallenBehind = bus.Since(1);
        fallenBehind.ResyncRequired.ShouldBeTrue();
        fallenBehind.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task RosterFileEmitsRosterChangedWithRolesChangedFlagOnUpdateAndPeerMerge()
    {
        string dirA = Path.Combine(Path.GetTempPath(), "ccar-roster-evt-a-" + Guid.NewGuid().ToString("N"));
        string dirB = Path.Combine(Path.GetTempPath(), "ccar-roster-evt-b-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new TestClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
            using var bus = new AppEventBus(clock, NullLogger<AppEventBus>.Instance, webhookUrlResolver: static () => null);
            using var fileA = new RosterFile(dirA, clock, localMachine: MachineId.Parse("machine-a").Value, eventBus: bus);
            using var fileB = new RosterFile(dirB, clock, localMachine: MachineId.Parse("machine-b").Value);

            AccountEmail alice = AccountEmail.Parse("alice@example.com").Value;
            CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");

            await fileA.UpdateAsync(roster => roster.With(new RosterEntry(alice, Alias: "one")), Token);
            clock.Advance(TimeSpan.FromMinutes(1));
            await fileA.UpdateAsync(
                roster => roster.With(roster.Find(alice)!.ClaimingToken(reviews, new DateOnly(2026, 12, 1), clock.GetUtcNow())),
                Token);

            clock.Advance(TimeSpan.FromMinutes(1));
            await fileB.UpdateAsync(roster => roster.With(new RosterEntry(alice, Alias: "from-peer")), Token);
            RosterMergeResult merged = await fileA.MergeFromPeerAsync(await fileB.ReadSnapshotAsync(Token), Token);
            merged.Changed.ShouldBeTrue();

            List<AppEvent> rosterEvents = [.. bus.Recent(20).Where(static e => e.Type == AppEventTypes.RosterChanged)];
            rosterEvents.Count.ShouldBe(3);
            rosterEvents[0].Payload["rolesChanged"]!.GetValue<bool>().ShouldBeFalse();
            rosterEvents[1].Payload["rolesChanged"]!.GetValue<bool>().ShouldBeTrue();
            rosterEvents[2].Payload["source"]!.GetValue<string>().ShouldBe("peer_merge");
            rosterEvents[2].Payload["rolesChanged"]!.GetValue<bool>().ShouldBeFalse();
        }
        finally
        {
            if (Directory.Exists(dirA))
            {
                Directory.Delete(dirA, recursive: true);
            }

            if (Directory.Exists(dirB))
            {
                Directory.Delete(dirB, recursive: true);
            }
        }
    }

    [Fact]
    public async Task QuotaRefreshEmitsRefreshStateStartAndEndEvents()
    {
        await using var factory = new AppFactory();
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-live", Token);
        await factory.WriteStateFileAsync("live@example.com", Token);
        using HttpClient client = factory.CreateMutatingClient();

        using (HttpResponseMessage started = await client.PostAsync(new Uri("/api/refresh", UriKind.Relative), content: null, Token))
        {
            started.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        }

        await factory.Services.GetRequiredService<QuotaState>().CurrentRun;

        AppEventBus eventBus = factory.Services.GetRequiredService<AppEventBus>();
        List<bool> states =
        [
            .. eventBus.Recent(50)
                .Where(static evt => evt.Type == AppEventTypes.RefreshState)
                .Select(static evt => evt.Payload["inProgress"]!.GetValue<bool>()),
        ];

        states.ShouldContain(true);
        states.ShouldContain(false);
        states[0].ShouldBeTrue();
        states[^1].ShouldBeFalse();
    }

    [Fact]
    public async Task EventsSseHonorsLastEventIdAndEmitsResyncRequiredWhenBehindRingBuffer()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateClient();
        AppEventBus bus = factory.Services.GetRequiredService<AppEventBus>();

        AppEvent e1 = bus.Publish(AppEventTypes.RosterChanged, new JsonObject { ["rolesChanged"] = false, ["seqTag"] = "first" });
        AppEvent e2 = bus.Publish(AppEventTypes.RosterChanged, new JsonObject { ["rolesChanged"] = true, ["seqTag"] = "second" });
        AppEvent e3 = bus.Publish(AppEventTypes.QuotaUpdated, new JsonObject { ["account"] = "a@example.com" });

        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/events?replay=10", UriKind.Relative));
            request.Headers.TryAddWithoutValidation("Last-Event-ID", e1.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);

            string frames = await ReadSseFramesAsync(response, expectedEvents: 2, cts.Token);
            frames.ShouldNotContain("seqTag\":\"first\"");
            frames.ShouldContain($"id: {bus.Epoch}-{e2.Sequence}");
            frames.ShouldContain($"id: {bus.Epoch}-{e3.Sequence}");
        }

        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/events", UriKind.Relative));
            request.Headers.TryAddWithoutValidation("Last-Event-ID", bus.FormatEventId(e1.Sequence));
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);

            string frames = await ReadSseFramesAsync(response, expectedEvents: 2, cts.Token);
            frames.ShouldNotContain("seqTag\":\"first\"");
            frames.ShouldContain($"id: {bus.Epoch}-{e2.Sequence}");
            frames.ShouldContain($"id: {bus.Epoch}-{e3.Sequence}");
        }

        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/events", UriKind.Relative));
            string staleEpoch = string.Equals(bus.Epoch, "deadbeef", StringComparison.OrdinalIgnoreCase) ? "cafebabe" : "deadbeef";
            request.Headers.TryAddWithoutValidation("Last-Event-ID", $"{staleEpoch}-{e1.Sequence}");
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);

            string frames = await ReadSseFramesAsync(response, expectedEvents: 1, cts.Token);
            frames.ShouldContain("event: resync_required");
            frames.ShouldContain("epoch_mismatch");
            frames.ShouldContain($"id: {bus.Epoch}-{e3.Sequence}");
        }

        for (int index = 0; index < 105; index++)
        {
            _ = bus.Publish(AppEventTypes.QuotaUpdated, new JsonObject { ["account"] = $"overflow{index}@example.com" });
        }

        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(Token))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/events", UriKind.Relative));
            request.Headers.TryAddWithoutValidation("Last-Event-ID", e1.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);

            string frames = await ReadSseFramesAsync(response, expectedEvents: 1, cts.Token);
            frames.ShouldContain("event: resync_required");
            frames.ShouldContain("event_buffer_overflow");
        }
    }

    [Fact]
    public async Task AppEventBusConcurrentPublishPreservesStrictSequenceOrderAcrossHistoryResumeAndSubscribers()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 11, 0, 0, TimeSpan.Zero));
        using var bus = new AppEventBus(clock, NullLogger<AppEventBus>.Instance, webhookUrlResolver: static () => null);
        bus.Epoch.Length.ShouldBe(8);

        using AppEventBus.EventSubscription subscription = bus.Subscribe();
        const int writers = 6;
        const int perWriter = 10;
        const int totalEvents = writers * perWriter;

        using var barrier = new Barrier(writers);
        List<Task> tasks = [];
        for (int w = 0; w < writers; w++)
        {
            int writerIndex = w;
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait(Token);
                for (int i = 0; i < perWriter; i++)
                {
                    AppEvent published = bus.Publish("concurrent_test", new JsonObject { ["writer"] = writerIndex, ["i"] = i });
                    AppEventBus.EventReplayResult resume = bus.Since(Math.Max(0, published.Sequence - 3), bus.Epoch);
                    resume.ResyncRequired.ShouldBeFalse();
                    for (int idx = 1; idx < resume.Events.Count; idx++)
                    {
                        resume.Events[idx].Sequence.ShouldBe(resume.Events[idx - 1].Sequence + 1);
                    }
                }
            }, Token));
        }

        await Task.WhenAll(tasks);

        IReadOnlyList<AppEvent> history = bus.Recent(100);
        history.Count.ShouldBe(totalEvents);
        history.Select(static e => e.Sequence).ShouldBe(Enumerable.Range(1, totalEvents).Select(static i => (long)i));

        List<long> delivered = [];
        while (subscription.Reader.TryRead(out AppEvent? evt))
        {
            delivered.Add(evt.Sequence);
        }

        delivered.Count.ShouldBe(totalEvents);
        delivered.ShouldBe(Enumerable.Range(1, totalEvents).Select(static i => (long)i));

        string mismatchedEpoch = string.Equals(bus.Epoch, "00000000", StringComparison.OrdinalIgnoreCase) ? "11111111" : "00000000";
        AppEventBus.EventReplayResult mismatch = bus.Since(5, mismatchedEpoch);
        mismatch.ResyncRequired.ShouldBeTrue();
        mismatch.Reason.ShouldBe("epoch_mismatch");
        mismatch.LatestSequence.ShouldBe(totalEvents);
    }

    [Fact]
    public async Task LiveSseSubscriberDetectsChannelOverflowGapAndReplaysOrEmitsResyncRequired()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
        var lifetime = new StubHostLifetime();

        using (var bus = new AppEventBus(clock, NullLogger<AppEventBus>.Instance, webhookUrlResolver: static () => null))
        {
            const int recoverableBurst = 75;
            string sseBody = await CaptureSlowSubscriberSseAsync(bus, clock, lifetime, recoverableBurst, recoverableBurst, Token);
            List<long> receivedSequences = ParseSseSequences(sseBody, bus.Epoch);
            receivedSequences.ShouldBe(Enumerable.Range(1, recoverableBurst).Select(static i => (long)i));
        }

        using (var overflowBus = new AppEventBus(clock, NullLogger<AppEventBus>.Instance, webhookUrlResolver: static () => null))
        {
            const int overflowBurst = 120;
            string body = await CaptureSlowSubscriberSseAsync(overflowBus, clock, lifetime, overflowBurst, expectedDataLines: 1, Token);
            body.ShouldContain("event: resync_required");
            body.ShouldContain("event_buffer_overflow");
            body.ShouldContain($"id: {overflowBus.Epoch}-{overflowBurst}");
        }
    }

    private static async Task<string> CaptureSlowSubscriberSseAsync(
        AppEventBus bus,
        TimeProvider clock,
        Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime,
        int publishCount,
        int expectedDataLines,
        CancellationToken cancellationToken)
    {
        using var stream = new GatedSseStream(expectedDataLines);
        var http = new DefaultHttpContext();
        http.Response.Body = stream;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await Task.WhenAll(
            ClaudeCodeAccountRotation.App.Endpoints.AutomationEndpoints.HandleEventsSseAsync(
                http,
                replay: null,
                bus,
                clock,
                lifetime,
                cts.Token),
            PublishBurstAndStopAsync(bus, stream, cts, publishCount, cancellationToken));

        return stream.ReadText();
    }

    private static async Task PublishBurstAndStopAsync(
        AppEventBus bus,
        GatedSseStream stream,
        CancellationTokenSource cts,
        int publishCount,
        CancellationToken cancellationToken)
    {
        try
        {
            await stream.WaitConnectedAsync(TimeSpan.FromSeconds(5), cancellationToken);
            for (int index = 1; index <= publishCount; index++)
            {
                _ = bus.Publish(AppEventTypes.QuotaUpdated, new JsonObject { ["seq"] = index });
            }

            stream.ReleaseConnectedFlush();
            await stream.WaitTargetFramesAsync(TimeSpan.FromSeconds(5), cancellationToken);
        }
        finally
        {
            await cts.CancelAsync();
        }
    }

    [Fact]
    public async Task LaneHistorySupportsCursorPaginationAndValidatesQueryParameters()
    {
        await using var factory = new AppFactory();
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        DateTimeOffset t0 = factory.Clock.GetUtcNow();
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");

        await rosterFile.History.AppendAsync(
            [
                new LaneHistoryEntry(t0, reviews, LaneHistoryEntry.TokenHalf, "a@example.com", null, LaneVia.Assign),
                new LaneHistoryEntry(t0, evals, LaneHistoryEntry.TokenHalf, "b@example.com", null, LaneVia.Assign),
                new LaneHistoryEntry(t0.AddMinutes(1), reviews, LaneHistoryEntry.TokenHalf, "c@example.com", "a@example.com", LaneVia.Assign),
                new LaneHistoryEntry(t0.AddMinutes(2), evals, LaneHistoryEntry.TokenHalf, "d@example.com", "b@example.com", LaneVia.Assign),
                new LaneHistoryEntry(t0.AddMinutes(3), reviews, LaneHistoryEntry.TokenHalf, "e@example.com", "c@example.com", LaneVia.AutoRotate),
            ],
            Token);

        using HttpClient client = factory.CreateClient();

        JsonArray bare = (await client.GetFromJsonAsync<JsonArray>(new Uri("/api/lane-history", UriKind.Relative), Token))!;
        bare.Count.ShouldBe(5);

        List<string> collectedAccounts = [];
        string? cursor = null;
        int pages = 0;
        while (true)
        {
            string url = cursor is null
                ? "/api/lane-history?limit=2"
                : "/api/lane-history?limit=2&cursor=" + Uri.EscapeDataString(cursor);
            JsonObject page = (await client.GetFromJsonAsync<JsonObject>(new Uri(url, UriKind.Relative), Token))!;
            pages++;
            JsonArray entries = page["entries"]!.AsArray();
            collectedAccounts.AddRange(entries.Select(static item => item!["account"]!.GetValue<string>()));

            bool hasMore = page["hasMore"]!.GetValue<bool>();
            cursor = page["nextCursor"]?.GetValue<string>();
            if (!hasMore)
            {
                cursor.ShouldBeNull();
                break;
            }

            cursor.ShouldNotBeNullOrWhiteSpace();
        }

        pages.ShouldBe(3);
        collectedAccounts.Count.ShouldBe(5);
        collectedAccounts.Distinct(StringComparer.Ordinal).Count().ShouldBe(5);
        collectedAccounts.Take(2).ShouldBe(["a@example.com", "b@example.com"], ignoreOrder: true);
        collectedAccounts.Skip(2).ShouldBe(["c@example.com", "d@example.com", "e@example.com"]);

        (await client.GetAsync(new Uri("/api/lane-history?limit=0", UriKind.Relative), Token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync(new Uri("/api/lane-history?limit=201", UriKind.Relative), Token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync(new Uri("/api/lane-history?cursor=not-a-valid-cursor", UriKind.Relative), Token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync(new Uri("/api/lane-history?limit=2&order=invalid", UriKind.Relative), Token)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task LaneHistoryDescendingOrderReturnsNewestEntriesFirstAndPagesBackwards()
    {
        await using var factory = new AppFactory();
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        DateTimeOffset t0 = factory.Clock.GetUtcNow();
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");

        await rosterFile.History.AppendAsync(
            [
                new LaneHistoryEntry(t0, reviews, LaneHistoryEntry.TokenHalf, "a@example.com", null, LaneVia.Assign),
                new LaneHistoryEntry(t0, evals, LaneHistoryEntry.TokenHalf, "b@example.com", null, LaneVia.Assign),
                new LaneHistoryEntry(t0.AddMinutes(1), reviews, LaneHistoryEntry.TokenHalf, "c@example.com", "a@example.com", LaneVia.Assign),
                new LaneHistoryEntry(t0.AddMinutes(2), evals, LaneHistoryEntry.TokenHalf, "d@example.com", "b@example.com", LaneVia.Assign),
                new LaneHistoryEntry(t0.AddMinutes(3), reviews, LaneHistoryEntry.TokenHalf, "e@example.com", "c@example.com", LaneVia.AutoRotate),
            ],
            Token);

        using HttpClient client = factory.CreateClient();

        JsonObject page1 = (await client.GetFromJsonAsync<JsonObject>(
            new Uri("/api/lane-history?limit=2&order=desc", UriKind.Relative),
            Token))!;
        page1["hasMore"]!.GetValue<bool>().ShouldBeTrue();
        string cursor1 = page1["nextCursor"]!.GetValue<string>();
        cursor1.ShouldNotBeNullOrWhiteSpace();
        page1["entries"]!.AsArray().Select(static item => item!["account"]!.GetValue<string>())
            .ShouldBe(["e@example.com", "d@example.com"]);

        JsonObject page2 = (await client.GetFromJsonAsync<JsonObject>(
            new Uri("/api/lane-history?limit=2&order=desc&cursor=" + Uri.EscapeDataString(cursor1), UriKind.Relative),
            Token))!;
        page2["hasMore"]!.GetValue<bool>().ShouldBeTrue();
        string cursor2 = page2["nextCursor"]!.GetValue<string>();
        cursor2.ShouldNotBeNullOrWhiteSpace();
        string[] page2Accounts = [.. page2["entries"]!.AsArray().Select(static item => item!["account"]!.GetValue<string>())];
        page2Accounts[0].ShouldBe("c@example.com");

        JsonObject page3 = (await client.GetFromJsonAsync<JsonObject>(
            new Uri("/api/lane-history?limit=2&order=desc&cursor=" + Uri.EscapeDataString(cursor2), UriKind.Relative),
            Token))!;
        page3["hasMore"]!.GetValue<bool>().ShouldBeFalse();
        page3["nextCursor"].ShouldBeNull();
        string[] page3Accounts = [.. page3["entries"]!.AsArray().Select(static item => item!["account"]!.GetValue<string>())];
        page3Accounts.Length.ShouldBe(1);
        new[] { page2Accounts[1], page3Accounts[0] }.ShouldBe(["a@example.com", "b@example.com"], ignoreOrder: true);

        JsonObject defaultPage1 = (await client.GetFromJsonAsync<JsonObject>(
            new Uri("/api/lane-history?limit=2", UriKind.Relative),
            Token))!;
        defaultPage1["entries"]!.AsArray().Select(static item => item!["account"]!.GetValue<string>())
            .ShouldBe(["a@example.com", "b@example.com"], ignoreOrder: true);

        JsonObject ascPage1 = (await client.GetFromJsonAsync<JsonObject>(
            new Uri("/api/lane-history?limit=2&order=asc", UriKind.Relative),
            Token))!;
        ascPage1["entries"]!.AsArray().Select(static item => item!["account"]!.GetValue<string>())
            .ShouldBe(["a@example.com", "b@example.com"], ignoreOrder: true);
    }

    [Fact]
    public async Task SettingsAndOldCredentialMutationsPublishSseEvents()
    {
        await using var factory = new AppFactory();
        using HttpClient client = factory.CreateMutatingClient();
        AppEventBus eventBus = factory.Services.GetRequiredService<AppEventBus>();

        (await client.PutAsJsonAsync(new Uri("/api/settings/ui", UriKind.Relative), new { mode = "dark" }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PutAsJsonAsync(new Uri("/api/settings/automation", UriKind.Relative), new { rotateThresholdPercent = 85 }, Token))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        const string staleRelative = "recovery/stale/acct.20260801T000000000Z.credentials.json";
        string stalePath = Path.Combine(factory.AppData, staleRelative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(stalePath)!);
        await File.WriteAllTextAsync(stalePath, "{\"refreshToken\":\"old\"}", Token);
        (await client.PostAsJsonAsync(
            new Uri("/api/old-credentials/delete", UriKind.Relative),
            new { paths = new[] { staleRelative }, confirm = true },
            Token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        IReadOnlyList<AppEvent> recent = eventBus.Recent(50);
        recent.Count(static e => e.Type == AppEventTypes.SettingsChanged).ShouldBe(2);
        recent.ShouldContain(static e => e.Type == AppEventTypes.CredentialsChanged && e.Payload["deletedCount"]!.GetValue<int>() == 1);
    }

    [Fact]
    public async Task AcknowledgeSharedBrowserProfileClearsWarningWhileKeepingSharedInfoAndDashboardEmbedsSides()
    {
        await using var factory = new AppFactory();
        factory.Overrides = services =>
        {
            var stubPeer = new Peer(
                new StubPeerInstance(SideName.Wsl, new PeerDashboard(SideName.Wsl, AccountEmail.Parse("a@example.com").Value, LiveFingerprint: null, ImportJournalStep: null, Version: "test")),
                Host: null,
                StorePathFromPeer: "/mnt/c/store");
            services.Replace(ServiceDescriptor.Singleton(new PeerRegistry([stubPeer])));
        };

        using HttpClient client = factory.CreateMutatingClient();
        (await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = "a@example.com", browser = "chrome", browserProfileDirectory = "Profile 1" },
            Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = "b@example.com", browser = "chrome", browserProfileDirectory = "Profile 1" },
            Token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonObject before = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject cardABefore = before["accounts"]!.AsArray().Single(static n => n!["email"]!.GetValue<string>() == "a@example.com")!.AsObject();
        cardABefore["browserProfileWarning"]!.GetValue<string>().ShouldContain("b@example.com");
        cardABefore["browserProfileSharedWith"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["b@example.com"]);
        cardABefore["roster"]!["acknowledgeSharedBrowserProfile"]!.GetValue<bool>().ShouldBeFalse();

        using HttpResponseMessage patched = await client.PatchAsJsonAsync(
            new Uri("/api/accounts/a%40example.com", UriKind.Relative),
            new { acknowledgeSharedBrowserProfile = true },
            Token);
        patched.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject patchedRoster = (await patched.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        patchedRoster["acknowledgeSharedBrowserProfile"]!.GetValue<bool>().ShouldBeTrue();

        JsonObject after = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject cardAAfter = after["accounts"]!.AsArray().Single(static n => n!["email"]!.GetValue<string>() == "a@example.com")!.AsObject();
        JsonObject cardBAfter = after["accounts"]!.AsArray().Single(static n => n!["email"]!.GetValue<string>() == "b@example.com")!.AsObject();

        cardAAfter["browserProfileWarning"].ShouldBeNull();
        cardAAfter["browserProfileSharedWith"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe(["b@example.com"]);
        cardAAfter["roster"]!["acknowledgeSharedBrowserProfile"]!.GetValue<bool>().ShouldBeTrue();
        cardBAfter["browserProfileWarning"]!.GetValue<string>().ShouldContain("a@example.com");

        JsonArray dashboardSides = after["sides"]!.AsArray();
        JsonArray endpointSides = (await client.GetFromJsonAsync<JsonArray>(new Uri("/api/sides", UriKind.Relative), Token))!;
        dashboardSides.Count.ShouldBe(1);
        endpointSides.Count.ShouldBe(1);
        dashboardSides[0]!["side"]!.GetValue<string>().ShouldBe("wsl");
        dashboardSides[0]!["liveAccount"]!.GetValue<string>().ShouldBe("a@example.com");
        dashboardSides[0]!["side"]!.GetValue<string>().ShouldBe(endpointSides[0]!["side"]!.GetValue<string>());
    }

    private static async Task<string> ReadSseFramesAsync(HttpResponseMessage response, int expectedEvents, CancellationToken cancellationToken)
    {
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        StringBuilder buffer = new();
        int dataLines = 0;
        while (dataLines < expectedEvents)
        {
            string? line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            _ = buffer.AppendLine(line);
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                dataLines++;
            }
        }

        return buffer.ToString();
    }

    private static UsageLimit Weekly(double percent, DateTimeOffset resetsAt) =>
        new("weekly_all", LimitKind.WeeklyAll, "weekly", percent, null, resetsAt, null, IsActive: true);

    private static UsageLimit Session(double percent, DateTimeOffset resetsAt) =>
        new("session", LimitKind.Session, "session", percent, null, resetsAt, null, IsActive: true);

    private static List<long> ParseSseSequences(string sseBody, string expectedEpoch)
    {
        List<long> sequences = [];
        string prefix = "id: " + expectedEpoch + "-";
        foreach (string line in sseBody.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal)
                && long.TryParse(trimmed[prefix.Length..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long seq))
            {
                sequences.Add(seq);
            }
        }

        return sequences;
    }

    private sealed class GatedSseStream(int expectedDataLines) : Stream
    {
        private readonly MemoryStream _buffer = new();
        private readonly SemaphoreSlim _connectedFlushed = new(0, 1);
        private readonly SemaphoreSlim _releaseGate = new(0, 1);
        private readonly SemaphoreSlim _targetFramesWritten = new(0, 1);
        private int _flushCount;
        private int _dataLineCount;
        private int _targetSignaled;

        public async Task WaitConnectedAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            (await _connectedFlushed.WaitAsync(timeout, cancellationToken)).ShouldBeTrue();

        public async Task WaitTargetFramesAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            (await _targetFramesWritten.WaitAsync(timeout, cancellationToken)).ShouldBeTrue();

        public void ReleaseConnectedFlush() => _releaseGate.Release();

        public string ReadText() => Encoding.UTF8.GetString(_buffer.ToArray());

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _buffer.Length;
        public override long Position { get => _buffer.Position; set => _buffer.Position = value; }

        public override void Flush() => _buffer.Flush();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await _buffer.FlushAsync(cancellationToken);
            if (Interlocked.Increment(ref _flushCount) == 1)
            {
                _connectedFlushed.Release();
                await _releaseGate.WaitAsync(cancellationToken);
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _buffer.Write(buffer, offset, count);
            TrackDataLines(Encoding.UTF8.GetString(buffer, offset, count));
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _buffer.Write(buffer.Span);
            TrackDataLines(Encoding.UTF8.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }

        private void TrackDataLines(string chunk)
        {
            bool hasData = chunk.Contains("\ndata:", StringComparison.Ordinal) || chunk.StartsWith("data:", StringComparison.Ordinal);
            if (hasData && Interlocked.Increment(ref _dataLineCount) >= expectedDataLines && Interlocked.Exchange(ref _targetSignaled, 1) == 0)
            {
                _targetFramesWritten.Release();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _connectedFlushed.Dispose();
                _releaseGate.Dispose();
                _targetFramesWritten.Dispose();
                _buffer.Dispose();
            }

            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class StubHostLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class RecordingHttpHandler(Action<string> onBody) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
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
