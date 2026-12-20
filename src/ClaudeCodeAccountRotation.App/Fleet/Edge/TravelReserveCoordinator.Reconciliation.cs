using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Fleet.Edge;

internal sealed partial class TravelReserveCoordinator
{
    public const string CheckinReceiptsFileName = "travel-reserve-checkin-receipts.json";
    private const int MaxCheckinReceiptsPerMachine = 16;

    internal string CheckinReceiptsPath =>
        Path.Combine(Path.GetFullPath(_storage.Options.AppDataDirectory), "state", CheckinReceiptsFileName);
    public async Task<int> ReconcileReserveOrphansAsync(CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _storage.Gate.AcquireAsync(_storage.Options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return 0;
            }

            int recovered = 0;
            foreach (string transitFile in EnumerateReserveTransitFiles())
            {
                if (await TryRestoreOrphanTransitFileAsync(transitFile, cancellationToken))
                {
                    recovered++;
                }
            }

            foreach (ParkedProfile profile in await _storage.Profiles.ListAsync(cancellationToken))
            {
                if (await TryClearPreRenameReserveHolderAsync(profile.FolderPath, cancellationToken))
                {
                    recovered++;
                }
            }

            recovered += await CleanOrphanLocalReserveLeasesAsync(cancellationToken);

            return recovered;
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private async Task ReconcileSlotOrphanLockedAsync(string folder, CancellationToken cancellationToken)
    {
        string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        string claimedName = FileSystemCredentialPairStore.ClaimedFileName(folderName);
        foreach (string transitFile in EnumerateReserveTransitFiles()
            .Where(path => string.Equals(Path.GetFileName(path), claimedName, StringComparison.Ordinal)))
        {
            await TryRestoreOrphanTransitFileAsync(transitFile, cancellationToken);
        }

        await TryClearPreRenameReserveHolderAsync(folder, cancellationToken);
    }

    private IEnumerable<string> EnumerateReserveTransitFiles()
    {
        string transitRoot = Path.Combine(Path.GetFullPath(_storage.Options.ProfilesRoot), FileSystemCredentialPairStore.TransitDirectoryName);
        if (!Directory.Exists(transitRoot))
        {
            return [];
        }

        string claimedSuffix = FileSystemCredentialPairStore.FileName;
        return Directory.EnumerateDirectories(transitRoot)
            .Select(static machineDir => Path.Combine(machineDir, TravelReserveRules.ReserveSide.Value))
            .Where(Directory.Exists)
            .SelectMany(Directory.EnumerateFiles)
            .Where(path => Path.GetFileName(path).EndsWith(claimedSuffix, StringComparison.Ordinal));
    }

    private async Task<bool> TryRestoreOrphanTransitFileAsync(string transitFile, CancellationToken cancellationToken)
    {
        if (!File.Exists(transitFile))
        {
            return false;
        }

        string fileName = Path.GetFileName(transitFile);
        string suffix = FileSystemCredentialPairStore.FileName;
        if (fileName.Length <= suffix.Length)
        {
            return false;
        }

        string folderName = fileName[..^suffix.Length];
        string slotFolder = Path.Combine(Path.GetFullPath(_storage.Options.ProfilesRoot), folderName);
        string slotPairPath = Path.Combine(slotFolder, FileSystemCredentialPairStore.FileName);
        if (File.Exists(slotPairPath))
        {
            return false;
        }

        if (await HolderRecordFile.ReadAsync(slotFolder, cancellationToken) is not null)
        {
            return false;
        }

        Directory.CreateDirectory(slotFolder);
        RenameOnSameVolume(transitFile, slotPairPath);
        return true;
    }

    private async Task<bool> TryClearPreRenameReserveHolderAsync(string folder, CancellationToken cancellationToken)
    {
        string slotPairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
        if (!File.Exists(slotPairPath) || HasAnyTransitFile(folder))
        {
            return false;
        }

        HolderRecord? holder = await HolderRecordFile.ReadAsync(folder, cancellationToken);
        if (holder is null || holder.Side != TravelReserveRules.ReserveSide)
        {
            return false;
        }

        CredentialPair? parked = await StagedImportCredentialPairStore.ReadFreshAsync(slotPairPath, cancellationToken);
        if (parked is null || parked.Fingerprint != holder.Fingerprint)
        {
            return false;
        }

        await HolderRecordFile.DeleteAsync(folder, CancellationToken.None);
        return true;
    }

    private async Task RecordCheckinReceiptLockedAsync(
        AccountEmail email,
        MachineId holderMachine,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        List<CheckinReceiptRecord> receipts = await ReadCheckinReceiptsAsync(cancellationToken);
        receipts.RemoveAll(r =>
            string.Equals(r.Email, email.Value, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.HolderMachine, holderMachine.Value, StringComparison.Ordinal)
            && string.Equals(r.Fingerprint, fingerprint.Sha256Hex, StringComparison.Ordinal));
        receipts.Add(new CheckinReceiptRecord(
            email.Value,
            holderMachine.Value,
            fingerprint.Sha256Hex,
            _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture)));
        int machineCount = receipts.Count(r => string.Equals(r.HolderMachine, holderMachine.Value, StringComparison.Ordinal));
        if (machineCount > MaxCheckinReceiptsPerMachine)
        {
            int toDrop = machineCount - MaxCheckinReceiptsPerMachine;
            for (int index = 0; index < receipts.Count && toDrop > 0;)
            {
                if (string.Equals(receipts[index].HolderMachine, holderMachine.Value, StringComparison.Ordinal))
                {
                    receipts.RemoveAt(index);
                    toDrop--;
                }
                else
                {
                    index++;
                }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(CheckinReceiptsPath)!);
        JsonArray items = new([.. receipts.Select(static receipt => (JsonNode)new JsonObject
        {
            ["email"] = receipt.Email,
            ["holderMachine"] = receipt.HolderMachine,
            ["fingerprint"] = receipt.Fingerprint,
            ["checkedInAt"] = receipt.CheckedInAt,
        })]);
        await AtomicJsonFile.WriteAsync(CheckinReceiptsPath, new JsonObject { ["receipts"] = items }, cancellationToken);
    }

    private async Task<bool> HasMatchingCheckinReceiptAsync(
        AccountEmail email,
        MachineId holderMachine,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        List<CheckinReceiptRecord> receipts = await ReadCheckinReceiptsAsync(cancellationToken);
        return receipts.Exists(r =>
            string.Equals(r.Email, email.Value, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.HolderMachine, holderMachine.Value, StringComparison.Ordinal)
            && string.Equals(r.Fingerprint, fingerprint.Sha256Hex, StringComparison.Ordinal));
    }

    private async Task<List<CheckinReceiptRecord>> ReadCheckinReceiptsAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(CheckinReceiptsPath))
        {
            return [];
        }

        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(CheckinReceiptsPath, cancellationToken);
            if (JsonNode.Parse(bytes) is not JsonObject root || root["receipts"] is not JsonArray items)
            {
                return [];
            }

