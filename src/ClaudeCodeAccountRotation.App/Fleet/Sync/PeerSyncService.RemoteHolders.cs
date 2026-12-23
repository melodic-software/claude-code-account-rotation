using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed partial class PeerSyncService
{
    private async Task<DateTimeOffset?> CaptureRemoteHolderObservationBoundAsync(
        MachineId machine,
        CancellationToken cancellationToken)
    {
        RemoteSwitchJournal remoteJournal = _localSources.RemoteJournal
            ?? new RemoteSwitchJournal(_localSources.SwitchOptions.AppDataDirectory);
        try
        {
            return await HasOpenRemoteSwitchForAsync(remoteJournal, machine, cancellationToken)
                ? null
                : _clock.GetUtcNow();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            LogRemoteJournalUnreadableForObservationBound(machine.Value, exception);
            return null;
        }
    }

    /// <summary>
    /// Drops stale remote-machine <c>holder.json</c> records whenever fresh
    /// online telemetry collected after the holder was written proves that
    /// remote side is now live on a different account (or holding nothing).
    /// Never touches a slot with credentials, transit files, a running login,
    /// or an open remote hand-off journal.
    /// </summary>
    private async Task ReconcileRemoteHoldersAsync(
        PeerTelemetrySnapshot snapshot,
        DateTimeOffset observedNotBefore,
        CancellationToken cancellationToken)
    {
        if (!snapshot.Online || snapshot.Sides.Count == 0)
        {
            return;
        }

        string profilesRoot = _localSources.SwitchOptions.ProfilesRoot;
        if (string.IsNullOrWhiteSpace(profilesRoot) || !Directory.Exists(profilesRoot))
        {
            return;
        }

        RemoteSwitchJournal remoteJournal = _localSources.RemoteJournal
            ?? new RemoteSwitchJournal(_localSources.SwitchOptions.AppDataDirectory);
        if (await HasOpenRemoteSwitchForAsync(remoteJournal, snapshot.MachineId, cancellationToken))
        {
            return;
        }

        using IDisposable? permit = _localSources.Gate is null
            ? null
            : await _localSources.Gate.TryAcquireAsync(TimeSpan.Zero, cancellationToken);
        if (_localSources.Gate is not null && permit is null)
        {
            return;
        }

        if (await HasOpenRemoteSwitchForAsync(remoteJournal, snapshot.MachineId, cancellationToken))
        {
            return;
        }

        await DropStaleRemoteHoldersLockedAsync(profilesRoot, snapshot, observedNotBefore, cancellationToken);
    }

    private static async Task<bool> HasOpenRemoteSwitchForAsync(
        RemoteSwitchJournal journal,
        MachineId machine,
        CancellationToken cancellationToken) =>
        await journal.ReadOpenAsync(cancellationToken) is RemoteSwitchJournalEntry open
        && open.Target.Machine == machine;

    private async Task DropStaleRemoteHoldersLockedAsync(
        string profilesRoot,
        PeerTelemetrySnapshot snapshot,
        DateTimeOffset observedNotBefore,
        CancellationToken cancellationToken)
    {
        foreach (string accountFolder in Directory.EnumerateDirectories(profilesRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(accountFolder));
            if (folderName.StartsWith('.') || DirectoryLinks.ItselfALink(accountFolder))
            {
                continue;
            }

            Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(folderName);
            if (parsedEmail.IsFailure)
            {
                continue;
            }

            await DropStaleRemoteHoldersInAccountAsync(accountFolder, parsedEmail.Value, snapshot, observedNotBefore, cancellationToken);
        }
    }

    private async Task DropStaleRemoteHoldersInAccountAsync(
        string accountFolder,
        AccountEmail email,
        PeerTelemetrySnapshot snapshot,
        DateTimeOffset observedNotBefore,
        CancellationToken cancellationToken)
    {
        foreach (SessionFamilyId familyId in SessionFamilyStore.ListFamilyIds(accountFolder))
        {
            string slotPath = SessionFamilyStore.SlotPathFor(accountFolder, familyId);
            HolderRecord? record = await FindDroppableRemoteHolderAsync(slotPath, email, snapshot, observedNotBefore, cancellationToken);
            if (record is null)
            {
                continue;
            }

            await HolderRecordFile.DeleteAsync(slotPath, CancellationToken.None);
            if (!familyId.IsDefault && Directory.Exists(slotPath) && !Directory.EnumerateFileSystemEntries(slotPath).Any())
            {
                _ = _localSources.SessionFamilies.DeleteIdleFamily(accountFolder, familyId);
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                PeerSideTelemetry? reportedSide = FindReportedSide(snapshot, record.Side);
                string sanitizedLive = SanitizeRemoteAccountForLog(reportedSide?.LiveAccount);
                LogRemoteHolderDropped(
                    email.Value,
                    familyId.Value,
                    snapshot.MachineId.Value,
                    record.Side.Value,
                    sanitizedLive);
            }
        }
    }

    private async Task<HolderRecord?> FindDroppableRemoteHolderAsync(
        string slotPath,
        AccountEmail email,
        PeerTelemetrySnapshot snapshot,
        DateTimeOffset observedNotBefore,
        CancellationToken cancellationToken)
    {
        if (File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName))
            || _localSources.SessionFamilies.HasTransitFile(slotPath)
            || _localSources.Logins.IsRunningAgainst(slotPath))
        {
            return null;
        }

        HolderRecord? record = await HolderRecordFile.ReadAsync(slotPath, cancellationToken);
        if (record is null || record.Machine != snapshot.MachineId || record.Since >= observedNotBefore)
        {
            return null;
        }

        PeerSideTelemetry? side = FindReportedSide(snapshot, record.Side);
        if (side is not { Online: true })
        {
            return null;
        }

        return string.Equals(side.LiveAccount, email.Value, StringComparison.OrdinalIgnoreCase)
            ? null
            : record;
    }

    private static PeerSideTelemetry? FindReportedSide(PeerTelemetrySnapshot snapshot, SideName side) =>
        snapshot.Sides.FirstOrDefault(item => string.Equals(item.Side, side.Value, StringComparison.OrdinalIgnoreCase));

    private static string SanitizeRemoteAccountForLog(string? liveAccount) =>
        string.IsNullOrWhiteSpace(liveAccount)
            ? "(none)"
            : AccountEmail.Parse(liveAccount).Match(static parsed => parsed.Value, static _ => "(unrecognized)");

    [LoggerMessage(Level = LogLevel.Information, Message = "Dropped stale remote holder record for {Account} ({Family}) previously held by {Machine}/{Side}; remote side now reports {RemoteLive}")]
    private partial void LogRemoteHolderDropped(string account, string family, string machine, string side, string remoteLive);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped remote-holder reconciliation for {Machine} because remote-switch-journal.json could not be read")]
    private partial void LogRemoteJournalUnreadableForObservationBound(string machine, Exception exception);
}
