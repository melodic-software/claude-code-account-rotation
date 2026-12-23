using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class PeerV2ImportHandler
{
    /// <summary>
    /// Backfills missing local <c>holder.json</c> records for active sides whose
    /// live account arrived via a recorded peer-v2 import before slot tracking ran.
    /// Never overwrites an occupied slot.
    /// </summary>
    public async Task<int> ReconcileUntrackedReceiptHoldersAsync(CancellationToken cancellationToken)
    {
        if (!IsSharedStoreEnabled() || string.IsNullOrWhiteSpace(_storage.Options.ProfilesRoot))
        {
            return 0;
        }

        Result<List<PeerV2ImportReceipt>, string> loaded = await _receiptStore.ReadAllAsync(cancellationToken);
        if (loaded.IsFailure || loaded.Value.Count == 0)
        {
            return 0;
        }

        Dictionary<SideName, PeerV2ImportReceipt> latestBySide = [];
        foreach (PeerV2ImportReceipt receipt in loaded.Value)
        {
            if (!latestBySide.TryGetValue(receipt.Side, out PeerV2ImportReceipt? existing)
                || receipt.CompletedAt >= existing.CompletedAt)
            {
                latestBySide[receipt.Side] = receipt;
            }
        }

        using IDisposable? permit = await _storage.Gate.TryAcquireAsync(_storage.Options.MutationGateTimeout, cancellationToken);
        if (permit is null)
        {
            return 0;
        }

        int healed = 0;
        foreach (PeerV2ImportReceipt receipt in latestBySide.Values)
        {
            if (await TryHealSideReceiptLockedAsync(receipt, cancellationToken))
            {
                healed++;
            }
        }

        return healed;
    }

    private async Task<SessionFamilyId?> SyncLocalSlotsOnCommitLockedAsync(
        PeerV2PendingPatch pending,
        RefreshTokenFingerprint effectiveFingerprint)
    {
        string profilesRoot = _storage.Options.ProfilesRoot;
        if (string.IsNullOrWhiteSpace(profilesRoot))
        {
            return null;
        }

        SideName localSlotSide = LocalSlotSideFor(pending.Side);
        MachineId? localMachine = (_runtimeConfig?.Machine ?? _configuration.Machine)?.Id;
        SessionFamilyStore familyStore = new(profilesRoot);
        ProfileFolderStore profileStore = new(profilesRoot, NullLogger<ProfileFolderStore>.Instance);

        if (pending.Outgoing is AccountEmail outgoing)
        {
            await ReleaseOutgoingLocalHolderLockedAsync(
                familyStore,
                outgoing,
                localSlotSide,
                pending.OutgoingFingerprint,
                localMachine);
        }

        await EnsureIncomingProfileAsync(profileStore, pending.Email, pending.IncomingAccount);

        (SessionFamilyId FamilyId, string SlotPath)? allocated = await AllocateIncomingSlotLockedAsync(
            familyStore,
            profileStore,
            pending.Email,
            localSlotSide,
            effectiveFingerprint);
        if (allocated is not { } slot)
        {
            return null;
        }

        if (IsSharedStoreEnabled() && !File.Exists(Path.Combine(slot.SlotPath, FileSystemCredentialPairStore.FileName)))
        {
            SessionFamilyId? recordedFamily = slot.FamilyId.IsDefault ? null : slot.FamilyId;
            await HolderRecordFile.WriteAsync(
                slot.SlotPath,
                new HolderRecord(localSlotSide, effectiveFingerprint, _clock.GetUtcNow(), SessionFamily: recordedFamily),
                CancellationToken.None);
        }

        return slot.FamilyId;
    }

    private async Task<bool> TryHealSideReceiptLockedAsync(
        PeerV2ImportReceipt receipt,
        CancellationToken cancellationToken)
    {
        (AccountEmail? liveEmail, RefreshTokenFingerprint? liveFingerprint, OAuthAccountBlock? liveBlock) =
            await ReadLiveSideStateAsync(receipt.Side, cancellationToken);
        if (liveEmail != receipt.Email || liveFingerprint is not RefreshTokenFingerprint currentFp)
        {
            return false;
        }

        string profilesRoot = _storage.Options.ProfilesRoot;
        SideName localSlotSide = LocalSlotSideFor(receipt.Side);
        MachineId? localMachine = (_runtimeConfig?.Machine ?? _configuration.Machine)?.Id;
        ProfileFolderStore profileStore = new(profilesRoot, NullLogger<ProfileFolderStore>.Instance);
        SessionFamilyStore familyStore = new(profilesRoot);
        string accountFolder = profileStore.FolderPathFor(receipt.Email);

        if (Directory.Exists(accountFolder)
            && await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, localSlotSide, currentFp, cancellationToken, localMachine) is not null)
        {
            return false;
        }

        if (liveBlock is not null)
        {
            await EnsureIncomingProfileAsync(profileStore, receipt.Email, liveBlock.Raw);
        }

        (SessionFamilyId FamilyId, string SlotPath)? allocated = await AllocateIncomingSlotLockedAsync(
            familyStore,
            profileStore,
            receipt.Email,
            localSlotSide,
            currentFp);
        if (allocated is not { } slot
            || File.Exists(Path.Combine(slot.SlotPath, FileSystemCredentialPairStore.FileName)))
        {
            return false;
        }

        SessionFamilyId? recordedFamily = slot.FamilyId.IsDefault ? null : slot.FamilyId;
        await HolderRecordFile.WriteAsync(
            slot.SlotPath,
            new HolderRecord(localSlotSide, currentFp, receipt.CompletedAt, SessionFamily: recordedFamily),
            CancellationToken.None);

        if (receipt.Side == LocalSideName && liveBlock is not null)
        {
            await new LiveOwnerRecord(_storage.Options.AppDataDirectory, _clock, NullLogger.Instance)
                .WriteAsync(currentFp, receipt.Email, liveBlock, CancellationToken.None, slot.FamilyId);
        }

        return true;
    }

    private async Task<(AccountEmail? Email, RefreshTokenFingerprint? Fingerprint, OAuthAccountBlock? Block)> ReadLiveSideStateAsync(
        SideName side,
        CancellationToken cancellationToken)
    {
        if (side == LocalSideName)
        {
            CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
            OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(cancellationToken);
            LiveOwner? owner = livePair is null
                ? null
                : await new LiveOwnerRecord(_storage.Options.AppDataDirectory, _clock, NullLogger.Instance)
                    .ResolveAsync(livePair.Fingerprint, stateBlock, cancellationToken);
            AccountEmail? email = owner?.Email ?? stateBlock?.Email;
            OAuthAccountBlock? block = ResolveEffectiveAccountBlock(owner, stateBlock);
            return (email, livePair?.Fingerprint, block);
        }

        if (_storage.LocalPeers.For(side) is not Peer child)
        {
            return (null, null, null);
        }

        Result<PeerDashboard, string> childDash = await child.Instance.ReadDashboardAsync(cancellationToken);
        if (childDash.IsFailure)
        {
            return (null, null, null);
        }

        OAuthAccountBlock? childBlock = childDash.Value.LiveAccountBlock is JsonObject rawBlock
            ? OAuthAccountBlock.FromJson(rawBlock)
            : null;
        return (childDash.Value.LiveAccount, childDash.Value.LiveFingerprint, childBlock);
    }

    private static async Task ReleaseOutgoingLocalHolderLockedAsync(
        SessionFamilyStore familyStore,
        AccountEmail outgoing,
        SideName localSlotSide,
        RefreshTokenFingerprint? outgoingFingerprint,
        MachineId? localMachine)
    {
        string outgoingAccountFolder = familyStore.SlotPathFor(outgoing, SessionFamilyId.Default);
        if (!Directory.Exists(outgoingAccountFolder))
        {
            return;
        }

        string? heldSlot = await SessionFamilyStore.FindHeldSlotForSideAsync(
            outgoingAccountFolder,
            localSlotSide,
            outgoingFingerprint,
            CancellationToken.None,
            localMachine);
        if (heldSlot is null)
        {
            return;
        }

        if (File.Exists(Path.Combine(heldSlot, FileSystemCredentialPairStore.FileName))
            || familyStore.HasTransitFile(heldSlot))
        {
            return;
        }

        await HolderRecordFile.DeleteAsync(heldSlot, CancellationToken.None);
    }

    private static async Task EnsureIncomingProfileAsync(
        ProfileFolderStore profileStore,
        AccountEmail incoming,
        JsonObject? accountJson)
    {
        if (accountJson is null || accountJson.Count == 0)
        {
            return;
        }

        var block = OAuthAccountBlock.FromJson(accountJson);
        if (block.Email != incoming)
        {
            return;
        }

        string accountFolder = (await profileStore.EnsureFolderAsync(incoming, CancellationToken.None)).FolderPath;
        if (await profileStore.ReadAccountAsync(accountFolder, CancellationToken.None) is null)
        {
            await profileStore.WriteProfileAsync(accountFolder, block, CancellationToken.None);
        }
    }

    private async Task<(SessionFamilyId FamilyId, string SlotPath)?> AllocateIncomingSlotLockedAsync(
        SessionFamilyStore familyStore,
        ProfileFolderStore profileStore,
        AccountEmail incoming,
        SideName localSlotSide,
        RefreshTokenFingerprint incomingFingerprint)
    {
        MachineId? localMachine = (_runtimeConfig?.Machine ?? _configuration.Machine)?.Id;
        string accountFolder = (await profileStore.EnsureFolderAsync(incoming, CancellationToken.None)).FolderPath;

        string? existingHeld = await SessionFamilyStore.FindHeldSlotForSideAsync(
            accountFolder,
            localSlotSide,
            incomingFingerprint,
            CancellationToken.None,
            localMachine);
        if (existingHeld is not null)
        {
            return (familyStore.FamilyIdFor(existingHeld), existingHeld);
        }

        WindowsHold? windowsHold = localSlotSide == SideName.Windows
            ? null
            : await ReadWindowsHoldForSlotAllocationAsync(profileStore, localMachine);

        IReadOnlyList<SessionFamilyId> existingIds = SessionFamilyStore.ListFamilyIds(accountFolder);
        foreach (SessionFamilyId familyId in existingIds)
        {
            string slotPath = SessionFamilyStore.SlotPathFor(accountFolder, familyId);
            if (await IsSlotFreeForImportAsync(familyStore, incoming, familyId, slotPath, windowsHold))
            {
                return (familyId, slotPath);
            }
        }

        HashSet<SessionFamilyId> reservedIds = [.. existingIds];
        while (MultiSessionPolicy.AllocateNextFamilyId(reservedIds) is { IsSuccess: true } nextFamily)
        {
            string nextSlotPath = SessionFamilyStore.SlotPathFor(accountFolder, nextFamily.Value);
            if (_storage.Logins?.IsRunningAgainst(nextSlotPath) == true)
            {
                reservedIds.Add(nextFamily.Value);
                continue;
            }

            Directory.CreateDirectory(nextSlotPath);
            return (nextFamily.Value, nextSlotPath);
        }

        return null;
    }

    private async Task<WindowsHold> ReadWindowsHoldForSlotAllocationAsync(
        ProfileFolderStore profileStore,
        MachineId? localMachine)
    {
        CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, CancellationToken.None);
        OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(CancellationToken.None);
        LiveOwnerRecord liveOwner = new(_storage.Options.AppDataDirectory, _clock, NullLogger.Instance);
        return await WindowsHoldResolver.ResolveAsync(
            stateBlock,
            livePair?.Fingerprint,
            profileStore,
            liveOwner,
            CancellationToken.None,
            localMachine);
    }

    private async Task<bool> IsSlotFreeForImportAsync(
        SessionFamilyStore familyStore,
        AccountEmail incoming,
        SessionFamilyId familyId,
        string slotPath,
        WindowsHold? windowsHold)
    {
        if (File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName))
            || familyStore.HasTransitFile(slotPath)
            || _storage.Logins?.IsRunningAgainst(slotPath) == true)
        {
            return false;
        }

        if (await HolderRecordFile.ReadAsync(slotPath, CancellationToken.None) is not null
            || await SupersededFamilyFile.ReadAsync(slotPath, CancellationToken.None) is not null)
        {
            return false;
        }

        bool heldLiveByWindows = windowsHold is { Account: AccountEmail liveAccount } hold
            && liveAccount == incoming
            && hold.EffectiveSessionFamily == familyId;
        return !heldLiveByWindows;
    }

    private bool IsSharedStoreEnabled() =>
        _configuration.SharedStore || _configuration.RemotePeers is { Count: > 0 };

    private static SideName LocalSlotSideFor(SideName targetSide) =>
        targetSide == LocalSideName ? SideName.Windows : targetSide;
}
