using System.Security.Cryptography;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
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
    QuotaState Quota,
    PeerTelemetryCache PeerTelemetry,
    ParkedFamilyHandoffService? ParkedFamilyHandoff = null);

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
    private const string LegacyReserveSideName = "reserve";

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

        await ReconcileUntrackedReceiptHoldersAsync(cancellationToken);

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
        await ReconcileLegacyTravelReserveAsync(cancellationToken);
        await ReconcileOrphanedLoginStagingAsync(cancellationToken);
        await RestoreStrandedPairsAsync(cancellationToken);
        await LoadCachedUsageAsync(cancellationToken);
        await LoadPeerTelemetryCacheAsync(cancellationToken);
        await ReconcileParkedFamilyHandoffsAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task ReconcileUntrackedReceiptHoldersAsync(CancellationToken cancellationToken)
    {
        try
        {
            _ = await coordinators.PeerImportHandler.ReconcileUntrackedReceiptHoldersAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Best-effort startup backfill must never abort host startup.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogPeerReconcileFailed(exception.GetType().Name);
        }
    }

    /// <summary>
    /// Cleans up any legacy <c>reserve-lease.json</c> files, <c>side: "reserve"</c>
    /// <c>holder.json</c> locks, and stranded reserve transit pairs left over from
    /// pre-P2P travel-reserve builds so no account is ever stranded on upgrade.
    /// </summary>
    private async Task ReconcileLegacyTravelReserveAsync(CancellationToken cancellationToken)
    {
        const string legacyReserveLeaseFileName = "reserve-lease.json";

        try
        {
            using IDisposable? permit = await services.Gate.TryAcquireAsync(services.Options.MutationGateTimeout, cancellationToken);
            if (permit is null)
            {
                LogLegacyReserveCleanupDeferred();
                return;
            }

            string profilesRoot = Path.GetFullPath(services.Options.ProfilesRoot);
            if (!Directory.Exists(profilesRoot))
            {
                return;
            }

            (int restoredTransit, HashSet<string> unacknowledgedCheckoutSlots) =
                await RestoreLegacyReserveTransitFilesAsync(profilesRoot, cancellationToken);
            int cleanedMarkers = 0;

            foreach (string folder in Directory.EnumerateDirectories(profilesRoot))
            {
                string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
                if (name.StartsWith('.') || DirectoryLinks.ItselfALink(folder))
                {
                    continue;
                }

                string leasePath = Path.Combine(folder, legacyReserveLeaseFileName);
                if (File.Exists(leasePath))
                {
                    StagedImportCredentialPairStore.DeleteIfPresent(leasePath);
                    cleanedMarkers++;
                }

                foreach (SessionFamilyId familyId in SessionFamilyStore.ListFamilyIds(folder))
                {
                    string slotPath = SessionFamilyStore.SlotPathFor(folder, familyId);
                    string slotLeasePath = Path.Combine(slotPath, legacyReserveLeaseFileName);
                    if (!string.Equals(slotLeasePath, leasePath, StringComparison.Ordinal) && File.Exists(slotLeasePath))
                    {
                        StagedImportCredentialPairStore.DeleteIfPresent(slotLeasePath);
                        cleanedMarkers++;
                    }

                    if (unacknowledgedCheckoutSlots.Contains(Path.GetFullPath(slotPath)))
                    {
                        continue;
                    }

                    HolderRecord? holder = await HolderRecordFile.ReadAsync(slotPath, cancellationToken);
                    if (holder is not null && string.Equals(holder.Side.Value, LegacyReserveSideName, StringComparison.OrdinalIgnoreCase))
                    {
                        await HolderRecordFile.DeleteAsync(slotPath, CancellationToken.None);
                        cleanedMarkers++;
                    }
                }
            }

            if (restoredTransit > 0 || cleanedMarkers > 0)
            {
                LogLegacyReserveCleaned(cleanedMarkers, restoredTransit);
            }
        }
#pragma warning disable CA1031 // The app must start whatever a leftover reserve file holds; the failure is logged.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogLegacyReserveCleanupFailed(exception.GetType().Name);
            LogLegacyReserveCleanupFailedDetail(exception);
        }
    }

    private async Task<(int Restored, HashSet<string> UnacknowledgedCheckoutSlots)> RestoreLegacyReserveTransitFilesAsync(
        string profilesRoot,
        CancellationToken cancellationToken)
    {
        StringComparer pathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        HashSet<string> unacknowledgedSlots = new(pathComparer);

        string transitRoot = Path.Combine(profilesRoot, FileSystemCredentialPairStore.TransitDirectoryName);
        if (!Directory.Exists(transitRoot) || DirectoryLinks.ItselfALink(transitRoot))
        {
            return (0, unacknowledgedSlots);
        }

        List<string> reserveDirs = [];
        IEnumerable<string> machineDirs = Directory.EnumerateDirectories(transitRoot).Where(static dir => !DirectoryLinks.ItselfALink(dir));
        foreach (string parent in machineDirs.Prepend(transitRoot))
        {
            string reserveDir = Path.Combine(parent, LegacyReserveSideName);
            if (Directory.Exists(reserveDir) && !DirectoryLinks.ItselfALink(reserveDir))
            {
                reserveDirs.Add(reserveDir);
            }
        }

        Dictionary<string, (AccountEmail Email, List<(string Path, bool IsExport)> Files)> bySlot = new(pathComparer);
        foreach (string reserveDir in reserveDirs)
        {
            foreach (string transitFile in Directory.EnumerateFiles(reserveDir))
            {
                string fileName = Path.GetFileName(transitFile);
                if (!SessionFamilyStore.TryResolveMailboxSlot(profilesRoot, fileName, out string slotFolder, out AccountEmail email, out bool isExport))
                {
                    continue;
                }

                string normalizedSlot = Path.GetFullPath(slotFolder);
                if (!bySlot.TryGetValue(normalizedSlot, out (AccountEmail Email, List<(string Path, bool IsExport)> Files) bucket))
                {
                    bucket = (email, []);
                    bySlot[normalizedSlot] = bucket;
                }

                bucket.Files.Add((transitFile, isExport));
            }
        }

        int restored = 0;
        foreach ((string slotFolder, (AccountEmail email, List<(string Path, bool IsExport)> files)) in bySlot)
        {
            if (DirectoryLinks.ItselfALink(slotFolder))
            {
                continue;
            }

            string slotPairPath = Path.Combine(slotFolder, FileSystemCredentialPairStore.FileName);
            if (File.Exists(slotPairPath))
            {
                continue;
            }

            HolderRecord? holder = await HolderRecordFile.ReadAsync(slotFolder, cancellationToken);
            bool hasReserveHolder = holder is not null
                && string.Equals(holder.Side.Value, LegacyReserveSideName, StringComparison.OrdinalIgnoreCase);

            List<string> exports = [.. files.Where(static item => item.IsExport).Select(static item => item.Path)];
            List<string> claims = [.. files.Where(static item => !item.IsExport).Select(static item => item.Path)];

            string? chosenPath = await FindFirstValidTransitFileAsync(exports, cancellationToken);

            if (chosenPath is null && claims.Count > 0)
            {
                if (hasReserveHolder)
                {
                    unacknowledgedSlots.Add(slotFolder);
                    LogLegacyReserveUnacknowledgedCheckout(email.Value);
                    continue;
                }

                chosenPath = await FindFirstValidTransitFileAsync(claims, cancellationToken);
            }

            if (chosenPath is null)
            {
                continue;
            }

            Directory.CreateDirectory(slotFolder);
            if (DirectoryLinks.ItselfALink(slotFolder))
            {
                continue;
            }

            File.Move(chosenPath, slotPairPath);
            restored++;

            foreach ((string otherPath, _) in files.Where(item => !pathComparer.Equals(item.Path, chosenPath)))
            {
                await QuarantineLegacyReserveTransitFileAsync(profilesRoot, otherPath, slotFolder, cancellationToken);
            }
        }

        return (restored, unacknowledgedSlots);
    }

    private static async Task<string?> FindFirstValidTransitFileAsync(
        List<string> candidates,
        CancellationToken cancellationToken)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            if (await StagedImportCredentialPairStore.ReadFreshAsync(candidates[i], cancellationToken) is not null)
            {
                return candidates[i];
            }
        }

        return null;
    }

    private async Task QuarantineLegacyReserveTransitFileAsync(
        string profilesRoot,
        string sourcePath,
        string slotFolder,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(sourcePath))
        {
            return;
        }

        string slotKey = SessionFamilyStore.SlotKey(profilesRoot, slotFolder);
        CredentialPair? parsed = await StagedImportCredentialPairStore.ReadFreshAsync(sourcePath, cancellationToken);
        string quarantineDir = parsed is null
            ? Path.Combine(services.Options.SupersededQuarantineDirectory, slotKey, "legacy-reserve")
            : Path.Combine(services.Options.SupersededQuarantineDirectory, slotKey, parsed.Fingerprint.Sha256Hex[..12]);
        string destination = Path.Combine(
            quarantineDir,
            parsed is null ? Path.GetFileName(sourcePath) : FileSystemCredentialPairStore.FileName);

        if (File.Exists(destination))
        {
            StagedImportCredentialPairStore.DeleteIfPresent(sourcePath);
            return;
        }

        Directory.CreateDirectory(quarantineDir);
        if (SameVolume.MoveByRename(sourcePath, destination, rename: null) == 0)
        {
            return;
        }

        byte[] content = await SharedFileReader.ReadAllBytesAsync(sourcePath, cancellationToken);
        try
        {
            AtomicBytesFile.WriteOwnerOnly(destination, content);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }

        StagedImportCredentialPairStore.DeleteIfPresent(sourcePath);
    }

    /// <summary>
    /// Sweeps any orphaned directories left under <c>profiles/.login-staging/</c>
    /// by a crashed secondary login, moving credential-bearing ones into the
    /// non-blocking superseded quarantine directory so no refresh token leaks in
    /// staging or gets silently dropped.
    /// </summary>
    private async Task ReconcileOrphanedLoginStagingAsync(CancellationToken cancellationToken)
    {
        try
        {
            using IDisposable? permit = await services.Gate.TryAcquireAsync(services.Options.MutationGateTimeout, cancellationToken);
            if (permit is null)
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
#pragma warning disable CA1031 // The app must start whatever a crashed login left behind; the failure is logged.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogStagingSweepFailed(exception.GetType().Name);
            LogStagingSweepFailedDetail(exception);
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
        try
        {
            using IDisposable? permit = await services.Gate.TryAcquireAsync(services.Options.MutationGateTimeout, cancellationToken);
            if (permit is null)
            {
                LogRecoveryDeferred();
                return;
            }

            await services.Recovery.RestoreAllAsync(cancellationToken);
        }
#pragma warning disable CA1031 // The app must start to show the page that explains a stranded pair; the failure is logged.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogRestoreSweepFailed(exception.GetType().Name);
            LogRestoreSweepFailedDetail(exception);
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
#pragma warning disable CA1031 // The app must start without its cached usage figures; the failure is logged.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogCacheLoadFailed(exception.GetType().Name);
            LogCacheLoadFailedDetail(exception);
        }
    }

    private async Task LoadPeerTelemetryCacheAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<PeerTelemetrySnapshot> loaded = await services.PeerTelemetry.LoadAsync(cancellationToken);
            if (loaded.Count > 0)
            {
                LogPeerTelemetryLoaded(loaded.Count);
            }
        }
