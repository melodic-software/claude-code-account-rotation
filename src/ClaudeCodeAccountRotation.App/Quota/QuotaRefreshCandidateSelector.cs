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
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefreshCandidateSelector
{
    private readonly QuotaRefreshContext _context;
    private readonly QuotaRefreshTelemetry _telemetry;
    private readonly ILogger _logger;

    public QuotaRefreshCandidateSelector(QuotaRefreshContext context, QuotaRefreshTelemetry telemetry)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(telemetry);
        _context = context;
        _telemetry = telemetry;
        _logger = context.Logger;
    }

    public async Task<(IReadOnlyList<QuotaRefreshCandidate> Candidates, Roster Roster)> CandidatesAsync(
        RefreshRequest request,
        Dictionary<RefreshOutcomeKind, int> summary,
        CancellationToken stopping)
    {
        IdentityRepair? repair = await RepairLiveIdentityAsync(stopping);
        RefreshTokenFingerprint? liveFingerprint = repair is null ? null : await _context.LiveFingerprintAsync(stopping);
        OAuthAccountBlock? liveAccount = await _context.Files.StateFile.ReadAccountBlockAsync(stopping);
        AccountEmail? liveEmail = liveAccount?.Email;
        IReadOnlyList<ParkedProfile> parked = await _context.Files.Profiles.ListAsync(stopping);
        Roster roster = await _context.Records.RosterFile.ReadAsync(stopping);
        WindowsHold hold = await _context.ResolveWindowsHoldAsync(liveAccount, liveFingerprint, stopping);

        List<QuotaRefreshCandidate?> found = [];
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

        List<QuotaRefreshCandidate> candidates = [.. found.OfType<QuotaRefreshCandidate>()];
        IReadOnlyList<RefreshCandidate> order = RefreshOrder.Order(
            [.. candidates.Select(candidate => new RefreshCandidate(candidate.Email, _context.LastReadAt(candidate.Email)))]);
        return ([.. order.Select(ordered => candidates.First(candidate => candidate.Email == ordered.Email))], roster);
    }

    public bool ActiveRefreshAllowed(Roster roster, QuotaRefreshCandidate candidate)
    {
        RosterEntry? entry = roster.Find(candidate.Email);
        FleetRuntimeConfig? runtimeConfig = _context.Peers.RuntimeConfig;
        if (entry is { HasTokenHalf: true })
        {
            return runtimeConfig?.CiAutomation.ActiveRefreshEnabled == true;
        }

        if (entry is { BacksCiRole: true })
        {
            return runtimeConfig?.CiAutomation.ActiveRefreshEnabled == true
                || (runtimeConfig?.LocalAutomation.Enabled == true
                    && (candidate.IsLive || candidate.Remote is not null || candidate.LiveOnly));
        }

        return runtimeConfig?.LocalAutomation.Enabled == true;
    }

    private sealed record RefreshPass(RefreshRequest Request, Roster Roster, Dictionary<RefreshOutcomeKind, int> Summary);

    private async Task<IdentityRepair?> RepairLiveIdentityAsync(CancellationToken stopping)
    {
        try
        {
            return await _context.Gate.Repair.RepairStaleIdentityAsync(_context.GateWait, stopping);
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

    private QuotaRefreshCandidate? ClassifyLiveAccount(
        AccountEmail live,
        string? folder,
        IdentityRepair? repair,
        Dictionary<RefreshOutcomeKind, int> summary)
    {
        switch (repair)
        {
            case null:
                _telemetry.Record(live, _context.Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.CliLoggedOut), summary);
                return null;
            case IdentityRepair.Busy:
                LogLiveRepairBusy(live.Value);
                _telemetry.Record(live, _context.Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.LiveIdentityBusy), summary);
                return null;
            case IdentityRepair.NoProfileBlock:
                _telemetry.Record(live, _context.Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.LiveIdentityUnverified), summary);
                return null;
            default:
                return new QuotaRefreshCandidate(live, folder, IsLive: true);
        }
    }

    private QuotaRefreshCandidate? ClassifyFolderlessAccount(RosterEntry entry, RefreshRequest request, Dictionary<RefreshOutcomeKind, int> summary)
    {
        if (entry.IsRotationExcluded)
        {
            _telemetry.Record(entry.Email, _context.Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.Paused), summary);
            return null;
        }

        bool allowParked = request.AllowParked(entry.BacksCiRole);
        if (FindOnlineRemoteMeshHolder(entry.Email, familySlots: [], allowParked) is RemotePeerConfiguration meshPeer)
        {
            return new QuotaRefreshCandidate(entry.Email, FolderPath: null, IsLive: false)
            {
                RemoteMeshPeer = meshPeer,
                LiveOnly = !allowParked,
            };
        }

        _telemetry.Record(entry.Email, _context.Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin), summary);
        return null;
    }

    private async Task<QuotaRefreshCandidate?> ClassifyParkedAccountAsync(
        ParkedProfile profile,
        WindowsHold hold,
        RefreshPass pass,
        CancellationToken stopping)
    {
        IReadOnlyList<SessionFamilySlotDetail> familySlots = await TokenFamilySlotReader.ReadSlotsAsync(
            profile.Email, profile.FolderPath, hold, _context.Files.Slots, stopping);
        RosterEntry? entry = pass.Roster.Find(profile.Email);
        bool isPaused = entry is { IsRotationExcluded: true };
        bool allowParked = pass.Request.AllowParked(entry is { BacksCiRole: true });
        if (!isPaused && await RefreshableCandidateAsync(profile, familySlots, allowParked, stopping) is QuotaRefreshCandidate candidate)
        {
            return candidate;
        }

        _telemetry.Record(profile.Email, NoCandidateOutcome(familySlots, isPaused), pass.Summary);
        return null;
    }

    private async Task<QuotaRefreshCandidate?> RefreshableCandidateAsync(
        ParkedProfile profile,
        IReadOnlyList<SessionFamilySlotDetail> familySlots,
        bool allowParked,
        CancellationToken stopping)
    {
        (SessionFamilySlotDetail? usableParked, SessionFamilySlotDetail? fallbackParked) =
            allowParked ? await SelectParkedRefreshSlotAsync(profile.Email, familySlots, stopping) : default;
        if (usableParked is not null)
        {
            return new QuotaRefreshCandidate(profile.Email, usableParked.SlotPath, IsLive: false);
        }

        if (familySlots.Select(slot => HeldByLocalSide(profile.Email, slot)).FirstOrDefault(static held => held is not null) is QuotaRefreshCandidate held)
        {
            return held;
        }

        if (fallbackParked is not null)
        {
            return new QuotaRefreshCandidate(profile.Email, fallbackParked.SlotPath, IsLive: false);
        }

        return FindOnlineRemoteMeshHolder(profile.Email, familySlots, allowParked) is RemotePeerConfiguration meshPeer
            ? new QuotaRefreshCandidate(profile.Email, profile.FolderPath, IsLive: false)
            {
                RemoteMeshPeer = meshPeer,
                LiveOnly = !allowParked,
            }
            : null;
    }

    private QuotaRefreshCandidate? HeldByLocalSide(AccountEmail email, SessionFamilySlotDetail slot) =>
        slot.EffectiveState == SlotState.HeldElsewhere
        && slot.Snapshot?.Record is HolderRecord record
        && _context.Files.Slots.IsLocalMachineHolder(record)
        && _context.Peers.Local?.For(record.Side) is Peer peer
            ? new QuotaRefreshCandidate(email, slot.SlotPath, IsLive: false)
            {
                Remote = peer,
                Expected = record.Fingerprint,
            }
            : null;

    private RefreshOutcome NoCandidateOutcome(IReadOnlyList<SessionFamilySlotDetail> familySlots, bool isPaused)
    {
        if (familySlots.Any(static slot => slot.EffectiveState == SlotState.HeldElsewhere))
        {
            return _context.Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.HeldElsewhere);
        }

        if (familySlots.Any(static slot => slot.EffectiveState == SlotState.InTransit))
        {
            return _context.Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.InTransit);
        }

        return isPaused
            ? _context.Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.Paused)
            : _context.Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin);
    }

    private async Task<(SessionFamilySlotDetail? Usable, SessionFamilySlotDetail? Fallback)> SelectParkedRefreshSlotAsync(
        AccountEmail email,
        IReadOnlyList<SessionFamilySlotDetail> familySlots,
        CancellationToken stopping)
    {
        SessionFamilySlotDetail? fallback = null;
        DateTimeOffset now = _context.Calls.Clock.GetUtcNow();
        foreach (SessionFamilySlotDetail slot in familySlots)
        {
            if (slot.EffectiveState != SlotState.Parked || !slot.HasCredentials)
            {
                continue;
            }

            fallback ??= slot;
            CredentialPair? pair = await _context.Files.Pairs.TryReadParkedAsync(slot.SlotPath, stopping);
            if (pair is not null && !_context.Records.State.IsLoginDead(email, pair.Fingerprint, now))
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
        FleetPeers peers = _context.Peers;
        if (peers.Transport is null || peers.Remote is null || peers.Telemetry is null || peers.RuntimeConfig?.SyncPaused == true)
        {
            return null;
        }

        IEnumerable<SessionFamilySlotDetail> slots = allowParked ? familySlots : [];
        return slots
            .Select(slot => RemoteHolderOf(slot, peers.Remote))
            .Concat(peers.Remote.All
                .Where(peer => peers.Telemetry.TryGet(peer.Machine) is PeerTelemetrySnapshot telemetry && HasAccount(telemetry, email, allowParked))
                .OrderBy(static peer => peer.Machine.Value, StringComparer.Ordinal))
            .FirstOrDefault(peer => peer is { Paused: false }
                && PeerScopePolicy.CanMutateControlPlane(peer.Policy.Scope)
                && peers.Telemetry.TryGet(peer.Machine) is { Online: true });
    }

    private RemotePeerConfiguration? RemoteHolderOf(SessionFamilySlotDetail slot, RemotePeerRegistry remotePeers) =>
        slot.EffectiveState == SlotState.HeldElsewhere
        && slot.Snapshot?.Record is HolderRecord record
        && record.Machine is MachineId holderMachine
        && !_context.Files.Slots.IsLocalMachineHolder(record)
            ? remotePeers.ForMachine(holderMachine)
            : null;

    private static bool HasAccount(PeerTelemetrySnapshot telemetry, AccountEmail email, bool allowParked)
    {
        bool IsAccount(string? account) => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase);

        return telemetry.Sides.Any(side => side.Online && IsAccount(side.LiveAccount))
            || (allowParked && (telemetry.LoggedInAccounts.Any(IsAccount) || telemetry.ParkedPullableAccounts?.Any(IsAccount) == true));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "the live account {Account} was not read: a credential change held the gate past the pass's wait")]
    private partial void LogLiveRepairBusy(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the live account was not read: the check of its identity failed ({Failure})")]
    private partial void LogLiveRepairFailed(string failure);
}
