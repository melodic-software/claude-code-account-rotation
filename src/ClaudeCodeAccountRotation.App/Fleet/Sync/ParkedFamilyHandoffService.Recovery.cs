using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

internal sealed partial class ParkedFamilyHandoffService
{
    private async Task<int> ReclaimExpiredStagedUnguardedAsync(DateTimeOffset now, CancellationToken cancellationToken)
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
            JsonObject? meta = await ReadJsonObjectAsync(metadataPath, cancellationToken);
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

    private async Task<bool> ReclaimSingleStagedUnguardedAsync(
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

        bool movedBack = false;
        string? failureReason = null;
        string destCredPath = Path.Combine(sourceSlotPath, FileSystemCredentialPairStore.FileName);
        if (!File.Exists(destCredPath))
        {
            try
            {
                Directory.CreateDirectory(sourceSlotPath);
                Result<string, string> moved = await MoveFileSameVolumeAsync(stagedCredPath, destCredPath, "reclaimed slot", cancellationToken);
                movedBack = moved.IsSuccess;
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
        else
        {
            CredentialPair? existing = await TryReadParkedPairAsync(sourceSlotPath, cancellationToken);
            if (existing?.Fingerprint == expectedFingerprint)
            {
                movedBack = true;
            }
            else
            {
                failureReason = "destination slot already holds a different or unreadable credential pair";
            }
        }

        if (movedBack)
        {
            TryDeleteDirectory(stagingDir);
            return true;
        }

        LogStagedReclaimPreserved(stagingDir, sourceSlotPath, failureReason ?? "reclaim did not move staged credential back");
        return false;
    }

    private async Task<int> ReplayPendingAcksAsync(CancellationToken cancellationToken)
    {
        string pendingRoot = PendingAcksRootDirectory();
        if (!Directory.Exists(pendingRoot))
        {
            return 0;
        }

        int replayed = 0;
        foreach (string file in Directory.EnumerateFiles(pendingRoot, "*.json"))
        {
            JsonObject? ack = await ReadJsonObjectAsync(file, cancellationToken);
            if (ack is null
                || PeerSyncJson.Text(ack, "handoffId") is not string handoffId
                || !IsValidHandoffId(handoffId)
                || PeerSyncJson.Text(ack, "sourceMachine") is not string machineText
                || MachineId.Parse(machineText) is not { IsSuccess: true } sourceMachine
                || PeerSyncJson.Text(ack, "email") is not string email
                || PeerSyncJson.Text(ack, "fingerprint") is not string fingerprint
                || string.IsNullOrWhiteSpace(fingerprint))
            {
                StagedImportCredentialPairStore.DeleteIfPresent(file);
                continue;
            }

            if (!_inFlightHandoffs.TryAdd(handoffId, 0))
            {
                continue;
            }

            try
            {
                if (!File.Exists(file))
                {
                    continue;
                }

                RefreshTokenFingerprint expectedFp = new(fingerprint.Trim());
                bool confirmed = ack["confirmed"] is JsonValue confirmedVal
                    && confirmedVal.GetValueKind() == JsonValueKind.True;
                string stagingDir = RequesterStagingDirectory(handoffId);
                string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);

                bool hasStaged = await HasMatchingCredentialFileAsync(stagedCredPath, expectedFp, cancellationToken);
                if (confirmed)
                {
                    if (await CompleteConfirmedPendingAckAsync(file, handoffId, sourceMachine.Value, email, expectedFp, stagingDir, hasStaged, cancellationToken))
                    {
                        replayed++;
                    }

                    continue;
                }

                bool hasInstalled = !hasStaged && await HasLocalInstalledCopyAsync(email, expectedFp, cancellationToken);
                if (!hasStaged && !hasInstalled)
                {
                    Result<int, string> aborted = await SendAckAsync(
                        sourceMachine.Value,
                        handoffId,
                        email,
                        expectedFp.Sha256Hex,
                        accepted: false,
                        cancellationToken);
                    TryDeleteDirectory(stagingDir);
                    if (aborted.IsSuccess && (aborted.Value is >= 200 and < 300 || IsTerminalAckRejection(aborted.Value)))
                    {
                        StagedImportCredentialPairStore.DeleteIfPresent(file);
                        replayed++;
                    }

                    continue;
                }

                Result<int, string> sent = await SendAckAsync(
                    sourceMachine.Value,
                    handoffId,
                    email,
                    expectedFp.Sha256Hex,
                    accepted: true,
                    cancellationToken);
                if (sent.IsFailure)
                {
                    continue;
                }

                if (sent.Value is >= 200 and < 300)
                {
                    await TryMarkPendingAckConfirmedAsync(
                        handoffId,
                        sourceMachine.Value,
                        email,
                        expectedFp.Sha256Hex,
                        stagedCredPath);

                    if (await CompleteConfirmedPendingAckAsync(file, handoffId, sourceMachine.Value, email, expectedFp, stagingDir, hasStaged, cancellationToken))
                    {
                        replayed++;
                    }
                }
                else if (IsTerminalAckRejection(sent.Value))
                {
                    TryDeleteDirectory(stagingDir);
                    StagedImportCredentialPairStore.DeleteIfPresent(file);
                    replayed++;
                }
            }
            finally
            {
                _inFlightHandoffs.TryRemove(handoffId, out _);
            }
        }

        return replayed;
    }

    private async Task<bool> CompleteConfirmedPendingAckAsync(
        string pendingAckFile,
        string handoffId,
        MachineId sourceMachine,
        string email,
        RefreshTokenFingerprint expectedFp,
        string stagingDir,
        bool hasStaged,
        CancellationToken cancellationToken)
    {
        if (hasStaged)
        {
            if (AccountEmail.Parse(email) is not { IsSuccess: true } parsedEmail)
            {
                TryDeleteDirectory(stagingDir);
                StagedImportCredentialPairStore.DeleteIfPresent(pendingAckFile);
                return true;
            }

            Result<SessionFamilyId, string> promoted = await PromoteStagedFamilyAsync(
                parsedEmail.Value,
                stagingDir,
                expectedFp,
                CancellationToken.None);
            if (promoted.IsFailure)
            {
                if (await HasLocalInstalledCopyAsync(email, expectedFp, cancellationToken))
                {
                    TryDeleteDirectory(stagingDir);
                    StagedImportCredentialPairStore.DeleteIfPresent(pendingAckFile);
                    return true;
                }

                return false;
            }

            _syncTrigger.NotifyLocalMutation();
            LogParkedFamilyInstalled(email, promoted.Value.Value, sourceMachine.Value, handoffId);
        }
        else
        {
            TryDeleteDirectory(stagingDir);
        }

        StagedImportCredentialPairStore.DeleteIfPresent(pendingAckFile);
        return true;
    }

    private async Task<Result<int, string>> SendAckAsync(
        MachineId sourceMachine,
        string handoffId,
        string email,
        string fingerprint,
        bool accepted,
        CancellationToken cancellationToken)
    {
        byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["handoffId"] = handoffId,
            ["email"] = email,
            ["fingerprint"] = fingerprint,
            ["accepted"] = accepted,
        }.ToJsonString());

