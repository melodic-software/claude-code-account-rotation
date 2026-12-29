using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

public sealed class ActiveUsageRefreshLoopTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DisabledByDefaultAndRechecksRuntimeOptInAfterDelay()
    {
        await using AppFactory factory = new();
        await factory.MakeLiveAsync("live@example.com", Token);
        TaskCompletionSource<TimeSpan> firstDelay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<TimeSpan> nextDelay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<ActiveUsageRefreshDelay>(
            (interval, ct) =>
            {
                if (firstDelay.TrySetResult(interval))
                {
                    return release.Task.WaitAsync(ct);
                }

                nextDelay.TrySetResult(interval);
                return Task.Delay(Timeout.Infinite, ct);
            }));
        ActiveUsageRefreshLoop loop = Loop(factory);
        (await firstDelay.Task.WaitAsync(TimeSpan.FromSeconds(5), Token)).ShouldBe(TimeSpan.FromMinutes(5));
        (await loop.TryStartAsync(Token)).ShouldBeFalse();

        FleetRuntimeConfig settings = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        (await settings.UpdateLocalAutomationAsync(
            new LocalAutomationOptions(Enabled: true, ActiveRefreshIntervalMinutes: 8), Token)).IsSuccess.ShouldBeTrue();
        factory.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(factory.Clock.GetUtcNow()));
        release.SetResult();
        (await nextDelay.Task.WaitAsync(TimeSpan.FromSeconds(5), Token)).ShouldBe(TimeSpan.FromMinutes(8));
        await factory.Services.GetRequiredService<QuotaState>().CurrentRun.WaitAsync(Token);
        factory.LiveUsage.Calls.ShouldBe(1);
        factory.Outbound.Requests.ShouldBeEmpty();
    }

    [Fact]
    public void CandidatesUnionDistinctCiRolesAndOnlyStaleOnlineAccounts()
    {
        DateTimeOffset now = DateTimeOffset.UnixEpoch.AddDays(1);
        AccountEmail ci = RefreshHarness.Email("ci@example.com");
        AccountEmail tee = RefreshHarness.Email("tee@example.com");
        AccountEmail read = RefreshHarness.Email("read@example.com");
        AccountEmail stale = RefreshHarness.Email("stale@example.com");
        AccountEmail offline = RefreshHarness.Email("offline@example.com");
        AccountEmail idle = RefreshHarness.Email("idle@example.com");
        QuotaState state = new();
        state.RecordObservation(Observation(tee, now));
        state.RecordSnapshot(Observation(read, now) with { Source = QuotaSource.OnDemandRefresh });
        state.RecordObservation(Observation(stale, now.AddMinutes(-6)));
        Roster roster = Roster.Empty.With(Role(ci, "FIRST", now)).With(new RosterEntry(idle));

        IReadOnlySet<AccountEmail> candidates = ActiveUsageRefreshLoop.Candidates(
            roster,
            [new FleetHolder(ci, "a", "windows"), new FleetHolder(tee, "a", "wsl"),
             new FleetHolder(read, "b", "windows"), new FleetHolder(stale, "b", "wsl"),
             new FleetHolder(stale, "c", "windows"), new FleetHolder(offline, "d", "wsl", Online: false)],
            state, now.AddMinutes(-5), new AutomationSettings(new(ActiveRefreshEnabled: true), new(Enabled: true)));

        candidates.SetEquals([ci, stale]).ShouldBeTrue();
        FleetHolder[] live = [new(ci, "a", "windows"), new(stale, "b", "wsl")];
        ActiveUsageRefreshLoop.Candidates(roster, live, state, now.AddMinutes(-5),
            new AutomationSettings(new(), new(Enabled: true))).SetEquals([stale]).ShouldBeTrue();
        ActiveUsageRefreshLoop.Candidates(roster, live, state, now.AddMinutes(-5),
            new AutomationSettings(new(ActiveRefreshEnabled: true), new())).SetEquals([ci]).ShouldBeTrue();
    }

    [Fact]
    public void CandidatesExcludeCanceledAndOnHoldSubscriptionsFromActiveRefresh()
    {
        DateTimeOffset now = DateTimeOffset.UnixEpoch.AddDays(1);
        AccountEmail activeCi = RefreshHarness.Email("active-ci@example.com");
        AccountEmail canceledCi = RefreshHarness.Email("canceled-ci@example.com");
        AccountEmail onHoldLive = RefreshHarness.Email("on-hold@example.com");
        QuotaState state = new();
        Roster roster = Roster.Empty
            .With(Role(activeCi, "FIRST", now))
            .With(Role(canceledCi, "SECOND", now) with { SubscriptionStatus = SubscriptionStatus.Canceled })
            .With(new RosterEntry(onHoldLive) { SubscriptionStatus = SubscriptionStatus.OnHold });

        IReadOnlySet<AccountEmail> candidates = ActiveUsageRefreshLoop.Candidates(
            roster,
            [new FleetHolder(onHoldLive, "a", "wsl")],
            state,
            now.AddMinutes(-5),
            new AutomationSettings(new(ActiveRefreshEnabled: true), new(Enabled: true)));

        candidates.SetEquals([activeCi]).ShouldBeTrue();
    }

    [Fact]
    public async Task BoundarySkewToleranceRefreshesLiveSideCapturedJustAfterPriorTick()
    {
        await using var factory = new AppFactory();
        factory.EditConfiguration(config => config["localAutomation"] = new JsonObject
        {
            ["enabled"] = true,
            ["activeRefreshIntervalMinutes"] = 5,
        });
        AccountEmail live = RefreshHarness.Email("live@example.com");
        await factory.MakeLiveAsync(live.Value, Token);
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();
        DateTimeOffset start = factory.Clock.GetUtcNow();
        state.RecordSnapshot(Observation(live, start.AddSeconds(2)) with { Source = QuotaSource.OnDemandRefresh });

        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        factory.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(factory.Clock.GetUtcNow()));

        (await Loop(factory).TryStartAsync(Token)).ShouldBeTrue();
        await state.CurrentRun.WaitAsync(Token);
        factory.LiveUsage.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task LocalOnlyPassRefreshesLiveKeyOnlyCiHolderWhileSkippingTokenBackedCiHolder()
    {
        await using var factory = new AppFactory();
        factory.EditConfiguration(static config => config["localAutomation"] = new JsonObject { ["enabled"] = true });
        AccountEmail keyOnlyLive = RefreshHarness.Email("key-only@example.com");
        AccountEmail tokenBackedParked = RefreshHarness.Email("token-backed@example.com");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        CiRole evals = new("EVALS", CiSecretScope.Organization, "octo");
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");

        await factory.MakeLiveAsync(keyOnlyLive.Value, Token);
        await factory.ParkedProfileAsync(tokenBackedParked.Value, "refresh-token", Token);
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster
                .With(new RosterEntry(keyOnlyLive).ClaimingKey(evals, today, now))
                .With(new RosterEntry(tokenBackedParked).ClaimingToken(reviews, today, now)),
            Token);

        factory.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(now));
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();

        (await Loop(factory).TryStartAsync(Token)).ShouldBeTrue();
        await state.CurrentRun.WaitAsync(Token);
        state.OutcomeFor(keyOnlyLive)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        state.OutcomeFor(tokenBackedParked).ShouldBeNull();
        factory.Outbound.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task LocalOnlyPassExcludesParkedCiRolesEvenWhenTheirLoginIsExpired()
    {
        await using var factory = new AppFactory();
        factory.EditConfiguration(config => config["localAutomation"] = new JsonObject { ["enabled"] = true });
        AccountEmail ci = RefreshHarness.Email("ci@example.com");
        AccountEmail live = RefreshHarness.Email("live@example.com");
        DateTimeOffset now = factory.Clock.GetUtcNow();
        string folder = await factory.ParkedProfileAsync(ci.Value, "refresh-ci", Token);
        await File.WriteAllTextAsync(Path.Combine(folder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-ci", now.AddHours(-1)).ToJsonString(), Token);
        await factory.MakeLiveAsync(live.Value, Token);
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(roster => roster.With(Role(ci, "CI", now)), Token);
        factory.Services.GetRequiredService<FleetRuntimeConfig>().LocalAutomation.IncludeRemotePeers.ShouldBeFalse();
        factory.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(now));
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();

        (await Loop(factory).TryStartAsync(Token)).ShouldBeTrue();
        await state.CurrentRun.WaitAsync(Token);
        state.OutcomeFor(live)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        state.OutcomeFor(ci).ShouldBeNull();
        factory.Outbound.Requests.ShouldBeEmpty();
        (await Loop(factory).TryStartAsync(Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task ActivePassStopsOnFirstRateLimitAndSkipsIdleAccountsAndLockedTicks()
    {
        await using AppFactory factory = new();
        factory.EditConfiguration(static config => config["ciAutomation"] = new JsonObject { ["activeRefreshEnabled"] = true });
        DateTimeOffset now = factory.Clock.GetUtcNow();
        AccountEmail first = RefreshHarness.Email("a@example.com");
        AccountEmail second = RefreshHarness.Email("b@example.com");
        AccountEmail spare = RefreshHarness.Email("spare@example.com");
        foreach (AccountEmail account in new[] { first, second, spare })
        {
            await factory.ParkedProfileAsync(account.Value, "refresh-" + account.Value, Token);
        }

        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(Role(first, "FIRST", now)).With(Role(second, "SECOND", now)).With(new RosterEntry(spare)),
            Token);
        factory.Outbound.EnqueueJson(HttpStatusCode.TooManyRequests, "{}");

        ActiveUsageRefreshLoop loop = Loop(factory);
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();
        (await loop.TryStartAsync(Token)).ShouldBeTrue();
        await state.CurrentRun.WaitAsync(Token);
        state.LockedUntil(now).ShouldNotBeNull();
        state.OutcomeFor(first)!.Kind.ShouldBe(RefreshOutcomeKind.RateLimited);
        state.OutcomeFor(second).ShouldBeNull();
        state.OutcomeFor(spare).ShouldBeNull();
        (await loop.TryStartAsync(Token)).ShouldBeFalse();
        factory.Outbound.Requests.Count.ShouldBe(1);
        AppEventBus bus = factory.Services.GetRequiredService<AppEventBus>();
        bus.Recent().Count(static evt => evt.Type == AppEventTypes.RefreshFailed).ShouldBe(1);
    }

    [Fact]
    public async Task StaleRemoteSideUsesLivePeerInsteadOfLocallyParkedLogin()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail email = RefreshHarness.Email("remote@example.com");
        await mesh.Desktop.ParkedProfileAsync(email.Value, "desktop-parked", Token);
        await mesh.Laptop.MakeLiveAsync(email.Value, Token);
        FleetRuntimeConfig settings = mesh.Desktop.Services.GetRequiredService<FleetRuntimeConfig>();
        (await settings.UpdateLocalAutomationAsync(new LocalAutomationOptions(Enabled: true), Token)).IsSuccess.ShouldBeTrue();
        PeerSyncOutcome synced = await mesh.Desktop.Services.GetRequiredService<PeerSynchronizer>()
            .SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        synced.Synced.ShouldBeTrue(synced.Error ?? string.Empty);
        mesh.Laptop.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(mesh.Laptop.Clock.GetUtcNow()));

        (await Loop(mesh.Desktop).TryStartAsync(Token)).ShouldBeTrue();
        QuotaState state = mesh.Desktop.Services.GetRequiredService<QuotaState>();
        await state.CurrentRun.WaitAsync(Token);
        state.OutcomeFor(email)!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        mesh.Laptop.LiveUsage.Calls.ShouldBe(1);
        mesh.Desktop.Outbound.Requests.ShouldBeEmpty();
        (await Loop(mesh.Desktop).TryStartAsync(Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task LocalOnlyRefreshCannotUseAParkedLoginAfterThePeerChangesAccounts()
    {
        await using var mesh = InProcessPeerMesh.Create();
        AccountEmail email = RefreshHarness.Email("remote@example.com");
        await mesh.Laptop.MakeLiveAsync(email.Value, Token);
        FleetRuntimeConfig settings = mesh.Desktop.Services.GetRequiredService<FleetRuntimeConfig>();
        (await settings.UpdateLocalAutomationAsync(new LocalAutomationOptions(Enabled: true), Token)).IsSuccess.ShouldBeTrue();
        PeerSyncOutcome synced = await mesh.Desktop.Services.GetRequiredService<PeerSynchronizer>()
            .SyncPeerAsync(InProcessPeerMesh.LaptopId, Token);
        synced.Synced.ShouldBeTrue(synced.Error ?? string.Empty);
        await mesh.Laptop.MakeLiveAsync("other@example.com", Token, "refresh-other");
        await mesh.Laptop.ParkedProfileAsync(email.Value, "refresh-live", Token);

        (await Loop(mesh.Desktop).TryStartAsync(Token)).ShouldBeTrue();
        await mesh.Desktop.Services.GetRequiredService<QuotaState>().CurrentRun.WaitAsync(Token);
        mesh.SentRequests.ShouldContain(req => req.Operation == "POST /api/peer/refresh");
        mesh.Laptop.Outbound.Requests.ShouldBeEmpty();
        mesh.Laptop.LiveUsage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task StaleLiveAccountStillHonorsTheSharedRefreshBudget()
    {
        await using AppFactory factory = new();
        AccountEmail email = RefreshHarness.Email("active@example.com");
        await factory.MakeLiveAsync(email.Value, Token);
        factory.EditConfiguration(static config => config["localAutomation"] = new JsonObject { ["enabled"] = true });
        RefreshBudget budget = factory.Services.GetRequiredService<RefreshBudget>();
        budget.TryReserve(email).ShouldBeTrue();

        (await Loop(factory).TryStartAsync(Token)).ShouldBeTrue();
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();
        await state.CurrentRun.WaitAsync(Token);
        state.OutcomeFor(email)!.Kind.ShouldBe(RefreshOutcomeKind.BudgetRefused);
        factory.LiveUsage.Calls.ShouldBe(0);
        factory.Outbound.Requests.ShouldBeEmpty();
    }

    private static ActiveUsageRefreshLoop Loop(AppFactory factory) =>
        factory.Services.GetServices<IHostedService>().OfType<ActiveUsageRefreshLoop>().Single();

    private static RosterEntry Role(AccountEmail email, string prefix, DateTimeOffset now) =>
        new RosterEntry(email).ClaimingToken(new CiRole(prefix, CiSecretScope.Organization, "octo"), DateOnly.FromDateTime(now.UtcDateTime), now);

    private static UsageSnapshot Observation(AccountEmail email, DateTimeOffset at) =>
        UsageSnapshot.FromStatusline(new StatuslineSnapshot(at, null, email, 20, at.AddHours(1), null, null), email);
}
