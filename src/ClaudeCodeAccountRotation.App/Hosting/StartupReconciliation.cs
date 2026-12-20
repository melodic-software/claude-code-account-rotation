using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal sealed record StartupReconciliationCoordinators(
    LiveDirectorySwitch Executor,
    WslSwitch Coordinator,
    RemotePeerSwitch RemoteCoordinator,
    PeerV2ImportHandler PeerImportHandler);

internal sealed record StartupReconciliationServices(
    SessionFamilyStore SessionFamilies,
    RecoveryFiles Recovery,
    CredentialMutationGate Gate,
    SwitchOptions Options,
    UsageSnapshotCache Cache,
    QuotaState Quota);

/// <summary>
/// Runs the switch executor's reconciliation once at startup, before the
/// first request, and keeps its report for the page's banner. It also puts the
/// last pass's numbers back on the cards, so a restart to install a build does
/// not cost the rate window a second set of reads.
/// </summary>
internal sealed partial class StartupReconciliation(
    StartupReconciliationCoordinators coordinators,
    StartupReconciliationServices services,
    DashboardState state,
    TimeProvider timeProvider,
    ILogger<StartupReconciliation> logger) : IHostedService
{
    private readonly ILogger<StartupReconciliation> _logger = logger;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ReconciliationReport? report = null;
        try
        {
            report = await coordinators.Executor.ReconcileAsync(cancellationToken);
            LogReconciled(report.JournalOutcome, report.Quarantined.Count, report.SwitchingBlocked);
        }
        catch (TimeoutException)
        {
            LogReconcileSkipped();
        }

        WslReconciliation handOff = await coordinators.Coordinator.ReconcileAsync(cancellationToken);
        LogHandOffReconciled(handOff.Outcome);

        coordinators.PeerImportHandler.DiscardOrphanedRelayFiles();

        try
        {
            Result<string, string> pendingPatch = await coordinators.PeerImportHandler.RecoverPendingPatchAsync(cancellationToken);
            LogPeerPendingPatchReconciled(pendingPatch.IsSuccess ? pendingPatch.Value : pendingPatch.Error);
        }
        catch (Exception exception) when (exception is TimeoutException or IOException or JsonException)
        {
            LogPeerReconcileFailed(exception.GetType().Name);
        }

        try
        {
            RemoteSwitchReconciliation remoteHandOff = await coordinators.RemoteCoordinator.ReconcileAsync(cancellationToken);
            LogRemoteHandOffReconciled(remoteHandOff.Outcome);
        }
        catch (TimeoutException)
        {
            LogReconcileSkipped();
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            LogPeerReconcileFailed(exception.GetType().Name);
        }

        state.Publish(current => current with
        {
            LastReconciliation = report ?? current.LastReconciliation,
            HandOffBanner = handOff.Decided ? handOff.Banner : current.HandOffBanner,
        });
        await ReconcileOrphanedLoginStagingAsync(cancellationToken);
        await RestoreStrandedPairsAsync(cancellationToken);
        await LoadCachedUsageAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Sweeps any orphaned directories left under <c>profiles/.login-staging/</c>
    /// by a crashed secondary login, moving credential-bearing ones into the
    /// non-blocking superseded quarantine directory so no refresh token leaks in
    /// staging or gets silently dropped.
    /// </summary>
    private async Task ReconcileOrphanedLoginStagingAsync(CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await services.Gate.AcquireAsync(services.Options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                LogStagingSweepDeferred();
                return;
            }

            (int swept, int quarantined) = await services.SessionFamilies.ReconcileOrphanedStagingAsync(
                services.Options.SupersededQuarantineDirectory,
                timeProvider.GetUtcNow(),
                cancellationToken);
            if (swept > 0)
            {
                LogStagingSwept(swept, quarantined);
            }
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogStagingSweepFailed(exception.GetType().Name);
            LogStagingSweepFailedDetail(exception);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    /// <summary>
    /// Puts back any credential pair a refresh rotated and could not write, now
    /// that nothing else is running. The sweep writes a parked pair after it has
    /// compared fingerprints, so it takes the same mutation gate as a switch. A
    /// busy gate is logged and the file stays where it is: applying it beside
    /// the holder could recreate a pair that holder just moved, or overwrite a
    /// login it just wrote. Every file is already attempted inside its own
    /// catch; this outer guard covers everything else, because a tool that
    /// refuses to start over a recovery file would leave the operator with no way
    /// to reach the very page that explains it.
    /// </summary>
    private async Task RestoreStrandedPairsAsync(CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await services.Gate.AcquireAsync(services.Options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                LogRecoveryDeferred();
                return;
            }

            await services.Recovery.RestoreAllAsync(cancellationToken);
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogRestoreSweepFailed(exception.GetType().Name);
            LogRestoreSweepFailedDetail(exception);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    /// <summary>
    /// Seeds the cards with the numbers the last run read. Nothing here is
    /// allowed to matter: the cache's own read is tolerant of every file it might
    /// find, and this guard covers the rest, because a tool that will not start
    /// over a cache of percentages would be worse than one showing "unknown".
    /// </summary>
    private async Task LoadCachedUsageAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<UsageSnapshot> cached = await services.Cache.LoadAsync(cancellationToken);
            foreach (UsageSnapshot snapshot in cached)
            {
                services.Quota.RecordSnapshot(snapshot);
            }

            LogCacheLoaded(cached.Count);
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogCacheLoadFailed(exception.GetType().Name);
            LogCacheLoadFailedDetail(exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "startup reconciliation: {JournalOutcome}; quarantined {QuarantinedCount}; switching blocked: {Blocked}")]
    private partial void LogReconciled(string journalOutcome, int quarantinedCount, bool blocked);

    [LoggerMessage(Level = LogLevel.Warning, Message = "startup reconciliation did not run: another credential mutation holds the gate")]
    private partial void LogReconcileSkipped();

    [LoggerMessage(Level = LogLevel.Information, Message = "hand-off reconciliation at start: {Outcome}")]
    private partial void LogHandOffReconciled(string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "remote hand-off reconciliation at start: {Outcome}")]
    private partial void LogRemoteHandOffReconciled(string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "peer pending patch reconciliation at start: {Outcome}")]
    private partial void LogPeerPendingPatchReconciled(string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "peer startup reconciliation could not run ({Failure})")]
    private partial void LogPeerReconcileFailed(string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "startup recovery did not run: another credential mutation holds the gate")]
    private partial void LogRecoveryDeferred();

    [LoggerMessage(Level = LogLevel.Warning, Message = "the recovery sweep could not run ({Failure})")]
    private partial void LogRestoreSweepFailed(string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the recovery sweep could not run")]
    private partial void LogRestoreSweepFailedDetail(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "loaded cached usage for {AccountCount} account(s)")]
    private partial void LogCacheLoaded(int accountCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the cached usage could not be loaded ({Failure})")]
    private partial void LogCacheLoadFailed(string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the cached usage could not be loaded")]
    private partial void LogCacheLoadFailedDetail(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "login staging sweep did not run: another credential mutation holds the gate")]
    private partial void LogStagingSweepDeferred();

    [LoggerMessage(Level = LogLevel.Information, Message = "swept {SweptCount} orphaned login staging folder(s) ({QuarantinedCount} credential file(s) moved to quarantine)")]
    private partial void LogStagingSwept(int sweptCount, int quarantinedCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the login staging sweep could not run ({Failure})")]
    private partial void LogStagingSweepFailed(string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the login staging sweep could not run")]
    private partial void LogStagingSweepFailedDetail(Exception exception);
}
