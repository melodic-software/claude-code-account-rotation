using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed record ParkedFamilyDependencies(
    HandoffChannel Channel,
    SessionFamilyStore SessionFamilies,
    AccountFiles Files,
    SwitchGuards Guards,
    ILogger Logger);

internal sealed record HandoffTicket(string HandoffId, MachineId SourceMachine, string Email, string Fingerprint);

internal sealed partial class ParkedFamilyHandoverRecovery
{
    private readonly IPeerTransport _transport;
    private readonly PeerSyncTrigger _syncTrigger;
    private readonly ProfileFolderStore _profiles;
    private readonly ICredentialPairStore _pairs;
    private readonly SwitchOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Lock _retiredLock = new();
    private readonly Dictionary<string, (MachineId Requester, DateTimeOffset RetiredAt)> _retiredReceipts = [with(StringComparer.Ordinal)];
    private readonly ConcurrentDictionary<string, byte> _inFlightHandoffs = new(StringComparer.Ordinal);
    private bool _retiredReceiptsLoaded;

    public ParkedFamilyHandoverRecovery(ParkedFamilyDependencies deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        _transport = deps.Channel.Mesh.Transport;
        _syncTrigger = deps.Channel.SyncTrigger;
        _profiles = deps.Files.Profiles;
        _pairs = deps.Files.Pairs;
        _options = deps.Guards.Options;
        _clock = deps.Guards.Clock;
        _logger = deps.Logger;
    }

    public void MarkInFlight(string handoffId) => _inFlightHandoffs[handoffId] = 0;

    public void ClearInFlight(string handoffId) => _inFlightHandoffs.TryRemove(handoffId, out _);

    public async Task<int> ReclaimExpiredStagedUnguardedAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        string handoffRoot = HandoffRootDirectory();
        if (!Directory.Exists(handoffRoot))
        {
            return 0;
        }

        Result<Unit, string> loadedReceipts = await EnsureRetiredReceiptsLoadedUnguardedAsync(cancellationToken);
        if (loadedReceipts.IsFailure)
        {
            LogRetiredReceiptsReadFailed(loadedReceipts.Error);
            return 0;
        }

        int reclaimed = 0;
        foreach (string dir in Directory.EnumerateDirectories(handoffRoot))
        {
            string dirHandoffId = Path.GetFileName(dir);
            if (IsRetiredReceipt(dirHandoffId))
            {
                TryDeleteFile(Path.Combine(dir, FileSystemCredentialPairStore.FileName));
                TryDeleteDirectory(dir);
                continue;
            }

            string metadataPath = Path.Combine(dir, "handoff.json");
            JsonObject? meta = await SharedFileReader.TryReadJsonObjectAsync(metadataPath, cancellationToken);
            if (meta is null)
            {
                continue;
            }

            string? metaHandoffId = PeerSyncJson.Text(meta, "handoffId");
            if (!string.IsNullOrWhiteSpace(metaHandoffId) && IsRetiredReceipt(metaHandoffId))
            {
                TryDeleteFile(Path.Combine(dir, FileSystemCredentialPairStore.FileName));
                TryDeleteDirectory(dir);
                continue;
            }

            DateTimeOffset? expiresAt = PeerSyncJson.ParseInstant(PeerSyncJson.Text(meta, "expiresAt"));
            if (expiresAt is null || now < expiresAt.Value)
            {
                continue;
            }

            string sourceSlotPath = PeerSyncJson.Text(meta, "sourceSlotPath") ?? string.Empty;
            string fingerprintText = PeerSyncJson.Text(meta, "fingerprint") ?? string.Empty;
            if (await ReclaimSingleStagedUnguardedAsync(dir, sourceSlotPath, new RefreshTokenFingerprint(fingerprintText), cancellationToken))
            {
                reclaimed++;
            }
        }