        Result<PeerTransportResponse, string> response = await _transport.SendAsync(
            new PeerTransportRequest(new TargetId(sourceMachine, SideName.Windows), "POST /api/peer/v2/families/pull/ack", payload, _clock.GetUtcNow()),
            cancellationToken);
        return response.IsSuccess
            ? Result<int, string>.Success(response.Value.StatusCode)
            : Result<int, string>.Failure(response.Error);
    }

    private async Task SendAckBestEffortAsync(
        MachineId sourceMachine,
        string handoffId,
        string email,
        string fingerprint,
        bool accepted,
        CancellationToken cancellationToken)
    {
        _ = await SendAckAsync(sourceMachine, handoffId, email, fingerprint, accepted, cancellationToken);
    }

    private async Task WritePendingAckAsync(
        string handoffId,
        MachineId sourceMachine,
        string email,
        string fingerprint,
        string? stagedPath,
        bool confirmed,
        CancellationToken cancellationToken)
    {
        string dir = PendingAcksRootDirectory();
        Directory.CreateDirectory(dir);
        JsonObject payload = new()
        {
            ["handoffId"] = handoffId,
            ["sourceMachine"] = sourceMachine.Value,
            ["email"] = email,
            ["fingerprint"] = fingerprint,
            ["confirmed"] = confirmed,
        };
        if (!string.IsNullOrWhiteSpace(stagedPath))
        {
            payload["stagedPath"] = stagedPath;
        }

        await AtomicJsonFile.WriteAsync(
            Path.Combine(dir, handoffId + ".json"),
            payload,
            cancellationToken);
    }

    private async Task TryMarkPendingAckConfirmedAsync(
        string handoffId,
        MachineId sourceMachine,
        string email,
        string fingerprint,
        string? stagedPath)
    {
        try
        {
            await WritePendingAckAsync(
                handoffId,
                sourceMachine,
                email,
                fingerprint,
                stagedPath,
                confirmed: true,
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogHandoffAckConfirmPersistFailed(email, sourceMachine.Value, handoffId, exception.Message);
        }
    }

    private void DeletePendingAck(string handoffId) =>
        StagedImportCredentialPairStore.DeleteIfPresent(Path.Combine(PendingAcksRootDirectory(), handoffId + ".json"));

    private string HandoffRootDirectory() =>
        Path.Combine(Path.GetFullPath(_options.ProfilesRoot), FileSystemCredentialPairStore.TransitDirectoryName, HandoffTransitDirectoryName);

    private string HandoffDirectory(string handoffId) => Path.Combine(HandoffRootDirectory(), handoffId);

    private string RequesterStagingRootDirectory() =>
        Path.Combine(Path.GetFullPath(_options.ProfilesRoot), FileSystemCredentialPairStore.TransitDirectoryName, RequesterStagingDirectoryName);

    private string RequesterStagingDirectory(string handoffId) => Path.Combine(RequesterStagingRootDirectory(), handoffId);

    private string PendingAcksRootDirectory() =>
        Path.Combine(Path.GetFullPath(_options.AppDataDirectory), "state", PendingAcksDirectoryName);

    private string RetiredReceiptsPath() =>
        Path.Combine(Path.GetFullPath(_options.AppDataDirectory), "state", RetiredReceiptsFileName);

    private static bool IsTerminalAckRejection(int statusCode) =>
        statusCode is 400 or 403 or 404 or 409;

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
                    CredentialPair? slotPair = await TryReadParkedPairAsync(slotPath, cancellationToken);
                    if (slotPair?.Fingerprint == expectedFingerprint)
                    {
                        return true;
                    }
                }
            }
        }

        CredentialPair? livePair = await TryReadLivePairAsync(cancellationToken);
        return livePair?.Fingerprint == expectedFingerprint;
    }

    private bool TryGetRetiredReceipt(string handoffId, out (MachineId Requester, DateTimeOffset RetiredAt) receipt)
    {
        lock (_retiredLock)
        {
            return _retiredReceipts.TryGetValue(handoffId, out receipt);
        }
    }

    private bool IsRetiredReceipt(string handoffId)
    {
        lock (_retiredLock)
        {
            return _retiredReceipts.ContainsKey(handoffId);
        }
    }

    private async Task<Result<Unit, string>> SaveRetiredReceiptAsync(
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

    private async Task<Result<Unit, string>> EnsureRetiredReceiptsLoadedUnguardedAsync(CancellationToken cancellationToken)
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

    private static SessionFamilyId ChooseTargetFamily(IReadOnlyList<SessionFamilySlotDetail> existingSlots)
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

    private static bool IsValidHandoffId(string? handoffId) =>
        !string.IsNullOrWhiteSpace(handoffId)
        && handoffId.Length is >= 8 and <= 64
        && handoffId.All(static c => char.IsAsciiLetterOrDigit(c));

    private static bool TryValidateAccountBlock(JsonObject block, AccountEmail expected)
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

    private static async Task<JsonObject?> ReadJsonObjectAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
            return JsonNode.Parse(bytes) as JsonObject;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private async Task<CredentialPair?> TryReadLivePairAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _pairs.ReadLiveAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<CredentialPair?> TryReadParkedPairAsync(string slotPath, CancellationToken cancellationToken)
    {
        try
        {
            return await _pairs.ReadParkedAsync(slotPath, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<Result<string, string>> MoveFileSameVolumeAsync(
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

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException exception)
        {
            _ = exception;
        }
        catch (UnauthorizedAccessException exception)
        {
            _ = exception;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException exception)
        {
            _ = exception;
        }
        catch (UnauthorizedAccessException exception)
        {
            _ = exception;
        }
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
}
