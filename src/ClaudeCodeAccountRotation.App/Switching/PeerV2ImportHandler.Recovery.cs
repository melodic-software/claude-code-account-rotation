using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class PeerV2ImportHandler
{
    public async Task<Result<string, string>> RecoverPendingPatchAsync(CancellationToken cancellationToken)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            PeerV2PendingPatch? pending = await LoadPendingPatchLockedAsync();
            if (pending is null)
            {
                return Result<string, string>.Success("no pending peer patch");
            }

            PendingPatchRecovery recovery = await RecoverPendingPatchWithGateLockedAsync(pending);
            if (recovery.Error is string recoveryError)
            {
                return Result<string, string>.Failure(recoveryError);
            }

            return recovery.Completed is CompletedImport done
                ? Result<string, string>.Success("recovered pending peer patch for " + done.Email.Value)
                : Result<string, string>.Success("discarded unswapped pending peer patch");
        }
        finally
        {
            _sync.Release();
        }
    }

    private static bool MatchesCompleted(CompletedImport done, MachineId caller, AccountEmail email, SideName side) =>
        done.Caller == caller && done.Email == email && done.Side == side;

    private async Task<PeerV2PendingPatch?> LoadPendingPatchLockedAsync()
    {
        _pendingPatch ??= await _pendingPatchStore.ReadAsync(CancellationToken.None);
        return _pendingPatch;
    }

    private async Task ClearPendingPatchLockedAsync()
    {
        await _pendingPatchStore.ClearAsync(CancellationToken.None);
        _pendingPatch = null;
    }

    private async Task<PendingPatchRecovery> RecoverPendingPatchWithGateLockedAsync(PeerV2PendingPatch pending)
    {
        try
        {
            using IDisposable permit = await _storage.Gate.AcquireAsync(TimeSpan.Zero, CancellationToken.None);
            if (ResolveTargetSide(pending.Side.Value) != LocalSideName)
            {
                return await RecoverChildPendingCommitLockedAsync(pending);
            }

            CredentialPair? live = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, CancellationToken.None);
            bool swapOccurred = pending.Swapped
                || (!File.Exists(LocalStagingPath)
                    && live is not null
                    && (live.Fingerprint == pending.IncomingFingerprint || live.Fingerprint != pending.OutgoingFingerprint));
            if (!swapOccurred)
            {
                await ClearPendingPatchLockedAsync();
                StagedImportCredentialPairStore.DeleteIfPresent(LocalStagingPath);
                return PendingPatchRecovery.Discarded();
            }

            RefreshTokenFingerprint effectiveFingerprint = live?.Fingerprint ?? pending.IncomingFingerprint;
            Result<CompletedImport, string> patched = await TryCompletePendingPatchLockedAsync(pending, effectiveFingerprint);
            return patched.Match(PendingPatchRecovery.Done, PendingPatchRecovery.Fail);
        }
        catch (TimeoutException)
        {
            return PendingPatchRecovery.Fail("another credential change is in progress while completing state-file patch");
        }
    }

    private async Task<PendingPatchRecovery> RecoverChildPendingCommitLockedAsync(PeerV2PendingPatch pending)
    {
        if (!pending.Swapped)
        {
            if (_storage.LocalPeers.For(pending.Side) is not Peer child)
            {
                return PendingPatchRecovery.Fail("unknown child side " + pending.Side.Value + " while recovering pending child commit");
            }

            Result<ImportStatus, string> childStatus = await child.Instance.ImportStatusAsync(pending.Email, CancellationToken.None);
            if (childStatus.IsFailure)
            {
                return PendingPatchRecovery.Fail("child side " + pending.Side.Value + " is unreachable while recovering pending child commit: " + childStatus.Error);
            }

            if (!childStatus.Value.Imported)
            {
                if (childStatus.Value.JournalStep == ImportStep.Exported)
                {
                    _ = await child.Instance.AbortImportAsync(pending.Email, CancellationToken.None);
                }

                await ClearPendingPatchLockedAsync();
                return PendingPatchRecovery.Discarded();
            }
        }

        Result<CompletedImport, string> completed = await TryCompleteChildReceiptLockedAsync(pending);
        return completed.Match(PendingPatchRecovery.Done, PendingPatchRecovery.Fail);
    }

    private async Task<Result<CompletedImport, string>> TryCompleteChildReceiptLockedAsync(PeerV2PendingPatch pending)
    {
        var completed = CompletedImport.From(pending, pending.IncomingFingerprint);
        try
        {
            _ = await SyncLocalSlotsOnCommitLockedAsync(pending, pending.IncomingFingerprint);
            await RecordReceiptAsync(completed, pending.IncomingFingerprint);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            return Result<CompletedImport, string>.Failure(
                "child import committed but receipt persistence failed; retry commit to finish: " + exception.Message);
        }

        await ClearPendingPatchLockedAsync();
        _lastCompleted = completed;
        return Result<CompletedImport, string>.Success(completed);
    }

    private async Task<Result<CompletedImport, string>> TryCompletePendingPatchLockedAsync(
        PeerV2PendingPatch pending,
        RefreshTokenFingerprint effectiveFingerprint)
    {
        var completed = CompletedImport.From(pending, effectiveFingerprint);
        try
        {
            SessionFamilyId? chosenFamily = await SyncLocalSlotsOnCommitLockedAsync(pending, effectiveFingerprint);
            if (pending.IncomingAccount.Count > 0)
            {
                var incomingBlock = OAuthAccountBlock.FromJson(pending.IncomingAccount);
                await _storage.StateFile.PatchAccountBlockAndOnboardingAsync(
                    incomingBlock,
                    CancellationToken.None);
                await _liveOwner.WriteAsync(effectiveFingerprint, pending.Email, incomingBlock, CancellationToken.None, chosenFamily);
            }

            await RecordReceiptAsync(completed, pending.IncomingFingerprint);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            return Result<CompletedImport, string>.Failure(
                "credentials swapped but state-file account patch failed; retry commit to finish: " + exception.Message);
        }

        await ClearPendingPatchLockedAsync();
        _lastCompleted = completed;
        return Result<CompletedImport, string>.Success(completed);
    }

    private async Task<Result<PeerV2Protocol.PeerV2CommitResultView, string>> CommitChildSideLockedAsync(
        ActiveImport active,
        CancellationToken cancellationToken)
    {
        PeerV2PendingPatch pending = new(
            active.Email,
            active.Side,
            active.IncomingFingerprint,
            active.IncomingAccount?.DeepClone().AsObject() ?? new JsonObject(),
            active.Outgoing)
        {
            Caller = active.Caller,
            OutgoingFingerprint = active.OutgoingFingerprint,
            OutgoingAccount = active.OutgoingAccount?.DeepClone().AsObject(),
            Swapped = false,
        };
        bool permitReleased = false;
        try
        {
            try
            {
                await _pendingPatchStore.WriteAsync(pending, CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                await AbortClaimedAsync(active, CancellationToken.None);
                permitReleased = true;
                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(
                    "could not persist child commit recovery marker: " + exception.Message);
            }

            Result<ImportResult, string> committed = await active.ChildPeer!.Instance.CommitImportAsync(active.Email, cancellationToken);
            if (committed.IsFailure)
            {
                _pendingPatch = pending;
                PendingPatchRecovery recovery = await RecoverChildPendingCommitLockedAsync(pending);
                if (recovery.Completed is CompletedImport recovered)
                {
                    active.DeleteTransferFiles();

                    return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Success(recovered.ToCommitResult(alreadyImported: true));
                }

                if (recovery.Error is null)
                {
                    await AbortClaimedAsync(active, CancellationToken.None);
                    permitReleased = true;
                }

                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(committed.Error);
            }

            active.DeleteTransferFiles();

            pending = pending with
            {
                Outgoing = committed.Value.Outgoing ?? active.Outgoing,
                OutgoingFingerprint = committed.Value.OutgoingFingerprint ?? active.OutgoingFingerprint,
                OutgoingAccount = (committed.Value.OutgoingAccount ?? active.OutgoingAccount)?.DeepClone().AsObject(),
                Swapped = true,
            };
            try
            {
                await _pendingPatchStore.WriteAsync(pending, CancellationToken.None);
                _pendingPatch = pending;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(
                    "child import committed but recovery marker update failed; retry commit to finish: " + exception.Message);
            }

            Result<CompletedImport, string> finished = await TryCompleteChildReceiptLockedAsync(pending);
            if (finished.IsFailure)
            {
                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(finished.Error);
            }

            return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Success(finished.Value.ToCommitResult(committed.Value.AlreadyImported));
        }
        finally
        {
            if (!permitReleased)
            {
                active.TimeoutTimer?.Dispose();
                active.Permit.Dispose();
            }
        }
    }

    private Task RecordReceiptAsync(CompletedImport completed, RefreshTokenFingerprint receiptFingerprint) =>
        _receiptStore.RecordAsync(
            new PeerV2ImportReceipt(
                completed.Caller,
                completed.Email,
                completed.Side,
                receiptFingerprint,
                completed.Outgoing,
                completed.OutgoingFingerprint,
                completed.OutgoingAccount?.DeepClone().AsObject(),
                _clock.GetUtcNow()),
            CancellationToken.None);

    private static async Task AbortClaimedAsync(ActiveImport active, CancellationToken cancellationToken)
    {
        active.TimeoutTimer?.Dispose();
        try
        {
            if (active.ChildPeer is Peer child)
            {
                _ = await child.Instance.AbortImportAsync(active.Email, cancellationToken);
            }

            active.DeleteTransferFiles();
        }
        finally
        {
            await active.ReleaseLocksAsync();
        }
    }

    private ActiveImport? GetActive()
    {
        lock (_activeLock)
        {
            return _active;
        }
    }

    private bool TryInstallActive(ActiveImport active)
    {
        lock (_activeLock)
        {
            if (_disposed)
            {
                return false;
            }

            _active = active;
            return true;
        }
    }

    private ActiveImport? TryClaimActiveForCommit()
    {
        ActiveImport? claimed;
        lock (_activeLock)
        {
            claimed = _active;
            _active = null;
        }

        claimed?.TimeoutTimer?.Dispose();
        return claimed;
    }

    private void RestoreActiveAfterMismatch(ActiveImport active)
    {
        TimeSpan remaining = active.CommitBudget - (_clock.GetUtcNow() - active.StartedAt);
        if (remaining <= TimeSpan.Zero)
        {
            UnwindActiveImport(active);
            return;
        }

        ITimer freshTimer = _clock.CreateTimer(OnActiveImportTimedOut, active.Id, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ActiveImport restored = active with { TimeoutTimer = freshTimer };
        if (!TryInstallActive(restored))
        {
            freshTimer.Dispose();
            UnwindActiveImport(active);
            return;
        }

        _ = freshTimer.Change(remaining, Timeout.InfiniteTimeSpan);
    }

    private void OnActiveImportTimedOut(object? state)
    {
        if (state is not Guid importId)
        {
            return;
        }

        ActiveImport? expired = null;
        lock (_activeLock)
        {
            if (!_disposed && _active is ActiveImport active && active.Id == importId)
            {
                _active = null;
                expired = active;
            }
        }

        if (expired is not null)
        {
            UnwindActiveImport(expired);
        }
    }

    private void UnwindActiveImport(ActiveImport active)
    {
        active.TimeoutTimer?.Dispose();
        try
        {
            active.DeleteTransferFiles();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogTransferFilesKept(active.Email.Value, exception.Message);
        }

        if (active.RefreshLock is IAsyncDisposable refreshLock)
        {
            ValueTask release = refreshLock.DisposeAsync();
            if (!release.IsCompleted)
            {
                _ = release.AsTask();
            }
        }

        active.Permit.Dispose();
        if (active.ChildPeer is Peer child)
        {
            _ = AbortChildQuietlyAsync(child, active.Email);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not delete the staged files of the unwound peer import for {Account}: {Reason}")]
    private partial void LogTransferFilesKept(string account, string reason);

    private static async Task AbortChildQuietlyAsync(Peer child, AccountEmail email)
    {
        try
        {
            _ = await child.Instance.AbortImportAsync(email, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
        {
            _ = exception;
        }
    }

    private async Task<Result<PeerV2Protocol.SealedPayloadWire, string>> SealExportAsync(
        string path,
        MachineId caller,
        byte[] aad,
        CancellationToken cancellationToken)
    {
        byte[] plaintext = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
        try
        {
            Result<SealedPeerPayload, string> sealedResult = _crypto.Seal(plaintext, caller, aad);
            return sealedResult.IsFailure
                ? Result<PeerV2Protocol.SealedPayloadWire, string>.Failure(sealedResult.Error)
                : Result<PeerV2Protocol.SealedPayloadWire, string>.Success(PeerV2Protocol.ToWire(sealedResult.Value));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static Result<CredentialPair, string> ParseAndVerifyPair(byte[] plaintext, RefreshTokenFingerprint expected)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(plaintext);
        }
        catch (System.Text.Json.JsonException)
        {
            return Result<CredentialPair, string>.Failure("unsealed credentials are not valid JSON");
        }

        if (node is not JsonObject raw)
        {
            return Result<CredentialPair, string>.Failure("unsealed credentials are not a JSON object");
        }

        Result<CredentialPair, string> parsed = CredentialPair.FromJson(raw);
        if (parsed.IsFailure)
        {
            return parsed;
        }

        return parsed.Value.Fingerprint == expected
            ? parsed
            : Result<CredentialPair, string>.Failure("unsealed credential fingerprint does not match expected fingerprint");
    }

    private static async Task<Result<Unit, string>> WriteAndVerifyOwnerOnlyAsync(
        string destinationPath,
        byte[] content,
        RefreshTokenFingerprint expected,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        AtomicBytesFile.WriteOwnerOnly(destinationPath, content);
        CredentialPair? readBack = await StagedImportCredentialPairStore.ReadFreshAsync(destinationPath, cancellationToken);
        if (readBack is null || readBack.Fingerprint != expected)
        {
            StagedImportCredentialPairStore.DeleteIfPresent(destinationPath);
            return Result<Unit, string>.Failure("staged file read-back failed SHA-256 fingerprint verification");
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    private async Task<(AccountEmail? Email, OAuthAccountBlock? Block)> ResolveLiveIdentityAsync(
        RefreshTokenFingerprint? liveFingerprint,
        CancellationToken cancellationToken)
    {
        OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(cancellationToken);
        LiveOwner? owner = await _liveOwner.ResolveAsync(liveFingerprint, stateBlock, cancellationToken);
        if (owner is null)
        {
            return (stateBlock?.Email, stateBlock);
        }

        return (owner.Email, owner.Account ?? (stateBlock?.Email == owner.Email ? stateBlock : null));
    }

    internal static string? ValidateIncomingAccountBlock(JsonObject? account, AccountEmail expectedEmail)
    {
        if (account is null)
        {
            return "account block is required for " + expectedEmail.Value;
        }

        return PeerV2Protocol.AccountBlockNaming(account, expectedEmail) is null
            ? "the account block does not name " + expectedEmail.Value + " as its emailAddress"
            : null;
    }

    public void DiscardOrphanedRelayFiles()
    {
        if (GetActive() is not null)
        {
            return;
        }

        foreach (Peer peer in _storage.LocalPeers.All)
        {
            string mailbox = FileSystemCredentialPairStore.MailboxPath(_storage.Options.ProfilesRoot, peer.Side);
            if (!Directory.Exists(mailbox))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(mailbox, RelayFilePrefix + "*"))
            {
                StagedImportCredentialPairStore.DeleteIfPresent(file);
            }
        }
    }

    private async Task<bool> IsLastCompletedStillLiveAsync(CompletedImport done, CancellationToken cancellationToken)
    {
        if (_storage.LocalPeers.For(done.Side) is Peer child)
        {
            Result<PeerDashboard, string> dashboard = await child.Instance.ReadDashboardAsync(cancellationToken);
            return dashboard.IsSuccess
                && dashboard.Value.LiveFingerprint == done.IncomingFingerprint
                && (dashboard.Value.LiveAccount is null || dashboard.Value.LiveAccount == done.Email);
        }

        CredentialPair? live = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
        if (live?.Fingerprint != done.IncomingFingerprint)
        {
            return false;
        }

        (AccountEmail? effectiveEmail, _) = await ResolveLiveIdentityAsync(live.Fingerprint, cancellationToken);
        return effectiveEmail is null || effectiveEmail == done.Email;
    }

    private sealed record IncomingImportEnvelope(
        MachineId Caller,
        SideName TargetSide,
        AccountEmail Email,
        RefreshTokenFingerprint IncomingFingerprint,
        byte[] Plaintext)
    {
        public JsonObject? Account { get; init; }

        public TimeSpan CommitBudget { get; init; } = RemotePeerPolicy.DefaultCommitBudget;
    }

    private sealed record ActiveImport(
        AccountEmail Email,
        SideName Side,
        RefreshTokenFingerprint IncomingFingerprint,
        JsonObject? IncomingAccount,
        string StagingPath)
    {
        public required MachineId Caller { get; init; }

        public Guid Id { get; init; }

        public required IDisposable Permit { get; init; }

        public IAsyncDisposable? RefreshLock { get; init; }

        public ITimer? TimeoutTimer { get; init; }

        public DateTimeOffset StartedAt { get; init; }

        public TimeSpan CommitBudget { get; init; } = RemotePeerPolicy.DefaultCommitBudget;

        public AccountEmail? Outgoing { get; init; }

        public RefreshTokenFingerprint? OutgoingFingerprint { get; init; }

        public JsonObject? OutgoingAccount { get; init; }

        public Peer? ChildPeer { get; init; }

        public string? ChildExportPath { get; init; }

        public void DeleteTransferFiles()
        {
            StagedImportCredentialPairStore.DeleteIfPresent(StagingPath);
            if (ChildExportPath is string exportPath)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
            }
        }

        public async ValueTask ReleaseLocksAsync()
        {
            if (RefreshLock is not null)
            {
                await RefreshLock.DisposeAsync();
            }

            Permit.Dispose();
        }
    }

    private readonly record struct PendingPatchRecovery(CompletedImport? Completed, string? Error)
    {
        public static PendingPatchRecovery Done(CompletedImport completed) => new(completed, null);

        public static PendingPatchRecovery Fail(string error) => new(null, error);

        public static PendingPatchRecovery Discarded() => new(null, null);
    }

    private sealed record CompletedImport(
        AccountEmail Email,
        SideName Side,
        RefreshTokenFingerprint IncomingFingerprint,
        AccountEmail? Outgoing,
        RefreshTokenFingerprint? OutgoingFingerprint)
    {
        public MachineId Caller { get; init; }

        public JsonObject? OutgoingAccount { get; init; }

        public static CompletedImport From(PeerV2PendingPatch pending, RefreshTokenFingerprint incomingFingerprint) => new(
            pending.Email,
            pending.Side,
            incomingFingerprint,
            pending.Outgoing,
            pending.OutgoingFingerprint)
        {
            Caller = pending.Caller,
            OutgoingAccount = pending.OutgoingAccount?.DeepClone().AsObject(),
        };

        public PeerV2Protocol.PeerV2ImportAnswerView ToImportAnswer() => new()
        {
            Outgoing = Outgoing?.Value,
            ExportedFingerprint = OutgoingFingerprint?.Sha256Hex,
            OutgoingAccount = OutgoingAccount?.DeepClone().AsObject(),
            AlreadyImported = true,
        };

        public PeerV2Protocol.PeerV2CommitResultView ToCommitResult(bool alreadyImported) => new()
        {
            Outgoing = Outgoing?.Value,
            OutgoingFingerprint = OutgoingFingerprint?.Sha256Hex,
            OutgoingAccount = OutgoingAccount?.DeepClone().AsObject(),
            AlreadyImported = alreadyImported,
        };
    }
}
