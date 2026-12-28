using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static ClaudeCodeAccountRotation.App.Tests.Quota.WeeklyUsage;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class LocalAutoRotatorTests
{
    private static readonly AccountEmail _hot = new("hot@example.com");
    private static readonly AccountEmail _spare = new("spare@example.com");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OptedInEventSwitchesNativeSideOnceAndCooldownFollowsTheSide()
    {
        await using var factory = new AppFactory();
        await factory.MakeLiveAsync(_hot.Value, Token);
        await factory.ParkedProfileAsync(_spare.Value, "refresh-spare", Token);
        factory.Cli.Email = _spare.Value;
        await SeedAsync(factory);
        LocalAutoRotator rotation = factory.Services.GetRequiredService<LocalAutoRotator>();
        AppEventBus events = factory.Services.GetRequiredService<AppEventBus>();
        AppEvent update = Update(factory, _hot);
        await rotation.HandleAsync(update, Token);
        events.Recent().ShouldNotContain(evt => evt.Type == AppEventTypes.LocalThresholdHit);

        await EnableAsync(factory);
        TaskCompletionSource<AppEvent> switched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        events.RegisterHandler((evt, _) =>
        {
            if (evt.Type == AppEventTypes.AccountSwitched)
            {
                switched.TrySetResult(evt);
            }

            return Task.CompletedTask;
        });
        _ = events.Publish(AppEventTypes.QuotaMerged, update.Payload);
        AppEvent change = await switched.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        change.Payload["trigger"]!.GetValue<string>().ShouldBe("auto_local");
        change.Payload["account"]!.GetValue<string>().ShouldBe(_spare.Value);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, Token)).ShouldBe(CredentialFiles.Pair("refresh-spare").Fingerprint);

        Record(factory, _spare, 96);
        await rotation.HandleAsync(Update(factory, _spare), Token);
        events.Recent().Count(evt => evt.Type == AppEventTypes.LocalThresholdHit).ShouldBe(1);
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        await rotation.HandleAsync(Update(factory, _spare), Token);
        events.Recent().ShouldContain(evt => evt.Type == AppEventTypes.FleetExhausted);
    }

    [Fact]
    public async Task ParallelEventsLatchFailuresAndNeverPickANearLimitSpare()
    {
        await using var factory = new AppFactory();
        await factory.MakeLiveAsync(_hot.Value, Token);
        await factory.ParkedProfileAsync(_spare.Value, "refresh-spare", Token);
        await SeedAsync(factory);
        Record(factory, _spare, 94);
        await EnableAsync(factory);
        AppEventBus events = factory.Services.GetRequiredService<AppEventBus>();
        LocalAutoRotator rotation = factory.Services.GetRequiredService<LocalAutoRotator>();
        AppEvent update = Update(factory, _hot);
        await Task.WhenAll(rotation.HandleAsync(update, Token), rotation.HandleAsync(update, Token));
        events.Recent().Count(evt => evt.Type == AppEventTypes.FleetExhausted).ShouldBe(1);

        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        Record(factory, _spare, 12);
        Directory.CreateDirectory(Path.Combine(factory.LiveDirectory, OAuthRefreshLock.DirectoryName));
        await rotation.HandleAsync(update, Token);
        events.Recent().ShouldContain(evt => evt.Type == AppEventTypes.LocalRotationFailed
            && evt.Payload["refusal"]!.GetValue<string>() == nameof(SwitchRefusal.RefreshLockPresent));
        events.Recent().ShouldNotContain(evt => evt.Type == AppEventTypes.AccountSwitched);
    }

    [Fact]
    public async Task WslRotationUsesTheExistingHandoff()
    {
        await using var factory = new AppFactory(sharedStore: true);
        FakePeerRotationInstance peer = new(FileSystemCredentialPairStore.MailboxPath(factory.ProfilesRoot, SideName.Wsl))
        {
            OutgoingEmail = _hot.Value,
            OutgoingRefreshToken = "refresh-hot",
        };
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(
            new PeerRegistry([new Peer(peer, null, factory.ProfilesRoot)])));
        await factory.HeldProfileAsync(_hot.Value, new HolderRecord(SideName.Wsl,
            CredentialFiles.Pair("refresh-hot").Fingerprint, factory.Clock.GetUtcNow()), Token);
        await factory.ParkedProfileAsync(_spare.Value, "refresh-spare", Token);
        await SeedAsync(factory);
        await EnableAsync(factory);
        await factory.Services.GetRequiredService<LocalAutoRotator>().HandleAsync(Update(factory, _hot), Token);
        peer.Calls.ShouldContain("Commit");
        factory.Services.GetRequiredService<AppEventBus>().Recent().ShouldContain(evt =>
            evt.Type == AppEventTypes.AccountSwitched && evt.Payload["side"]!.GetValue<string>() == SideName.Wsl.Value);
    }

    [Fact]
    public async Task PeerSyncOnlySwitchesAnAuthorizedOnlinePeerWhenIncluded()
    {
        await using var mesh = InProcessPeerMesh.Create();
        await mesh.Laptop.MakeLiveAsync(_hot.Value, Token);
        await mesh.Laptop.ParkedProfileAsync(_spare.Value, "refresh-spare", Token);
        mesh.Laptop.Cli.Email = _spare.Value;
        await SeedAsync(mesh.Desktop);
        PeerTelemetrySnapshot remote = await mesh.Laptop.Services.GetRequiredService<PeerSynchronizer>().BuildLocalTelemetryAsync(Token);
        PeerTelemetryCache cache = mesh.Desktop.Services.GetRequiredService<PeerTelemetryCache>();
        (await cache.UpsertAsync(remote, Token)).IsSuccess.ShouldBeTrue();
        LocalAutoRotator rotation = mesh.Desktop.Services.GetRequiredService<LocalAutoRotator>();
        AppEvent sync = new(1, AppEventTypes.PeerSynced, mesh.Desktop.Clock.GetUtcNow(),
            new JsonObject { ["machineId"] = InProcessPeerMesh.LaptopId.Value });
        await EnableAsync(mesh.Desktop, includePeers: false);
        await rotation.HandleAsync(sync, Token);
        await EnableAsync(mesh.Desktop);
        (await cache.UpsertAsync(remote with { Online = false }, Token)).IsSuccess.ShouldBeTrue();
        await rotation.HandleAsync(sync, Token);
        mesh.SentRequests.ShouldNotContain(req => req.Operation == "POST /api/peer/remote-switch");

        (await cache.UpsertAsync(remote, Token)).IsSuccess.ShouldBeTrue();
        await rotation.HandleAsync(sync, Token);
        mesh.SentRequests.ShouldContain(req => req.Operation == "POST /api/peer/remote-switch");
        (await CredentialFiles.FingerprintAsync(mesh.Laptop.LiveDirectory, Token)).ShouldBe(CredentialFiles.Pair("refresh-spare").Fingerprint);
    }

    private static AppEvent Update(AppFactory factory, AccountEmail account) =>
        new(1, AppEventTypes.QuotaUpdated, factory.Clock.GetUtcNow(), new JsonObject { ["account"] = account.Value });

    private static async Task SeedAsync(AppFactory factory)
    {
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(_hot)).With(new RosterEntry(_spare)), Token);
        Record(factory, _hot, 94);
        Record(factory, _spare, 30);
    }

    private static void Record(AppFactory factory, AccountEmail account, int percent)
    {
        DateTimeOffset now = factory.Clock.GetUtcNow();
        factory.Services.GetRequiredService<QuotaState>().RecordSnapshot(WeeklySnapshot(account, now, percent, now.AddDays(1)));
    }

    private static async Task EnableAsync(AppFactory factory, bool includePeers = true)
    {
        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        (await runtime.UpdateLocalAutomationAsync(
            runtime.LocalAutomation with { Enabled = true, IncludeRemotePeers = includePeers }, Token)).IsSuccess.ShouldBeTrue();
    }
}
