using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class WslSwitch
{
    private readonly record struct WslSwitchRequest(AccountEmail? Target, bool QuarantineForeignFamily, AccountEmail? Expected);

    private readonly record struct ArrivingFamily(string? SlotPath, RefreshTokenFingerprint? Fingerprint);

    private readonly record struct DepartingFamily(AccountEmail Account, SideName Side, RefreshTokenFingerprint? Fingerprint);

    private async Task<Result<WslSwitchJournalEntry, SwitchRefusal>> PlanAsync(
        Peer peer,
        PeerDashboard remote,
        WslSwitchRequest request,
        CancellationToken cancellationToken)
    {
        (AccountEmail? target, bool quarantineForeignFamily, AccountEmail? expected) = request;
        if (!_slots.Enabled)
        {
            return Refuse(SwitchRefusal.SideOffline);
        }

        remote = await TrustFingerprintAsync(peer.Side, remote, cancellationToken);
        if (expected is not null && remote.LiveAccount != expected)
        {
            return Refuse(SwitchRefusal.LiveNameStale);
        }

        if (await PlanBlockedByAsync(remote, target, cancellationToken) is SwitchRefusal blocked)
        {
            return Refuse(blocked);
        }

        WindowsHold hold = await WindowsHoldAsync(cancellationToken);
        Result<ArrivingFamily, SwitchRefusal> arriving = target is AccountEmail account
            ? await PlanArrivalAsync(account, peer.Side, hold, cancellationToken)
            : Result<ArrivingFamily, SwitchRefusal>.Success(default);
        if (arriving.IsFailure)
        {
            return Refuse(arriving.Error);
        }

        AccountEmail? loggedOut = remote.LiveLoginDead && remote.LiveFingerprint is null ? remote.LiveAccount : null;
        if (loggedOut is AccountEmail gone
            && _slots.HasTransitFile(await HeldSlotOrAccountFolderAsync(gone, peer.Side, cancellationToken)))
        {
            return Refuse(SwitchRefusal.SlotInTransit);
        }

        AccountEmail? outgoing = loggedOut is null ? remote.LiveAccount : null;
        Result<string?, SwitchRefusal> outgoingFolder = outgoing is AccountEmail leaving
            ? await PlanDepartureAsync(new DepartingFamily(leaving, peer.Side, remote.LiveFingerprint), hold, quarantineForeignFamily, cancellationToken)
            : Result<string?, SwitchRefusal>.Success(null);
        if (outgoingFolder.IsFailure)
        {
            return Refuse(outgoingFolder.Error);
        }

        return Result<WslSwitchJournalEntry, SwitchRefusal>.Success(new WslSwitchJournalEntry(
            peer.Side,
            target,
            arriving.Value.Fingerprint,
            arriving.Value.SlotPath,
            outgoing,
            remote.LiveFingerprint,
            outgoingFolder.Value,
            WslSwitchStep.Claimed,
            _timeProvider.GetUtcNow(),
            loggedOut is null ? remote.LiveAccountBlock : null,
            loggedOut));
    }

    private async Task<SwitchRefusal?> PlanBlockedByAsync(PeerDashboard remote, AccountEmail? target, CancellationToken cancellationToken)
    {
        if (target is null && remote.LiveAccount is null)
        {
            return SwitchRefusal.NothingToRelease;
        }

        if (target is not null && remote.LiveAccount == target)
        {
            return SwitchRefusal.AlreadyOnTarget;
        }

        if (await _journal.ReadOpenAsync(cancellationToken) is not null
            || await _windowsJournal.ReadOpenAsync(cancellationToken) is not null)
        {
            return SwitchRefusal.LiveIdentityUnverified;
        }

        return (await _policyReader.ReadAsync(cancellationToken)).RefusalOrNull();
    }

    private async Task<Result<ArrivingFamily, SwitchRefusal>> PlanArrivalAsync(
        AccountEmail arriving,
        SideName side,
        WindowsHold hold,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ParkedProfile> profiles = await _profiles.ListAsync(cancellationToken);
        if (profiles.FirstOrDefault(profile => profile.Email == arriving) is not ParkedProfile found)
        {
            return RefuseArrival(SwitchRefusal.TargetHasNoCredentials);
        }

        IReadOnlyList<SessionFamilySlotDetail> families = await TokenFamilySlotReader.ReadSlotsAsync(
            arriving, found.FolderPath, hold, _slots, cancellationToken);
        SessionFamilySelector.SelectionContext selectionContext = new(_pairs, _recovery, _logins, _quota, _timeProvider.GetUtcNow());
        SessionFamilySlotDetail? selected = await SessionFamilySelector.PickParkedAsync(
            arriving, families, selectionContext, cancellationToken);
        if (selected is null)
        {
            return RefuseArrival(NoParkedFamilyRefusal(families, side));
        }

        if (found.Account?.Email is null)
        {
            return RefuseArrival(SwitchRefusal.TargetHasNoAccountBlock);
        }

        if (_recovery.HasRecoveryFor(selected.SlotPath))
        {
            return RefuseArrival(SwitchRefusal.TargetStrandedInRecovery);
        }

        if (_logins.IsRunningAgainst(selected.SlotPath))
        {
            return RefuseArrival(SwitchRefusal.LoginInProgress);
        }

        if (await _pairs.ReadParkedAsync(selected.SlotPath, cancellationToken) is not CredentialPair pair)
        {
            return RefuseArrival(SwitchRefusal.TargetHasNoCredentials);
        }

        return (pair.LoginExpiresAt is DateTimeOffset expiry && expiry <= _timeProvider.GetUtcNow())
            || _quota.IsLoginDead(arriving, pair.Fingerprint, _timeProvider.GetUtcNow())
                ? RefuseArrival(SwitchRefusal.TargetLoginExpired)
                : Result<ArrivingFamily, SwitchRefusal>.Success(new ArrivingFamily(selected.SlotPath, pair.Fingerprint));
    }

    private static SwitchRefusal NoParkedFamilyRefusal(IReadOnlyList<SessionFamilySlotDetail> families, SideName side) =>
        MultiSessionPolicy.EvaluateAssignment([.. families.Select(static slot => slot.ToCoreSlot())], side).Kind switch
        {
            MultiSessionAssignmentKind.BlockedInTransit => SwitchRefusal.SlotInTransit,
            MultiSessionAssignmentKind.NeedsAdditionalSession => SwitchRefusal.NoFreeSessionFamily,
            MultiSessionAssignmentKind.AlreadyActiveOnTarget => SwitchRefusal.AlreadyOnTarget,
            _ => SwitchRefusal.TargetHasNoCredentials,
        };

    private static Result<ArrivingFamily, SwitchRefusal> RefuseArrival(SwitchRefusal refusal) =>
        Result<ArrivingFamily, SwitchRefusal>.Failure(refusal);

    private async Task<Result<string?, SwitchRefusal>> PlanDepartureAsync(
        DepartingFamily departing,
        WindowsHold hold,
        bool quarantineForeignFamily,
        CancellationToken cancellationToken)
    {
        (AccountEmail outgoing, SideName side, RefreshTokenFingerprint? liveFingerprint) = departing;
        string accountFolder = _profiles.FolderPathFor(outgoing);
        string folder = await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(accountFolder, side, liveFingerprint, _slots.LocalMachine, cancellationToken)
            ?? accountFolder;
        bool slotHoldsPair = ProfileFolderStore.HasCredentials(folder);

        bool foreign = await ForeignFamilyAsync(outgoing, folder, hold, side, cancellationToken);
        if (foreign && !quarantineForeignFamily)
        {
            return RefuseDeparture(SwitchRefusal.ForeignFamily);
        }

        CredentialPair? deadParked = null;
        if (slotHoldsPair && !foreign)
        {
            deadParked = await DeadParkedPairAsync(outgoing, folder, liveFingerprint, cancellationToken);
            if (deadParked is null)
            {
                LogSideLiveAccountAmbiguous(side.Value, outgoing.Value, liveFingerprint?.Sha256Hex[..12] ?? "none");
                return RefuseDeparture(SwitchRefusal.SideLiveAccountAmbiguous);
            }
        }

        if (_slots.HasTransitFile(folder))
        {
            return RefuseDeparture(SwitchRefusal.SlotInTransit);
        }

        if (liveFingerprint is null)
        {
            return RefuseDeparture(SwitchRefusal.LiveIdentityUnverified);
        }

        return deadParked is not null && !await SetAsideDeadLoginAsync(side, outgoing, folder, deadParked.Fingerprint)
            ? RefuseDeparture(SwitchRefusal.SideLiveAccountAmbiguous)
            : Result<string?, SwitchRefusal>.Success(folder);
    }

    private static Result<string?, SwitchRefusal> RefuseDeparture(SwitchRefusal refusal) =>
        Result<string?, SwitchRefusal>.Failure(refusal);

    private async Task<CredentialPair?> DeadParkedPairAsync(
        AccountEmail outgoing,
        string folder,
        RefreshTokenFingerprint? sideFingerprint,
        CancellationToken cancellationToken)
    {
        if (_logins.IsRunningAgainst(folder))
        {
            return null;
        }

        CredentialPair? parked = await _pairs.TryReadParkedAsync(folder, cancellationToken);
        return parked is not null && parked.Fingerprint != sideFingerprint && _quota.IsLoginRejected(outgoing, parked.Fingerprint)
            ? parked
            : null;
    }

    private async Task<bool> SetAsideDeadLoginAsync(
        SideName side,
        AccountEmail outgoing,
        string folder,
        RefreshTokenFingerprint fingerprint)
    {
        string familyFingerprint = fingerprint.Sha256Hex[..12];
        string destination = _options.SupersededDirectoryFor(folder, fingerprint) + DeadLoginSuffix;
        try
        {
            await _pairs.MoveParkedToQuarantineAsync(folder, destination, CancellationToken.None);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            LogDeadLoginNotSetAside(side.Value, outgoing.Value, familyFingerprint, exception.Message);
            return false;
        }

        LogDeadLoginSetAside(side.Value, outgoing.Value, familyFingerprint, destination);
        return true;
    }

    internal const string DeadLoginSuffix = "-login-rejected";
}
