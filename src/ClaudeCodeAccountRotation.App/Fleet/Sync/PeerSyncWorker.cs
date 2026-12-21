using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

/// <summary>Waits one interval or debounce window in <see cref="PeerSyncWorker"/>.</summary>
internal delegate Task PeerSyncDelay(TimeSpan interval, CancellationToken cancellationToken);

/// <summary>
/// Background peer-sync loop running on a 15-second cadence plus immediate
/// debounced pushes after local roster, usage, or switch mutations.
/// </summary>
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

            if (triggeredByMutation)
            {
                try
                {
                    await delay(DebounceWindow, stoppingToken);
                    _ = trigger.DrainPending();
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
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

    private async Task<bool> WaitForNextTickOrMutationAsync(CancellationToken stoppingToken)
    {
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task cadenceTask = delay(Cadence, waitCts.Token);
        Task signalTask = trigger.WaitForSignalAsync(waitCts.Token).AsTask();
        try
        {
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
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Background peer sync cycle failed unexpectedly")]
    private static partial void LogWorkerPassFailed(ILogger logger, Exception exception);
}