        return reclaimed;
    }

    public async Task<bool> ReclaimSingleStagedUnguardedAsync(
        string stagingDir,
        string sourceSlotPath,
        RefreshTokenFingerprint expectedFingerprint,
        CancellationToken cancellationToken)
    {
        string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);
        if (!File.Exists(stagedCredPath))
        {
            TryDeleteDirectory(stagingDir);
            return false;
        }

        if (string.IsNullOrWhiteSpace(sourceSlotPath))
        {
            LogStagedReclaimPreserved(stagingDir, sourceSlotPath, "source slot path is missing from handoff metadata");
            return false;
        }

        string? failureReason = null;
        string destCredPath = Path.Combine(sourceSlotPath, FileSystemCredentialPairStore.FileName);
        if (File.Exists(destCredPath))
        {
            CredentialPair? existing = await _pairs.TryReadParkedAsync(sourceSlotPath, cancellationToken);
            if (existing?.Fingerprint != expectedFingerprint)
            {
                failureReason = "destination slot already holds a different or unreadable credential pair";
            }
        }
        else
        {
            try
            {
                Directory.CreateDirectory(sourceSlotPath);
                Result<string, string> moved = await MoveFileSameVolumeAsync(stagedCredPath, destCredPath, "reclaimed slot", cancellationToken);
                if (moved.IsFailure)
                {
                    failureReason = moved.Error;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failureReason = exception.Message;
            }
        }

        if (failureReason is null)
        {
            TryDeleteDirectory(stagingDir);
            return true;
        }

        LogStagedReclaimPreserved(stagingDir, sourceSlotPath, failureReason);
        return false;
    }

    public async Task<int> ReplayPendingAcksAsync(
        TimeSpan sendLimit,
        Func<AccountEmail, string, RefreshTokenFingerprint, CancellationToken, Task<Result<SessionFamilyId, string>>> promoteStagedFamily,
        CancellationToken cancellationToken)
    {
        string pendingRoot = PendingAcksRootDirectory();
        if (!Directory.Exists(pendingRoot))
        {
            return 0;
        }

        using var sends = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        sends.CancelAfter(sendLimit);
        int replayed = 0;
        foreach (string file in Directory.EnumerateFiles(pendingRoot, "*.json"))
        {
            if (ReadPendingAck(await SharedFileReader.TryReadJsonObjectAsync(file, cancellationToken)) is not PendingAck pending)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(file);
                continue;
            }

            if (!_inFlightHandoffs.TryAdd(pending.Ticket.HandoffId, 0))
            {
                continue;
            }

            try
            {
                if (File.Exists(file) && await ReplayPendingAckAsync(file, pending, promoteStagedFamily, sends.Token, cancellationToken))
                {
                    replayed++;
                }
            }
            catch (OperationCanceledException) when (sends.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                continue;
            }
            finally
            {
                _inFlightHandoffs.TryRemove(pending.Ticket.HandoffId, out _);
            }
        }

        return replayed;
    }

    public async Task<Result<PeerTransportResponse, string>> SendAckAsync(
        HandoffTicket ticket,
        bool accepted,
        CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["handoffId"] = ticket.HandoffId,
            ["email"] = ticket.Email,
            ["fingerprint"] = ticket.Fingerprint,
            ["accepted"] = accepted,
        }.ToJsonString());

        return await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(ticket.SourceMachine, SideName.Windows), "POST /api/peer/families/pull/ack", payload, _clock.GetUtcNow()),
            cancellationToken);
    }

    public async Task WritePendingAckAsync(
        HandoffTicket ticket,
        string stagedPath,
        bool confirmed,
        CancellationToken cancellationToken)
    {
        string dir = PendingAcksRootDirectory();
        Directory.CreateDirectory(dir);
        JsonObject payload = new()
        {
            ["handoffId"] = ticket.HandoffId,
            ["sourceMachine"] = ticket.SourceMachine.Value,
            ["email"] = ticket.Email,
            ["fingerprint"] = ticket.Fingerprint,
            ["confirmed"] = confirmed,
            ["stagedPath"] = stagedPath,
        };

        await AtomicJsonFile.WriteAsync(
            Path.Combine(dir, ticket.HandoffId + ".json"),
            payload,
            cancellationToken);
    }

    public async Task TryMarkPendingAckConfirmedAsync(HandoffTicket ticket, string stagedPath)
    {
        try
        {
            await WritePendingAckAsync(ticket, stagedPath, confirmed: true, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogHandoffAckConfirmPersistFailed(ticket.Email, ticket.SourceMachine.Value, ticket.HandoffId, exception.Message);
        }
    }

    public void DeletePendingAck(string handoffId) =>
        StagedImportCredentialPairStore.DeleteIfPresent(Path.Combine(PendingAcksRootDirectory(), handoffId + ".json"));

    public string HandoffRootDirectory() =>
        Path.Combine(Path.GetFullPath(_options.ProfilesRoot), FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandover.HandoffTransitDirectoryName);

    public string HandoffDirectory(string handoffId) => Path.Combine(HandoffRootDirectory(), handoffId);

    public string RequesterStagingRootDirectory() =>
        Path.Combine(Path.GetFullPath(_options.ProfilesRoot), FileSystemCredentialPairStore.TransitDirectoryName, ParkedFamilyHandover.RequesterStagingDirectoryName);

    public string RequesterStagingDirectory(string handoffId) => Path.Combine(RequesterStagingRootDirectory(), handoffId);

    public string PendingAcksRootDirectory() =>
        Path.Combine(Path.GetFullPath(_options.AppDataDirectory), "state", ParkedFamilyHandover.PendingAcksDirectoryName);

    public string RetiredReceiptsPath() =>
        Path.Combine(Path.GetFullPath(_options.AppDataDirectory), "state", ParkedFamilyHandover.RetiredReceiptsFileName);

    public bool TryGetRetiredReceipt(string handoffId, out (MachineId Requester, DateTimeOffset RetiredAt) receipt)
    {
        lock (_retiredLock)
        {
            return _retiredReceipts.TryGetValue(handoffId, out receipt);
        }
    }

    public async Task<Result<Unit, string>> SaveRetiredReceiptAsync(
        string handoffId,
        MachineId requester,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        Result<Unit, string> loaded = await EnsureRetiredReceiptsLoadedUnguardedAsync(cancellationToken);
        if (loaded.IsFailure)
        {
            return loaded;
        }

        Dictionary<string, (MachineId Requester, DateTimeOffset RetiredAt)> snapshot;
        lock (_retiredLock)
        {
            snapshot = new Dictionary<string, (MachineId Requester, DateTimeOffset RetiredAt)>(_retiredReceipts, StringComparer.Ordinal)
            {
                [handoffId] = (requester, now),
            };
            PruneRetiredReceipts(snapshot, now);
        }

        try
        {
            await PersistRetiredReceiptsSnapshotAsync(snapshot, cancellationToken);
            lock (_retiredLock)
            {
                _retiredReceipts.Clear();
                foreach ((string key, (MachineId Requester, DateTimeOffset RetiredAt) value) in snapshot)
                {
                    _retiredReceipts[key] = value;
                }
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<Unit, string>.Failure("could not persist retired handoff receipt: " + exception.Message);
        }
    }

    public async Task<Result<Unit, string>> EnsureRetiredReceiptsLoadedUnguardedAsync(CancellationToken cancellationToken)
    {
        lock (_retiredLock)
        {
            if (_retiredReceiptsLoaded)
            {
                return Result<Unit, string>.Success(Unit.Value);
            }
        }

        string path = RetiredReceiptsPath();
        if (!File.Exists(path))
        {
            lock (_retiredLock)
            {
                _retiredReceiptsLoaded = true;
            }

            return Result<Unit, string>.Success(Unit.Value);
        }

        JsonObject? root;
        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
            root = JsonNode.Parse(bytes) as JsonObject;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Result<Unit, string>.Failure("could not read retired handoff receipts: " + exception.Message);
        }

        if (root is null)
        {
            return Result<Unit, string>.Failure("retired handoff receipts file is not a JSON object");
        }

        DateTimeOffset now = _clock.GetUtcNow();
        lock (_retiredLock)
        {
            if (_retiredReceiptsLoaded)
            {
                return Result<Unit, string>.Success(Unit.Value);
            }

            if (root["receipts"] is JsonObject receipts)
            {
                foreach ((string handoffId, JsonNode? node) in receipts)
                {
                    if (node is JsonObject item
                        && PeerSyncJson.Text(item, "requester") is string requesterText
                        && MachineId.Parse(requesterText) is { IsSuccess: true } requester
                        && PeerSyncJson.ParseInstant(PeerSyncJson.Text(item, "retiredAt")) is DateTimeOffset retiredAt)
                    {
                        _retiredReceipts[handoffId] = (requester.Value, retiredAt);
                    }
                }
            }

            PruneRetiredReceipts(_retiredReceipts, now);
            _retiredReceiptsLoaded = true;
            return Result<Unit, string>.Success(Unit.Value);
        }
    }

    public void LogInstalled(string account, string family, string machine, string handoffId) =>
        LogParkedFamilyInstalled(account, family, machine, handoffId);

    public static bool IsSuccessStatus(PeerTransportResponse response) => response.StatusCode is >= 200 and < 300;

    public static bool IsTerminalAckRejection(PeerTransportResponse response)
    {
        if (response.StatusCode is not (400 or 403 or 409) || response.Payload.IsEmpty)
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(response.Payload.Span) is not JsonObject body)
            {
                return false;
            }

            return IsTrueFlag(body, "handoffRefusal")
                || IsTrueFlag(body, "reclaimed")
                || IsTrueFlag(body, "retired");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static SessionFamilyId ChooseTargetFamily(IReadOnlyList<SessionFamilySlotDetail> existingSlots)
    {
        SessionFamilySlotDetail? defaultSlot = existingSlots.FirstOrDefault(static s => s.Id.IsDefault);
        if (defaultSlot is null || (!defaultSlot.HasCredentials && defaultSlot.EffectiveState == SlotState.NeverLoggedIn && defaultSlot.HeldBy is null))
        {
            return SessionFamilyId.Default;
        }

        HashSet<SessionFamilyId> used = [.. existingSlots.Select(static s => s.Id)];
        for (int index = 2; index < 100; index++)
        {
            SessionFamilyId candidate = SessionFamilyId.Parse("s" + index.ToString(CultureInfo.InvariantCulture)).Value;
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }

        return SessionFamilyId.Parse("s99").Value;
    }

    public static bool IsValidHandoffId(string? handoffId) =>
        !string.IsNullOrWhiteSpace(handoffId)
        && handoffId.Length is >= 8 and <= 64
        && handoffId.All(static c => char.IsAsciiLetterOrDigit(c));

    public static bool TryValidateAccountBlock(JsonObject block, AccountEmail expected)
    {
        try
        {
            return OAuthAccountBlock.FromJson(block).Email == expected;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static async Task<Result<string, string>> MoveFileSameVolumeAsync(
        string sourcePath,
        string destinationPath,
        string destinationLabel,
        CancellationToken cancellationToken)
    {
        if (!SameVolume.OnOneVolume(sourcePath, destinationPath, SameVolume.DeviceId))
        {
            return Result<string, string>.Failure("credential pair and " + destinationLabel + " are on different volumes; refusing to copy");
        }

        if (OperatingSystem.IsWindows())
        {
            try
            {
                await AtomicBytesFile.MoveIntoPlaceWithRetryAsync(sourcePath, destinationPath, cancellationToken);
                return Result<string, string>.Success(destinationPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Result<string, string>.Failure("could not move credential pair into " + destinationLabel + ": " + exception.Message);
            }
        }

        int renamed = SameVolume.MoveByRename(sourcePath, destinationPath, rename: null);
        return renamed == 0
            ? Result<string, string>.Success(destinationPath)
            : Result<string, string>.Failure("could not move credential pair into " + destinationLabel + " (errno " + renamed.ToString(CultureInfo.InvariantCulture) + ")");
    }

    public static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }
    }

    public static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }
    }

    private sealed record PendingAck(HandoffTicket Ticket, bool Confirmed);

    private static PendingAck? ReadPendingAck(JsonObject? ack) =>
        ack is not null
        && PeerSyncJson.Text(ack, "handoffId") is string handoffId
        && IsValidHandoffId(handoffId)
        && PeerSyncJson.Text(ack, "sourceMachine") is string machineText
        && MachineId.Parse(machineText) is { IsSuccess: true } sourceMachine
        && PeerSyncJson.Text(ack, "email") is string email
        && PeerSyncJson.Text(ack, "fingerprint") is string fingerprint
        && !string.IsNullOrWhiteSpace(fingerprint)
            ? new PendingAck(new HandoffTicket(handoffId, sourceMachine.Value, email, fingerprint.Trim()), IsTrueFlag(ack, "confirmed"))
            : null;

    private async Task<bool> ReplayPendingAckAsync(
        string pendingAckFile,
        PendingAck pending,
        Func<AccountEmail, string, RefreshTokenFingerprint, CancellationToken, Task<Result<SessionFamilyId, string>>> promoteStagedFamily,
        CancellationToken sendToken,
        CancellationToken cancellationToken)
    {
        HandoffTicket ticket = pending.Ticket;
        RefreshTokenFingerprint expected = new(ticket.Fingerprint);
        string stagingDir = RequesterStagingDirectory(ticket.HandoffId);
        string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);
        bool hasStaged = await HasMatchingCredentialFileAsync(stagedCredPath, expected, cancellationToken);
        if (pending.Confirmed)
        {
            return await CompleteConfirmedPendingAckAsync(pendingAckFile, ticket, hasStaged, promoteStagedFamily, cancellationToken);
        }

        if (!hasStaged && !await HasLocalInstalledCopyAsync(ticket.Email, expected, cancellationToken))
        {
            return await WithdrawPendingAckAsync(pendingAckFile, ticket, stagingDir, sendToken);
        }

        Result<PeerTransportResponse, string> sent = await SendAckAsync(ticket, accepted: true, sendToken);
        if (sent.IsFailure)
        {
            return false;
        }

        if (IsSuccessStatus(sent.Value))
        {
            await TryMarkPendingAckConfirmedAsync(ticket, stagedCredPath);
            return await CompleteConfirmedPendingAckAsync(pendingAckFile, ticket, hasStaged, promoteStagedFamily, cancellationToken);
        }

        if (!IsTerminalAckRejection(sent.Value))
        {
            return false;
        }

        DiscardPendingAck(pendingAckFile, stagingDir);
        return true;
    }

    private async Task<bool> WithdrawPendingAckAsync(
        string pendingAckFile,
        HandoffTicket ticket,
        string stagingDir,
        CancellationToken cancellationToken)
    {
        Result<PeerTransportResponse, string> withdrawn = await SendAckAsync(ticket, accepted: false, cancellationToken);
        TryDeleteDirectory(stagingDir);
        if (withdrawn.IsFailure || !(IsSuccessStatus(withdrawn.Value) || IsTerminalAckRejection(withdrawn.Value)))
        {
            return false;
        }

        StagedImportCredentialPairStore.DeleteIfPresent(pendingAckFile);
        return true;
    }

    private async Task<bool> CompleteConfirmedPendingAckAsync(
        string pendingAckFile,
        HandoffTicket ticket,
        bool hasStaged,
        Func<AccountEmail, string, RefreshTokenFingerprint, CancellationToken, Task<Result<SessionFamilyId, string>>> promoteStagedFamily,
        CancellationToken cancellationToken)
    {
        RefreshTokenFingerprint expected = new(ticket.Fingerprint);
        string stagingDir = RequesterStagingDirectory(ticket.HandoffId);
        if (!hasStaged || AccountEmail.Parse(ticket.Email) is not { IsSuccess: true } parsedEmail)
        {
            DiscardPendingAck(pendingAckFile, stagingDir);
            return true;
        }

        Result<SessionFamilyId, string> promoted = await promoteStagedFamily(
            parsedEmail.Value,
            stagingDir,
            expected,
            CancellationToken.None);
        if (promoted.IsFailure)
        {
            if (await HasLocalInstalledCopyAsync(ticket.Email, expected, cancellationToken))
            {
                DiscardPendingAck(pendingAckFile, stagingDir);
                return true;
            }

            return false;
        }

        _syncTrigger.NotifyLocalMutation();
        LogParkedFamilyInstalled(ticket.Email, promoted.Value.Value, ticket.SourceMachine.Value, ticket.HandoffId);
        StagedImportCredentialPairStore.DeleteIfPresent(pendingAckFile);
        return true;
    }

    private static void DiscardPendingAck(string pendingAckFile, string stagingDir)
    {
        TryDeleteDirectory(stagingDir);
        StagedImportCredentialPairStore.DeleteIfPresent(pendingAckFile);
    }

    private static bool IsTrueFlag(JsonObject body, string propertyName) =>
        body.TryGetPropertyValue(propertyName, out JsonNode? node)
        && node is JsonValue value
        && value.GetValueKind() == JsonValueKind.True;

    private static async Task<bool> HasMatchingCredentialFileAsync(
        string path,
        RefreshTokenFingerprint expectedFingerprint,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        CredentialPair? pair = await StagedImportCredentialPairStore.ReadFreshAsync(path, cancellationToken);
        return pair?.Fingerprint == expectedFingerprint;
    }

    private async Task<bool> HasLocalInstalledCopyAsync(
        string emailText,
        RefreshTokenFingerprint expectedFingerprint,
        CancellationToken cancellationToken)
    {
        if (AccountEmail.Parse(emailText) is { IsSuccess: true } email)
        {
            string accountFolder = _profiles.FolderPathFor(email.Value);
            if (Directory.Exists(accountFolder))
            {
                foreach (string slotPath in SessionFamilyStore.AllSlotPaths(accountFolder))
                {
                    CredentialPair? slotPair = await _pairs.TryReadParkedAsync(slotPath, cancellationToken);
                    if (slotPair?.Fingerprint == expectedFingerprint)
                    {
                        return true;
                    }
                }
            }
        }

        CredentialPair? livePair = await _pairs.TryReadLiveAsync(cancellationToken);
        return livePair?.Fingerprint == expectedFingerprint;
    }

    private bool IsRetiredReceipt(string handoffId)
    {
        lock (_retiredLock)
        {
            return _retiredReceipts.ContainsKey(handoffId);
        }
    }

    private async Task PersistRetiredReceiptsSnapshotAsync(
        Dictionary<string, (MachineId Requester, DateTimeOffset RetiredAt)> snapshot,
        CancellationToken cancellationToken)
    {
        JsonObject receipts = [];
        foreach ((string handoffId, (MachineId requester, DateTimeOffset retiredAt)) in snapshot.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            receipts[handoffId] = new JsonObject
            {
                ["requester"] = requester.Value,
                ["retiredAt"] = PeerSyncJson.FormatInstant(retiredAt),
            };
        }

        string path = RetiredReceiptsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await AtomicJsonFile.WriteAsync(path, new JsonObject { ["receipts"] = receipts }, cancellationToken);
    }

    private void PruneRetiredReceipts(
        Dictionary<string, (MachineId Requester, DateTimeOffset RetiredAt)> receipts,
        DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - TimeSpan.FromHours(24);
        foreach (string key in receipts
            .Where(kv => kv.Value.RetiredAt < cutoff && !Directory.Exists(HandoffDirectory(kv.Key)))
            .Select(static kv => kv.Key)
            .ToList())
        {
            receipts.Remove(key);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Installed pulled family {Family} of {Account} from peer {Machine} (handoff {HandoffId})")]
    private partial void LogParkedFamilyInstalled(string account, string family, string machine, string handoffId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not persist confirmed handoff ack for {Account} from peer {Machine} (handoff {HandoffId}): {Reason}")]
    private partial void LogHandoffAckConfirmPersistFailed(string account, string machine, string handoffId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Preserving staged handoff directory {StagingDir} because credential could not be reclaimed to {SourceSlotPath}: {Reason}")]
    private partial void LogStagedReclaimPreserved(string stagingDir, string sourceSlotPath, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping staged handoff reclaim because retired handoff receipts could not be loaded: {Reason}")]
    private partial void LogRetiredReceiptsReadFailed(string reason);
}
