using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record PeerV2ImportRuntime(
    IPeerCrypto Crypto,
    PeerV2ImportStorage Storage,
    ClaudeCodeAccountRotationConfiguration Configuration,
    TimeProvider Clock,
    FleetRuntimeConfig? RuntimeConfig)
{
    public ILogger Logger => Storage.Logger ?? NullLogger.Instance;

    public MachineId? LocalMachineId => (RuntimeConfig?.Machine ?? Configuration.Machine)?.Id;

    public string LiveCredentialPath =>
        Path.Combine(Path.GetFullPath(Storage.Options.LiveConfigDirectory), FileSystemCredentialPairStore.FileName);

    public string LocalStagingPath =>
        Path.Combine(Path.GetFullPath(Storage.Options.LiveConfigDirectory), StagedImportCredentialPairStore.StagingFileName);

    public required OAuthRefreshLock RefreshLock { get; init; }

    public required LiveOwnerRecord LiveOwner { get; init; }

    public required PeerV2PendingPatchStore PendingPatchStore { get; init; }

    public required PeerV2ImportReceiptStore ReceiptStore { get; init; }

    public required SemaphoreSlim Sync { get; init; }
}

internal sealed partial class PeerV2ImportSlots
{
    private readonly PeerV2ImportRuntime _runtime;
    private readonly ILogger _logger;

    public PeerV2ImportSlots(PeerV2ImportRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
        _logger = runtime.Logger;
    }

    public async Task<int> ReconcileUntrackedReceiptHoldersAsync(CancellationToken cancellationToken)
    {
        if (!IsSharedStoreEnabled() || string.IsNullOrWhiteSpace(_runtime.Storage.Options.ProfilesRoot))
        {
            return 0;
        }

        Result<List<PeerV2ImportReceipt>, string> loaded = await _runtime.ReceiptStore.ReadAllAsync(cancellationToken);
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

        using IDisposable? permit = await _runtime.Storage.Gate.TryAcquireAsync(_runtime.Storage.Options.MutationGateTimeout, cancellationToken);
        if (permit is null)
        {
            return 0;
        }

        LocalSlotStores stores = CreateLocalSlotStores(_runtime.Storage.Options.ProfilesRoot);
        int healed = 0;
        foreach (PeerV2ImportReceipt receipt in latestBySide.Values)
        {
            if (await TryHealSideReceiptLockedAsync(stores, receipt, cancellationToken))
            {
                healed++;
            }
        }

        return healed;
    }

    public string? ValidateIncomingProfilePath(AccountEmail incoming)
    {
        string profilesRoot = _runtime.Storage.Options.ProfilesRoot;
        if (string.IsNullOrWhiteSpace(profilesRoot))
        {
            return null;
        }

        string accountFolder = Path.Combine(Path.GetFullPath(profilesRoot), ProfileFolderName.FromEmail(incoming));
        Result<string, string> validated = DirectoryLinks.DirectChild(profilesRoot, accountFolder);
        return validated.IsFailure ? validated.Error : null;
    }

    public async Task<SessionFamilyId?> SyncLocalSlotsOnCommitLockedAsync(
        PeerV2PendingPatch pending,
        RefreshTokenFingerprint effectiveFingerprint)
    {
        string profilesRoot = _runtime.Storage.Options.ProfilesRoot;
        if (string.IsNullOrWhiteSpace(profilesRoot))
        {
            return null;
        }

        SideName localSlotSide = LocalSlotSideFor(pending.Side);
        LocalSlotStores stores = CreateLocalSlotStores(profilesRoot);

        if (pending.Outgoing is AccountEmail outgoing)
        {
            await ReleaseOutgoingLocalHolderLockedAsync(
                stores,
                outgoing,
                localSlotSide,
                pending.OutgoingFingerprint);
        }

        if (ValidateIncomingProfilePath(pending.Email) is string pathRefusal)
        {
            LogSlotTrackingSkippedForLinkedPath(pending.Email.Value, localSlotSide.Value, pathRefusal);
            return null;
        }

        await EnsureIncomingProfileAsync(stores.Profiles, pending.Email, pending.IncomingAccount);

        (SessionFamilyId FamilyId, string SlotPath)? allocated = await AllocateIncomingSlotLockedAsync(
            stores,
            pending.Email,
            localSlotSide,
            effectiveFingerprint);
        if (allocated is not { } slot)
        {
            return null;
        }

        if (IsSharedStoreEnabled() && !ProfileFolderStore.HasCredentials(slot.SlotPath))
        {
            await HolderRecordFile.WriteAsync(
                slot.SlotPath,
                new HolderRecord(localSlotSide, effectiveFingerprint, _runtime.Clock.GetUtcNow(), SessionFamily: slot.FamilyId),
                CancellationToken.None);
        }

        return slot.FamilyId;
    }

