using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefreshRemoteReader
{
    private readonly QuotaRefreshContext _context;
    private readonly QuotaRefreshTelemetry _telemetry;
    private readonly Func<AccountEmail, JsonElement, DateTimeOffset?, string, Task<QuotaRefreshTurn>> _recordRead;
    private readonly ILogger _logger;

    public QuotaRefreshRemoteReader(
        QuotaRefreshContext context,
        QuotaRefreshTelemetry telemetry,
        Func<AccountEmail, JsonElement, DateTimeOffset?, string, Task<QuotaRefreshTurn>> recordRead)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(telemetry);
        ArgumentNullException.ThrowIfNull(recordRead);
        _context = context;
        _telemetry = telemetry;
        _recordRead = recordRead;
        _logger = context.Logger;
    }

    public async Task<QuotaRefreshTurn> RemoteMeshReadAsync(
        QuotaRefreshCandidate candidate,
        RemotePeerConfiguration peer,
        bool sentRead,
        CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        if (!_context.Records.Budget.TryReserve(candidate.Email))
        {
            return new QuotaRefreshTurn(_context.BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await _context.PaceReadAsync(candidate.Email, releaseOnCancel: true, stopping);
        }

        Result<PeerTransportResponse, string> response = await RequestMeshRefreshAsync(candidate, peer.Machine, stopping);
        if (response.IsFailure)
        {
            return MeshPeerUnreachable(candidate.Email, peer, response.Error);
        }

        int statusCode = response.Value.StatusCode;
        JsonObject? body = TryParsePeerRefreshBody(response.Value.Payload.Span, candidate.Email, peer.Machine);
        if (body is not null && PeerPayloadSanitizer.ContainsForbiddenSecretKey(body))
        {
            _context.Records.Budget.Release(candidate.Email);
            LogRemoteMeshRefreshFailed(candidate.Email.Value, peer.Machine.Value, "response failed sanitization check");
            return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedMalformed));
        }

        return statusCode switch
        {
            409 => MeshRefusalTurn(candidate.Email, peer, body),
            202 => new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.RemotePeerDetail(peer.Label, "refresh started on peer")), SentRead: true),
            >= 200 and < 300 when body is not null => await MeshAnswerTurnAsync(candidate.Email, peer, body),
            _ => MeshPeerUnreachable(candidate.Email, peer, "HTTP " + statusCode),
        };
    }

    public async Task<QuotaRefreshTurn> ReadExpiredLiveViaCliAsync(
        QuotaRefreshCandidate candidate,
        CredentialPair pair,
        bool sentRead,
        CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        if (_context.Calls.LiveUsage is null)
        {
            return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefresh));
        }

        if (!_context.Records.Budget.TryReserve(candidate.Email))
        {
            return new QuotaRefreshTurn(_context.BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await _context.PaceReadAsync(candidate.Email, releaseOnCancel: true, stopping);
        }

        LiveRead live = await LiveUsageRead.ReadExpiredAsync(_context.Calls.LiveUsage, _context.LiveSeatOf(candidate.Email, pair), _logger, stopping);
        if (live.Read.IsSuccess)
        {
            using JsonDocument body = live.Read.Value;
            return await _recordRead(candidate.Email, body.RootElement, live.CapturedAt, RefreshMessages.Read);
        }

        _context.Records.Budget.RecordUnauthorized(candidate.Email);
        return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefresh));
    }

    public async Task<QuotaRefreshTurn> RemoteReadAsync(
        QuotaRefreshCandidate candidate,
        Peer peer,
        bool sentRead,
        CancellationToken stopping)
    {
        if (!_context.Records.Budget.TryReserve(candidate.Email))
        {
            return new QuotaRefreshTurn(_context.BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await _context.PaceReadAsync(candidate.Email, releaseOnCancel: true, stopping);
        }

        Result<PeerUsageRead, string> asked = await peer.Instance.ReadUsageAsync(candidate.Email, candidate.Expected, stopping);
        if (asked.IsFailure)
        {
            _context.Records.Budget.Release(candidate.Email);
            LogRemoteUnreachable(candidate.Email.Value, peer.Side.Value, asked.Error);
            return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.SideUnreachable(peer.Side)));
        }

        PeerUsageRead read = asked.Value;
        switch (read.Outcome)
        {
            case PeerUsageOutcome.Read when read.Body is JsonObject answer:
                {
                    using var body = JsonDocument.Parse(answer.ToJsonString());
                    return await _recordRead(candidate.Email, body.RootElement, read.CapturedAt, RefreshMessages.ReadBy(peer.Side));
                }

            case PeerUsageOutcome.SessionWillRefresh:
                _context.Records.Budget.RecordUnauthorized(candidate.Email);
                return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefreshOn(peer.Side)), SentRead: true);

            case PeerUsageOutcome.NotHeld:
                _context.Records.Budget.Release(candidate.Email);
                LogRemoteNotHeld(candidate.Email.Value, peer.Side.Value, read.Detail);
                return read.Detail == PeerUsageRead.NotOwnedDetail(candidate.Email) && await DropReplacedHolderAsync(candidate, peer, stopping)
                    ? new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin))
                    : new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.NotHeldBy(peer.Side)));

            case PeerUsageOutcome.RateLimited:
                return _telemetry.RateLimitedTurn(candidate.Email, read.RetryAfter);

            default:
                _telemetry.LogUsageReadFailed(candidate.Email.Value, read.Outcome.ToString(), read.Detail);
                return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedTransport), SentRead: true);
        }
    }

    public async Task<(string SlotPath, CredentialPair Pair)?> FindPausedRetryCandidateAsync(
        AccountEmail account,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if ((await _context.Files.Profiles.ListAsync(cancellationToken)).FirstOrDefault(profile => profile.Email == account) is not ParkedProfile profile
            || (await _context.Records.RosterFile.ReadAsync(cancellationToken)).Find(account) is { Paused: true })
        {
            return null;
        }

        OAuthAccountBlock? liveAccount = await _context.Files.StateFile.ReadAccountBlockAsync(cancellationToken);
        WindowsHold hold = await _context.ResolveWindowsHoldAsync(liveAccount, await _context.LiveFingerprintAsync(cancellationToken), cancellationToken);
        IReadOnlyList<SessionFamilySlotDetail> slots = await TokenFamilySlotReader.ReadSlotsAsync(
            account, profile.FolderPath, hold, _context.Files.Slots, cancellationToken);

        (string SlotPath, CredentialPair Pair)? firstPaused = null;
        foreach (string slotPath in slots
            .Where(static slot => slot.EffectiveState == SlotState.Parked && slot.HasCredentials)
            .Select(static slot => slot.SlotPath))
        {
            if (await _context.Files.Pairs.TryReadParkedAsync(slotPath, cancellationToken) is not CredentialPair pair
                || _context.Files.Recovery.HasRecoveryFor(slotPath))
            {
                continue;
            }

            if (!_context.Records.State.IsLoginDead(account, pair.Fingerprint, now))
            {
                return null;
            }

            if (!_context.Records.State.IsLoginRejected(account, pair.Fingerprint))
            {
                firstPaused ??= (slotPath, pair);
            }
        }

        return firstPaused;
    }

    private Task<Result<PeerTransportResponse, string>> RequestMeshRefreshAsync(QuotaRefreshCandidate candidate, MachineId machine, CancellationToken stopping)
    {
        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["email"] = candidate.Email.Value,
            ["liveOnly"] = candidate.LiveOnly,
            ["wait"] = true,
        }.ToJsonString());
        return _context.Peers.Transport!.SendAsync(
            new PeerTransportRequest(
                new TargetId(machine, SideName.Windows),
                "POST /api/peer/refresh",
                payload,
                _context.Calls.Clock.GetUtcNow()),
            stopping);
    }

    private QuotaRefreshTurn MeshPeerUnreachable(AccountEmail account, RemotePeerConfiguration peer, string reason)
    {
        _context.Records.Budget.Release(account);
        LogRemoteMeshRefreshFailed(account.Value, peer.Machine.Value, reason);
        return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.RemotePeerUnreachable(peer.Label)));
    }

    private QuotaRefreshTurn MeshRefusalTurn(AccountEmail account, RemotePeerConfiguration peer, JsonObject? body)
    {
        JsonObject refusal = body ?? [];
        if (string.Equals(PeerSyncJson.Text(refusal, "refusal"), "RateLimited", StringComparison.OrdinalIgnoreCase))
        {
            return _telemetry.RateLimitedTurn(account, ParseRetryAfterSeconds(refusal));
        }

        _context.Records.Budget.Release(account);
        string detail = PeerSyncJson.Text(refusal, "message")
            ?? PeerSyncJson.Text(refusal, "error")
            ?? "refresh already running or paused";
        return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.RemotePeerDetail(peer.Label, detail)));
    }

    private async Task<QuotaRefreshTurn> MeshAnswerTurnAsync(AccountEmail account, RemotePeerConfiguration peer, JsonObject body)
    {
        if (PeerSyncJson.UsageSnapshotFromJson(body["snapshot"]) is UsageSnapshot remoteSnapshot
            && remoteSnapshot.Account == account)
        {
            UsageSnapshot merged = _context.Records.State.MergeSnapshot(remoteSnapshot);
            await _context.Records.Cache.MergeAsync(merged, CancellationToken.None);
        }

        if (!Enum.TryParse(PeerSyncJson.Text(body, "outcome"), ignoreCase: true, out RefreshOutcomeKind remoteKind))
        {
            remoteKind = body["snapshot"] is null ? RefreshOutcomeKind.HeldElsewhere : RefreshOutcomeKind.Read;
        }

        return MeshOutcomeTurn(account, peer, remoteKind, body);
    }

    private QuotaRefreshTurn MeshOutcomeTurn(AccountEmail account, RemotePeerConfiguration peer, RefreshOutcomeKind remoteKind, JsonObject body)
    {
        string? remoteMessage = PeerSyncJson.Text(body, "message");
        DateTimeOffset? remoteRetryAt = PeerSyncJson.ParseInstant(PeerSyncJson.Text(body, "retryAt"));
        switch (remoteKind)
        {
            case RefreshOutcomeKind.Read:
                return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.Read, RefreshMessages.ReadByRemotePeer(peer.Label)), SentRead: true);

            case RefreshOutcomeKind.RateLimited:
                TimeSpan? retryWait = remoteRetryAt is DateTimeOffset until ? until - _context.Calls.Clock.GetUtcNow() : null;
                return _telemetry.RateLimitedTurn(account, retryWait);

            case RefreshOutcomeKind.SessionWillRefresh:
                _context.Records.Budget.RecordUnauthorized(account);
                return new QuotaRefreshTurn(
                    _context.Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? RefreshMessages.SessionWillRefresh)),
                    SentRead: true);

            case RefreshOutcomeKind.BudgetRefused:
                return new QuotaRefreshTurn(_context.Outcome(
                    RefreshOutcomeKind.BudgetRefused,
                    RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? RefreshMessages.BudgetSpent),
                    remoteRetryAt));

            default:
                return new QuotaRefreshTurn(
                    _context.Outcome(remoteKind, RefreshMessages.RemotePeerDetail(peer.Label, remoteMessage ?? remoteKind.ToString()), remoteRetryAt),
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

    private async Task<bool> DropReplacedHolderAsync(QuotaRefreshCandidate candidate, Peer peer, CancellationToken stopping)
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

        using IDisposable? permit = await _context.Gate.Gate.TryAcquireAsync(_context.GateWait, CancellationToken.None);
        if (permit is null)
        {
            return false;
        }

        if (await HolderRecordFile.ReadAsync(folder, stopping) is not HolderRecord record
            || !_context.Files.Slots.IsLocalSideHolder(record, peer.Side)
            || record.Fingerprint != candidate.Expected
            || File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName))
            || _context.Files.Slots.HasTransitFile(folder)
            || _context.Gate.Logins.IsRunningAgainst(folder))
        {
            return false;
        }

        await RecordSecondFamilyAcrossSlotsAsync(replacement, replacing, peer.Side, stopping);
        await _context.Files.Slots.ReleaseAsync(folder, CancellationToken.None);
        LogReplacedHolderDropped(candidate.Email.Value, peer.Side.Value, replacement.Value);
        return true;
    }

    private async Task RecordSecondFamilyAcrossSlotsAsync(
        AccountEmail account,
        RefreshTokenFingerprint family,
        SideName side,
        CancellationToken stopping)
    {
        if ((await _context.Files.Profiles.ListAsync(stopping)).FirstOrDefault(profile => profile.Email == account) is not ParkedProfile profile)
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

        await _context.Files.Slots.SupersedeAsync(supersedeTarget, new HolderRecord(side, family, _context.Calls.Clock.GetUtcNow()), CancellationToken.None);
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
            return await _context.Files.Pairs.ReadParkedAsync(slotPath, stopping);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            LogSecondFamilyNotRecorded(account.Value, side.Value, exception);
            return null;
        }
    }

    private bool CanSupersede(AccountEmail account, string slotPath, CredentialPair parked) =>
        !File.Exists(SupersededFamilyFile.PathIn(slotPath))
        && !_context.Gate.Logins.IsRunningAgainst(slotPath)
        && !_context.Records.State.IsLoginRejected(account, parked.Fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "remote mesh refresh of {Account} via {Machine} failed: {Reason}")]
    private partial void LogRemoteMeshRefreshFailed(string account, string machine, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage read of {Account} through {Side} could not be made: {Reason}")]
    private partial void LogRemoteUnreachable(string account, string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} did not read {Account}: {Reason}")]
    private partial void LogRemoteNotHeld(string account, string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "holder record for {Account} dropped: {Side} released it and is live on {Replacement}, so no family of it is left; log it in again")]
    private partial void LogReplacedHolderDropped(string account, string side, string replacement);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on a second token family of {Account} ({Fingerprint}) made by its own CLI login; a switch of that side quarantines it")]
    private partial void LogSecondFamilyRecorded(string account, string side, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the parked pair of {Account} could not be read, so the login on {Side} was not recorded as a second family")]
    private partial void LogSecondFamilyNotRecorded(string account, string side, Exception exception);
}
