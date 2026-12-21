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
        bool movedBack = false;
        if (File.Exists(stagedCredPath) && !string.IsNullOrWhiteSpace(sourceSlotPath))
        {
            string destCredPath = Path.Combine(sourceSlotPath, FileSystemCredentialPairStore.FileName);
            if (!File.Exists(destCredPath))
            {
                Directory.CreateDirectory(sourceSlotPath);
                Result<string, string> moved = await MoveFileSameVolumeAsync(stagedCredPath, destCredPath, "reclaimed slot", cancellationToken);
                movedBack = moved.IsSuccess;
            }
            else
            {
                CredentialPair? existing = await TryReadParkedPairAsync(sourceSlotPath, cancellationToken);
                if (existing?.Fingerprint == expectedFingerprint)
                {
                    movedBack = true;
                }
            }
        }

        TryDeleteDirectory(stagingDir);
        return movedBack;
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
                || PeerSyncJson.Text(ack, "sourceMachine") is not string machineText
                || MachineId.Parse(machineText) is not { IsSuccess: true } sourceMachine
                || PeerSyncJson.Text(ack, "email") is not string email
                || PeerSyncJson.Text(ack, "fingerprint") is not string fingerprint)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(file);
                continue;
            }

            Result<int, string> sent = await SendAckAsync(sourceMachine.Value, handoffId, email, fingerprint, accepted: true, cancellationToken);
            if (sent.IsSuccess && (sent.Value is >= 200 and < 300 || sent.Value is 404 or 409))
            {
                StagedImportCredentialPairStore.DeleteIfPresent(file);
                replayed++;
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

    private async Task WritePendingAckAsync(string handoffId, MachineId sourceMachine, string email, string fingerprint, CancellationToken cancellationToken)
    {
        string dir = PendingAcksRootDirectory();
        Directory.CreateDirectory(dir);
        await AtomicJsonFile.WriteAsync(
            Path.Combine(dir, handoffId + ".json"),
            new JsonObject
            {
                ["handoffId"] = handoffId,
                ["sourceMachine"] = sourceMachine.Value,
                ["email"] = email,
                ["fingerprint"] = fingerprint,
            },
            cancellationToken);
    }

    private void DeletePendingAck(string handoffId) =>
        StagedImportCredentialPairStore.DeleteIfPresent(Path.Combine(PendingAcksRootDirectory(), handoffId + ".json"));

    private string HandoffRootDirectory() =>
        Path.Combine(Path.GetFullPath(_options.ProfilesRoot), FileSystemCredentialPairStore.TransitDirectoryName, HandoffTransitDirectoryName);

    private string HandoffDirectory(string handoffId) => Path.Combine(HandoffRootDirectory(), handoffId);

    private string PendingAcksRootDirectory() =>
        Path.Combine(Path.GetFullPath(_options.AppDataDirectory), "state", PendingAcksDirectoryName);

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
            await AtomicBytesFile.MoveIntoPlaceWithRetryAsync(sourcePath, destinationPath, cancellationToken);
            return Result<string, string>.Success(destinationPath);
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
        DateTimeOffset cutoff = now - TimeSpan.FromHours(1);
        foreach (string key in _retiredReceipts.Where(kv => kv.Value.RetiredAt < cutoff).Select(static kv => kv.Key).ToList())
        {
            _retiredReceipts.Remove(key);
        }
    }
}
