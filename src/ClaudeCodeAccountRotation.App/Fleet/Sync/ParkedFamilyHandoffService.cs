using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

/// <summary>Outcome of pulling an idle parked OAuth session family from an online peer.</summary>
internal sealed record ParkedFamilyPullResult(
    MachineId SourceMachine,
    string SourceLabel,
    SessionFamilyId InstalledFamily,
    string HandoffId);

/// <summary>HTTP-style response from handling a peer-v2 parked-family pull or ack request.</summary>
internal sealed record HandoffEndpointResult(int StatusCode, JsonObject Body);

/// <summary>
/// Crash-safe two-phase on-demand handoff of an idle parked OAuth session family
/// between <see cref="PeerScope.FullOperator"/> peers over ECDH/AES-256-GCM.
/// Never touches a live Windows or WSL family and never duplicates a refresh token.
/// </summary>
internal sealed partial class ParkedFamilyHandoffService
{
    public const string HandoffTransitDirectoryName = "handoff";
    public const string RequesterStagingDirectoryName = "handoff-incoming";
    public const string PendingAcksDirectoryName = "pending-handoff-acks";
    public const string RetiredReceiptsFileName = "retired-handoff-receipts.json";
    public static readonly TimeSpan DefaultHandoffTimeout = TimeSpan.FromSeconds(60);
    private const string LineageAlreadyHeld = "this machine already holds a credential pair of that token family";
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
    private readonly QuotaState _quota;
    private readonly RecoveryFiles _recovery;
    private readonly ILoginSessionRunner _logins;
    private readonly CredentialMutationGate _gate;
    private readonly SwitchOptions _options;
    private readonly PeerRegistry _localPeers;
    private readonly TimeProvider _clock;
    private readonly ILogger<ParkedFamilyHandoffService> _logger;
    private readonly Lock _retiredLock = new();
    private readonly Dictionary<string, (MachineId Requester, DateTimeOffset RetiredAt)> _retiredReceipts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlightHandoffs = new(StringComparer.Ordinal);
    private bool _retiredReceiptsLoaded;