#pragma warning disable CA1031 // The app must start without its cached peer telemetry; the failure is logged.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogPeerTelemetryLoadFailed(exception.GetType().Name);
            LogPeerTelemetryLoadFailedDetail(exception);
        }
    }

    private async Task ReconcileParkedFamilyHandoffsAsync(CancellationToken cancellationToken)
    {
        if (services.ParkedFamilyHandoff is null)
        {
            return;
        }

        try
        {
            (int reclaimed, int acksReplayed) = await services.ParkedFamilyHandoff.ReconcileAsync(cancellationToken);
            if (reclaimed > 0 || acksReplayed > 0)
            {
                LogParkedHandoffsReconciled(reclaimed, acksReplayed);
            }
        }
#pragma warning disable CA1031 // Startup handoff cleanup must never block host startup.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogPeerReconcileFailed(exception.GetType().Name);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "legacy travel-reserve cleanup did not run: another credential mutation holds the gate")]
    private partial void LogLegacyReserveCleanupDeferred();

    [LoggerMessage(Level = LogLevel.Warning, Message = "skipped restoring claimed legacy travel-reserve transit file for {Account} because a reserve holder record still exists; reconcile manually")]
    private partial void LogLegacyReserveUnacknowledgedCheckout(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "cleaned {MarkerCount} legacy travel-reserve marker(s) and restored {RestoredCount} stranded reserve transit pair(s)")]
    private partial void LogLegacyReserveCleaned(int markerCount, int restoredCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "legacy travel-reserve cleanup could not run ({Failure})")]
    private partial void LogLegacyReserveCleanupFailed(string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "legacy travel-reserve cleanup could not run")]
    private partial void LogLegacyReserveCleanupFailedDetail(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "loaded cached telemetry for {PeerCount} remote peer(s)")]
    private partial void LogPeerTelemetryLoaded(int peerCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cached remote peer telemetry could not be loaded ({Failure})")]
    private partial void LogPeerTelemetryLoadFailed(string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "cached remote peer telemetry could not be loaded")]
    private partial void LogPeerTelemetryLoadFailedDetail(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "reconciled parked-family handoffs at start: reclaimed {ReclaimedCount}, acks replayed {AcksReplayedCount}")]
    private partial void LogParkedHandoffsReconciled(int reclaimedCount, int acksReplayedCount);
}
