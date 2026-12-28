using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Configuration;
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
    public async Task LeaderObservesInitialFileAndAtomicReplacementWithoutDashboardPolling()
    {
        await using AppFactory factory = new();
        await factory.MakeLiveAsync(Live, Token);
        string path = ConfigurationDefaults.TeePathFor(factory.LiveDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, RateLimitsTeeFileReaderTests.Tee(Live), Token);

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
        if (state.ObservedFor(email) is null)
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        }

        string alternate = Path.Combine(factory.LiveDirectory, "statusline", "rate-limits.json");
        string temp = alternate + ".tmp";
        await File.WriteAllTextAsync(temp, Tee(Live, 70, 1), Token);
        File.Move(temp, alternate);
        await next.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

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
}