            List<CheckinReceiptRecord> parsed = [];
            foreach (CheckinReceiptRecord receipt in items.OfType<JsonObject>().Select(TryParseReceipt).OfType<CheckinReceiptRecord>())
            {
                parsed.Add(receipt);
            }

            return parsed;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static CheckinReceiptRecord? TryParseReceipt(JsonObject item)
    {
        string? email = ReceiptText(item, "email");
        string? machine = ReceiptText(item, "holderMachine");
        string? fp = ReceiptText(item, "fingerprint");
        string? at = ReceiptText(item, "checkedInAt");
        return email is not null && machine is not null && fp is not null && at is not null
            ? new CheckinReceiptRecord(email, machine, fp, at)
            : null;
    }

    private static string? ReceiptText(JsonObject item, string key) =>
        item[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private async Task<Result<TravelReserveCheckoutPayload, string>?> TryResumeUnacknowledgedCheckoutAsync(
        AccountEmail email,
        MachineId holderMachine,
        string folder,
        CancellationToken cancellationToken)
    {
        string transitPath = ReserveClaimedPath(holderMachine, folder);
        if (!File.Exists(transitPath))
        {
            return null;
        }

        HolderRecord? existingHolder = await HolderRecordFile.ReadAsync(folder, cancellationToken);
        if (existingHolder is null
            || existingHolder.Side != TravelReserveRules.ReserveSide
            || existingHolder.Machine != holderMachine)
        {
            return null;
        }

        if (File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName))
            || await SupersededFamilyFile.ReadAsync(folder, cancellationToken) is not null)
        {
            return null;
        }