    public async Task<(AccountEmail? Email, OAuthAccountBlock? Block)> ResolveLiveIdentityAsync(
        RefreshTokenFingerprint? liveFingerprint,
        CancellationToken cancellationToken)
    {
        OAuthAccountBlock? stateBlock = await _runtime.Storage.StateFile.ReadAccountBlockAsync(cancellationToken);
        LiveOwner? owner = await _runtime.LiveOwner.ResolveAsync(liveFingerprint, stateBlock, cancellationToken);
        if (owner is null)
        {
            return (stateBlock?.Email, stateBlock);
        }

        return (owner.Email, owner.Account ?? (stateBlock?.Email == owner.Email ? stateBlock : null));
    }

    private async Task<bool> TryHealSideReceiptLockedAsync(
        LocalSlotStores stores,
        PeerV2ImportReceipt receipt,
        CancellationToken cancellationToken)
    {
        (AccountEmail? liveEmail, RefreshTokenFingerprint? liveFingerprint, OAuthAccountBlock? liveBlock) =
            await ReadLiveSideStateAsync(receipt.Side, cancellationToken);
        if (liveEmail != receipt.Email || liveFingerprint is not RefreshTokenFingerprint currentFp)
        {
            return false;
        }

        SideName localSlotSide = LocalSlotSideFor(receipt.Side);
        string accountFolder = stores.Profiles.FolderPathFor(receipt.Email);
        if (DirectoryLinks.DirectChild(stores.ProfilesRoot, accountFolder).IsFailure)
        {
            return false;
        }

        if (Directory.Exists(accountFolder)
            && await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, localSlotSide, currentFp, _runtime.LocalMachineId, cancellationToken) is not null)
        {
            return false;
        }

        if (liveBlock is not null)
        {
            await EnsureIncomingProfileAsync(stores.Profiles, receipt.Email, liveBlock.Raw);
        }

        (SessionFamilyId FamilyId, string SlotPath)? allocated = await AllocateIncomingSlotLockedAsync(
            stores,
            receipt.Email,
            localSlotSide,
            currentFp);
        if (allocated is not { } slot
            || ProfileFolderStore.HasCredentials(slot.SlotPath))
        {
            return false;
        }

        await HolderRecordFile.WriteAsync(
            slot.SlotPath,
            new HolderRecord(localSlotSide, currentFp, receipt.CompletedAt, SessionFamily: slot.FamilyId),
            CancellationToken.None);

        if (receipt.Side == PeerV2ImportHandler.LocalSideName && liveBlock is not null)
        {
            await _runtime.LiveOwner.WriteAsync(currentFp, receipt.Email, liveBlock, CancellationToken.None, slot.FamilyId);
        }

