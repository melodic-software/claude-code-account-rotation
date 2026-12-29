using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

public sealed class RateLimitsTeeWatcherTests
{
    private const string Live = "live@example.com";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task LeaderObservesInitialFileAndAtomicReplacementWithoutCreatingLiveConfigFolders()
    {
        await using AppFactory factory = new();
        string usageDir = Path.Combine(Path.GetDirectoryName(factory.LiveDirectory)!, "usage-state");
        factory.EditConfiguration(config => config["usageStateDirectory"] = usageDir);
        await factory.MakeLiveAsync(Live, Token);

        Directory.Exists(Path.Combine(factory.LiveDirectory, "rate-limits")).ShouldBeFalse();
        Directory.Exists(Path.Combine(factory.LiveDirectory, "statusline")).ShouldBeFalse();

        AppEventBus bus = factory.Services.GetRequiredService<AppEventBus>();
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();
        AccountEmail email = RefreshHarness.Email(Live);
        TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.RegisterHandler((evt, _) =>
        {
            if (evt.Type == AppEventTypes.QuotaUpdated)
            {
                (state.ObservedFor(email)?.CapturedAt == CapturedAt(0) ? first : next).TrySetResult();
            }

            return Task.CompletedTask;
        });

        string instanceDir = Path.Combine(usageDir, "instances", "opaque-01");
        Directory.CreateDirectory(instanceDir);
        string versionedPath = Path.Combine(instanceDir, "rate-limits.json");
        await File.WriteAllTextAsync(versionedPath, VersionedTee(Live, factory.LiveDirectory, 69, 0), Token);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        string temp = versionedPath + ".tmp";
        await File.WriteAllTextAsync(temp, VersionedTee(Live, factory.LiveDirectory, 70, 1), Token);
        File.Move(temp, versionedPath, overwrite: true);
        await next.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        Directory.Exists(Path.Combine(factory.LiveDirectory, "rate-limits")).ShouldBeFalse();
        Directory.Exists(Path.Combine(factory.LiveDirectory, "statusline")).ShouldBeFalse();

        UsageSnapshot seen = state.ObservedFor(email).ShouldNotBeNull();
        seen.Source.ShouldBe(QuotaSource.StatuslineSnapshot);
        seen.Limits[0].Percent.ShouldBe(70);
        AppEvent[] updates = [.. bus.Recent().Where(static evt => evt.Type == AppEventTypes.QuotaUpdated)];
        updates.Length.ShouldBe(2);
        updates[1].Payload["account"]!.GetValue<string>().ShouldBe(Live);
        updates[1].Payload["source"]!.GetValue<string>().ShouldBe("statusline");
        factory.Outbound.Requests.ShouldBeEmpty();
        factory.LiveUsage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task FollowerStatuslinePusherDeliversObservationToLeaderAndHonorsCarryover()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateAnonymousClient();
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();
        DashboardState dashboardState = factory.Services.GetRequiredService<DashboardState>();
        AccountEmail email = RefreshHarness.Email(Live);

        StatuslineSnapshot initial = new(
            CapturedAt(0), "sess-1", email,
            FiveHourPercent: 85, FiveHourResetsAt: DateTimeOffset.FromUnixTimeSeconds(1788800400),
            SevenDayPercent: 95, SevenDayResetsAt: DateTimeOffset.FromUnixTimeSeconds(1789315200));
        dashboardState.Publish(current => current.WithSidePreSwitchWindows(Core.Fleet.SideName.Wsl, PreSwitchWindows.From(initial)));

        FollowerStatuslinePusher pusher = new(
            () => client,
            () => (client.BaseAddress!.ToString(), factory.Services.GetRequiredService<InstanceLock>().Token),
            Core.Fleet.SideName.Wsl,
            NullLogger<FollowerStatuslinePusher>.Instance);

        await pusher.PushAsync(initial, Token);
        state.ObservedFor(email).ShouldBeNull();

        StatuslineSnapshot fresh = initial with
        {
            CapturedAt = CapturedAt(5),
            FiveHourPercent = 96,
            FiveHourResetsAt = DateTimeOffset.FromUnixTimeSeconds(1788900400),
        };
        await pusher.PushAsync(fresh, Token);

        UsageSnapshot observed = state.ObservedFor(email).ShouldNotBeNull();
        observed.Source.ShouldBe(QuotaSource.StatuslineSnapshot);
        observed.Limits[0].Percent.ShouldBe(96);
    }