        CredentialPair? transitPair = await StagedImportCredentialPairStore.ReadFreshAsync(transitPath, cancellationToken);
        if (transitPair is null)
        {
            return Result<TravelReserveCheckoutPayload, string>.Failure("unacknowledged transit credential pair is unreadable");
        }

        OAuthAccountBlock? account = await _storage.Profiles.ReadAccountAsync(folder, cancellationToken);
        byte[] pairBytes = await SharedFileReader.ReadAllBytesAsync(transitPath, cancellationToken);
        try
        {
            Result<SealedPeerPayload, string> sealedPair =
                _crypto.Seal(pairBytes, holderMachine, CheckoutAad(email, transitPair.Fingerprint));
            if (sealedPair.IsFailure)
            {
                return Result<TravelReserveCheckoutPayload, string>.Failure(sealedPair.Error);
            }

            TravelReserveLease lease = new(email, holderMachine, transitPair.Fingerprint, existingHolder.Since);
            return Result<TravelReserveCheckoutPayload, string>.Success(new TravelReserveCheckoutPayload(
                lease,
                account?.Raw.DeepClone().AsObject(),
                sealedPair.Value));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pairBytes);
        }
    }

    private bool VerifySealedCheckinPayload(TravelReserveCheckinRequest request)
    {
        Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(
            request.SealedReturn,
            request.HolderMachine,
            CheckinAad(request.Email, request.ExpectedFingerprint));
        return unsealed.IsSuccess
            && TryReadFingerprintFromBytes(unsealed.Value.Span) == request.ExpectedFingerprint;
    }

    private async Task<RefreshTokenFingerprint?> TryVerifyAlreadyCheckedInByReceiptAsync(
        TravelReserveCheckinRequest request,
        string folder,
        CancellationToken cancellationToken)
    {
        if (!VerifySealedCheckinPayload(request))
        {
            return null;
        }

        if (!await HasMatchingCheckinReceiptAsync(request.Email, request.HolderMachine, request.ExpectedFingerprint, cancellationToken))
        {
            return null;
        }

        StagedImportCredentialPairStore.DeleteIfPresent(ReserveClaimedPath(request.HolderMachine, folder));
        return request.ExpectedFingerprint;
    }

    private async Task<RefreshTokenFingerprint?> TryVerifyAlreadyCheckedInByParkedSlotAsync(
        TravelReserveCheckinRequest request,
        string folder,
        string slotPairPath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(slotPairPath) || !VerifySealedCheckinPayload(request))
        {
            return null;
        }

        CredentialPair? existingParked = await StagedImportCredentialPairStore.ReadFreshAsync(slotPairPath, cancellationToken);
        if (existingParked is null || existingParked.Fingerprint != request.ExpectedFingerprint)
        {
            return null;
        }

        StagedImportCredentialPairStore.DeleteIfPresent(ReserveClaimedPath(request.HolderMachine, folder));
        return existingParked.Fingerprint;
    }

    private async Task<RefreshTokenFingerprint?> TryCompletePartiallyCommittedCheckinAsync(
        TravelReserveCheckinRequest request,
        string folder,
        string slotPairPath,
        CancellationToken cancellationToken)
    {
        if (!VerifySealedCheckinPayload(request))
        {
            return null;
        }

        CredentialPair? existingParked = await StagedImportCredentialPairStore.ReadFreshAsync(slotPairPath, cancellationToken);
        if (existingParked is null || existingParked.Fingerprint != request.ExpectedFingerprint)
        {
            return null;
        }

        await RecordCheckinReceiptLockedAsync(request.Email, request.HolderMachine, existingParked.Fingerprint, CancellationToken.None);
        StagedImportCredentialPairStore.DeleteIfPresent(ReserveClaimedPath(request.HolderMachine, folder));
        await HolderRecordFile.DeleteAsync(folder, CancellationToken.None);
        return existingParked.Fingerprint;
    }

    private static async Task<Result<Unit, string>> VerifyEdgeReserveLeaseAsync(
        string folder,
        MachineId expectedPrimary,
        CancellationToken cancellationToken)
    {
        string leasePath = Path.Combine(folder, EdgeLeaseFileName);
        if (!File.Exists(leasePath))
        {
            return Result<Unit, string>.Failure("slot is not a checked-out travel reserve (missing " + EdgeLeaseFileName + ")");
        }

        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(leasePath, cancellationToken);
            if (JsonNode.Parse(bytes) is not JsonObject root)
            {
                return Result<Unit, string>.Failure("travel-reserve lease file is corrupt");
            }

            Result<MachineId, string> primary = MachineId.Parse(ReceiptText(root, "primaryMachine") ?? string.Empty);
            if (primary.IsFailure || primary.Value != expectedPrimary)
            {
                return Result<Unit, string>.Failure("travel-reserve lease belongs to a different primary machine");
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return Result<Unit, string>.Failure("travel-reserve lease file could not be read");
        }
    }

    private async Task<(int ActiveCount, int MaxSlots)> ResolveCheckoutQuotaAsync(
        MachineId holderMachine,
        PeerScope? callerScope,
        CancellationToken cancellationToken)
    {
        int configuredMax = _configuration.Machine?.TravelReserve?.MaxSlots ?? TravelReserveConfiguration.DefaultMaxSlots;
        if (callerScope == PeerScope.SingleSlotLeased)
        {
            int effectiveMax = Math.Min(configuredMax, 1);
            int heldCount = await CountTotalMachineHoldsAsync(holderMachine, cancellationToken);
            return (heldCount, effectiveMax);
        }

        int reserveCount = await CountActiveReserveLeasesAsync(holderMachine, cancellationToken);
        return (reserveCount, configuredMax);
    }

    private async Task<int> CountTotalMachineHoldsAsync(MachineId holderMachine, CancellationToken cancellationToken)
    {
        int count = 0;
        foreach (ParkedProfile profile in await _storage.Profiles.ListAsync(cancellationToken))
        {
            HolderRecord? record = await HolderRecordFile.ReadAsync(profile.FolderPath, cancellationToken);
            if (record is not null && record.Machine == holderMachine)
            {
                count++;
            }
        }

        return count;
    }

    private async Task<IReadOnlyList<AccountEmail>> ListActiveLocalReserveSlotsAsync(CancellationToken cancellationToken)
    {
        AccountEmail? liveEmail = await ResolveActiveEdgeLiveEmailAsync(cancellationToken);
        return [.. (await _storage.Profiles.ListAsync(cancellationToken))
            .Where(profile => HasActiveLocalReserveLease(profile, liveEmail))
            .Select(static profile => profile.Email)];
    }

    private async Task<int> CountActiveLocalReserveSlotsAsync(CancellationToken cancellationToken)
    {
        AccountEmail? liveEmail = await ResolveActiveEdgeLiveEmailAsync(cancellationToken);
        HashSet<string> folders = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        IEnumerable<string> leased = (await _storage.Profiles.ListAsync(cancellationToken))
            .Where(profile => HasActiveLocalReserveLease(profile, liveEmail))
            .Select(static profile => Path.GetFileName(Path.TrimEndingDirectorySeparator(profile.FolderPath)));
        folders.UnionWith(leased);

        string checkinRoot = Path.Combine(Path.GetFullPath(_storage.Options.ProfilesRoot), CheckinDirectoryName);
        if (Directory.Exists(checkinRoot))
        {
            IEnumerable<string> checkingIn = Directory.EnumerateDirectories(checkinRoot)
                .Where(static folder => File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName)))
                .Select(static folder => Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)));
            folders.UnionWith(checkingIn);
        }

        return folders.Count;
    }

    private async Task<int> CleanOrphanLocalReserveLeasesAsync(CancellationToken cancellationToken)
    {
        if (await _journal.ReadOpenAsync(cancellationToken) is not null)
        {
            return 0;
        }

        string profilesRoot = Path.GetFullPath(_storage.Options.ProfilesRoot);
        if (!Directory.Exists(profilesRoot))
        {
            return 0;
        }

        AccountEmail? liveEmail = await ResolveActiveEdgeLiveEmailAsync(cancellationToken);
        int cleaned = 0;
        foreach (string folder in Directory.EnumerateDirectories(profilesRoot))
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
            string leasePath = Path.Combine(folder, EdgeLeaseFileName);
            if (name.StartsWith('.') || !File.Exists(leasePath))
            {
                continue;
            }

            bool hasParked = File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName));
            bool hasCheckin = File.Exists(Path.Combine(profilesRoot, CheckinDirectoryName, name, FileSystemCredentialPairStore.FileName));
            string? liveFolderName = liveEmail is AccountEmail live
                ? Path.GetFileName(Path.TrimEndingDirectorySeparator(_storage.Profiles.FolderPathFor(live)))
                : null;
            bool isLive = liveFolderName is not null && string.Equals(name, liveFolderName, StringComparison.OrdinalIgnoreCase);
            if (!hasParked && !hasCheckin && !isLive)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(leasePath);
                cleaned++;
            }
        }

        return cleaned;
    }

    internal async Task<AccountEmail?> ResolveLiveEmailWithStateFallbackAsync(CancellationToken cancellationToken)
    {
        OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(cancellationToken);
        string livePath = Path.Combine(_storage.Options.LiveConfigDirectory, FileSystemCredentialPairStore.FileName);
        CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(livePath, cancellationToken);
        if (livePair is null)
        {
            return stateBlock?.Email;
        }

        LiveOwner? recorded = await _liveOwner.ResolveAsync(livePair.Fingerprint, stateBlock, cancellationToken);
        return recorded?.Email ?? stateBlock?.Email;
    }

    private async Task<AccountEmail?> ResolveActiveEdgeLiveEmailAsync(CancellationToken cancellationToken)
    {
        string livePath = Path.Combine(_storage.Options.LiveConfigDirectory, FileSystemCredentialPairStore.FileName);
        CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(livePath, cancellationToken);
        if (livePair is null)
        {
            return null;
        }

        OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(cancellationToken);
        LiveOwner? recorded = await _liveOwner.ResolveAsync(livePair.Fingerprint, stateBlock, cancellationToken);
        return recorded?.Email ?? stateBlock?.Email;
    }

    private bool HasActiveLocalReserveLease(ParkedProfile profile, AccountEmail? liveEmail)
    {
        if (!File.Exists(Path.Combine(profile.FolderPath, EdgeLeaseFileName)))
        {
            return false;
        }

        return File.Exists(Path.Combine(profile.FolderPath, FileSystemCredentialPairStore.FileName))
            || File.Exists(LocalCheckinPairPath(profile.Email))
            || liveEmail == profile.Email;
    }

    private sealed record CheckinReceiptRecord(string Email, string HolderMachine, string Fingerprint, string CheckedInAt);
}

/// <summary>
/// Reconciles any orphaned travel-reserve transit files or pre-rename holder
/// records once at host startup.
/// </summary>
internal sealed class TravelReserveStartupReconciler(TravelReserveCoordinator reserve) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => reserve.ReconcileReserveOrphansAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