    public ParkedFamilyHandoffService(
        IPeerTransport transport,
        IPeerCrypto crypto,
        RemotePeerRegistry peers,
        FleetRuntimeConfig runtimeConfig,
        PeerTelemetryCache telemetryCache,
        PeerSyncTrigger syncTrigger,
        SessionFamilyStore sessionFamilies,
        ProfileFolderStore profiles,
        ClaudeStateFile stateFile,
        ICredentialPairStore pairs,
        SharedStoreSlots slots,
        QuotaState quota,
        RecoveryFiles recovery,
        ILoginSessionRunner logins,
        CredentialMutationGate gate,
        SwitchOptions options,
        PeerRegistry localPeers,
        TimeProvider clock,
        ILogger<ParkedFamilyHandoffService> logger)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentNullException.ThrowIfNull(runtimeConfig);
        ArgumentNullException.ThrowIfNull(telemetryCache);
        ArgumentNullException.ThrowIfNull(syncTrigger);
        ArgumentNullException.ThrowIfNull(sessionFamilies);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(recovery);
        ArgumentNullException.ThrowIfNull(logins);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(localPeers);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _transport = transport;
        _crypto = crypto;
        _peers = peers;
        _runtimeConfig = runtimeConfig;
        _telemetryCache = telemetryCache;
        _syncTrigger = syncTrigger;
        _sessionFamilies = sessionFamilies;
        _profiles = profiles;
        _stateFile = stateFile;
        _pairs = pairs;
        _slots = slots;
        _quota = quota;
        _recovery = recovery;
        _logins = logins;
        _gate = gate;
        _options = options;
        _localPeers = localPeers;
        _clock = clock;
        _logger = logger;
    }

    internal TimeSpan HandoffTimeout { get; init; } = DefaultHandoffTimeout;

    public static byte[] PullAad(string handoffId, string email, string fingerprint) =>
        Encoding.UTF8.GetBytes("peer-v2-family-pull:" + handoffId + ":" + email + ":" + fingerprint);

    /// <summary>
    /// Source-peer handler for <c>POST /api/peer/v2/families/pull</c>: verifies an
    /// idle parked family exists, stages it atomically out of its slot, seals it
    /// to the requester's pinned encryption SPKI, and returns the handoff envelope.
    /// </summary>
    public async Task<HandoffEndpointResult> HandlePullRequestAsync(
        AuthenticatedPeerContext caller,
        JsonObject body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);

        if (_runtimeConfig.SyncPaused || caller.Peer.Paused)
        {
            return Refused(409, "peer sync is paused");
        }

        Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(PeerSyncJson.Text(body, "email") ?? string.Empty);
        if (parsedEmail.IsFailure)
        {
            return Refused(400, parsedEmail.Error);
        }

        string? originatingText = PeerSyncJson.Text(body, "originatingPeer");
        if (!string.IsNullOrWhiteSpace(originatingText))
        {
            Result<MachineId, string> parsedOrigin = MachineId.Parse(originatingText);
            if (parsedOrigin.IsFailure)
            {
                return Refused(400, "invalid originatingPeer: " + parsedOrigin.Error);
            }

            RemotePeerConfiguration? originPeer = _peers.All.FirstOrDefault(p => p.Machine == parsedOrigin.Value);
            if (originPeer is null || originPeer.Paused || !PeerScopePolicy.CanPullParkedFamily(originPeer.Policy.Scope))
            {
                LogTransitivePullRefused(parsedEmail.Value.Value, caller.Peer.Machine.Value, parsedOrigin.Value.Value);
                return Refused(403, "originating peer is not paired with FullOperator scope on this machine");
            }

            LogTransitivePullAccepted(parsedEmail.Value.Value, caller.Peer.Machine.Value, parsedOrigin.Value.Value);
        }

        AccountEmail email = parsedEmail.Value;
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_peerGateWait, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Refused(503, "another credential mutation is in progress");
            }

            DateTimeOffset now = _clock.GetUtcNow();
            await ReclaimExpiredStagedUnguardedAsync(now, cancellationToken);

            Result<StagedPullCandidate, string> selected = await SelectIdleParkedCandidateUnguardedAsync(email, now, cancellationToken);
            if (selected.IsFailure)
            {
                return new HandoffEndpointResult(409, new JsonObject { ["error"] = selected.Error, ["refusal"] = "NoParkedFamilyAvailable" });
            }

            StagedPullCandidate candidate = selected.Value;
            string handoffId = Guid.NewGuid().ToString("N");
            string stagingDir = HandoffDirectory(handoffId);
            string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);
            string metadataPath = Path.Combine(stagingDir, "handoff.json");
            DateTimeOffset expiresAt = now + HandoffTimeout;

            Directory.CreateDirectory(stagingDir);
            JsonObject metadata = new()
            {
                ["handoffId"] = handoffId,
                ["email"] = email.Value,
                ["requesterMachine"] = caller.Peer.Machine.Value,
                ["sourceSlotPath"] = candidate.SlotPath,
                ["familyId"] = candidate.FamilyId.Value,
                ["fingerprint"] = candidate.Pair.Fingerprint.Sha256Hex,
                ["stagedAt"] = PeerSyncJson.FormatInstant(now),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expiresAt),
            };
            await AtomicJsonFile.WriteAsync(metadataPath, metadata, CancellationToken.None);

            string sourceCredPath = Path.Combine(candidate.SlotPath, FileSystemCredentialPairStore.FileName);
            Result<string, string> moved = await MoveFileSameVolumeAsync(sourceCredPath, stagedCredPath, "handoff staging", cancellationToken);
            if (moved.IsFailure)
            {
                if (!File.Exists(stagedCredPath))
                {
                    TryDeleteDirectory(stagingDir);
                }

                return Refused(409, moved.Error);
            }

            string payloadSha256;
            PeerV2Protocol.SealedPayloadWire sealedWire;
            OAuthAccountBlock? accountBlock;
            try
            {
                byte[] rawBytes = await SharedFileReader.ReadAllBytesAsync(stagedCredPath, cancellationToken);
                try
                {
                    payloadSha256 = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
                    byte[] aad = PullAad(handoffId, email.Value, candidate.Pair.Fingerprint.Sha256Hex);
                    Result<SealedPeerPayload, string> sealedResult = _crypto.Seal(rawBytes, caller.Peer.Machine, aad);
                    if (sealedResult.IsFailure)
                    {
                        await ReclaimSingleStagedUnguardedAsync(stagingDir, candidate.SlotPath, candidate.Pair.Fingerprint, CancellationToken.None);
                        return Refused(409, sealedResult.Error);
                    }

                    sealedWire = PeerV2Protocol.ToWire(sealedResult.Value);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(rawBytes);
                }

                accountBlock = await _profiles.ReadAccountAsync(candidate.AccountFolder, cancellationToken);
            }
            catch
            {
                await ReclaimSingleStagedUnguardedAsync(stagingDir, candidate.SlotPath, candidate.Pair.Fingerprint, CancellationToken.None);
                throw;
            }

            JsonObject response = new()
            {
                ["handoffId"] = handoffId,
                ["email"] = email.Value,
                ["fingerprint"] = candidate.Pair.Fingerprint.Sha256Hex,
                ["payloadSha256"] = payloadSha256,
                ["account"] = accountBlock?.Raw.DeepClone().AsObject(),
                ["sealedCredentials"] = JsonSerializer.SerializeToNode(sealedWire, PeerV2Protocol.JsonOptions),
                ["expiresAt"] = PeerSyncJson.FormatInstant(expiresAt),
            };
            LogParkedFamilyStaged(email.Value, candidate.FamilyId.Value, caller.Peer.Machine.Value, handoffId);
            return new HandoffEndpointResult(200, response);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    /// <summary>
    /// Source-peer handler for <c>POST /api/peer/v2/families/pull/ack</c>: permanently
    /// retires the staged copy on commit (<c>accepted: true</c>), or reclaims it back
    /// into its original slot on abort (<c>accepted: false</c>).
    /// </summary>
    public async Task<HandoffEndpointResult> HandlePullAckAsync(
        AuthenticatedPeerContext caller,
        JsonObject body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);

        string? handoffId = PeerSyncJson.Text(body, "handoffId");
        if (!IsValidHandoffId(handoffId))
        {
            return Refused(400, "invalid handoffId");
        }

        if (!body.TryGetPropertyValue("accepted", out JsonNode? acceptedNode)
            || acceptedNode is not JsonValue acceptedValue
            || acceptedValue.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Refused(400, "accepted must be a boolean");
        }

        bool accepted = acceptedValue.GetValue<bool>();
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_peerGateWait, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Refused(503, "another credential mutation is in progress");
            }

            string stagingDir = HandoffDirectory(handoffId!);
            string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);
            string metadataPath = Path.Combine(stagingDir, "handoff.json");

            Result<Unit, string> loadedReceipts = await EnsureRetiredReceiptsLoadedUnguardedAsync(cancellationToken);
            if (loadedReceipts.IsFailure)
            {
                return Refused(500, loadedReceipts.Error);
            }

            if (TryGetRetiredReceipt(handoffId!, out (MachineId Requester, DateTimeOffset RetiredAt) receipt))
            {
                if (receipt.Requester != caller.Peer.Machine)
                {
                    return Refused(403, "handoff belongs to another peer");
                }

                if (Directory.Exists(stagingDir))
                {
                    TryDeleteFile(stagedCredPath);
                    TryDeleteDirectory(stagingDir);
                }

                return accepted
                    ? new HandoffEndpointResult(200, new JsonObject { ["retired"] = true, ["alreadyRetired"] = true })
                    : new HandoffEndpointResult(409, new JsonObject { ["error"] = "handoff was already retired", ["retired"] = true });
            }

            if (!File.Exists(metadataPath))
            {
                return new HandoffEndpointResult(409, new JsonObject { ["error"] = "handoff expired and was reclaimed", ["reclaimed"] = true });
            }

            JsonObject? meta = await SharedFileReader.TryReadJsonObjectAsync(metadataPath, cancellationToken);
            if (meta is null || PeerSyncJson.Text(meta, "requesterMachine") is not string requesterText
                || MachineId.Parse(requesterText) is not { IsSuccess: true } requester)
            {
                return Refused(409, "staged handoff metadata is unreadable");
            }

            if (requester.Value != caller.Peer.Machine)
            {
                return Refused(403, "handoff belongs to another peer");
            }

            string sourceSlotPath = PeerSyncJson.Text(meta, "sourceSlotPath") ?? string.Empty;
            string emailText = PeerSyncJson.Text(meta, "email") ?? string.Empty;
            string familyText = PeerSyncJson.Text(meta, "familyId") ?? SessionFamilyId.Default.Value;
            string fingerprintText = PeerSyncJson.Text(meta, "fingerprint") ?? string.Empty;

            if (!accepted)
            {
                await ReclaimSingleStagedUnguardedAsync(stagingDir, sourceSlotPath, new RefreshTokenFingerprint(fingerprintText), CancellationToken.None);
                return new HandoffEndpointResult(200, new JsonObject { ["reclaimed"] = true });
            }

            DateTimeOffset now = _clock.GetUtcNow();
            Result<Unit, string> savedReceipt = await SaveRetiredReceiptAsync(handoffId!, caller.Peer.Machine, now, CancellationToken.None);
            if (savedReceipt.IsFailure)
            {
                return Refused(500, savedReceipt.Error);
            }

            TryDeleteFile(stagedCredPath);
            TryDeleteDirectory(stagingDir);
            if (SessionFamilyId.Parse(familyText) is { IsSuccess: true } family
                && !family.Value.IsDefault
                && AccountEmail.Parse(emailText) is { IsSuccess: true } account)
            {
                _ = _sessionFamilies.DeleteIdleFamily(_profiles.FolderPathFor(account.Value), family.Value);
            }

            _syncTrigger.NotifyLocalMutation();
            LogParkedFamilyRetired(emailText, caller.Peer.Machine.Value, handoffId!);
            return new HandoffEndpointResult(200, new JsonObject { ["retired"] = true });
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private static HandoffEndpointResult Refused(int statusCode, string error) =>
        new(statusCode, new JsonObject { ["error"] = error });

    /// <summary>
    /// Requester entry point: attempts to pull an idle parked session family for
    /// <paramref name="email"/> from an online <see cref="PeerScope.FullOperator"/>
    /// peer that advertises one, installing it atomically into the local
    /// <see cref="SessionFamilyStore"/> and acknowledging retirement on the source.
    /// </summary>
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

    /// <summary>
    /// Reclaims expired staged handoffs on this source peer and replays any pending
    /// acks left by a crash between local install and ack delivery.
    /// </summary>
    public async Task<(int Reclaimed, int AcksReplayed)> ReconcileAsync(CancellationToken cancellationToken)
    {
        int reclaimed = 0;
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
                reclaimed = await ReclaimExpiredStagedUnguardedAsync(_clock.GetUtcNow(), cancellationToken);
            }
            catch (TimeoutException exception)
            {
                _ = exception;
            }
        }
        finally
        {
            permit?.Dispose();
        }

        int acksReplayed = await ReplayPendingAcksAsync(cancellationToken);
        return (reclaimed, acksReplayed);
    }

    private async Task<Result<ParkedFamilyPullResult, string>> TryPullFromPeerAsync(
        RemotePeerConfiguration peer,
        AccountEmail email,
        MachineId? originatingPeer,
        CancellationToken cancellationToken)
    {
        TargetId target = new(peer.Machine, SideName.Windows);
        JsonObject requestBody = new() { ["email"] = email.Value };
        if (originatingPeer is MachineId origin)
        {
            requestBody["originatingPeer"] = origin.Value;
        }

        byte[] requestPayload = Encoding.UTF8.GetBytes(requestBody.ToJsonString());
        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(target, "POST /api/peer/v2/families/pull", requestPayload, _clock.GetUtcNow()),
            cancellationToken);
        if (response.IsFailure || response.Value.StatusCode is < 200 or >= 300)
        {
            return Result<ParkedFamilyPullResult, string>.Failure(
                response.IsFailure ? response.Error : "peer refused family pull with HTTP " + response.Value.StatusCode.ToString(CultureInfo.InvariantCulture));
        }

        JsonObject? body;
        try
        {
            body = JsonNode.Parse(response.Value.Payload.Span) as JsonObject;
        }
        catch (JsonException exception)
        {
            return Result<ParkedFamilyPullResult, string>.Failure("invalid pull response: " + exception.Message);
        }

        if (body is null)
        {
            return Result<ParkedFamilyPullResult, string>.Failure("pull response is missing required fields");
        }

        string? handoffId = PeerSyncJson.Text(body, "handoffId");
        string? fingerprintText = PeerSyncJson.Text(body, "fingerprint");
        string? expectedSha256 = PeerSyncJson.Text(body, "payloadSha256");

        async Task<Result<ParkedFamilyPullResult, string>> RejectAsync(string fingerprint, string reason)
        {
            if (IsValidHandoffId(handoffId))
            {
                await SendAckBestEffortAsync(peer.Machine, handoffId!, email.Value, fingerprint, accepted: false, CancellationToken.None);
            }

            return Result<ParkedFamilyPullResult, string>.Failure(reason);
        }

        PeerV2Protocol.SealedPayloadWire? sealedWire = null;
        if (body["sealedCredentials"] is JsonNode sealedNode)
        {
            try
            {
                sealedWire = sealedNode.Deserialize<PeerV2Protocol.SealedPayloadWire>(PeerV2Protocol.JsonOptions);
            }
            catch (JsonException exception)
            {
                return await RejectAsync(fingerprintText ?? string.Empty, "invalid sealed credentials payload: " + exception.Message);
            }
        }

        if (!IsValidHandoffId(handoffId)
            || string.IsNullOrWhiteSpace(fingerprintText)
            || string.IsNullOrWhiteSpace(expectedSha256)
            || PeerV2Protocol.FromWire(sealedWire) is not { IsSuccess: true } sealedPayload)
        {
            return await RejectAsync(fingerprintText ?? string.Empty, "pull response is missing required fields");
        }

        _inFlightHandoffs[handoffId!] = 0;
        try
        {
            byte[] aad = PullAad(handoffId!, email.Value, fingerprintText);
            Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(sealedPayload.Value, peer.Machine, aad);
            if (unsealed.IsFailure)
            {
                return await RejectAsync(fingerprintText, "could not unseal pulled family: " + unsealed.Error);
            }

            byte[] plaintext = unsealed.Value.ToArray();
            try
            {
                string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(plaintext));
                if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actualSha256), Encoding.UTF8.GetBytes(expectedSha256.Trim().ToLowerInvariant())))
                {
                    return await RejectAsync(fingerprintText, "pulled credential SHA-256 verification failed");
                }

                CredentialPair? parsedPair;
                try
                {
                    parsedPair = JsonNode.Parse(plaintext) is JsonObject credObj
                        && CredentialPair.FromJson(credObj) is { IsSuccess: true } validPair
                        ? validPair.Value
                        : null;
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
                {
                    return await RejectAsync(fingerprintText, "pulled credential payload is not valid JSON: " + exception.Message);
                }
                RefreshTokenFingerprint expectedFp = new(fingerprintText.Trim());
                if (parsedPair is null || parsedPair.Fingerprint != expectedFp)
                {
                    return await RejectAsync(fingerprintText, "pulled credential fingerprint verification failed");
                }

                Result<Unit, string> lineageCheck = await EnsureLineageNotHeldLocallyAsync(email, expectedFp, cancellationToken);
                if (lineageCheck.IsFailure)
                {
                    return await RejectAsync(expectedFp.Sha256Hex, lineageCheck.Error);
                }

                Result<string, string> staged = await StagePulledPairAsync(
                    handoffId!,
                    email,
                    plaintext,
                    expectedFp,
                    body["account"] as JsonObject,
                    cancellationToken);
                if (staged.IsFailure)
                {
                    return await RejectAsync(expectedFp.Sha256Hex, staged.Error);
                }

                try
                {
                    await WritePendingAckAsync(
                        handoffId!,
                        peer.Machine,
                        email.Value,
                        expectedFp.Sha256Hex,
                        stagedPath: staged.Value,
                        confirmed: false,
                        CancellationToken.None);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    TryDeleteDirectory(RequesterStagingDirectory(handoffId!));
                    return await RejectAsync(expectedFp.Sha256Hex, "could not persist pending handoff ack: " + exception.Message);
                }

                Result<int, string> ackStatus = await SendAckAsync(
                    peer.Machine,
                    handoffId!,
                    email.Value,
                    expectedFp.Sha256Hex,
                    accepted: true,
                    cancellationToken);
                if (ackStatus.IsSuccess && ackStatus.Value is >= 200 and < 300)
                {
                    await TryMarkPendingAckConfirmedAsync(
                        handoffId!,
                        peer.Machine,
                        email.Value,
                        expectedFp.Sha256Hex,
                        staged.Value);

                    Result<SessionFamilyId, string> promoted = await PromoteStagedFamilyAsync(
                        email,
                        RequesterStagingDirectory(handoffId!),
                        expectedFp,
                        CancellationToken.None);
                    if (promoted.IsFailure)
                    {
                        return Result<ParkedFamilyPullResult, string>.Failure(promoted.Error);
                    }

                    DeletePendingAck(handoffId!);
                    _syncTrigger.NotifyLocalMutation();
                    LogParkedFamilyInstalled(email.Value, promoted.Value.Value, peer.Machine.Value, handoffId!);
                    return Result<ParkedFamilyPullResult, string>.Success(
                        new ParkedFamilyPullResult(peer.Machine, peer.Label, promoted.Value, handoffId!));
                }

                if (ackStatus.IsSuccess && IsTerminalAckRejection(ackStatus.Value))
                {
                    TryDeleteDirectory(RequesterStagingDirectory(handoffId!));
                    DeletePendingAck(handoffId!);
                    string reason = ackStatus.Value == 409
                        ? "handoff expired on source peer before ack; quarantined copy removed to prevent token duplication"
                        : "source peer rejected handoff ack with HTTP " + ackStatus.Value.ToString(CultureInfo.InvariantCulture) + "; quarantined copy removed";
                    return Result<ParkedFamilyPullResult, string>.Failure(reason);
                }

                string detail = ackStatus.IsFailure
                    ? ackStatus.Error
                    : "HTTP " + ackStatus.Value.ToString(CultureInfo.InvariantCulture);
                LogHandoffAckDeferred(email.Value, peer.Machine.Value, handoffId!, detail);
                return Result<ParkedFamilyPullResult, string>.Failure(
                    "handoff ack could not be confirmed by source peer (" + detail + "); pulled family remains quarantined pending reconciliation");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _inFlightHandoffs.TryRemove(handoffId!, out _);
        }
    }

    private async Task<Result<Unit, string>> EnsureLineageNotHeldLocallyAsync(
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
        return await HoldsLineageUnguardedAsync(email, livePair, fingerprint, cancellationToken)
            ? Result<Unit, string>.Failure(LineageAlreadyHeld)
            : Result<Unit, string>.Success(Unit.Value);
    }

    private async Task<bool> HoldsLineageUnguardedAsync(
        AccountEmail email,
        CredentialPair? livePair,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken) =>
        (await _sessionFamilies.CollectKnownFingerprintsAsync(email, livePair, _pairs, cancellationToken)).Contains(fingerprint);

    private Task<WindowsHold> ResolveLiveHoldAsync(
        OAuthAccountBlock? stateBlock,
        CredentialPair? livePair,
        CancellationToken cancellationToken) =>
        WindowsHoldResolver.ResolveAsync(
            stateBlock,
            livePair?.Fingerprint,
            _profiles,
            new LiveOwnerRecord(_options.AppDataDirectory, _clock, NullLogger.Instance),
            cancellationToken,
            _slots.LocalMachine);

    private async Task<Result<string, string>> StagePulledPairAsync(
        string handoffId,
        AccountEmail email,
        byte[] plaintext,
        RefreshTokenFingerprint expectedFingerprint,
        JsonObject? accountBlock,
        CancellationToken cancellationToken)
    {
        string stagingDir = RequesterStagingDirectory(handoffId);
        string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);
        try
        {
            Directory.CreateDirectory(stagingDir);
            AtomicBytesFile.WriteOwnerOnly(stagedCredPath, plaintext);

            CredentialPair? verified = await StagedImportCredentialPairStore.ReadFreshAsync(stagedCredPath, cancellationToken);
            if (verified is null || verified.Fingerprint != expectedFingerprint)
            {
                TryDeleteDirectory(stagingDir);
                return Result<string, string>.Failure("staged pulled credential failed read-back verification");
            }

            if (accountBlock is not null && TryValidateAccountBlock(accountBlock, email))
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
            TryDeleteDirectory(stagingDir);
            return Result<string, string>.Failure("could not stage pulled family: " + exception.Message);
        }
    }

    private async Task<Result<SessionFamilyId, string>> PromoteStagedFamilyAsync(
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
            if (await HoldsLineageUnguardedAsync(email, livePair, fingerprint, cancellationToken))
            {
                return Result<SessionFamilyId, string>.Failure(LineageAlreadyHeld);
            }

            ParkedProfile ensured = await _profiles.EnsureFolderAsync(email, cancellationToken);
            string accountFolder = ensured.FolderPath;

            string stagedProfilePath = Path.Combine(stagingDir, "profile.json");
            if (!File.Exists(Path.Combine(accountFolder, "profile.json")))
            {
                JsonObject? accountBlock = await SharedFileReader.TryReadJsonObjectAsync(stagedProfilePath, cancellationToken);
                if (accountBlock is not null && TryValidateAccountBlock(accountBlock, email))
                {
                    await AtomicJsonFile.WriteAsync(Path.Combine(accountFolder, "profile.json"), accountBlock, CancellationToken.None);
                }
            }

            OAuthAccountBlock? stateBlock = await _stateFile.ReadAccountBlockAsync(cancellationToken);
            WindowsHold liveHold = await ResolveLiveHoldAsync(stateBlock, livePair, cancellationToken);
            IReadOnlyList<SessionFamilySlotDetail> existingSlots = await SessionFamilyStore.ReadSlotsAsync(
                email,
                accountFolder,
                liveHold,
                _slots,
                cancellationToken);

            SessionFamilyId targetFamily = ChooseTargetFamily(existingSlots);
            string targetSlotPath = SessionFamilyStore.SlotPathFor(accountFolder, targetFamily);
            Directory.CreateDirectory(targetSlotPath);

            string destinationPath = Path.Combine(targetSlotPath, FileSystemCredentialPairStore.FileName);
            Result<string, string> moved = await MoveFileSameVolumeAsync(stagedCredPath, destinationPath, "pulled family " + targetFamily.Value, CancellationToken.None);
            if (moved.IsFailure)
            {
                return Result<SessionFamilyId, string>.Failure(moved.Error);
            }

            TryDeleteDirectory(stagingDir);
            return Result<SessionFamilyId, string>.Success(targetFamily);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private async Task<Result<StagedPullCandidate, string>> SelectIdleParkedCandidateUnguardedAsync(
        AccountEmail email,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        string accountFolder = _profiles.FolderPathFor(email);
        if (!Directory.Exists(accountFolder))
        {
            return Result<StagedPullCandidate, string>.Failure("no local profile folder for " + email.Value);
        }

        OAuthAccountBlock? stateBlock = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        CredentialPair? livePair = await _pairs.TryReadLiveAsync(cancellationToken);
        WindowsHold liveHold = await ResolveLiveHoldAsync(stateBlock, livePair, cancellationToken);

        HashSet<RefreshTokenFingerprint> childLiveFingerprints = [];
        foreach (Peer child in _localPeers.All)
        {
            using var childCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            childCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                Result<PeerDashboard, string> childView = await child.Instance.ReadDashboardAsync(childCts.Token);
                if (childView.IsSuccess && childView.Value.LiveFingerprint is RefreshTokenFingerprint childFp)
                {
                    childLiveFingerprints.Add(childFp);
                }
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                _ = exception;
            }
        }

        IReadOnlyList<SessionFamilySlotDetail> slots = await SessionFamilyStore.ReadSlotsAsync(
            email,
            accountFolder,
            liveHold,
            _slots,
            cancellationToken);

        SessionFamilySelector.SelectionContext context = new(_pairs, _recovery, _logins, _quota, now);
        foreach (SessionFamilySlotDetail slot in slots.OrderBy(static s => s.Id.IsDefault ? 1 : 0).ThenBy(static s => s.Id.Value, StringComparer.Ordinal))
        {
            if (slot.EffectiveState != SlotState.Parked
                || !slot.HasCredentials
                || slot.HeldBy is not null
                || slot.Returning
                || _sessionFamilies.HasTransitFile(slot.SlotPath))
            {
                continue;
            }

            if (await HolderRecordFile.ReadAsync(slot.SlotPath, cancellationToken) is not null)
            {
                continue;
            }

            CredentialPair? pair = await _pairs.TryReadParkedAsync(slot.SlotPath, cancellationToken);
            if (pair is null
                || livePair?.Fingerprint == pair.Fingerprint
                || childLiveFingerprints.Contains(pair.Fingerprint)
                || !await SessionFamilySelector.IsUsableParkedAsync(email, slot.SlotPath, context, cancellationToken))
            {
                continue;
            }

            return Result<StagedPullCandidate, string>.Success(new StagedPullCandidate(accountFolder, slot.SlotPath, slot.Id, pair));
        }

        return Result<StagedPullCandidate, string>.Failure("no idle parked session family is available for " + email.Value);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Staged idle parked family {Family} of {Account} for peer {Machine} (handoff {HandoffId})")]
    private partial void LogParkedFamilyStaged(string account, string family, string machine, string handoffId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Retired staged family of {Account} after ack from peer {Machine} (handoff {HandoffId})")]
    private partial void LogParkedFamilyRetired(string account, string machine, string handoffId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Installed pulled family {Family} of {Account} from peer {Machine} (handoff {HandoffId})")]
    private partial void LogParkedFamilyInstalled(string account, string family, string machine, string handoffId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Deferred handoff ack for {Account} from peer {Machine} (handoff {HandoffId}): {Reason}; pulled copy remains quarantined")]
    private partial void LogHandoffAckDeferred(string account, string machine, string handoffId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not persist confirmed handoff ack for {Account} from peer {Machine} (handoff {HandoffId}): {Reason}")]
    private partial void LogHandoffAckConfirmPersistFailed(string account, string machine, string handoffId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Preserving staged handoff directory {StagingDir} because credential could not be reclaimed to {SourceSlotPath}: {Reason}")]
    private partial void LogStagedReclaimPreserved(string stagingDir, string sourceSlotPath, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping staged handoff reclaim because retired handoff receipts could not be loaded: {Reason}")]
    private partial void LogRetiredReceiptsReadFailed(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Attempting transitive parked-family pull for {Account} from peer {SourceMachine} on behalf of originating peer {OriginatingMachine}")]
    private partial void LogTransitivePullAttempt(string account, string sourceMachine, string originatingMachine);

    [LoggerMessage(Level = LogLevel.Information, Message = "Authorized transitive parked-family pull for {Account} via peer {RelayMachine} for originating peer {OriginatingMachine}")]
    private partial void LogTransitivePullAccepted(string account, string relayMachine, string originatingMachine);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused transitive parked-family pull for {Account} via peer {RelayMachine}: originating peer {OriginatingMachine} is not paired with FullOperator scope")]
    private partial void LogTransitivePullRefused(string account, string relayMachine, string originatingMachine);

    private sealed record StagedPullCandidate(
        string AccountFolder,
        string SlotPath,
        SessionFamilyId FamilyId,
        CredentialPair Pair);
}
