using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed partial class ParkedFamilyPullClient
{
    private const string TokenFamilyAlreadyHeld = "this machine already holds a credential pair of that token family";
    private static readonly TimeSpan _peerGateWait = TimeSpan.FromSeconds(2);

    private readonly IPeerTransport _transport;
    private readonly IPeerCrypto _crypto;
    private readonly RemotePeerRegistry _peers;
    private readonly FleetRuntimeConfig _runtimeConfig;
    private readonly PeerTelemetryCache _telemetryCache;
    private readonly PeerSyncTrigger _syncTrigger;
    private readonly SessionFamilyStore _sessionFamilies;
    private readonly ProfileFolderStore _profiles;
    private readonly ClaudeStateFile _stateFile;
    private readonly ICredentialPairStore _pairs;
    private readonly SharedStoreSlots _slots;
    private readonly CredentialMutationGate _gate;
    private readonly SwitchOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly ParkedFamilyHandoverRecovery _recovery;

    public ParkedFamilyPullClient(ParkedFamilyDependencies deps, ParkedFamilyHandoverRecovery recovery)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(recovery);
        _transport = deps.Channel.Mesh.Transport;
        _peers = deps.Channel.Mesh.Peers;
        _runtimeConfig = deps.Channel.Mesh.RuntimeConfig;
        _telemetryCache = deps.Channel.Mesh.Telemetry;
        _crypto = deps.Channel.Crypto;
        _syncTrigger = deps.Channel.SyncTrigger;
        _sessionFamilies = deps.SessionFamilies;
        _profiles = deps.Files.Profiles;
        _stateFile = deps.Files.StateFile;
        _pairs = deps.Files.Pairs;
        _slots = deps.Files.Slots;
        _gate = deps.Guards.Gate;
        _options = deps.Guards.Options;
        _clock = deps.Guards.Clock;
        _logger = deps.Logger;
        _recovery = recovery;
    }

    public async Task<Result<ParkedFamilyPullResult, string>> TryPullFromFleetAsync(
        AccountEmail email,
        CancellationToken cancellationToken,
        MachineId? excludePeer = null,
        MachineId? originatingPeer = null)
    {
        if (_runtimeConfig.SyncPaused)
        {
            return Result<ParkedFamilyPullResult, string>.Failure("sync is paused on this machine");
        }

        List<RemotePeerConfiguration> candidates =
        [
            .. SelectPullCandidatePeers(email).Where(peer => excludePeer is null || peer.Machine != excludePeer),
        ];
        if (candidates.Count == 0)
        {
            return Result<ParkedFamilyPullResult, string>.Failure("no online FullOperator peer advertises a spare parked family for " + email.Value);
        }

        string? lastError = null;
        foreach (RemotePeerConfiguration peer in candidates)
        {
            if (originatingPeer is MachineId origin)
            {
                LogTransitivePullAttempt(email.Value, peer.Machine.Value, origin.Value);
            }

            Result<ParkedFamilyPullResult, string> pulled = await TryPullFromPeerAsync(peer, email, originatingPeer, cancellationToken);
            if (pulled.IsSuccess)
            {
                return pulled;
            }

            lastError = pulled.Error;
        }

        return Result<ParkedFamilyPullResult, string>.Failure(lastError ?? "no peer could provide an idle parked family");
    }

    public async Task<Result<SessionFamilyId, string>> PromoteStagedFamilyAsync(
        AccountEmail email,
        string stagingDir,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_peerGateWait, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<SessionFamilyId, string>.Failure("another credential mutation is in progress");
            }

            CredentialPair? stagedPair = await StagedImportCredentialPairStore.ReadFreshAsync(stagedCredPath, cancellationToken);
            if (stagedPair is null || stagedPair.Fingerprint != fingerprint)
            {
                return Result<SessionFamilyId, string>.Failure("quarantined pulled credential is missing or fingerprint mismatched");
            }

            CredentialPair? livePair = await _pairs.TryReadLiveAsync(cancellationToken);
            if (await HoldsTokenFamilyUnguardedAsync(email, livePair, fingerprint, cancellationToken))
            {
                return Result<SessionFamilyId, string>.Failure(TokenFamilyAlreadyHeld);
            }

            ParkedProfile ensured = await _profiles.EnsureFolderAsync(email, cancellationToken);
            string accountFolder = ensured.FolderPath;

            string stagedProfilePath = Path.Combine(stagingDir, "profile.json");
            if (!File.Exists(Path.Combine(accountFolder, "profile.json")))
            {
                JsonObject? accountBlock = await SharedFileReader.TryReadJsonObjectAsync(stagedProfilePath, cancellationToken);
                if (accountBlock is not null && ParkedFamilyHandoverRecovery.TryValidateAccountBlock(accountBlock, email))
                {
                    await AtomicJsonFile.WriteAsync(Path.Combine(accountFolder, "profile.json"), accountBlock, CancellationToken.None);
                }
            }

            OAuthAccountBlock? stateBlock = await _stateFile.ReadAccountBlockAsync(cancellationToken);
            WindowsHold liveHold = await ResolveLiveHoldAsync(stateBlock, livePair, cancellationToken);
            IReadOnlyList<SessionFamilySlotDetail> existingSlots = await TokenFamilySlotReader.ReadSlotsAsync(
                email,
                accountFolder,
                liveHold,
                _slots,
                cancellationToken);

            SessionFamilyId targetFamily = ParkedFamilyHandoverRecovery.ChooseTargetFamily(existingSlots);
            string targetSlotPath = SessionFamilyStore.SlotPathFor(accountFolder, targetFamily);
            Directory.CreateDirectory(targetSlotPath);

            string destinationPath = Path.Combine(targetSlotPath, FileSystemCredentialPairStore.FileName);
            Result<string, string> moved = await ParkedFamilyHandoverRecovery.MoveFileSameVolumeAsync(
                stagedCredPath,
                destinationPath,
                "pulled family " + targetFamily.Value,
                CancellationToken.None);
            if (moved.IsFailure)
            {
                return Result<SessionFamilyId, string>.Failure(moved.Error);
            }

            ParkedFamilyHandoverRecovery.TryDeleteDirectory(stagingDir);
            return Result<SessionFamilyId, string>.Success(targetFamily);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private sealed record PullOffer(SealedPeerPayload Credentials, string PayloadSha256, JsonObject? Account);

    private async Task<Result<ParkedFamilyPullResult, string>> TryPullFromPeerAsync(
        RemotePeerConfiguration peer,
        AccountEmail email,
        MachineId? originatingPeer,
        CancellationToken cancellationToken)
    {
        Result<JsonObject, string> answered = await RequestPullAsync(peer.Machine, email, originatingPeer, cancellationToken);
        if (answered.IsFailure)
        {
            return Result<ParkedFamilyPullResult, string>.Failure(answered.Error);
        }

        JsonObject body = answered.Value;
        HandoffTicket ticket = new(
            PeerSyncJson.Text(body, "handoffId") ?? string.Empty,
            peer.Machine,
            email.Value,
            PeerSyncJson.Text(body, "fingerprint") ?? string.Empty);
        Result<PullOffer, string> offer = ReadPullOffer(ticket, body);
        if (offer.IsFailure)
        {
            return await RejectPullAsync(ticket, offer.Error);
        }

        _recovery.MarkInFlight(ticket.HandoffId);
        try
        {
            Result<string, string> stagedPath = await QuarantinePulledFamilyAsync(ticket, email, offer.Value, cancellationToken);
            return stagedPath.IsFailure
                ? await RejectPullAsync(ticket, stagedPath.Error)
                : await ConfirmPulledFamilyAsync(
                    peer, email, ticket with { Fingerprint = ticket.Fingerprint.Trim() }, stagedPath.Value, cancellationToken);
        }
        finally
        {
            _recovery.ClearInFlight(ticket.HandoffId);
        }
    }

    private async Task<Result<JsonObject, string>> RequestPullAsync(
        MachineId source,
        AccountEmail email,
        MachineId? originatingPeer,
        CancellationToken cancellationToken)
    {
        JsonObject requestBody = new() { ["email"] = email.Value };
        if (originatingPeer is MachineId origin)
        {
            requestBody["originatingPeer"] = origin.Value;
        }

        byte[] requestPayload = Encoding.UTF8.GetBytes(requestBody.ToJsonString());
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(source, SideName.Windows), "POST /api/peer/families/pull", requestPayload, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure)
        {
            return Result<JsonObject, string>.Failure(response.Error);
        }

        if (!ParkedFamilyHandoverRecovery.IsSuccessStatus(response.Value))
        {
            return Result<JsonObject, string>.Failure(
                "peer refused family pull with HTTP " + response.Value.StatusCode.ToString(CultureInfo.InvariantCulture));
        }

        try
        {
            return JsonNode.Parse(response.Value.Payload.Span) is JsonObject body
                ? Result<JsonObject, string>.Success(body)
                : Result<JsonObject, string>.Failure("pull response is missing required fields");
        }
        catch (JsonException exception)
        {
            return Result<JsonObject, string>.Failure("invalid pull response: " + exception.Message);
        }
    }

    private static Result<PullOffer, string> ReadPullOffer(HandoffTicket ticket, JsonObject body)
    {
        PeerV2Protocol.SealedPayloadWire? sealedWire;
        try
        {
            sealedWire = body["sealedCredentials"]?.Deserialize<PeerV2Protocol.SealedPayloadWire>(PeerV2Protocol.JsonOptions);
        }
        catch (JsonException exception)
        {
            return Result<PullOffer, string>.Failure("invalid sealed credentials payload: " + exception.Message);
        }

        return ParkedFamilyHandoverRecovery.IsValidHandoffId(ticket.HandoffId)
            && !string.IsNullOrWhiteSpace(ticket.Fingerprint)
            && PeerSyncJson.Text(body, "payloadSha256") is string payloadSha256
            && !string.IsNullOrWhiteSpace(payloadSha256)
            && PeerV2Protocol.FromWire(sealedWire) is { IsSuccess: true } credentials
                ? Result<PullOffer, string>.Success(new PullOffer(credentials.Value, payloadSha256, body["account"] as JsonObject))
                : Result<PullOffer, string>.Failure("pull response is missing required fields");
    }

    private async Task<Result<ParkedFamilyPullResult, string>> RejectPullAsync(HandoffTicket ticket, string reason)
    {
        if (ParkedFamilyHandoverRecovery.IsValidHandoffId(ticket.HandoffId))
        {
            _ = await _recovery.SendAckAsync(ticket, accepted: false, CancellationToken.None);
        }

        return Result<ParkedFamilyPullResult, string>.Failure(reason);
    }

    private async Task<Result<string, string>> QuarantinePulledFamilyAsync(
        HandoffTicket ticket,
        AccountEmail email,
        PullOffer offer,
        CancellationToken cancellationToken)
    {
        Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(
            offer.Credentials, ticket.SourceMachine, ParkedFamilyHandover.PullAad(ticket.HandoffId, ticket.Email, ticket.Fingerprint));
        if (unsealed.IsFailure)
        {
            return Result<string, string>.Failure("could not unseal pulled family: " + unsealed.Error);
        }

        byte[] plaintext = unsealed.Value.ToArray();
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsMemory(unsealed.Value).Span);
        try
        {
            RefreshTokenFingerprint expected = new(ticket.Fingerprint.Trim());
            if (PulledPairProblem(plaintext, offer.PayloadSha256, expected) is string problem)
            {
                return Result<string, string>.Failure(problem);
            }

            Result<Unit, string> familyCheck = await EnsureTokenFamilyNotHeldLocallyAsync(email, expected, cancellationToken);
            if (familyCheck.IsFailure)
            {
                return Result<string, string>.Failure(familyCheck.Error);
            }

            HandoffTicket verified = ticket with { Fingerprint = expected.Sha256Hex };
            Result<string, string> staged = await StagePulledPairAsync(verified, email, plaintext, offer.Account, cancellationToken);
            return staged.IsFailure
                ? staged
                : await RecordUnconfirmedAckAsync(verified, staged.Value);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static string? PulledPairProblem(byte[] plaintext, string payloadSha256, RefreshTokenFingerprint expected)
    {
        string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(plaintext));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actualSha256), Encoding.UTF8.GetBytes(payloadSha256.Trim().ToLowerInvariant())))
        {
            return "pulled credential SHA-256 verification failed";
        }

        try
        {
            return JsonNode.Parse(plaintext) is JsonObject credentials
                && CredentialPair.FromJson(credentials) is { IsSuccess: true } pair
                && pair.Value.Fingerprint == expected
                    ? null
                    : "pulled credential fingerprint verification failed";
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return "pulled credential payload is not valid JSON: " + exception.Message;
        }
    }

    private async Task<Result<string, string>> RecordUnconfirmedAckAsync(HandoffTicket ticket, string stagedPath)
    {
        try
        {
            await _recovery.WritePendingAckAsync(ticket, stagedPath, confirmed: false, CancellationToken.None);
            return Result<string, string>.Success(stagedPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ParkedFamilyHandoverRecovery.TryDeleteDirectory(_recovery.RequesterStagingDirectory(ticket.HandoffId));
            return Result<string, string>.Failure("could not persist pending handoff ack: " + exception.Message);
        }
    }

    private async Task<Result<ParkedFamilyPullResult, string>> ConfirmPulledFamilyAsync(
        RemotePeerConfiguration peer,
        AccountEmail email,
        HandoffTicket ticket,
        string stagedPath,
        CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> acked = await _recovery.SendAckAsync(ticket, accepted: true, cancellationToken);
        if (acked.IsSuccess && ParkedFamilyHandoverRecovery.IsSuccessStatus(acked.Value))
        {
            return await InstallPulledFamilyAsync(peer, email, ticket, stagedPath);
        }

        if (acked.IsSuccess && ParkedFamilyHandoverRecovery.IsTerminalAckRejection(acked.Value))
        {
            ParkedFamilyHandoverRecovery.TryDeleteDirectory(_recovery.RequesterStagingDirectory(ticket.HandoffId));
            _recovery.DeletePendingAck(ticket.HandoffId);
            return Result<ParkedFamilyPullResult, string>.Failure(acked.Value.StatusCode == 409
                ? "handoff expired on source peer before ack; quarantined copy removed to prevent token duplication"
                : "source peer rejected handoff ack with HTTP " + acked.Value.StatusCode.ToString(CultureInfo.InvariantCulture) + "; quarantined copy removed");
        }

        string detail = acked.IsFailure
            ? acked.Error
            : "HTTP " + acked.Value.StatusCode.ToString(CultureInfo.InvariantCulture);
        LogHandoffAckDeferred(email.Value, peer.Machine.Value, ticket.HandoffId, detail);
        return Result<ParkedFamilyPullResult, string>.Failure(
            "handoff ack could not be confirmed by source peer (" + detail + "); pulled family remains quarantined pending reconciliation");
    }

    private async Task<Result<ParkedFamilyPullResult, string>> InstallPulledFamilyAsync(
        RemotePeerConfiguration peer,
        AccountEmail email,
        HandoffTicket ticket,
        string stagedPath)
    {
        await _recovery.TryMarkPendingAckConfirmedAsync(ticket, stagedPath);

        Result<SessionFamilyId, string> promoted = await PromoteStagedFamilyAsync(
            email,
            _recovery.RequesterStagingDirectory(ticket.HandoffId),
            new RefreshTokenFingerprint(ticket.Fingerprint),
            CancellationToken.None);
        if (promoted.IsFailure)
        {
            return Result<ParkedFamilyPullResult, string>.Failure(promoted.Error);
        }

        _recovery.DeletePendingAck(ticket.HandoffId);
        _syncTrigger.NotifyLocalMutation();
        _recovery.LogInstalled(email.Value, promoted.Value.Value, peer.Machine.Value, ticket.HandoffId);
        return Result<ParkedFamilyPullResult, string>.Success(
            new ParkedFamilyPullResult(peer.Machine, peer.Label, promoted.Value, ticket.HandoffId));
    }

    private async Task<Result<Unit, string>> EnsureTokenFamilyNotHeldLocallyAsync(
        AccountEmail email,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        using IDisposable? permit = await _gate.TryAcquireAsync(_peerGateWait, cancellationToken);
        if (permit is null)
        {
            return Result<Unit, string>.Failure("another credential mutation is in progress");
        }

        CredentialPair? livePair = await _pairs.TryReadLiveAsync(cancellationToken);
        return await HoldsTokenFamilyUnguardedAsync(email, livePair, fingerprint, cancellationToken)
            ? Result<Unit, string>.Failure(TokenFamilyAlreadyHeld)
            : Result<Unit, string>.Success(Unit.Value);
    }

    private async Task<bool> HoldsTokenFamilyUnguardedAsync(
        AccountEmail email,
        CredentialPair? livePair,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken) =>
        (await _sessionFamilies.CollectKnownFingerprintsAsync(email, livePair, _pairs, cancellationToken)).Contains(fingerprint);

    private Task<WindowsHold> ResolveLiveHoldAsync(
        OAuthAccountBlock? stateBlock,
        CredentialPair? livePair,
        CancellationToken cancellationToken) =>
        new WindowsHoldResolver(
            _profiles,
            new LiveOwnerRecord(_options.AppDataDirectory, _clock, NullLogger.Instance),
            _slots.LocalMachine).ResolveAsync(stateBlock, livePair?.Fingerprint, cancellationToken);

    private async Task<Result<string, string>> StagePulledPairAsync(
        HandoffTicket ticket,
        AccountEmail email,
        byte[] plaintext,
        JsonObject? accountBlock,
        CancellationToken cancellationToken)
    {
        string stagingDir = _recovery.RequesterStagingDirectory(ticket.HandoffId);
        string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);
        try
        {
            Directory.CreateDirectory(stagingDir);
            AtomicBytesFile.WriteOwnerOnly(stagedCredPath, plaintext);

            CredentialPair? verified = await StagedImportCredentialPairStore.ReadFreshAsync(stagedCredPath, cancellationToken);
            if (verified is null || verified.Fingerprint != new RefreshTokenFingerprint(ticket.Fingerprint))
            {
                ParkedFamilyHandoverRecovery.TryDeleteDirectory(stagingDir);
                return Result<string, string>.Failure("staged pulled credential failed read-back verification");
            }

            if (accountBlock is not null && ParkedFamilyHandoverRecovery.TryValidateAccountBlock(accountBlock, email))
            {
                await AtomicJsonFile.WriteAsync(
                    Path.Combine(stagingDir, "profile.json"),
                    accountBlock.DeepClone().AsObject(),
                    CancellationToken.None);
            }

            return Result<string, string>.Success(stagedCredPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ParkedFamilyHandoverRecovery.TryDeleteDirectory(stagingDir);
            return Result<string, string>.Failure("could not stage pulled family: " + exception.Message);
        }
    }

    private List<RemotePeerConfiguration> SelectPullCandidatePeers(AccountEmail email)
    {
        List<RemotePeerConfiguration> advertised = [];
        foreach (RemotePeerConfiguration peer in _peers.All)
        {
            if (peer.Paused || !PeerScopePolicy.CanPullParkedFamily(peer.Policy.Scope))
            {
                continue;
            }

            PeerTelemetrySnapshot? snapshot = _telemetryCache.TryGet(peer.Machine);
            if (snapshot is { Online: true }
                && snapshot.ParkedPullableAccounts is not null
                && snapshot.ParkedPullableAccounts.Any(account => string.Equals(account, email.Value, StringComparison.OrdinalIgnoreCase)))
            {
                advertised.Add(peer);
            }
        }

        return advertised;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deferred handoff ack for {Account} from peer {Machine} (handoff {HandoffId}): {Reason}; pulled copy remains quarantined")]
    private partial void LogHandoffAckDeferred(string account, string machine, string handoffId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Attempting transitive parked-family pull for {Account} from peer {SourceMachine} on behalf of originating peer {OriginatingMachine}")]
    private partial void LogTransitivePullAttempt(string account, string sourceMachine, string originatingMachine);
}
