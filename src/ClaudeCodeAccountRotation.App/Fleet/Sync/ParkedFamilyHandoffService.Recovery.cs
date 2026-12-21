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

        int reclaimed = 0;
        foreach (string dir in Directory.EnumerateDirectories(handoffRoot))
        {
            string metadataPath = Path.Combine(dir, "handoff.json");
            JsonObject? meta = await ReadJsonObjectAsync(metadataPath, cancellationToken);
            if (meta is null)
            {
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

    private async Task RollbackInstalledSlotAsync(string slotPath, RefreshTokenFingerprint expectedFingerprint, CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        try
        {
            permit = await _gate.AcquireAsync(TimeSpan.FromSeconds(2), cancellationToken);
            CredentialPair? current = await TryReadParkedPairAsync(slotPath, cancellationToken);
            if (current?.Fingerprint == expectedFingerprint)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName));
            }
        }
        catch (TimeoutException exception)
        {
            _ = exception;
        }
        finally
        {
            permit?.Dispose();
        }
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
                string? recordedSlotPath = PeerSyncJson.Text(ack, "slotPath");
                string stagingDir = RequesterStagingDirectory(handoffId);
                string stagedCredPath = Path.Combine(stagingDir, FileSystemCredentialPairStore.FileName);

                bool hasStaged = await HasMatchingCredentialFileAsync(stagedCredPath, expectedFp, cancellationToken);
                bool hasInstalled = !hasStaged && await HasLocalInstalledCopyAsync(email, recordedSlotPath, expectedFp, cancellationToken);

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
                    if (hasStaged)
                    {
                        if (AccountEmail.Parse(email) is not { IsSuccess: true } parsedEmail)
                        {
                            TryDeleteDirectory(stagingDir);
                            StagedImportCredentialPairStore.DeleteIfPresent(file);
                            replayed++;
                            continue;
                        }

                        Result<(SessionFamilyId FamilyId, string SlotPath), string> promoted = await PromoteStagedFamilyAsync(
                            parsedEmail.Value,
                            stagingDir,
                            expectedFp,
                            CancellationToken.None);
                        if (promoted.IsFailure)
                        {
                            if (await HasLocalInstalledCopyAsync(email, recordedSlotPath, expectedFp, cancellationToken))
                            {
                                TryDeleteDirectory(stagingDir);
                                StagedImportCredentialPairStore.DeleteIfPresent(file);
                                replayed++;
                            }

                            continue;
                        }

                        _syncTrigger.NotifyLocalMutation();
                        LogParkedFamilyInstalled(email, promoted.Value.FamilyId.Value, sourceMachine.Value.Value, handoffId);
                    }
                    else
                    {
                        TryDeleteDirectory(stagingDir);
                    }

                    StagedImportCredentialPairStore.DeleteIfPresent(file);
                    replayed++;
                }
                else if (IsTerminalAckRejection(sent.Value))
                {
                    TryDeleteDirectory(stagingDir);
                    if (!string.IsNullOrWhiteSpace(recordedSlotPath))
                    {
                        await RollbackInstalledAccountAsync(email, recordedSlotPath, expectedFp, cancellationToken);
                    }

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
        string? slotPath,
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
        };
        if (!string.IsNullOrWhiteSpace(stagedPath))
        {
            payload["stagedPath"] = stagedPath;
        }

        if (!string.IsNullOrWhiteSpace(slotPath))
        {
            payload["slotPath"] = slotPath;
        }

        await AtomicJsonFile.WriteAsync(
            Path.Combine(dir, handoffId + ".json"),
            payload,
            cancellationToken);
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
        string? recordedSlotPath,
        RefreshTokenFingerprint expectedFingerprint,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(recordedSlotPath))
        {
            CredentialPair? recorded = await TryReadParkedPairAsync(recordedSlotPath, cancellationToken);
            if (recorded?.Fingerprint == expectedFingerprint)
            {
                return true;
            }
        }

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

    private async Task RollbackInstalledAccountAsync(
        string emailText,
        string? recordedSlotPath,
        RefreshTokenFingerprint expectedFingerprint,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(recordedSlotPath))
        {
            await RollbackInstalledSlotAsync(recordedSlotPath, expectedFingerprint, cancellationToken);
            return;
        }

        if (AccountEmail.Parse(emailText) is not { IsSuccess: true } email)
        {
            return;
        }

        string accountFolder = _profiles.FolderPathFor(email.Value);
        if (!Directory.Exists(accountFolder))
        {
            return;
        }

        foreach (string slotPath in SessionFamilyStore.AllSlotPaths(accountFolder))
        {
            await RollbackInstalledSlotAsync(slotPath, expectedFingerprint, cancellationToken);
        }
    }

    private async Task EnsureRetiredReceiptsLoadedUnguardedAsync(CancellationToken cancellationToken)
    {
        lock (_retiredLock)
        {
            if (_retiredReceiptsLoaded)
            {
                return;
            }
        }

        JsonObject? root = await ReadJsonObjectAsync(RetiredReceiptsPath(), cancellationToken);
        DateTimeOffset now = _clock.GetUtcNow();
        lock (_retiredLock)
        {
            if (_retiredReceiptsLoaded)
            {
                return;
            }

            if (root?["receipts"] is JsonObject receipts)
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

            PruneRetiredReceiptsLocked(now);
            _retiredReceiptsLoaded = true;
        }
    }

    private async Task PersistRetiredReceiptsUnguardedAsync(CancellationToken cancellationToken)
    {
        JsonObject receipts = [];
        lock (_retiredLock)
        {
            foreach ((string handoffId, (MachineId requester, DateTimeOffset retiredAt)) in _retiredReceipts.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                receipts[handoffId] = new JsonObject
                {
                    ["requester"] = requester.Value,
                    ["retiredAt"] = PeerSyncJson.FormatInstant(retiredAt),
                };
            }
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

    private void PruneRetiredReceiptsLocked(DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - TimeSpan.FromHours(24);
        foreach (string key in _retiredReceipts.Where(kv => kv.Value.RetiredAt < cutoff).Select(static kv => kv.Key).ToList())
        {
            _retiredReceipts.Remove(key);
        }
    }
}
