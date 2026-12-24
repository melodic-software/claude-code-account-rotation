using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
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

internal sealed record ParkedFamilyPullResult(
    MachineId SourceMachine,
    string SourceLabel,
    SessionFamilyId InstalledFamily,
    string HandoffId);

internal sealed record HandoffEndpointResult(int StatusCode, JsonObject Body);

internal sealed partial class ParkedFamilyHandoffService
{
    public const string HandoffTransitDirectoryName = "handoff";
    public const string RequesterStagingDirectoryName = "handoff-incoming";
    public const string PendingAcksDirectoryName = "pending-handoff-acks";
    public const string RetiredReceiptsFileName = "retired-handoff-receipts.json";
    public static readonly TimeSpan DefaultHandoffTimeout = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan StartupAckSendLimit = TimeSpan.FromSeconds(4);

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
        HandoffChannel channel,
        ICredentialPairStore pairs,
        SessionFamilyStore sessionFamilies,
        AccountFiles files,
        SwitchGuards guards,
        ILogger<ParkedFamilyHandoffService> logger)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(sessionFamilies);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(logger);
        _transport = channel.Mesh.Transport;
        _peers = channel.Mesh.Peers;
        _runtimeConfig = channel.Mesh.RuntimeConfig;
        _telemetryCache = channel.Mesh.Telemetry;
        _crypto = channel.Crypto;
        _syncTrigger = channel.SyncTrigger;
        _localPeers = channel.LocalPeers;
        _pairs = pairs;
        _sessionFamilies = sessionFamilies;
        _profiles = files.Profiles;
        _stateFile = files.StateFile;
        _slots = files.Slots;
        _recovery = files.Recovery;
        _gate = guards.Gate;
        _logins = guards.Logins;
        _quota = guards.Quota;
        _options = guards.Options;
        _clock = guards.Clock;
        _logger = logger;
    }

    internal TimeSpan HandoffTimeout { get; init; } = DefaultHandoffTimeout;

    public static byte[] PullAad(string handoffId, string email, string fingerprint) =>
        Encoding.UTF8.GetBytes("peer-v2-family-pull:" + handoffId + ":" + email + ":" + fingerprint);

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

        AccountEmail email = parsedEmail.Value;
        if (RefuseUntrustedOrigin(caller, email, PeerSyncJson.Text(body, "originatingPeer")) is HandoffEndpointResult refusedOrigin)
        {
            return refusedOrigin;
        }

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

            Result<(string PayloadSha256, PeerV2Protocol.SealedPayloadWire Credentials), string> sealedFamily;
            OAuthAccountBlock? accountBlock;
            try
            {
                sealedFamily = await SealStagedFamilyAsync(
                    stagedCredPath, caller.Peer.Machine, PullAad(handoffId, email.Value, candidate.Pair.Fingerprint.Sha256Hex), cancellationToken);
                accountBlock = sealedFamily.IsSuccess
                    ? await _profiles.ReadAccountAsync(candidate.AccountFolder, cancellationToken)
                    : null;
            }
            catch
            {
                await ReclaimSingleStagedUnguardedAsync(stagingDir, candidate.SlotPath, candidate.Pair.Fingerprint, CancellationToken.None);
                throw;
            }

            if (sealedFamily.IsFailure)
            {
                await ReclaimSingleStagedUnguardedAsync(stagingDir, candidate.SlotPath, candidate.Pair.Fingerprint, CancellationToken.None);
                return Refused(409, sealedFamily.Error);
            }

            JsonObject response = new()
            {
                ["handoffId"] = handoffId,
                ["email"] = email.Value,
                ["fingerprint"] = candidate.Pair.Fingerprint.Sha256Hex,
                ["payloadSha256"] = sealedFamily.Value.PayloadSha256,
                ["account"] = accountBlock?.Raw.DeepClone().AsObject(),
                ["sealedCredentials"] = JsonSerializer.SerializeToNode(sealedFamily.Value.Credentials, PeerV2Protocol.JsonOptions),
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

    private HandoffEndpointResult? RefuseUntrustedOrigin(AuthenticatedPeerContext caller, AccountEmail email, string? originatingText)
    {
        if (string.IsNullOrWhiteSpace(originatingText))
        {
            return null;
        }

        Result<MachineId, string> origin = MachineId.Parse(originatingText);
        if (origin.IsFailure)
        {
            return Refused(400, "invalid originatingPeer: " + origin.Error);
        }

        RemotePeerConfiguration? originPeer = _peers.All.FirstOrDefault(peer => peer.Machine == origin.Value);
        if (originPeer is null || originPeer.Paused || !PeerScopePolicy.CanPullParkedFamily(originPeer.Policy.Scope))
        {
            LogTransitivePullRefused(email.Value, caller.Peer.Machine.Value, origin.Value.Value);
            return Refused(403, "originating peer is not paired with FullOperator scope on this machine");
        }

        LogTransitivePullAccepted(email.Value, caller.Peer.Machine.Value, origin.Value.Value);
        return null;
    }

    private async Task<Result<(string PayloadSha256, PeerV2Protocol.SealedPayloadWire Credentials), string>> SealStagedFamilyAsync(
        string stagedCredPath,
        MachineId recipient,
        byte[] aad,
        CancellationToken cancellationToken)
    {
        byte[] rawBytes = await SharedFileReader.ReadAllBytesAsync(stagedCredPath, cancellationToken);
        try
        {
            Result<SealedPeerPayload, string> sealedResult = _crypto.Seal(rawBytes, recipient, aad);
            return sealedResult.IsFailure
                ? Result<(string PayloadSha256, PeerV2Protocol.SealedPayloadWire Credentials), string>.Failure(sealedResult.Error)
                : Result<(string PayloadSha256, PeerV2Protocol.SealedPayloadWire Credentials), string>.Success(
                    (Convert.ToHexStringLower(SHA256.HashData(rawBytes)), PeerV2Protocol.ToWire(sealedResult.Value)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawBytes);
        }
    }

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
                return receipt.Requester == caller.Peer.Machine
                    ? AnswerRetiredHandoff(stagingDir, accepted)
                    : Refused(403, "handoff belongs to another peer");
            }

            if (!File.Exists(metadataPath))
            {
                return new HandoffEndpointResult(409, new JsonObject { ["error"] = "handoff expired and was reclaimed", ["reclaimed"] = true, ["handoffRefusal"] = true });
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
            DeleteRetiredFamily(emailText, familyText);
            _syncTrigger.NotifyLocalMutation();
            LogParkedFamilyRetired(emailText, caller.Peer.Machine.Value, handoffId!);
            return new HandoffEndpointResult(200, new JsonObject { ["retired"] = true });
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private static HandoffEndpointResult AnswerRetiredHandoff(string stagingDir, bool accepted)
    {
        if (Directory.Exists(stagingDir))
        {
            TryDeleteFile(Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName));
            TryDeleteDirectory(stagingDir);
        }

        return accepted
            ? new HandoffEndpointResult(200, new JsonObject { ["retired"] = true, ["alreadyRetired"] = true })
            : new HandoffEndpointResult(409, new JsonObject { ["error"] = "handoff was already retired", ["retired"] = true, ["handoffRefusal"] = true });
    }

    private void DeleteRetiredFamily(string emailText, string familyText)
    {
        if (SessionFamilyId.Parse(familyText) is { IsSuccess: true } family
            && !family.Value.IsDefault
            && AccountEmail.Parse(emailText) is { IsSuccess: true } account)
        {
            _ = _sessionFamilies.DeleteIdleFamily(_profiles.FolderPathFor(account.Value), family.Value);
        }
    }

    private static HandoffEndpointResult Refused(int statusCode, string error)
    {
        JsonObject body = new() { ["error"] = error };
        if (statusCode is 400 or 403 or 409)
        {
            body["handoffRefusal"] = true;
        }

        return new HandoffEndpointResult(statusCode, body);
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

    public Task<(int Reclaimed, int AcksReplayed)> ReconcileAsync(CancellationToken cancellationToken) =>
        ReconcileAsync(Timeout.InfiniteTimeSpan, cancellationToken);

    public async Task<(int Reclaimed, int AcksReplayed)> ReconcileAsync(TimeSpan ackSendLimit, CancellationToken cancellationToken)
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

        int acksReplayed = await ReplayPendingAcksAsync(ackSendLimit, cancellationToken);
        return (reclaimed, acksReplayed);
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
            _slots.LocalMachine,
            cancellationToken);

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

        HashSet<RefreshTokenFingerprint> liveFingerprints = livePair is null ? [] : [livePair.Fingerprint];
        foreach (Peer child in _localPeers.All)
        {
            using var childCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            childCts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                Result<PeerDashboard, string> childView = await child.Instance.ReadDashboardAsync(childCts.Token);
                if (childView.IsSuccess && childView.Value.LiveFingerprint is RefreshTokenFingerprint childFp)
                {
                    liveFingerprints.Add(childFp);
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

        SessionFamilySelector.PullContext context = new(new(_pairs, _recovery, _logins, _quota, now), _sessionFamilies, liveFingerprints);
        foreach (SessionFamilySlotDetail slot in slots.OrderBy(static s => s.Id.IsDefault ? 1 : 0).ThenBy(static s => s.Id.Value, StringComparer.Ordinal))
        {
            if (await SessionFamilySelector.TryReadPullableAsync(email, slot, context, cancellationToken) is CredentialPair pair)
            {
                return Result<StagedPullCandidate, string>.Success(new StagedPullCandidate(accountFolder, slot.SlotPath, slot.Id, pair));
            }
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
