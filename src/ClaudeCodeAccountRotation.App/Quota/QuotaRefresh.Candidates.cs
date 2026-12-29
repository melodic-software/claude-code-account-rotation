using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefresh
{
    private async Task<(IReadOnlyList<Candidate> Candidates, Roster Roster)> CandidatesAsync(
        RefreshRequest request,
        Dictionary<RefreshOutcomeKind, int> summary,
        CancellationToken stopping)
    {
        IdentityRepair? repair = await RepairLiveIdentityAsync(stopping);
        RefreshTokenFingerprint? liveFingerprint = repair is null ? null : await LiveFingerprintAsync(stopping);
        OAuthAccountBlock? liveAccount = await _stateFile.ReadAccountBlockAsync(stopping);
        AccountEmail? liveEmail = liveAccount?.Email;
        IReadOnlyList<ParkedProfile> parked = await _profiles.ListAsync(stopping);
        Roster roster = await _rosterFile.ReadAsync(stopping);
        WindowsHold hold = await ResolveWindowsHoldAsync(liveAccount, liveFingerprint, stopping);

        List<Candidate?> found = [];
        if (liveEmail is AccountEmail live && IsWanted(request, roster, live))
        {
            string? folder = parked.FirstOrDefault(profile => profile.Email == live)?.FolderPath;
            found.Add(ClassifyLiveAccount(live, folder, repair, summary));
        }

        foreach (ParkedProfile profile in parked.Where(profile => profile.Email != liveEmail && IsWanted(request, roster, profile.Email)))
        {
            found.Add(await ClassifyParkedAccountAsync(profile, hold, new RefreshPass(request, roster, summary), stopping));
        }

        IEnumerable<RosterEntry> targets = request.ActiveAccounts is { } active
            ? active.Select(email => roster.Find(email) ?? new RosterEntry(email))
            : roster.Entries;
        foreach (RosterEntry entry in targets.Where(entry => entry.Email != liveEmail
            && IsWanted(request, roster, entry.Email)
            && !parked.Any(profile => profile.Email == entry.Email)))
        {
            found.Add(ClassifyFolderlessAccount(entry, request, summary));
        }

        List<Candidate> candidates = [.. found.OfType<Candidate>()];
        IReadOnlyList<RefreshCandidate> order = RefreshOrder.Order(
            [.. candidates.Select(candidate => new RefreshCandidate(candidate.Email, LastReadAt(candidate.Email)))]);
        return ([.. order.Select(ordered => candidates.First(candidate => candidate.Email == ordered.Email))], roster);
    }

    private async Task<IdentityRepair?> RepairLiveIdentityAsync(CancellationToken stopping)
    {
        try
        {
            return await _executor.RepairStaleIdentityAsync(_gateWait, stopping);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception))
        {
            return null;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            LogLiveRepairFailed(exception.GetType().Name);
            return IdentityRepair.NoProfileBlock;
        }
    }

    private static bool IsWanted(RefreshRequest request, Roster roster, AccountEmail email)
    {
        if (request.ActiveAccounts is { } active)
        {
            return active.Contains(email) && roster.Find(email) is not { IsRotationExcluded: true };
        }

        return request.CiRoles
            ? roster.Find(email) is { BacksCiRole: true }
            : request.Account is null || request.Account == email;
    }

    private Candidate? ClassifyLiveAccount(
        AccountEmail live,
        string? folder,
        IdentityRepair? repair,
        Dictionary<RefreshOutcomeKind, int> summary)
    {
        switch (repair)
        {
            case null:
                Record(live, Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.CliLoggedOut), summary);
                return null;
            case IdentityRepair.Busy:
                LogLiveRepairBusy(live.Value);
                Record(live, Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.LiveIdentityBusy), summary);
                return null;
            case IdentityRepair.NoProfileBlock:
                Record(live, Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.LiveIdentityUnverified), summary);
                return null;
            default:
                return new Candidate(live, folder, IsLive: true);
        }
    }

    private Candidate? ClassifyFolderlessAccount(RosterEntry entry, RefreshRequest request, Dictionary<RefreshOutcomeKind, int> summary)
    {
        if (entry.IsRotationExcluded)
        {
            Record(entry.Email, Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.Paused), summary);
            return null;
        }

        bool allowParked = request.AllowParked(entry.BacksCiRole);
        if (FindOnlineRemoteMeshHolder(entry.Email, familySlots: [], allowParked) is RemotePeerConfiguration meshPeer)
        {
            return new Candidate(entry.Email, FolderPath: null, IsLive: false, RemoteMeshPeer: meshPeer, LiveOnly: !allowParked);
        }

        Record(entry.Email, Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin), summary);
        return null;
    }

    private sealed record RefreshPass(RefreshRequest Request, Roster Roster, Dictionary<RefreshOutcomeKind, int> Summary);

    private async Task<Candidate?> ClassifyParkedAccountAsync(
        ParkedProfile profile,
        WindowsHold hold,
        RefreshPass pass,
        CancellationToken stopping)
    {
        IReadOnlyList<SessionFamilySlotDetail> familySlots = await TokenFamilySlotReader.ReadSlotsAsync(
            profile.Email, profile.FolderPath, hold, _slots, stopping);
        RosterEntry? entry = pass.Roster.Find(profile.Email);
        bool isPaused = entry is { IsRotationExcluded: true };
        bool allowParked = pass.Request.AllowParked(entry is { BacksCiRole: true });
        if (!isPaused && await RefreshableCandidateAsync(profile, familySlots, allowParked, stopping) is Candidate candidate)
        {
            return candidate;
        }

        Record(profile.Email, NoCandidateOutcome(familySlots, isPaused), pass.Summary);
        return null;
    }

    private async Task<Candidate?> RefreshableCandidateAsync(
        ParkedProfile profile,
        IReadOnlyList<SessionFamilySlotDetail> familySlots,
        bool allowParked,
        CancellationToken stopping)
    {
        (SessionFamilySlotDetail? usableParked, SessionFamilySlotDetail? fallbackParked) =
            allowParked ? await SelectParkedRefreshSlotAsync(profile.Email, familySlots, stopping) : default;
        if (usableParked is not null)
        {
            return new Candidate(profile.Email, usableParked.SlotPath, IsLive: false);
        }

        if (familySlots.Select(slot => HeldByLocalSide(profile.Email, slot)).FirstOrDefault(static held => held is not null) is Candidate held)
        {
            return held;
        }

        if (fallbackParked is not null)
        {
            return new Candidate(profile.Email, fallbackParked.SlotPath, IsLive: false);
        }

        return FindOnlineRemoteMeshHolder(profile.Email, familySlots, allowParked) is RemotePeerConfiguration meshPeer
            ? new Candidate(profile.Email, profile.FolderPath, IsLive: false, RemoteMeshPeer: meshPeer, LiveOnly: !allowParked)
            : null;
    }

    private Candidate? HeldByLocalSide(AccountEmail email, SessionFamilySlotDetail slot) =>
        slot.EffectiveState == SlotState.HeldElsewhere
        && slot.Snapshot?.Record is HolderRecord record
        && _slots.IsLocalMachineHolder(record)
        && _peers?.For(record.Side) is Peer peer
            ? new Candidate(email, slot.SlotPath, IsLive: false, peer, record.Fingerprint)
            : null;

    private RefreshOutcome NoCandidateOutcome(IReadOnlyList<SessionFamilySlotDetail> familySlots, bool isPaused)
    {
        if (familySlots.Any(static slot => slot.EffectiveState == SlotState.HeldElsewhere))
        {
            return Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.HeldElsewhere);
        }

        if (familySlots.Any(static slot => slot.EffectiveState == SlotState.InTransit))
        {
            return Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.InTransit);
        }

        return isPaused
            ? Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.Paused)
            : Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin);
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
            CredentialPair? pair = await _pairs.TryReadParkedAsync(slot.SlotPath, stopping);
            if (pair is not null && !_state.IsLoginDead(email, pair.Fingerprint, now))
            {
                return (slot, fallback);
            }
        }

        return (null, fallback);
    }

    private RemotePeerConfiguration? FindOnlineRemoteMeshHolder(
        AccountEmail email,
        IReadOnlyList<SessionFamilySlotDetail> familySlots,
        bool allowParked)
    {
        if (_peerTransport is null || _remotePeers is null || _peerTelemetry is null || _fleetRuntimeConfig?.SyncPaused == true)
        {
            return null;
        }

        IEnumerable<SessionFamilySlotDetail> slots = allowParked ? familySlots : [];
        return slots
            .Select(slot => RemoteHolderOf(slot, _remotePeers))
            .Concat(_remotePeers.All
                .Where(peer => _peerTelemetry.TryGet(peer.Machine) is PeerTelemetrySnapshot telemetry && HasAccount(telemetry, email, allowParked))
                .OrderBy(static peer => peer.Machine.Value, StringComparer.Ordinal))
            .FirstOrDefault(peer => peer is { Paused: false }
                && PeerScopePolicy.CanMutateControlPlane(peer.Policy.Scope)
                && _peerTelemetry.TryGet(peer.Machine) is { Online: true });
    }

    private RemotePeerConfiguration? RemoteHolderOf(SessionFamilySlotDetail slot, RemotePeerRegistry remotePeers) =>
        slot.EffectiveState == SlotState.HeldElsewhere
        && slot.Snapshot?.Record is HolderRecord record
        && record.Machine is MachineId holderMachine
        && !_slots.IsLocalMachineHolder(record)
            ? remotePeers.ForMachine(holderMachine)
            : null;

    private static bool HasAccount(PeerTelemetrySnapshot telemetry, AccountEmail email, bool allowParked)
    {
        bool IsAccount(string? account) => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase);

        return telemetry.Sides.Any(side => side.Online && IsAccount(side.LiveAccount))
            || (allowParked && (telemetry.LoggedInAccounts.Any(IsAccount) || telemetry.ParkedPullableAccounts?.Any(IsAccount) == true));
    }
}
