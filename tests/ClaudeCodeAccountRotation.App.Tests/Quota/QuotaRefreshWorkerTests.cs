using ClaudeCodeAccountRotation.App.Quota;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

/// <summary>
/// The hosted worker that runs passes off the request thread, and the one thing
/// it owes a caller besides running them: an honest answer about whether a pass
/// will actually run.
/// </summary>
public sealed class QuotaRefreshWorkerTests
{
    [Fact]
    public async Task ARefreshRequestedAfterShutdownIsRefused()
    {
        using RefreshHarness harness = new();
        using QuotaRefreshWorker worker = new(harness.Engine, harness.State, NullLogger<QuotaRefreshWorker>.Instance);

        await worker.StopAsync(TestContext.Current.CancellationToken);

        worker.TryStart(RefreshRequest.All).ShouldBeFalse();
        harness.State.InProgress.ShouldBeFalse();
    }

    [Fact]
    public async Task ALosingStartDoesNotEraseAYieldTheClaimedPassOwes()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, TestContext.Current.CancellationToken);
        using QuotaRefreshWorker worker = new(harness.Engine, harness.State, NullLogger<QuotaRefreshWorker>.Instance);
        worker.TryStart(RefreshRequest.All).ShouldBeTrue();
        Task yielded = worker.YieldAsync(TestContext.Current.CancellationToken);

        worker.TryStart(RefreshRequest.All).ShouldBeFalse();
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await yielded;

        harness.Usage.Calls.ShouldBe(0);
        await worker.StopAsync(TestContext.Current.CancellationToken);
    }
}