        return true;
    }

    private async Task<(AccountEmail? Email, RefreshTokenFingerprint? Fingerprint, OAuthAccountBlock? Block)> ReadLiveSideStateAsync(
        SideName side,
        CancellationToken cancellationToken)
    {
        if (side == PeerV2ImportHandler.LocalSideName)
        {
            CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(_runtime.LiveCredentialPath, cancellationToken);
            (AccountEmail? email, OAuthAccountBlock? block) = await ResolveLiveIdentityAsync(livePair?.Fingerprint, cancellationToken);
            return (email, livePair?.Fingerprint, block);
        }

        if (_runtime.Storage.LocalPeers.For(side) is not Peer child)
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

    private async Task ReleaseOutgoingLocalHolderLockedAsync(
        LocalSlotStores stores,
        AccountEmail outgoing,
        SideName localSlotSide,
        RefreshTokenFingerprint? outgoingFingerprint)
    {
        string outgoingAccountFolder = stores.Families.SlotPathFor(outgoing, SessionFamilyId.Default);
        if (DirectoryLinks.DirectChild(stores.ProfilesRoot, outgoingAccountFolder) is { IsFailure: true } linkCheck)
        {
            LogSlotTrackingSkippedForLinkedPath(outgoing.Value, localSlotSide.Value, linkCheck.Error);
            return;
        }

        if (!Directory.Exists(outgoingAccountFolder))
        {
            return;
        }

        string? heldSlot = await SessionFamilyStore.FindHeldSlotForSideAsync(
            outgoingAccountFolder,
            localSlotSide,
            outgoingFingerprint,
            _runtime.LocalMachineId,
            CancellationToken.None);
        if (heldSlot is null)
        {
            return;
        }

        if (ProfileFolderStore.HasCredentials(heldSlot)
            || stores.Families.HasTransitFile(heldSlot))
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
        LocalSlotStores stores,
        AccountEmail incoming,
        SideName localSlotSide,
        RefreshTokenFingerprint incomingFingerprint)
    {
        string accountFolder = (await stores.Profiles.EnsureFolderAsync(incoming, CancellationToken.None)).FolderPath;

        string? existingHeld = await SessionFamilyStore.FindHeldSlotForSideAsync(
            accountFolder,
            localSlotSide,
            incomingFingerprint,
            _runtime.LocalMachineId,
            CancellationToken.None);
        if (existingHeld is not null)
        {
            return (stores.Families.FamilyIdFor(existingHeld), existingHeld);
        }

        WindowsHold? windowsHold = localSlotSide == SideName.Windows
            ? null
            : await ReadWindowsHoldForSlotAllocationAsync(stores.Profiles);

        IReadOnlyList<SessionFamilyId> existingIds = SessionFamilyStore.ListFamilyIds(accountFolder);
        foreach (SessionFamilyId familyId in existingIds)
        {
            string slotPath = SessionFamilyStore.SlotPathFor(accountFolder, familyId);
            if (await IsSlotFreeForImportAsync(stores.Families, incoming, familyId, slotPath, windowsHold))
            {
                return (familyId, slotPath);
            }
        }

        HashSet<SessionFamilyId> reservedIds = [.. existingIds];
        while (MultiSessionPolicy.AllocateNextFamilyId(reservedIds) is { IsSuccess: true } nextFamily)
        {
            string nextSlotPath = SessionFamilyStore.SlotPathFor(accountFolder, nextFamily.Value);
            if (_runtime.Storage.Logins?.IsRunningAgainst(nextSlotPath) == true
                || DirectoryLinks.ProfileOrSessionSlot(stores.ProfilesRoot, nextSlotPath).IsFailure)
            {
                reservedIds.Add(nextFamily.Value);
                continue;
            }

            Directory.CreateDirectory(nextSlotPath);
            return (nextFamily.Value, nextSlotPath);
        }

        return null;
    }

    private async Task<WindowsHold> ReadWindowsHoldForSlotAllocationAsync(ProfileFolderStore profileStore)
    {
        CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(_runtime.LiveCredentialPath, CancellationToken.None);
        OAuthAccountBlock? stateBlock = await _runtime.Storage.StateFile.ReadAccountBlockAsync(CancellationToken.None);
        return await new WindowsHoldResolver(profileStore, _runtime.LiveOwner, _runtime.LocalMachineId)
            .ResolveAsync(stateBlock, livePair?.Fingerprint, CancellationToken.None);
    }

    private async Task<bool> IsSlotFreeForImportAsync(
        SessionFamilyStore familyStore,
        AccountEmail incoming,
        SessionFamilyId familyId,
        string slotPath,
        WindowsHold? windowsHold)
    {
        if (ProfileFolderStore.HasCredentials(slotPath)
            || familyStore.HasTransitFile(slotPath)
            || _runtime.Storage.Logins?.IsRunningAgainst(slotPath) == true)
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
        _runtime.Configuration.SharedStore || _runtime.Configuration.RemotePeers is { Count: > 0 };

    private static SideName LocalSlotSideFor(SideName targetSide) =>
        targetSide == PeerV2ImportHandler.LocalSideName ? SideName.Windows : targetSide;

    private static LocalSlotStores CreateLocalSlotStores(string profilesRoot) =>
        new(
            profilesRoot,
            new SessionFamilyStore(profilesRoot),
            new ProfileFolderStore(profilesRoot, NullLogger<ProfileFolderStore>.Instance));

    private sealed record LocalSlotStores(
        string ProfilesRoot,
        SessionFamilyStore Families,
        ProfileFolderStore Profiles);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped local peer-import slot tracking for {Account} ({Side}): {Reason}")]
    private partial void LogSlotTrackingSkippedForLinkedPath(string account, string side, string reason);
}