    [Fact]
    public async Task OnlyAdvancingWindowsPublishButHeartbeatKeepsObservationFresh()
    {
        using RefreshHarness harness = new();
        using AppEventBus bus = new(harness.Clock, NullLogger<AppEventBus>.Instance, static () => null);
        harness.State.AttachEventBus(bus);
        string path = Path.Combine(harness.LiveDirectory, "rate-limits.json");
        bool carryover = true;
        using RateLimitsTeeWatcher watcher = new(
            new RateLimitsTeeFileReader(path), harness.State,
            _ => carryover, NullLogger<RateLimitsTeeWatcher>.Instance);
        async Task WriteAsync(string contents)
        {
            await File.WriteAllTextAsync(path, contents, Token);
            await watcher.ObserveAsync(Token);
        }

        await WriteAsync(Tee(Live, 90, 0));
        carryover = false;
        await WriteAsync("{");
        await WriteAsync(Tee(null, 90, 0));
        bus.Recent().ShouldBeEmpty();

        AccountEmail email = RefreshHarness.Email(Live);
        await harness.WriteLiveIdentityAsync(Live, Token);
        await WriteAsync(Tee(null, 90, 0));
        harness.State.ObservedFor(email).ShouldBeNull();
        bus.Recent().ShouldBeEmpty();

        await WriteAsync(Tee(Live, 90, 0));
        await WriteAsync(Tee(Live, 90, 1));
        await WriteAsync(Tee(Live, 99, 0));
        await WriteAsync(Tee(null, 99, 2));
        harness.State.ObservedFor(email)!.CapturedAt.ShouldBe(CapturedAt(1));
        bus.Recent().Count.ShouldBe(1);

        await WriteAsync(Tee(Live, 91, 2));
        await WriteAsync(Tee(Live, 4, 3, 1788900400));
        bus.Recent().Count.ShouldBe(3);
        harness.State.ObservedFor(email)!.Limits[0].Percent.ShouldBe(4);
    }

    [Fact]
    public async Task UnusableTeeDirectoryDoesNotStopHostStartup()
    {
        using RefreshHarness harness = new();
        string blocked = Path.Combine(harness.LiveDirectory, "blocked");
        await File.WriteAllTextAsync(blocked, "file", Token);
        using RateLimitsTeeWatcher watcher = new(
            new RateLimitsTeeFileReader(Path.Combine(blocked, "rate-limits.json")),
            harness.State,
            static _ => false, NullLogger<RateLimitsTeeWatcher>.Instance);

        await watcher.StartAsync(Token);
        await watcher.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), Token);
        watcher.ExecuteTask.IsCompletedSuccessfully.ShouldBeTrue();
        await watcher.StopAsync(Token);
    }

    private static DateTimeOffset CapturedAt(int seconds) => new DateTimeOffset(2026, 9, 7, 15, 33, 52, TimeSpan.Zero).AddSeconds(seconds);

    private static string Tee(string? email, double percent, int seconds, long reset = 1788800400)
    {
        JsonObject tee = JsonNode.Parse(RateLimitsTeeFileReaderTests.Tee(email, reset))!.AsObject();
        tee["captured_at"] = CapturedAt(seconds);
        tee["rate_limits"]!["five_hour"]!["used_percentage"] = percent;
        return tee.ToJsonString();
    }

    private static string VersionedTee(string email, string configDirectory, double percent, int seconds, long reset = 1788800400)
    {
        JsonObject tee = JsonNode.Parse(Tee(email, percent, seconds, reset))!.AsObject();
        tee["schema_version"] = 1;
        tee["config_directory"] = configDirectory;
        return tee.ToJsonString();
    }
}
