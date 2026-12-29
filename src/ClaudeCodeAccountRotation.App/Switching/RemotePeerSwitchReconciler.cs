using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed class RemotePeerSwitchReconciler(
    IPeerTransport transport,
    RemotePeerSwitchStorage storage,
    TimeProvider clock,
    Func<MachineId, CancellationToken, Task<Result<RemoteMachineStatus, string>>> readDashboardAsync)
{
    private static readonly SwitchRefusal[] _incomingSlotRefusalOrder =
    [
        SwitchRefusal.LoginInProgress,
        SwitchRefusal.TargetStrandedInRecovery,
        SwitchRefusal.TargetLoginExpired,
        SwitchRefusal.HeldByOtherSide,
    ];

    public string RemoteMailboxPath(TargetId target) =>
        Path.Combine(
            Path.GetFullPath(storage.Options.ProfilesRoot),
            FileSystemCredentialPairStore.TransitDirectoryName,
            target.Machine.Value,
            target.Side.Value);

    public string RemoteClaimedPath(TargetId target, string folderPath) =>
        Path.Combine(RemoteMailboxPath(target), FileSystemCredentialPairStore.ClaimedFileName(SessionFamilyStore.SlotKey(storage.Options.ProfilesRoot, folderPath)));

    public string RemoteExportPath(TargetId target, string folderPath) =>
        RemoteClaimedPath(target, folderPath) + FileSystemCredentialPairStore.IncomingSuffix;

    public async Task CompleteParkAsync(RemoteSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        using IDisposable permit = await storage.Gate.AcquireAsync(storage.Options.MutationGateTimeout, cancellationToken);

        StagedImportCredentialPairStore.DeleteIfPresent(RemoteClaimedPath(entry.Target, entry.Incoming.FolderPath));
        if (entry.Outgoing is RemoteSwitchSlotRef outgoing)
        {
            await CompleteOutgoingParkLockedAsync(entry.Target, outgoing, cancellationToken);
        }

        string mailbox = RemoteMailboxPath(entry.Target);
        DeleteDirectoryIfEmpty(mailbox);
        if (Path.GetDirectoryName(mailbox) is string machineDir)
        {
            DeleteDirectoryIfEmpty(machineDir);
        }

        await StampIncomingHolderCompletionLockedAsync(entry, cancellationToken);
        await storage.Journal.ClearAsync(cancellationToken);
    }

    public async Task UnclaimAsync(RemoteSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        using IDisposable permit = await storage.Gate.AcquireAsync(storage.Options.MutationGateTimeout, cancellationToken);
        string claimedPath = RemoteClaimedPath(entry.Target, entry.Incoming.FolderPath);
        string slotPairPath = Path.Combine(entry.Incoming.FolderPath, FileSystemCredentialPairStore.FileName);
        if (File.Exists(claimedPath) && !File.Exists(slotPairPath))
        {
            RenameOnSameVolume(claimedPath, slotPairPath);
        }

        if (entry.Outgoing is RemoteSwitchSlotRef outgoing)
        {
            StagedImportCredentialPairStore.DeleteIfPresent(RemoteExportPath(entry.Target, outgoing.FolderPath));
        }

        await HolderRecordFile.DeleteAsync(entry.Incoming.FolderPath, cancellationToken);
        await storage.Journal.ClearAsync(cancellationToken);
    }

    public Task<Result<PeerV2Protocol.PeerV2ImportStatusView, string>> QueryImportStatusAsync(
        TargetId target,
        AccountEmail email,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        string operation = "GET /api/peer/import-status?email="
            + Uri.EscapeDataString(email.Value)
            + "&side=" + Uri.EscapeDataString(target.Side.Value)
            + "&fingerprint=" + Uri.EscapeDataString(fingerprint.Sha256Hex);
        return SendJsonAsync<PeerV2Protocol.PeerV2ImportStatusView>(target, operation, body: null, cancellationToken);
    }

    public async Task SendAbortAsync(TargetId target, AccountEmail email, CancellationToken cancellationToken)
    {
        PeerV2Protocol.PeerV2CommitBody body = new() { Email = email.Value, TargetSide = target.Side.Value };
        _ = await SendJsonAsync<JsonObject>(target, "POST /api/peer/import/abort", body, cancellationToken);
    }

    public async Task<Result<TResponse, string>> SendJsonAsync<TResponse>(
        TargetId target,
        string operation,
        object? body,
        CancellationToken cancellationToken)
    {
        byte[] payload = body is null
            ? []
            : JsonSerializer.SerializeToUtf8Bytes(body, PeerV2Protocol.JsonOptions);
        Result<PeerTransportResponse, string> sent = await transport.SendAsync(
            new PeerTransportRequest(target, operation, payload, clock.GetUtcNow()),
            cancellationToken);
        if (sent.IsFailure)
        {
            return Result<TResponse, string>.Failure(sent.Error);
        }

        if (sent.Value.StatusCode is < 200 or >= 300)
        {
            return Result<TResponse, string>.Failure("peer returned HTTP " + sent.Value.StatusCode);
        }

        try
        {
            TResponse? parsed = JsonSerializer.Deserialize<TResponse>(sent.Value.Payload.Span, PeerV2Protocol.JsonOptions);
            return parsed is null
                ? Result<TResponse, string>.Failure("peer returned an empty response body")
                : Result<TResponse, string>.Success(parsed);
        }
        catch (JsonException exception)
        {
            return Result<TResponse, string>.Failure("peer returned invalid JSON: " + exception.Message);
        }
    }

    public async Task<RemoteSwitchReconciliation> ReconcileOrphansAsync(CancellationToken cancellationToken)
    {
        string transitRoot = Path.Combine(
            Path.GetFullPath(storage.Options.ProfilesRoot),
            FileSystemCredentialPairStore.TransitDirectoryName);
        if (!Directory.Exists(transitRoot))
        {
            return new RemoteSwitchReconciliation("no remote hand-off in flight", Resolved: true);
        }

        List<string> outcomes = [];
        bool allResolved = true;
        foreach (string machineDir in Directory.EnumerateDirectories(transitRoot))
        {
            Result<MachineId, string> machine = MachineId.Parse(Path.GetFileName(machineDir));
            if (machine.IsFailure)
            {
                continue;
            }

            (List<string> machineOutcomes, bool machineResolved) =
                await ReconcileOrphanMachineAsync(machine.Value, machineDir, cancellationToken);
            outcomes.AddRange(machineOutcomes);
            allResolved &= machineResolved;
        }

        return outcomes.Count == 0
            ? new RemoteSwitchReconciliation("no remote hand-off in flight", Resolved: true)
            : new RemoteSwitchReconciliation(string.Join("; ", outcomes), allResolved);
    }

    public async Task<Result<(string SlotPath, CredentialPair Pair), SwitchRefusal>> SelectIncomingSlotAsync(
        AccountEmail account,
        string accountFolder,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SessionFamilyId> familyIds = Directory.Exists(accountFolder)
            ? SessionFamilyStore.ListFamilyIds(accountFolder)
            : [SessionFamilyId.Default];
        SessionFamilySelector.SelectionContext context = new(storage.Pairs, storage.Recovery, storage.Logins, storage.Quota, now);
        HashSet<SwitchRefusal> refusals = [];
        foreach (SessionFamilyId familyId in familyIds)
        {
            string slotPath = SessionFamilyStore.SlotPathFor(accountFolder, familyId);
            Result<CredentialPair, SwitchRefusal> read = await ReadIncomingSlotAsync(account, slotPath, context, cancellationToken);
            if (read.IsSuccess)
            {
                return Result<(string SlotPath, CredentialPair Pair), SwitchRefusal>.Success((slotPath, read.Value));
            }

            refusals.Add(read.Error);
        }

        return Result<(string SlotPath, CredentialPair Pair), SwitchRefusal>.Failure(
            _incomingSlotRefusalOrder.FirstOrDefault(refusals.Contains, SwitchRefusal.TargetHasNoCredentials));
    }

    public async Task<string> ResolveOutgoingSlotPathAsync(
        TargetId target,
        AccountEmail leaving,
        CancellationToken cancellationToken)
    {
        string accountFolder = storage.Profiles.FolderPathFor(leaving);
        if (Directory.Exists(accountFolder))
        {
            foreach (SessionFamilyId familyId in SessionFamilyStore.ListFamilyIds(accountFolder))
            {
                string slotPath = SessionFamilyStore.SlotPathFor(accountFolder, familyId);
                HolderRecord? holder = await HolderRecordFile.ReadAsync(slotPath, cancellationToken);
                if (holder is not null && IsHeldBy(holder, target))
                {
                    return slotPath;
                }
            }
        }

        return accountFolder;
    }

    public static void RenameOnSameVolume(string sourcePath, string destinationPath)
    {
        int result = SameVolume.MoveByRename(sourcePath, destinationPath, rename: null);
        if (result != 0)
        {
            throw new IOException("Refusing cross-volume or failed rename (" + result + ") from " + sourcePath + " to " + destinationPath);
        }
    }

    private async Task StampIncomingHolderCompletionLockedAsync(
        RemoteSwitchJournalEntry entry,
        CancellationToken cancellationToken)
    {
        HolderRecord? holder = await HolderRecordFile.ReadAsync(entry.Incoming.FolderPath, cancellationToken);
        if (holder is null || !IsHeldBy(holder, entry.Target))
        {
            return;
        }

        await HolderRecordFile.WriteAsync(
            entry.Incoming.FolderPath,
            holder with { Since = clock.GetUtcNow() },
            CancellationToken.None);
    }

    private async Task CompleteOutgoingParkLockedAsync(
        TargetId target,
        RemoteSwitchSlotRef outgoing,
        CancellationToken cancellationToken)
    {
        string exportPath = RemoteExportPath(target, outgoing.FolderPath);
        string slotPairPath = Path.Combine(outgoing.FolderPath, FileSystemCredentialPairStore.FileName);
        if (File.Exists(slotPairPath))
        {
            await QuarantineOrDiscardOccupiedExportAsync(exportPath, outgoing, cancellationToken);
            await DeleteMatchingHolderAsync(target, outgoing.FolderPath, cancellationToken);
            return;
        }

        if (await IsSupersededOrHeldElsewhereAsync(target, outgoing, cancellationToken))
        {
            if (File.Exists(exportPath))
            {
                CredentialPair? exported = await StagedImportCredentialPairStore.ReadFreshAsync(exportPath, cancellationToken);
                if (exported is null)
                {
                    StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
                }
                else
                {
                    await MoveToSupersededQuarantineAsync(exportPath, outgoing.FolderPath, exported.Fingerprint, cancellationToken);
                }
            }

            await SupersededFamilyFile.DeleteAsync(outgoing.FolderPath, cancellationToken);
            await DeleteMatchingHolderAsync(target, outgoing.FolderPath, cancellationToken);
            return;
        }

        await storage.Profiles.EnsureFolderAsync(outgoing.Email, cancellationToken);
        string accountRoot = storage.Profiles.FolderPathFor(outgoing.Email);
        if (PeerV2Protocol.AccountBlockNaming(outgoing.AccountBlock, outgoing.Email) is JsonObject block)
        {
            await storage.Profiles.WriteProfileAsync(accountRoot, OAuthAccountBlock.FromJson(block), cancellationToken);
        }

        if (File.Exists(exportPath))
        {
            CredentialPair? verified = await StagedImportCredentialPairStore.ReadFreshAsync(exportPath, cancellationToken);
            if (verified is not null && verified.Fingerprint == outgoing.Fingerprint)
            {
                Directory.CreateDirectory(outgoing.FolderPath);
                RenameOnSameVolume(exportPath, slotPairPath);
            }
            else
            {
                StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
            }
        }

        await HolderRecordFile.DeleteAsync(outgoing.FolderPath, cancellationToken);
    }

    private async Task<bool> IsSupersededOrHeldElsewhereAsync(
        TargetId target,
        RemoteSwitchSlotRef outgoing,
        CancellationToken cancellationToken)
    {
        if (await HolderRecordFile.ReadAsync(outgoing.FolderPath, cancellationToken) is HolderRecord holder
            && !IsHeldBy(holder, target))
        {
            return true;
        }

        if (await IsReplacementLiveLocallyAsync(outgoing, cancellationToken))
        {
            return true;
        }

        if (await SupersededFamilyFile.ReadAsync(outgoing.FolderPath, cancellationToken) is HolderRecord superseded)
        {
            bool matchesTarget = superseded.Side == target.Side
                && (superseded.Machine is null || superseded.Machine == target.Machine);
            if (storage.Logins.IsRunningAgainst(outgoing.FolderPath)
                && (superseded.Fingerprint == outgoing.Fingerprint || matchesTarget))
            {
                return true;
            }

            await SupersededFamilyFile.DeleteAsync(outgoing.FolderPath, cancellationToken);
        }

        return false;
    }

    private async Task<bool> IsReplacementLiveLocallyAsync(RemoteSwitchSlotRef outgoing, CancellationToken cancellationToken)
    {
        CredentialPair? localLive = await storage.Pairs.ReadLiveAsync(cancellationToken);
        if (localLive is null || localLive.Fingerprint == outgoing.Fingerprint)
        {
            return false;
        }

        OAuthAccountBlock? stateBlock = await new ClaudeStateFile(storage.Options.StateFilePath).ReadAccountBlockAsync(cancellationToken);
        LiveOwner? liveOwner = await new LiveOwnerRecord(storage.Options.AppDataDirectory, clock, NullLogger.Instance)
            .ResolveAsync(localLive.Fingerprint, stateBlock, cancellationToken);
        SessionFamilyId outgoingFamily = SessionFamilyStore.FamilyIdFor(storage.Options.ProfilesRoot, outgoing.FolderPath);
        SessionFamilyId liveFamily = liveOwner?.EffectiveSessionFamily ?? SessionFamilyId.Default;
        return (liveOwner?.Email ?? stateBlock?.Email) == outgoing.Email && liveFamily == outgoingFamily;
    }

    private static bool IsHeldBy(HolderRecord holder, TargetId target) =>
        holder.Machine == target.Machine && holder.Side == target.Side;

    private static async Task DeleteMatchingHolderAsync(TargetId target, string folderPath, CancellationToken cancellationToken)
    {
        HolderRecord? existingHolder = await HolderRecordFile.ReadAsync(folderPath, cancellationToken);
        if (existingHolder is not null && IsHeldBy(existingHolder, target))
        {
            await HolderRecordFile.DeleteAsync(folderPath, cancellationToken);
        }
    }

    private async Task QuarantineOrDiscardOccupiedExportAsync(
        string exportPath,
        RemoteSwitchSlotRef outgoing,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(exportPath))
        {
            return;
        }

        CredentialPair? existingParked = await storage.Pairs.ReadParkedAsync(outgoing.FolderPath, cancellationToken);
        CredentialPair? exported = await StagedImportCredentialPairStore.ReadFreshAsync(exportPath, cancellationToken);
        if (exported is not null && existingParked is not null && exported.Fingerprint != existingParked.Fingerprint)
        {
            await MoveToSupersededQuarantineAsync(exportPath, outgoing.FolderPath, exported.Fingerprint, cancellationToken);
            await SupersededFamilyFile.DeleteAsync(outgoing.FolderPath, cancellationToken);
            return;
        }

        StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
    }

    private async Task MoveToSupersededQuarantineAsync(
        string sourcePath,
        string folderPath,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        string folderName = SessionFamilyStore.SlotKey(storage.Options.ProfilesRoot, folderPath);
        string quarantineDir = Path.Combine(
            storage.Options.SupersededQuarantineDirectory,
            folderName,
            fingerprint.Sha256Hex[..12]);
        string destination = Path.Combine(quarantineDir, FileSystemCredentialPairStore.FileName);
        await StagedImportCredentialPairStore.QuarantineAsync(sourcePath, destination, cancellationToken);
    }

    private async Task<(List<string> Outcomes, bool Resolved)> ReconcileOrphanMachineAsync(
        MachineId machine,
        string machineDir,
        CancellationToken cancellationToken)
    {
        List<string> outcomes = [];
        bool allResolved = true;
        foreach (string sideDir in Directory.EnumerateDirectories(machineDir))
        {
            string sideName = Path.GetFileName(sideDir);
            if (string.IsNullOrWhiteSpace(sideName)
                || string.Equals(sideName, SharedStoreSlots.LegacyReserveSideName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (List<string> sideOutcomes, bool sideResolved) =
                await ReconcileOrphanMailboxAsync(new TargetId(machine, new SideName(sideName)), sideDir, cancellationToken);
            outcomes.AddRange(sideOutcomes);
            allResolved &= sideResolved;
            if (sideOutcomes.Count > 0)
            {
                DeleteDirectoryIfEmpty(sideDir);
            }
        }

        if (outcomes.Count > 0)
        {
            DeleteDirectoryIfEmpty(machineDir);
        }

        return (outcomes, allResolved);
    }

    private async Task<(List<string> Outcomes, bool Resolved)> ReconcileOrphanMailboxAsync(
        TargetId target,
        string sideDir,
        CancellationToken cancellationToken)
    {
        List<string> outcomes = [];
        bool allResolved = true;
        foreach (string path in Directory.EnumerateFiles(sideDir))
        {
            string name = Path.GetFileName(path);
            if (!SessionFamilyStore.TryResolveMailboxSlot(storage.Options.ProfilesRoot, name, out string slotFolder, out AccountEmail email, out bool isExport))
            {
                continue;
            }

            (string said, bool resolved) = isExport
                ? await ReconcileOrphanExportAsync(target, email, slotFolder, path, cancellationToken)
                : await ReconcileOrphanClaimAsync(target, email, slotFolder, path, cancellationToken);
            outcomes.Add(said);
            allResolved &= resolved;
        }

        return (outcomes, allResolved);
    }

    private async Task<(string Outcome, bool Resolved)> ReconcileOrphanClaimAsync(
        TargetId target,
        AccountEmail email,
        string folder,
        string claimedPath,
        CancellationToken cancellationToken)
    {
        string slotPairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
        if (File.Exists(slotPairPath))
        {
            return ("orphaned remote claim for " + email.Value + " cannot overwrite an occupied slot", false);
        }

        HolderRecord? holder = await HolderRecordFile.ReadAsync(folder, cancellationToken);
        if (holder is not null && !IsHeldBy(holder, target))
        {
            return ("orphaned remote claim for " + email.Value + " conflicts with another holder", false);
        }

        bool clearHolder = false;
        if (holder is not null)
        {
            Result<PeerV2Protocol.PeerV2ImportStatusView, string> asked =
                await QueryImportStatusAsync(target, email, holder.Fingerprint, cancellationToken);
            if (asked.IsFailure)
            {
                return ("orphaned remote claim for " + email.Value + " kept while remote peer is unreachable", false);
            }

            if (asked.Value.Imported)
            {
                using IDisposable removePermit = await storage.Gate.AcquireAsync(storage.Options.MutationGateTimeout, cancellationToken);
                StagedImportCredentialPairStore.DeleteIfPresent(claimedPath);
                return ("removed redundant remote claim for " + email.Value + " already imported on " + target.Machine.Value, true);
            }

            if (string.Equals(asked.Value.JournalStep, ImportStep.Exported.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                await SendAbortAsync(target, email, cancellationToken);
            }

            clearHolder = true;
        }

        using IDisposable permit = await storage.Gate.AcquireAsync(storage.Options.MutationGateTimeout, cancellationToken);
        if (File.Exists(slotPairPath))
        {
            return ("orphaned remote claim for " + email.Value + " cannot overwrite an occupied slot", false);
        }

        if (File.Exists(claimedPath))
        {
            await storage.Profiles.EnsureFolderAsync(email, cancellationToken);
            Directory.CreateDirectory(folder);
            RenameOnSameVolume(claimedPath, slotPairPath);
        }

        if (clearHolder)
        {
            await HolderRecordFile.DeleteAsync(folder, cancellationToken);
        }

        return ("restored orphaned remote claim for " + email.Value + " back to its slot", true);
    }

    private async Task<(string Outcome, bool Resolved)> ReconcileOrphanExportAsync(
        TargetId target,
        AccountEmail email,
        string folder,
        string exportPath,
        CancellationToken cancellationToken)
    {
        string slotPairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
        if (File.Exists(slotPairPath))
        {
            return ("orphaned remote export for " + email.Value + " cannot overwrite an occupied slot", false);
        }

        CredentialPair? verified = await StagedImportCredentialPairStore.ReadFreshAsync(exportPath, cancellationToken);
        if (verified is null)
        {
            return ("orphaned remote export for " + email.Value + " could not be read", false);
        }

        Result<RemoteMachineStatus, string> remoteStatus = await readDashboardAsync(target.Machine, cancellationToken);
        if (remoteStatus.IsFailure)
        {
            return ("orphaned remote export for " + email.Value + " kept while remote peer is unreachable", false);
        }

        PeerV2Protocol.PeerV2SideView? sideView = remoteStatus.Value.Sides
            .FirstOrDefault(side => string.Equals(side.Side, target.Side.Value, StringComparison.OrdinalIgnoreCase));
        if (sideView is null || !sideView.Online)
        {
            return ("orphaned remote export for " + email.Value + " kept while remote target side is offline", false);
        }

        AccountEmail? remoteLiveEmail = PeerV2Protocol.EmailOrNull(sideView.LiveAccount);
        bool remoteStillHolds = remoteLiveEmail == email
            || string.Equals(sideView.LiveFingerprint, verified.Fingerprint.Sha256Hex, StringComparison.OrdinalIgnoreCase);
        if (remoteStillHolds)
        {
            using IDisposable discardPermit = await storage.Gate.AcquireAsync(storage.Options.MutationGateTimeout, cancellationToken);
            StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
            return ("discarded orphaned remote export for " + email.Value + " because remote target still holds it live", true);
        }

        using IDisposable permit = await storage.Gate.AcquireAsync(storage.Options.MutationGateTimeout, cancellationToken);
        if (File.Exists(slotPairPath))
        {
            return ("orphaned remote export for " + email.Value + " cannot overwrite an occupied slot", false);
        }

        if (File.Exists(exportPath))
        {
            await storage.Profiles.EnsureFolderAsync(email, cancellationToken);
            Directory.CreateDirectory(folder);
            RenameOnSameVolume(exportPath, slotPairPath);
        }

        await DeleteMatchingHolderAsync(target, folder, cancellationToken);

        return ("parked orphaned remote export for " + email.Value + " back into its slot", true);
    }

    private async Task<Result<CredentialPair, SwitchRefusal>> ReadIncomingSlotAsync(
        AccountEmail account,
        string slotPath,
        SessionFamilySelector.SelectionContext context,
        CancellationToken cancellationToken)
    {
        if (storage.Logins.IsRunningAgainst(slotPath))
        {
            return Result<CredentialPair, SwitchRefusal>.Failure(SwitchRefusal.LoginInProgress);
        }

        if (await HolderRecordFile.ReadAsync(slotPath, cancellationToken) is not null)
        {
            return Result<CredentialPair, SwitchRefusal>.Failure(SwitchRefusal.HeldByOtherSide);
        }

        if (storage.Recovery.HasRecoveryFor(slotPath))
        {
            return Result<CredentialPair, SwitchRefusal>.Failure(SwitchRefusal.TargetStrandedInRecovery);
        }

        if (await storage.Pairs.TryReadParkedAsync(slotPath, cancellationToken) is not CredentialPair pair)
        {
            return Result<CredentialPair, SwitchRefusal>.Failure(SwitchRefusal.TargetHasNoCredentials);
        }

        return await SessionFamilySelector.IsUsableParkedAsync(account, slotPath, context, cancellationToken)
            ? Result<CredentialPair, SwitchRefusal>.Success(pair)
            : Result<CredentialPair, SwitchRefusal>.Failure(SwitchRefusal.TargetLoginExpired);
    }

    private static void DeleteDirectoryIfEmpty(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
        {
            Directory.Delete(path);
        }
    }
}
