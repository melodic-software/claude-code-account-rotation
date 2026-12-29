using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed record ParkedFamilyPullResult(
    MachineId SourceMachine,
    string SourceLabel,
    SessionFamilyId InstalledFamily,
    string HandoffId);

internal sealed record HandoffEndpointResult(int StatusCode, JsonObject Body);

internal sealed partial class ParkedFamilyHandover
{
    public const string HandoffTransitDirectoryName = "handoff";
    public const string RequesterStagingDirectoryName = "handoff-incoming";
    public const string PendingAcksDirectoryName = "pending-handoff-acks";
    public const string RetiredReceiptsFileName = "retired-handoff-receipts.json";
    public static readonly TimeSpan DefaultHandoffTimeout = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan StartupAckSendLimit = TimeSpan.FromSeconds(4);

    private static readonly TimeSpan _peerGateWait = TimeSpan.FromSeconds(2);

    private readonly IPeerCrypto _crypto;
    private readonly RemotePeerRegistry _peers;
    private readonly FleetRuntimeConfig _runtimeConfig;
    private readonly PeerSyncTrigger _syncTrigger;
    private readonly SessionFamilyStore _sessionFamilies;
    private readonly ProfileFolderStore _profiles;
    private readonly ClaudeStateFile _stateFile;
    private readonly ICredentialPairStore _pairs;
    private readonly SharedStoreSlots _slots;
    private readonly QuotaState _quota;
    private readonly RecoveryFiles _recoveryFiles;
    private readonly ILoginSessionRunner _logins;
    private readonly CredentialMutationGate _gate;
    private readonly SwitchOptions _options;
    private readonly PeerRegistry _localPeers;
    private readonly TimeProvider _clock;
    private readonly ILogger<ParkedFamilyHandover> _logger;
    private readonly ParkedFamilyHandoverRecovery _handoffRecovery;
    private readonly ParkedFamilyPullClient _pullClient;

    public ParkedFamilyHandover(
        HandoffChannel channel,
        SessionFamilyStore sessionFamilies,
        AccountFiles files,
        SwitchGuards guards,
        ILogger<ParkedFamilyHandover> logger)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(sessionFamilies);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(logger);
        _peers = channel.Mesh.Peers;
        _runtimeConfig = channel.Mesh.RuntimeConfig;
        _crypto = channel.Crypto;
        _syncTrigger = channel.SyncTrigger;
        _localPeers = channel.LocalPeers;
        _pairs = files.Pairs;
        _sessionFamilies = sessionFamilies;
        _profiles = files.Profiles;
        _stateFile = files.StateFile;
        _slots = files.Slots;
        _recoveryFiles = files.Recovery;
        _gate = guards.Gate;
        _logins = guards.Logins;
        _quota = guards.Quota;
        _options = guards.Options;
        _clock = guards.Clock;
        _logger = logger;

        ParkedFamilyDependencies deps = new(channel, sessionFamilies, files, guards, logger);
        _handoffRecovery = new ParkedFamilyHandoverRecovery(deps);
        _pullClient = new ParkedFamilyPullClient(deps, _handoffRecovery);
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
            await _handoffRecovery.ReclaimExpiredStagedUnguardedAsync(now, cancellationToken);

            Result<StagedPullCandidate, string> selected = await SelectIdleParkedCandidateUnguardedAsync(email, now, cancellationToken);
            if (selected.IsFailure)
            {
                return new HandoffEndpointResult(409, new JsonObject { ["error"] = selected.Error, ["refusal"] = "NoParkedFamilyAvailable" });
            }

