using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefresh
{
    private Task<WindowsHold> ResolveWindowsHoldAsync(
        OAuthAccountBlock? liveAccount,
        RefreshTokenFingerprint? liveFingerprint,
        CancellationToken cancellationToken) =>
        WindowsHoldResolver.ResolveAsync(liveAccount, liveFingerprint, _profiles, _liveOwner, cancellationToken, _slots.LocalMachine);

    private async Task<(string SlotPath, CredentialPair Pair)?> FindPausedRetryCandidateAsync(
        AccountEmail account,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if ((await _profiles.ListAsync(cancellationToken)).FirstOrDefault(profile => profile.Email == account) is not ParkedProfile profile
            || (await _rosterFile.ReadAsync(cancellationToken)).Find(account) is { Paused: true })
        {
            return null;
        }

        OAuthAccountBlock? liveAccount = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        WindowsHold hold = await ResolveWindowsHoldAsync(liveAccount, await LiveFingerprintAsync(cancellationToken), cancellationToken);
        IReadOnlyList<SessionFamilySlotDetail> slots = await SessionFamilyStore.ReadSlotsAsync(
            account, profile.FolderPath, hold, _slots, cancellationToken);

        (string SlotPath, CredentialPair Pair)? firstPaused = null;
        foreach (SessionFamilySlotDetail slot in slots)
        {
            if (slot.EffectiveState != SlotState.Parked || !slot.HasCredentials)
            {
                continue;
            }

            CredentialPair? pair = await TryReadParkedPairAsync(slot.SlotPath, cancellationToken);
            if (pair is null)
            {
                continue;
            }

            if (!_state.IsLoginDead(account, pair.Fingerprint, now))
            {
                if (!_recovery.HasRecoveryFor(slot.SlotPath))
                {
                    return null;
                }

                continue;
            }

            if (!_state.IsLoginRejected(account, pair.Fingerprint) && !_recovery.HasRecoveryFor(slot.SlotPath))
            {
                firstPaused ??= (slot.SlotPath, pair);
            }
        }

        return firstPaused;
    }

    private async Task<Candidate?> ClassifyParkedAccountAsync(
        ParkedProfile profile,
        WindowsHold hold,
        Roster roster,
        Dictionary<RefreshOutcomeKind, int> summary,
        CancellationToken stopping)
    {
        IReadOnlyList<SessionFamilySlotDetail> familySlots = await SessionFamilyStore.ReadSlotsAsync(
            profile.Email, profile.FolderPath, hold, _slots, stopping);
        bool isPaused = roster.Find(profile.Email) is { Paused: true };

        (SessionFamilySlotDetail? usableParked, SessionFamilySlotDetail? fallbackParked) = isPaused
            ? (null, null)
            : await SelectParkedRefreshSlotAsync(profile.Email, familySlots, stopping);
        if (usableParked is not null)
        {
            return new Candidate(profile.Email, usableParked.SlotPath, IsLive: false);
        }

        if (!isPaused
            && familySlots.FirstOrDefault(slot =>
                slot.EffectiveState == SlotState.HeldElsewhere
                && slot.Snapshot?.Record is HolderRecord record
                && _slots.IsLocalMachineHolder(record)
                && _peers?.For(record.Side) is not null) is SessionFamilySlotDetail localPeerHeld
            && localPeerHeld.Snapshot?.Record is HolderRecord localRecord
            && _peers?.For(localRecord.Side) is Peer peer)
        {
            return new Candidate(profile.Email, localPeerHeld.SlotPath, IsLive: false, peer, localRecord.Fingerprint);
        }

        if (familySlots.Any(static slot => slot.EffectiveState == SlotState.HeldElsewhere))
        {
            if (fallbackParked is not null)
            {
                return new Candidate(profile.Email, fallbackParked.SlotPath, IsLive: false);
            }

            Record(profile.Email, Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.HeldElsewhere), summary);
            return null;
        }

        if (fallbackParked is not null)
        {
            return new Candidate(profile.Email, fallbackParked.SlotPath, IsLive: false);
        }

        if (familySlots.Any(static slot => slot.EffectiveState == SlotState.InTransit))
        {
            Record(profile.Email, Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.InTransit), summary);
            return null;
        }

        if (isPaused)
        {
            Record(profile.Email, Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.Paused), summary);
            return null;
        }

        Record(profile.Email, Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin), summary);
        return null;
    }

    private async Task<(SessionFamilySlotDetail? Usable, SessionFamilySlotDetail? Fallback)> SelectParkedRefreshSlotAsync(
        AccountEmail email,
        IReadOnlyList<SessionFamilySlotDetail> familySlots,
        CancellationToken stopping)
    {
        SessionFamilySlotDetail? fallback = null;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        foreach (SessionFamilySlotDetail slot in familySlots)
        {
            if (slot.EffectiveState != SlotState.Parked || !slot.HasCredentials)
            {
                continue;
            }

            fallback ??= slot;
            CredentialPair? pair = await TryReadParkedPairAsync(slot.SlotPath, stopping);
            if (pair is not null && !_state.IsLoginDead(email, pair.Fingerprint, now))
            {
                return (slot, fallback);
            }
        }

        return (null, fallback);
    }

    private async Task RecordSecondFamilyAcrossSlotsAsync(
        AccountEmail account,
        RefreshTokenFingerprint family,
        SideName side,
        CancellationToken stopping)
    {
        if ((await _profiles.ListAsync(stopping)).FirstOrDefault(profile => profile.Email == account) is not ParkedProfile profile)
        {
            return;
        }

        string? supersedeTarget = null;
        foreach (string slotPath in SessionFamilyStore.AllSlotPaths(profile.FolderPath))
        {
            if (await HolderRecordFile.ReadAsync(slotPath, stopping) is HolderRecord holder && holder.Fingerprint == family)
            {
                return;
            }

            if (!File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName)))
            {
                continue;
            }

            CredentialPair? parked;
            try
            {
                parked = await _pairs.ReadParkedAsync(slotPath, stopping);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
            {
                LogSecondFamilyNotRecorded(account.Value, side.Value, exception);
                continue;
            }

            if (parked is null)
            {
                continue;
            }

            if (parked.Fingerprint == family)
            {
                return;
            }

            if (supersedeTarget is null
                && !File.Exists(SupersededFamilyFile.PathIn(slotPath))
                && !_logins.IsRunningAgainst(slotPath)
                && !_state.IsLoginRejected(account, parked.Fingerprint))
            {
                supersedeTarget = slotPath;
            }
        }

        if (supersedeTarget is null)
        {
            return;
        }

        await _slots.SupersedeAsync(supersedeTarget, new HolderRecord(side, family, _timeProvider.GetUtcNow()), CancellationToken.None);
        LogSecondFamilyRecorded(account.Value, side.Value, family.Sha256Hex[..12]);
    }

    private async Task<CredentialPair?> TryReadParkedPairAsync(string slotPath, CancellationToken cancellationToken)
    {
        try
        {
            return await _pairs.ReadParkedAsync(slotPath, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
