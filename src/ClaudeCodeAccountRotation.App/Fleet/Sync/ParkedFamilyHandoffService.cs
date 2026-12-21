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
    public const string PendingAcksDirectoryName = "pending-handoff-acks";
    public const string RetiredReceiptsFileName = "retired-handoff-receipts.json";
    public static readonly TimeSpan DefaultHandoffTimeout = TimeSpan.FromSeconds(60);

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
    private readonly CredentialMutationGate _gate;
    private readonly SwitchOptions _options;
    private readonly PeerRegistry _localPeers;
    private readonly TimeProvider _clock;
    private readonly ILogger<ParkedFamilyHandoffService> _logger;
    private readonly Lock _retiredLock = new();
    private readonly Dictionary<string, (MachineId Requester, DateTimeOffset RetiredAt)> _retiredReceipts = new(StringComparer.Ordinal);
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
            return new HandoffEndpointResult(409, new JsonObject { ["error"] = "peer sync is paused" });
        }

        Result<AccountEmail, string> parsedEmail = AccountEmail.Parse(PeerSyncJson.Text(body, "email") ?? string.Empty);
        if (parsedEmail.IsFailure)
        {
            return new HandoffEndpointResult(400, new JsonObject { ["error"] = parsedEmail.Error });
        }

        AccountEmail email = parsedEmail.Value;
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (TimeoutException)
            {
                return new HandoffEndpointResult(409, new JsonObject { ["error"] = "another credential mutation is in progress" });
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
            string sourceCredPath = Path.Combine(candidate.SlotPath, FileSystemCredentialPairStore.FileName);
            Result<string, string> moved = await MoveFileSameVolumeAsync(sourceCredPath, stagedCredPath, "handoff staging", cancellationToken);
            if (moved.IsFailure)
            {
                TryDeleteDirectory(stagingDir);
                return new HandoffEndpointResult(409, new JsonObject { ["error"] = moved.Error });
            }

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

            byte[] rawBytes = await SharedFileReader.ReadAllBytesAsync(stagedCredPath, cancellationToken);
            string payloadSha256;
            PeerV2Protocol.SealedPayloadWire sealedWire;
            try
            {
                payloadSha256 = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
                byte[] aad = PullAad(handoffId, email.Value, candidate.Pair.Fingerprint.Sha256Hex);
                Result<SealedPeerPayload, string> sealedResult = _crypto.Seal(rawBytes, caller.Peer.Machine, aad);
                if (sealedResult.IsFailure)
                {
                    await ReclaimSingleStagedUnguardedAsync(stagingDir, candidate.SlotPath, candidate.Pair.Fingerprint, CancellationToken.None);
                    return new HandoffEndpointResult(409, new JsonObject { ["error"] = sealedResult.Error });
                }

                sealedWire = PeerV2Protocol.ToWire(sealedResult.Value);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(rawBytes);
            }

            OAuthAccountBlock? accountBlock = await _profiles.ReadAccountAsync(candidate.AccountFolder, cancellationToken);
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
            return new HandoffEndpointResult(400, new JsonObject { ["error"] = "invalid handoffId" });
        }

        bool accepted = body["accepted"] is not JsonValue accVal || !accVal.TryGetValue(out bool parsedAcc) || parsedAcc;
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (TimeoutException)
            {
                return new HandoffEndpointResult(409, new JsonObject { ["error"] = "another credential mutation is in progress" });
            }

            string stagingDir = HandoffDirectory(handoffId!);
            string metadataPath = Path.Combine(stagingDir, "handoff.json");
            if (!File.Exists(metadataPath))
            {
                await EnsureRetiredReceiptsLoadedUnguardedAsync(cancellationToken);
                lock (_retiredLock)
                {
                    if (_retiredReceipts.TryGetValue(handoffId!, out (MachineId Requester, DateTimeOffset RetiredAt) receipt))
                    {
                        if (receipt.Requester != caller.Peer.Machine)
                        {
                            return new HandoffEndpointResult(403, new JsonObject { ["error"] = "handoff belongs to another peer" });
                        }

                        return new HandoffEndpointResult(200, new JsonObject { ["retired"] = true, ["alreadyRetired"] = true });
                    }
                }

                return new HandoffEndpointResult(409, new JsonObject { ["error"] = "handoff expired and was reclaimed", ["reclaimed"] = true });
            }

            JsonObject? meta = await ReadJsonObjectAsync(metadataPath, cancellationToken);
            if (meta is null || PeerSyncJson.Text(meta, "requesterMachine") is not string requesterText
                || MachineId.Parse(requesterText) is not { IsSuccess: true } requester)
            {
                return new HandoffEndpointResult(409, new JsonObject { ["error"] = "staged handoff metadata is unreadable" });
            }

            if (requester.Value != caller.Peer.Machine)
            {
                return new HandoffEndpointResult(403, new JsonObject { ["error"] = "handoff belongs to another peer" });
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

            TryDeleteDirectory(stagingDir);
            if (SessionFamilyId.Parse(familyText) is { IsSuccess: true } family
                && !family.Value.IsDefault
                && AccountEmail.Parse(emailText) is { IsSuccess: true } account)
            {
                _ = _sessionFamilies.DeleteIdleFamily(_profiles.FolderPathFor(account.Value), family.Value);
            }

            DateTimeOffset now = _clock.GetUtcNow();
            await EnsureRetiredReceiptsLoadedUnguardedAsync(CancellationToken.None);
            lock (_retiredLock)
            {
                _retiredReceipts[handoffId!] = (caller.Peer.Machine, now);
                PruneRetiredReceiptsLocked(now);
            }

            await PersistRetiredReceiptsUnguardedAsync(CancellationToken.None);

            _syncTrigger.NotifyLocalMutation();
            LogParkedFamilyRetired(emailText, caller.Peer.Machine.Value, handoffId!);
            return new HandoffEndpointResult(200, new JsonObject { ["retired"] = true });
        }
        finally
        {
            permit?.Dispose();
        }
    }

    /// <summary>
    /// Requester entry point: attempts to pull an idle parked session family for
    /// <paramref name="email"/> from an online <see cref="PeerScope.FullOperator"/>
    /// peer that advertises one, installing it atomically into the local
    /// <see cref="SessionFamilyStore"/> and acknowledging retirement on the source.
    /// </summary>
    public async Task<Result<ParkedFamilyPullResult, string>> TryPullFromFleetAsync(
        AccountEmail email,
        CancellationToken cancellationToken)
    {
        if (_runtimeConfig.SyncPaused)
        {
            return Result<ParkedFamilyPullResult, string>.Failure("sync is paused on this machine");
        }

        List<RemotePeerConfiguration> candidates = SelectPullCandidatePeers(email);
        if (candidates.Count == 0)
        {
            return Result<ParkedFamilyPullResult, string>.Failure("no online FullOperator peer advertises a spare parked family for " + email.Value);
        }

        string? lastError = null;
        foreach (RemotePeerConfiguration peer in candidates)
        {
            Result<ParkedFamilyPullResult, string> pulled = await TryPullFromPeerAsync(peer, email, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        TargetId target = new(peer.Machine, SideName.Windows);
        byte[] requestPayload = Encoding.UTF8.GetBytes(new JsonObject { ["email"] = email.Value }.ToJsonString());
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

        string? handoffId = body is null ? null : PeerSyncJson.Text(body, "handoffId");
        string? fingerprintText = body is null ? null : PeerSyncJson.Text(body, "fingerprint");
        string? expectedSha256 = body is null ? null : PeerSyncJson.Text(body, "payloadSha256");
        PeerV2Protocol.SealedPayloadWire? sealedWire = body?["sealedCredentials"] is JsonNode sealedNode
            ? sealedNode.Deserialize<PeerV2Protocol.SealedPayloadWire>(PeerV2Protocol.JsonOptions)
            : null;
        if (!IsValidHandoffId(handoffId)
            || string.IsNullOrWhiteSpace(fingerprintText)
            || string.IsNullOrWhiteSpace(expectedSha256)
            || PeerV2Protocol.FromWire(sealedWire) is not { IsSuccess: true } sealedPayload)
        {
            return Result<ParkedFamilyPullResult, string>.Failure("pull response is missing required fields");
        }

        byte[] aad = PullAad(handoffId!, email.Value, fingerprintText);
        Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(sealedPayload.Value, peer.Machine, aad);
        if (unsealed.IsFailure)
        {
            await SendAckBestEffortAsync(peer.Machine, handoffId!, email.Value, fingerprintText, accepted: false, CancellationToken.None);
            return Result<ParkedFamilyPullResult, string>.Failure("could not unseal pulled family: " + unsealed.Error);
        }

        byte[] plaintext = unsealed.Value.ToArray();
        try
        {
            string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(plaintext));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actualSha256), Encoding.UTF8.GetBytes(expectedSha256.Trim().ToLowerInvariant())))
            {
                await SendAckBestEffortAsync(peer.Machine, handoffId!, email.Value, fingerprintText, accepted: false, CancellationToken.None);
                return Result<ParkedFamilyPullResult, string>.Failure("pulled credential SHA-256 verification failed");
            }

            CredentialPair? parsedPair = JsonNode.Parse(plaintext) is JsonObject credObj
                && CredentialPair.FromJson(credObj) is { IsSuccess: true } validPair
                ? validPair.Value
                : null;
            RefreshTokenFingerprint expectedFp = new(fingerprintText.Trim());
            if (parsedPair is null || parsedPair.Fingerprint != expectedFp)
            {
                await SendAckBestEffortAsync(peer.Machine, handoffId!, email.Value, fingerprintText, accepted: false, CancellationToken.None);
                return Result<ParkedFamilyPullResult, string>.Failure("pulled credential fingerprint verification failed");
            }

            await WritePendingAckAsync(handoffId!, peer.Machine, email.Value, expectedFp.Sha256Hex, slotPath: null, CancellationToken.None);
            Result<(SessionFamilyId FamilyId, string SlotPath), string> installed = await InstallPulledFamilyAsync(
                email,
                plaintext,
                expectedFp,
                body?["account"] as JsonObject,
                cancellationToken);
            if (installed.IsFailure)
            {
                DeletePendingAck(handoffId!);
                await SendAckBestEffortAsync(peer.Machine, handoffId!, email.Value, expectedFp.Sha256Hex, accepted: false, CancellationToken.None);
                return Result<ParkedFamilyPullResult, string>.Failure(installed.Error);
            }

            await WritePendingAckAsync(handoffId!, peer.Machine, email.Value, expectedFp.Sha256Hex, installed.Value.SlotPath, CancellationToken.None);

            Result<int, string> ackStatus = await SendAckAsync(peer.Machine, handoffId!, email.Value, expectedFp.Sha256Hex, accepted: true, cancellationToken);
            if (ackStatus.IsSuccess && ackStatus.Value is >= 200 and < 300)
            {
                DeletePendingAck(handoffId!);
            }
            else if (ackStatus.IsSuccess && ackStatus.Value == 409)
            {
                await RollbackInstalledSlotAsync(installed.Value.SlotPath, expectedFp, CancellationToken.None);
                DeletePendingAck(handoffId!);
                return Result<ParkedFamilyPullResult, string>.Failure("handoff expired on source peer before ack; local copy removed to prevent token duplication");
            }

            _syncTrigger.NotifyLocalMutation();
            LogParkedFamilyInstalled(email.Value, installed.Value.FamilyId.Value, peer.Machine.Value, handoffId!);
            return Result<ParkedFamilyPullResult, string>.Success(
                new ParkedFamilyPullResult(peer.Machine, peer.Label, installed.Value.FamilyId, handoffId!));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private async Task<Result<(SessionFamilyId FamilyId, string SlotPath), string>> InstallPulledFamilyAsync(
        AccountEmail email,
        byte[] plaintext,
        RefreshTokenFingerprint fingerprint,
        JsonObject? accountBlock,
        CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(TimeSpan.FromSeconds(2), cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<(SessionFamilyId, string), string>.Failure("another credential mutation is in progress");
            }

            CredentialPair? livePair = await TryReadLivePairAsync(cancellationToken);
            HashSet<RefreshTokenFingerprint> known = await _sessionFamilies.CollectKnownFingerprintsAsync(email, livePair, _pairs, cancellationToken);
            if (known.Contains(fingerprint))
            {
                return Result<(SessionFamilyId, string), string>.Failure("this machine already holds a credential pair with that refresh-token lineage");
            }

            ParkedProfile ensured = await _profiles.EnsureFolderAsync(email, cancellationToken);
            string accountFolder = ensured.FolderPath;

            if (accountBlock is not null
                && !File.Exists(Path.Combine(accountFolder, "profile.json"))
                && TryValidateAccountBlock(accountBlock, email))
            {
                await AtomicJsonFile.WriteAsync(Path.Combine(accountFolder, "profile.json"), accountBlock.DeepClone().AsObject(), CancellationToken.None);
            }

            OAuthAccountBlock? stateBlock = await _stateFile.ReadAccountBlockAsync(cancellationToken);
            WindowsHold liveHold = await WindowsHoldResolver.ResolveAsync(
                stateBlock,
                livePair?.Fingerprint,
                _profiles,
                new LiveOwnerRecord(_options.AppDataDirectory, _clock, NullLogger.Instance),
                cancellationToken,
                _slots.LocalMachine);
            IReadOnlyList<SessionFamilySlotDetail> existingSlots = await SessionFamilyStore.ReadSlotsAsync(
                email,
                accountFolder,
                liveHold,
                _slots,
                cancellationToken);

            SessionFamilyId targetFamily = ChooseTargetFamily(existingSlots);
            string targetSlotPath = SessionFamilyStore.SlotPathFor(accountFolder, targetFamily);
            Directory.CreateDirectory(targetSlotPath);

            string tempDir = Path.Combine(Path.GetFullPath(_options.ProfilesRoot), SessionFamilyStore.LoginStagingDirectoryName, "pull-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string tempCredPath = Path.Combine(tempDir, FileSystemCredentialPairStore.FileName);
            try
            {
                AtomicBytesFile.WriteOwnerOnly(tempCredPath, plaintext);
                string destinationPath = Path.Combine(targetSlotPath, FileSystemCredentialPairStore.FileName);
                Result<string, string> moved = await MoveFileSameVolumeAsync(tempCredPath, destinationPath, "pulled family " + targetFamily.Value, CancellationToken.None);
                if (moved.IsFailure)
                {
                    return Result<(SessionFamilyId, string), string>.Failure(moved.Error);
                }

                return Result<(SessionFamilyId, string), string>.Success((targetFamily, targetSlotPath));
            }
            finally
            {
                TryDeleteDirectory(tempDir);
            }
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
        CredentialPair? livePair = await TryReadLivePairAsync(cancellationToken);
        WindowsHold liveHold = await WindowsHoldResolver.ResolveAsync(
            stateBlock,
            livePair?.Fingerprint,
            _profiles,
            new LiveOwnerRecord(_options.AppDataDirectory, _clock, NullLogger.Instance),
            cancellationToken,
            _slots.LocalMachine);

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

            CredentialPair? pair = await TryReadParkedPairAsync(slot.SlotPath, cancellationToken);
            if (pair is null
                || livePair?.Fingerprint == pair.Fingerprint
                || childLiveFingerprints.Contains(pair.Fingerprint)
                || _quota.IsLoginDead(email, pair.Fingerprint, now))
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

    private sealed record StagedPullCandidate(
        string AccountFolder,
        string SlotPath,
        SessionFamilyId FamilyId,
        CredentialPair Pair);
}
