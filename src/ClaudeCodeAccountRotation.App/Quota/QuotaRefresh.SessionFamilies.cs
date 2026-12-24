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
        foreach (string slotPath in slots
            .Where(static slot => slot.EffectiveState == SlotState.Parked && slot.HasCredentials)
            .Select(static slot => slot.SlotPath))
        {
            if (await _pairs.TryReadParkedAsync(slotPath, cancellationToken) is not CredentialPair pair
                || _recovery.HasRecoveryFor(slotPath))
            {
                continue;
            }

            if (!_state.IsLoginDead(account, pair.Fingerprint, now))
            {
                return null;
            }

            if (!_state.IsLoginRejected(account, pair.Fingerprint))
            {
                firstPaused ??= (slotPath, pair);
            }
        }

        return firstPaused;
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

            if (await ReadParkedForSupersedeAsync(account, slotPath, side, stopping) is not CredentialPair parked)
            {
                continue;
            }

            if (parked.Fingerprint == family)
            {
                return;
            }

            if (supersedeTarget is null && CanSupersede(account, slotPath, parked))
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

    private async Task<CredentialPair?> ReadParkedForSupersedeAsync(
        AccountEmail account,
        string slotPath,
        SideName side,
        CancellationToken stopping)
    {
        if (!File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName)))
        {
            return null;
        }

        try
        {
            return await _pairs.ReadParkedAsync(slotPath, stopping);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            LogSecondFamilyNotRecorded(account.Value, side.Value, exception);
            return null;
        }
    }

    private bool CanSupersede(AccountEmail account, string slotPath, CredentialPair parked) =>
        !File.Exists(SupersededFamilyFile.PathIn(slotPath))
        && !_logins.IsRunningAgainst(slotPath)
        && !_state.IsLoginRejected(account, parked.Fingerprint);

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
            LiveSeatOf(candidate.Email, pair),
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
}
