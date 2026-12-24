using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefresh
{
    private Task<WindowsHold> ResolveWindowsHoldAsync(
        OAuthAccountBlock? liveAccount,
        RefreshTokenFingerprint? liveFingerprint,
        CancellationToken cancellationToken) =>
        WindowsHoldResolver.ResolveAsync(liveAccount, liveFingerprint, _profiles, _liveOwner, _slots.LocalMachine, cancellationToken);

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

            CredentialPair? pair = await _pairs.TryReadParkedAsync(slot.SlotPath, cancellationToken);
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

        if (!isPaused)
        {
            foreach (SessionFamilySlotDetail slot in familySlots)
            {
                if (slot.EffectiveState == SlotState.HeldElsewhere
                    && slot.Snapshot?.Record is HolderRecord record
                    && _slots.IsLocalMachineHolder(record)
                    && _peers?.For(record.Side) is Peer peer)
                {
                    return new Candidate(profile.Email, slot.SlotPath, IsLive: false, peer, record.Fingerprint);
                }
            }
        }

        if (fallbackParked is not null)
        {
            return new Candidate(profile.Email, fallbackParked.SlotPath, IsLive: false);
        }

        if (!isPaused && FindOnlineRemoteMeshHolder(profile.Email, familySlots) is RemotePeerConfiguration meshPeer)
        {
            return new Candidate(profile.Email, profile.FolderPath, IsLive: false, RemoteMeshPeer: meshPeer);
        }

        if (familySlots.Any(static slot => slot.EffectiveState == SlotState.HeldElsewhere))
        {
            Record(profile.Email, Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.HeldElsewhere), summary);
            return null;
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
            CredentialPair? pair = await _pairs.TryReadParkedAsync(slot.SlotPath, stopping);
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

    private async Task<Turn> ReadExpiredLiveViaCliAsync(
        Candidate candidate,
        CredentialPair pair,
        bool sentRead,
        CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        if (_liveUsage is null)
        {
            return new Turn(Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefresh));
        }

        if (!_budget.TryReserve(candidate.Email))
        {
            return new Turn(BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await PaceReadAsync(candidate.Email, releaseOnCancel: true, stopping);
        }

        LiveRead live = await LiveUsageRead.ReadAsync(
            _liveUsage,
            _usage(),
            pair.AccessToken,
            candidate.Email,
            LiveAccountAsync,
            _logger,
            stopping,
            allowEndpointFallback: false);

        if (live.Read.IsSuccess)
        {
            using JsonDocument body = live.Read.Value;
            return await RecordReadAsync(candidate.Email, body.RootElement, live.CapturedAt, RefreshMessages.Read);
        }

        _budget.RecordUnauthorized(candidate.Email);
        return new Turn(Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefresh));
    }

    private RemotePeerConfiguration? FindOnlineRemoteMeshHolder(
        AccountEmail email,
        IReadOnlyList<SessionFamilySlotDetail>? familySlots)
    {
        if (_peerTransport is null || _remotePeers is null || _fleetRuntimeConfig?.SyncPaused == true)
        {
            return null;
        }

        if (familySlots is not null)
        {
            foreach (SessionFamilySlotDetail slot in familySlots)
            {
                if (slot.EffectiveState == SlotState.HeldElsewhere
                    && slot.Snapshot?.Record is HolderRecord record
                    && record.Machine is MachineId holderMachine
                    && !_slots.IsLocalMachineHolder(record)
                    && _remotePeers.ForMachine(holderMachine) is RemotePeerConfiguration holderPeer
                    && !holderPeer.Paused
                    && PeerScopePolicy.CanMutateControlPlane(holderPeer.Policy.Scope)
                    && _peerTelemetry?.TryGet(holderPeer.Machine) is { Online: true })
                {
                    return holderPeer;
                }
            }
        }

        if (_peerTelemetry is null)
        {
            return null;
        }

        foreach (RemotePeerConfiguration peer in _remotePeers.All.OrderBy(static p => p.Machine.Value, StringComparer.Ordinal))
        {
            if (peer.Paused || !PeerScopePolicy.CanMutateControlPlane(peer.Policy.Scope))
            {
                continue;
            }

            PeerTelemetrySnapshot? telemetry = _peerTelemetry.TryGet(peer.Machine);
            if (telemetry is not { Online: true })
            {
                continue;
            }

            bool heldOnPeer =
                telemetry.Sides.Any(side => side.Online && string.Equals(side.LiveAccount, email.Value, StringComparison.OrdinalIgnoreCase))
                || telemetry.LoggedInAccounts.Any(account => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase))
                || (telemetry.ParkedPullableAccounts?.Any(account => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase)) == true);
            if (heldOnPeer)
            {
                return peer;
            }
        }

        return null;
    }

    private async Task<Turn> RemoteMeshReadAsync(
        Candidate candidate,
        RemotePeerConfiguration peer,
        bool sentRead,
        CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        if (!_budget.TryReserve(candidate.Email))
        {
            return new Turn(BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await PaceReadAsync(candidate.Email, releaseOnCancel: true, stopping);
        }

        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["email"] = candidate.Email.Value,
            ["wait"] = true,
        }.ToJsonString());

        Result<PeerTransportResponse, string> response = await _peerTransport!.SendAsync(
            new PeerTransportRequest(
                new TargetId(peer.Machine, SideName.Windows),
                "POST /api/peer/v2/refresh",
                payload,
                _timeProvider.GetUtcNow()),
            stopping);

        if (response.IsFailure)
        {
            _budget.Release(candidate.Email);
            LogRemoteMeshRefreshFailed(candidate.Email.Value, peer.Machine.Value, response.Error);
            return new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.RemotePeerUnreachable(peer.Label)));
        }

        int statusCode = response.Value.StatusCode;
        JsonObject? body = TryParsePeerRefreshBody(response.Value.Payload.Span, candidate.Email, peer.Machine);
        if (body is not null && PeerPayloadSanitizer.ContainsForbiddenSecretKey(body))
        {
            _budget.Release(candidate.Email);
            LogRemoteMeshRefreshFailed(candidate.Email.Value, peer.Machine.Value, "response failed sanitization check");
            return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedMalformed));
        }

        if (statusCode == 409)
        {
            string? refusal = body is null ? null : PeerSyncJson.Text(body, "refusal");
            string? message = body is null ? null : PeerSyncJson.Text(body, "message") ?? PeerSyncJson.Text(body, "error");
            if (string.Equals(refusal, "RateLimited", StringComparison.OrdinalIgnoreCase))
            {
                TimeSpan? retryAfter = ParseRetryAfterSeconds(body);
                return RateLimitedTurn(candidate.Email, retryAfter);
            }

            _budget.Release(candidate.Email);
            return new Turn(Outcome(
                RefreshOutcomeKind.Skipped,
                RefreshMessages.RemotePeerDetail(peer.Label, message ?? "refresh already running or paused")));
        }

        if (statusCode == 202)
        {
            return new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.RemotePeerDetail(peer.Label, "refresh started on peer")), SentRead: true);
        }

        if (statusCode is < 200 or >= 300 || body is null)
        {
            _budget.Release(candidate.Email);
            LogRemoteMeshRefreshFailed(candidate.Email.Value, peer.Machine.Value, "HTTP " + statusCode);
            return new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.RemotePeerUnreachable(peer.Label)));
        }

        if (PeerSyncJson.UsageSnapshotFromJson(body["snapshot"]) is UsageSnapshot remoteSnapshot
            && remoteSnapshot.Account == candidate.Email)
        {
            UsageSnapshot merged = _state.MergeSnapshot(remoteSnapshot);
            await _cache.MergeAsync(merged, CancellationToken.None);
        }

        string? remoteOutcomeText = PeerSyncJson.Text(body, "outcome");
        string? remoteMessage = PeerSyncJson.Text(body, "message");
        DateTimeOffset? remoteRetryAt = PeerSyncJson.ParseInstant(PeerSyncJson.Text(body, "retryAt"));

        if (!Enum.TryParse(remoteOutcomeText, ignoreCase: true, out RefreshOutcomeKind remoteKind))
        {
            remoteKind = body["snapshot"] is null ? RefreshOutcomeKind.HeldElsewhere : RefreshOutcomeKind.Read;
        }

        switch (remoteKind)
        {
            case RefreshOutcomeKind.Read:
                return new Turn(Outcome(RefreshOutcomeKind.Read, RefreshMessages.ReadByRemotePeer(peer.Label)), SentRead: true);

            case RefreshOutcomeKind.RateLimited:
                TimeSpan? retryWait = remoteRetryAt is DateTimeOffset until ? until - _timeProvider.GetUtcNow() : null;
                return RateLimitedTurn(candidate.Email, retryWait);

            case RefreshOutcomeKind.SessionWillRefresh:
                _budget.RecordUnauthorized(candidate.Email);
                return new Turn(
                    Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? RefreshMessages.SessionWillRefresh)),
                    SentRead: true);

            case RefreshOutcomeKind.BudgetRefused:
                return new Turn(Outcome(
                    RefreshOutcomeKind.BudgetRefused,
                    RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? RefreshMessages.BudgetSpent),
                    remoteRetryAt));

            default:
                return new Turn(
                    Outcome(remoteKind, RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? remoteKind.ToString()), remoteRetryAt),
                    SentRead: remoteKind is RefreshOutcomeKind.ReadFailed or RefreshOutcomeKind.TokenRefreshFailed);
        }
    }

    private JsonObject? TryParsePeerRefreshBody(ReadOnlySpan<byte> payload, AccountEmail account, MachineId machine)
    {
        if (payload.IsEmpty)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(payload) as JsonObject;
        }
        catch (JsonException exception)
        {
            LogRemoteMeshRefreshFailed(account.Value, machine.Value, "invalid JSON response (" + exception.Message + ")");
            return null;
        }
    }

    private static TimeSpan? ParseRetryAfterSeconds(JsonObject? body)
    {
        if (body?["retryAfterSeconds"] is not JsonValue value
            || !value.TryGetValue(out double seconds)
            || !double.IsFinite(seconds)
            || seconds <= 0)
        {
            return null;
        }

        double cappedSeconds = Math.Min(seconds, AnthropicEndpoints.MaximumRetryAfter.TotalSeconds);
        return TimeSpan.FromSeconds(cappedSeconds);
    }

    private async Task<IReadOnlyList<FleetHolder>> CollectActiveHoldersAsync(CancellationToken stopping)
    {
        if (_holderReader is not null)
        {
            return await _holderReader.ReadActiveHoldersAsync(stopping);
        }

        List<FleetHolder> holders = [];
        string localMachine = (_fleetRuntimeConfig?.Machine ?? MachineConfiguration.Default).Id.Value;

        if ((await _stateFile.ReadAccountBlockAsync(stopping))?.Email is AccountEmail live)
        {
            holders.Add(new FleetHolder(live, localMachine, PeerV2ImportHandler.LocalSideName.Value, Online: true, IsLocal: true));
        }

        if (_peers is not null)
        {
            foreach (Peer side in _peers.All)
            {
                Result<PeerDashboard, string> sideDash = await side.Instance.ReadDashboardAsync(stopping);
                if (sideDash.IsSuccess && sideDash.Value.LiveAccount is AccountEmail sideLive)
                {
                    holders.Add(new FleetHolder(sideLive, localMachine, side.Side.Value, Online: true, IsLocal: true));
                }
            }
        }

        if (_remotePeers is not null && _peerTelemetry is not null)
        {
            foreach (RemotePeerConfiguration peer in _remotePeers.All)
            {
                if (peer.Paused)
                {
                    continue;
                }

                PeerTelemetrySnapshot? telemetry = _peerTelemetry.TryGet(peer.Machine);
                if (telemetry is not { Online: true })
                {
                    continue;
                }

                foreach (PeerSideTelemetry side in telemetry.Sides)
                {
                    if (side.Online
                        && !string.IsNullOrWhiteSpace(side.LiveAccount)
                        && AccountEmail.Parse(side.LiveAccount) is { IsSuccess: true } parsed)
                    {
                        holders.Add(new FleetHolder(parsed.Value, peer.Machine.Value, side.Side, Online: true, IsLocal: false));
                    }
                }
            }
        }

        return holders;
    }

    private async Task<Turn> RemoteReadAsync(Candidate candidate, Peer peer, bool sentRead, CancellationToken stopping)
    {
        if (!_budget.TryReserve(candidate.Email))
        {
            return new Turn(BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await PaceReadAsync(candidate.Email, releaseOnCancel: true, stopping);
        }

        Result<PeerUsageRead, string> asked = await peer.Instance.ReadUsageAsync(candidate.Email, candidate.Expected, stopping);
        if (asked.IsFailure)
        {
            _budget.Release(candidate.Email);
            LogRemoteUnreachable(candidate.Email.Value, peer.Side.Value, asked.Error);
            return new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.SideUnreachable(peer.Side)));
        }

        PeerUsageRead read = asked.Value;
        switch (read.Outcome)
        {
            case PeerUsageOutcome.Read when read.Body is JsonObject answer:
                {
                    using var body = JsonDocument.Parse(answer.ToJsonString());
                    return await RecordReadAsync(candidate.Email, body.RootElement, read.CapturedAt, RefreshMessages.ReadBy(peer.Side));
                }

            case PeerUsageOutcome.SessionWillRefresh:
                _budget.RecordUnauthorized(candidate.Email);
                return new Turn(Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefreshOn(peer.Side)), SentRead: true);

            case PeerUsageOutcome.NotHeld:
                _budget.Release(candidate.Email);
                LogRemoteNotHeld(candidate.Email.Value, peer.Side.Value, read.Detail);
                return read.Detail == PeerUsageRead.NotOwnedDetail(candidate.Email) && await DropReplacedHolderAsync(candidate, peer, stopping)
                    ? new Turn(Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin))
                    : new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.NotHeldBy(peer.Side)));

            case PeerUsageOutcome.RateLimited:
                return RateLimitedTurn(candidate.Email, read.RetryAfter);

            default:
                LogReadFailed(candidate.Email.Value, read.Outcome.ToString(), read.Detail);
                return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedTransport), SentRead: true);
        }
    }

    private async Task<bool> DropReplacedHolderAsync(Candidate candidate, Peer peer, CancellationToken stopping)
    {
        Result<PeerDashboard, string> side = await peer.Instance.ReadDashboardAsync(stopping);
        if (candidate.FolderPath is not string folder
            || side.IsFailure
            || side.Value.LiveAccount is not AccountEmail replacement
            || replacement == candidate.Email
            || side.Value.LiveFingerprint is not RefreshTokenFingerprint replacing)
        {
            return false;
        }

        using IDisposable? permit = await _gate.TryAcquireAsync(_gateWait, CancellationToken.None);
        if (permit is null)
        {
            return false;
        }

        if (await HolderRecordFile.ReadAsync(folder, stopping) is not HolderRecord record
            || !_slots.IsLocalSideHolder(record, peer.Side)
            || record.Fingerprint != candidate.Expected
            || File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName))
            || _slots.HasTransitFile(folder)
            || _logins.IsRunningAgainst(folder))
        {
            return false;
        }

        await RecordSecondFamilyAcrossSlotsAsync(replacement, replacing, peer.Side, stopping);
        await _slots.ReleaseAsync(folder, CancellationToken.None);
        LogReplacedHolderDropped(candidate.Email.Value, peer.Side.Value, replacement.Value);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "remote mesh refresh of {Account} via {Machine} failed: {Reason}")]
    private partial void LogRemoteMeshRefreshFailed(string account, string machine, string reason);
}
