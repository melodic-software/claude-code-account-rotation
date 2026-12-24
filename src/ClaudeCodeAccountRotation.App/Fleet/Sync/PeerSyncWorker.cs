using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal delegate Task PeerSyncDelay(TimeSpan interval, CancellationToken cancellationToken);

internal sealed partial class PeerSyncWorker(
    PeerSyncService syncService,
    PeerSyncTrigger trigger,
    FleetRuntimeConfig runtimeConfig,
    PeerSyncDelay delay,
    ILogger<PeerSyncWorker> logger,
    ParkedFamilyHandoffService? handoffService = null) : BackgroundService
{
    public static readonly TimeSpan Cadence = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DebounceWindow = TimeSpan.FromMilliseconds(250);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            bool triggeredByMutation = await WaitForNextTickOrMutationAsync(stoppingToken);
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            if (triggeredByMutation && !await SettleMutationsAsync(stoppingToken))
            {
                return;
            }

            if (runtimeConfig.SyncPaused)
            {
                continue;
            }

            try
            {
                _ = await syncService.SyncAllActivePeersAsync(stoppingToken);
                if (handoffService is not null)
                {
                    _ = await handoffService.ReconcileAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Offline peers or transient I/O faults must never crash the background worker.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogWorkerPassFailed(logger, exception);
            }
        }
    }

    private async Task<bool> SettleMutationsAsync(CancellationToken stoppingToken)
    {
        try
        {
            await delay(DebounceWindow, stoppingToken);
            _ = trigger.DrainPending();
            return true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task<bool> WaitForNextTickOrMutationAsync(CancellationToken stoppingToken)
    {
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task cadenceTask = delay(Cadence, waitCts.Token);
        Task signalTask = trigger.WaitForSignalAsync(waitCts.Token).AsTask();
        Task winner = await Task.WhenAny(cadenceTask, signalTask);
        await waitCts.CancelAsync();
        try
        {
            await Task.WhenAll(cadenceTask, signalTask);
        }
        catch (OperationCanceledException exception)
        {
            _ = exception;
        }

        return ReferenceEquals(winner, signalTask);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background peer sync cycle failed unexpectedly")]
    private static partial void LogWorkerPassFailed(ILogger logger, Exception exception);
}