            StagedPullCandidate candidate = selected.Value;
            string handoffId = Guid.NewGuid().ToString("N");
            string stagingDir = _handoffRecovery.HandoffDirectory(handoffId);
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
            Result<string, string> moved = await ParkedFamilyHandoverRecovery.MoveFileSameVolumeAsync(
                sourceCredPath,
                stagedCredPath,
                "handoff staging",
                cancellationToken);
            if (moved.IsFailure)
            {
                if (!File.Exists(stagedCredPath))
                {
                    ParkedFamilyHandoverRecovery.TryDeleteDirectory(stagingDir);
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
                await _handoffRecovery.ReclaimSingleStagedUnguardedAsync(stagingDir, candidate.SlotPath, candidate.Pair.Fingerprint, CancellationToken.None);
                throw;
            }

            if (sealedFamily.IsFailure)
            {
                await _handoffRecovery.ReclaimSingleStagedUnguardedAsync(stagingDir, candidate.SlotPath, candidate.Pair.Fingerprint, CancellationToken.None);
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

    public async Task<HandoffEndpointResult> HandlePullAckAsync(
        AuthenticatedPeerContext caller,
        JsonObject body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(body);

        string? handoffId = PeerSyncJson.Text(body, "handoffId");
        if (!ParkedFamilyHandoverRecovery.IsValidHandoffId(handoffId))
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

            string stagingDir = _handoffRecovery.HandoffDirectory(handoffId!);
            string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);
            string metadataPath = Path.Combine(stagingDir, "handoff.json");

            Result<Unit, string> loadedReceipts = await _handoffRecovery.EnsureRetiredReceiptsLoadedUnguardedAsync(cancellationToken);
            if (loadedReceipts.IsFailure)
            {
                return Refused(500, loadedReceipts.Error);
            }

            if (_handoffRecovery.TryGetRetiredReceipt(handoffId!, out (MachineId Requester, DateTimeOffset RetiredAt) receipt))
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
                await _handoffRecovery.ReclaimSingleStagedUnguardedAsync(stagingDir, sourceSlotPath, new RefreshTokenFingerprint(fingerprintText), CancellationToken.None);
                return new HandoffEndpointResult(200, new JsonObject { ["reclaimed"] = true });
            }

            DateTimeOffset now = _clock.GetUtcNow();
            Result<Unit, string> savedReceipt = await _handoffRecovery.SaveRetiredReceiptAsync(handoffId!, caller.Peer.Machine, now, CancellationToken.None);
            if (savedReceipt.IsFailure)
            {
                return Refused(500, savedReceipt.Error);
            }

            ParkedFamilyHandoverRecovery.TryDeleteFile(stagedCredPath);
            ParkedFamilyHandoverRecovery.TryDeleteDirectory(stagingDir);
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

    public Task<Result<ParkedFamilyPullResult, string>> TryPullFromFleetAsync(
        AccountEmail email,
        CancellationToken cancellationToken,
        MachineId? excludePeer = null,
        MachineId? originatingPeer = null) =>
        _pullClient.TryPullFromFleetAsync(email, cancellationToken, excludePeer, originatingPeer);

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
                reclaimed = await _handoffRecovery.ReclaimExpiredStagedUnguardedAsync(_clock.GetUtcNow(), cancellationToken);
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

        int acksReplayed = await _handoffRecovery.ReplayPendingAcksAsync(
            ackSendLimit,
            _pullClient.PromoteStagedFamilyAsync,
            cancellationToken);
        return (reclaimed, acksReplayed);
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

    private static HandoffEndpointResult AnswerRetiredHandoff(string stagingDir, bool accepted)
    {
        if (Directory.Exists(stagingDir))
        {
            ParkedFamilyHandoverRecovery.TryDeleteFile(Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName));
            ParkedFamilyHandoverRecovery.TryDeleteDirectory(stagingDir);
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

    private Task<WindowsHold> ResolveLiveHoldAsync(
        OAuthAccountBlock? stateBlock,
        CredentialPair? livePair,
        CancellationToken cancellationToken) =>
        new WindowsHoldResolver(
            _profiles,
            new LiveOwnerRecord(_options.AppDataDirectory, _clock, NullLogger.Instance),
            _slots.LocalMachine).ResolveAsync(stateBlock, livePair?.Fingerprint, cancellationToken);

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

        IReadOnlyList<SessionFamilySlotDetail> slots = await TokenFamilySlotReader.ReadSlotsAsync(
            email,
            accountFolder,
            liveHold,
            _slots,
            cancellationToken);

        SessionFamilySelector.PullContext context = new(new(_pairs, _recoveryFiles, _logins, _quota, now), _sessionFamilies, liveFingerprints);
        foreach (SessionFamilySlotDetail slot in slots.OrderBy(static s => s.Id.IsDefault ? 1 : 0).ThenBy(static s => s.Id.Value, StringComparer.Ordinal))
        {
            if (await SessionFamilySelector.TryReadPullableAsync(email, slot, context, cancellationToken) is CredentialPair pair)
            {
                return Result<StagedPullCandidate, string>.Success(new StagedPullCandidate(accountFolder, slot.SlotPath, slot.Id, pair));
            }
        }

        return Result<StagedPullCandidate, string>.Failure("no idle parked session family is available for " + email.Value);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Staged idle parked family {Family} of {Account} for peer {Machine} (handoff {HandoffId})")]
    private partial void LogParkedFamilyStaged(string account, string family, string machine, string handoffId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Retired staged family of {Account} after ack from peer {Machine} (handoff {HandoffId})")]
    private partial void LogParkedFamilyRetired(string account, string machine, string handoffId);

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
