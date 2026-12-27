using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using ImportAnswerResult = ClaudeCodeAccountRotation.Core.Result<
    ClaudeCodeAccountRotation.App.Adapters.Peers.PeerV2Protocol.PeerV2ImportAnswerView,
    string>;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class PeerV2ImportHandler
{
    private sealed record IncomingImport(
        MachineId Caller,
        AccountEmail Email,
        SideName TargetSide,
        Peer? Child,
        RefreshTokenFingerprint Fingerprint,
        SealedPeerPayload Credentials,
        JsonObject? Account);

    public async Task<Result<PeerV2Protocol.PeerV2ImportAnswerView, string>> ImportAsync(
        MachineId caller,
        PeerV2Protocol.PeerV2ImportRequestBody body,
        CancellationToken cancellationToken,
        TimeSpan? commitBudget = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        Result<IncomingImport, string> parsed = ParseImport(caller, body);
        if (parsed.IsFailure)
        {
            return ImportAnswerResult.Failure(parsed.Error);
        }

        IncomingImport incoming = parsed.Value;
        await _sync.WaitAsync(cancellationToken);
        ITimer? timerToArm = null;
        TimeSpan effectiveBudget = EffectiveCommitBudget(commitBudget, incoming.Child);
        try
        {
            if (GetActive() is not null)
            {
                return ImportAnswerResult.Failure("another peer import is already in flight");
            }

            if (await EarlierImportAnswerLockedAsync(incoming, cancellationToken) is { } settled)
            {
                return settled;
            }

            ImportAnswerResult answer = await UnsealAndImportLockedAsync(incoming, effectiveBudget, cancellationToken);
            if (answer.IsSuccess)
            {
                timerToArm = GetActive()?.TimeoutTimer;
            }

            return answer;
        }
        finally
        {
            _sync.Release();
            _ = timerToArm?.Change(effectiveBudget, Timeout.InfiniteTimeSpan);
        }
    }

    private TimeSpan EffectiveCommitBudget(TimeSpan? requested, Peer? child)
    {
        TimeSpan budget = requested is { Ticks: > 0 } custom ? custom : CommitBudget;
        return child is not null && budget > FollowerImport.DefaultCommitBudget
            ? FollowerImport.DefaultCommitBudget
            : budget;
    }

    private Result<IncomingImport, string> ParseImport(MachineId caller, PeerV2Protocol.PeerV2ImportRequestBody body)
    {
        Result<AccountEmail, string> email = AccountEmail.Parse(body.Email ?? string.Empty);
        if (email.IsFailure)
        {
            return Result<IncomingImport, string>.Failure(email.Error);
        }

        if (string.IsNullOrWhiteSpace(body.Fingerprint))
        {
            return Result<IncomingImport, string>.Failure("fingerprint is required");
        }

        if (ValidateIncomingAccountBlock(body.Account, email.Value) is string accountRefusal)
        {
            return Result<IncomingImport, string>.Failure(accountRefusal);
        }

        SideName targetSide = ResolveTargetSide(body.TargetSide);
        Peer? child = _storage.LocalPeers.For(targetSide);
        if (child is null && targetSide != LocalSideName)
        {
            return Result<IncomingImport, string>.Failure(UnknownTargetSide(targetSide));
        }

        Result<SealedPeerPayload, string> credentials = PeerV2Protocol.FromWire(body.SealedCredentials);
        return credentials.IsFailure
            ? Result<IncomingImport, string>.Failure(credentials.Error)
            : Result<IncomingImport, string>.Success(new IncomingImport(
                caller,
                email.Value,
                targetSide,
                child,
                new RefreshTokenFingerprint(body.Fingerprint.Trim()),
                credentials.Value,
                body.Account));
    }

    private static string UnknownTargetSide(SideName side) =>
        "unknown target side '" + side.Value + "' on this machine";

    private async Task<ImportAnswerResult?> EarlierImportAnswerLockedAsync(IncomingImport incoming, CancellationToken cancellationToken)
    {
        if (await LoadPendingPatchLockedAsync() is PeerV2PendingPatch pending)
        {
            PendingPatchRecovery recovery = await RecoverPendingPatchWithGateLockedAsync(pending);
            if (recovery.Error is string recoveryError)
            {
                return ImportAnswerResult.Failure(recoveryError);
            }

            if (recovery.Completed is CompletedImport recovered
                && MatchesCompleted(recovered, incoming.Caller, incoming.Email, incoming.TargetSide)
                && (recovered.IncomingFingerprint == incoming.Fingerprint || pending.IncomingFingerprint == incoming.Fingerprint))
            {
                return ImportAnswerResult.Success(recovered.ToImportAnswer());
            }
        }

        if (_lastCompleted is not CompletedImport done
            || !MatchesCompleted(done, incoming.Caller, incoming.Email, incoming.TargetSide)
            || done.IncomingFingerprint != incoming.Fingerprint)
        {
            return null;
        }

        if (await IsLastCompletedStillLiveAsync(done, cancellationToken))
        {
            return ImportAnswerResult.Success(done.ToImportAnswer());
        }

        _lastCompleted = null;
        return null;
    }

    private async Task<ImportAnswerResult> UnsealAndImportLockedAsync(
        IncomingImport incoming,
        TimeSpan commitBudget,
        CancellationToken cancellationToken)
    {
        byte[] importAad = PeerV2Protocol.ImportAad(incoming.Email.Value, incoming.TargetSide.Value, incoming.Fingerprint.Sha256Hex);
        Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(incoming.Credentials, incoming.Caller, importAad);
        if (unsealed.IsFailure)
        {
            return ImportAnswerResult.Failure("could not unseal incoming credentials: " + unsealed.Error);
        }

        byte[] plaintext = unsealed.Value.ToArray();
        CryptographicOperations.ZeroMemory(MemoryMarshal.AsMemory(unsealed.Value).Span);
        try
        {
            Result<CredentialPair, string> parsedPair = ParseAndVerifyPair(plaintext, incoming.Fingerprint);
            if (parsedPair.IsFailure)
            {
                return ImportAnswerResult.Failure(parsedPair.Error);
            }

            if (ValidateIncomingProfilePath(incoming.Email) is string pathRefusal)
            {
                return ImportAnswerResult.Failure(pathRefusal);
            }

            Result<Unit, string> removed = await _receiptStore.RemoveAsync(
                incoming.Caller, incoming.Email, incoming.TargetSide, incoming.Fingerprint, cancellationToken);
            if (removed.IsFailure)
            {
                return ImportAnswerResult.Failure(removed.Error);
            }

            IncomingImportEnvelope envelope = new(incoming.Caller, incoming.TargetSide, incoming.Email, incoming.Fingerprint, plaintext)
            {
                Account = incoming.Account,
                CommitBudget = commitBudget,
            };
            return incoming.Child is null
                ? await ImportToLocalSideAsync(envelope, cancellationToken)
                : await ImportToChildSideAsync(incoming.Child, envelope, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private async Task<string?> ManagedPolicyRefusalAsync(CancellationToken cancellationToken)
    {
        if (_storage.PolicyReader is not ManagedLoginPolicyReader policyReader)
        {
            return null;
        }

        ManagedLoginPolicy policy = await policyReader.ReadAsync(cancellationToken);
        if (!policy.BlocksSwitching)
        {
            return null;
        }

        return policy.Unreadable
            ? "managed login policy is unreadable (" + policy.Source + "); refusing peer import"
            : "managed login policy enforces forceLoginOrgUUID (" + policy.Source + "); refusing peer import";
    }

    private async Task<ImportAnswerResult> ImportToLocalSideAsync(
        IncomingImportEnvelope envelope,
        CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        IAsyncDisposable? refreshLock = null;
        try
        {
            permit = await _storage.Gate.TryAcquireAsync(TimeSpan.Zero, cancellationToken);
            if (permit is null)
            {
                return ImportAnswerResult.Failure("another credential change is in progress");
            }

            if (await ManagedPolicyRefusalAsync(cancellationToken) is string policyRefusal)
            {
                return ImportAnswerResult.Failure(policyRefusal);
            }

            if (await new SwitchJournal(_storage.Options.AppDataDirectory).ReadOpenAsync(cancellationToken) is not null)
            {
                return ImportAnswerResult.Failure(
                    "an unreconciled local switch journal is open; refusing peer import until resolved");
            }

            Result<IAsyncDisposable, string> acquiredLock =
                await _refreshLock.AcquireAsync(_storage.Options.RefreshLockWaitBound, cancellationToken);
            if (acquiredLock.IsFailure)
            {
                return ImportAnswerResult.Failure(acquiredLock.Error);
            }

            refreshLock = acquiredLock.Value;

            Result<Unit, string> staged = await WriteAndVerifyOwnerOnlyAsync(LocalStagingPath, envelope.Plaintext, envelope.IncomingFingerprint, cancellationToken);
            if (staged.IsFailure)
            {
                return ImportAnswerResult.Failure(staged.Error);
            }

            CredentialPair? outgoingPair = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
            (AccountEmail? outgoingEmail, OAuthAccountBlock? outgoingBlock) =
                await ResolveLiveIdentityAsync(outgoingPair?.Fingerprint, cancellationToken);
            PeerV2Protocol.SealedPayloadWire? sealedExport = null;

            if (outgoingPair is not null)
            {
                string outgoingLabel = outgoingEmail?.Value ?? envelope.Email.Value;
                byte[] exportAad = PeerV2Protocol.ExportAad(outgoingLabel, envelope.TargetSide.Value, outgoingPair.Fingerprint.Sha256Hex);
                Result<PeerV2Protocol.SealedPayloadWire, string> sealedResult =
                    await SealExportAsync(LiveCredentialPath, envelope.Caller, exportAad, cancellationToken);
                if (sealedResult.IsFailure)
                {
                    StagedImportCredentialPairStore.DeleteIfPresent(LocalStagingPath);
                    return ImportAnswerResult.Failure(sealedResult.Error);
                }

                sealedExport = sealedResult.Value;
            }

            var importId = Guid.NewGuid();
            ITimer timeoutTimer = _clock.CreateTimer(OnActiveImportTimedOut, importId, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ActiveImport installed = new(
                envelope.Email,
                envelope.TargetSide,
                envelope.IncomingFingerprint,
                envelope.Account?.DeepClone().AsObject(),
                LocalStagingPath)
            {
                Caller = envelope.Caller,
                Id = importId,
                Permit = permit,
                RefreshLock = refreshLock,
                TimeoutTimer = timeoutTimer,
                StartedAt = _clock.GetUtcNow(),
                CommitBudget = envelope.CommitBudget,
                Outgoing = outgoingEmail,
                OutgoingFingerprint = outgoingPair?.Fingerprint,
                OutgoingAccount = outgoingBlock?.Raw.DeepClone().AsObject(),
            };
            if (!TryInstallActive(installed))
            {
                timeoutTimer.Dispose();
                StagedImportCredentialPairStore.DeleteIfPresent(LocalStagingPath);
                return ImportAnswerResult.Failure("peer import handler is disposed");
            }

            permit = null;
            refreshLock = null;

            return ImportAnswerResult.Success(new PeerV2Protocol.PeerV2ImportAnswerView
            {
                Outgoing = outgoingEmail?.Value,
                ExportedFingerprint = outgoingPair?.Fingerprint.Sha256Hex,
                OutgoingAccount = outgoingBlock?.Raw.DeepClone().AsObject(),
                SealedExport = sealedExport,
                AlreadyImported = false,
            });
        }
        catch
        {
            StagedImportCredentialPairStore.DeleteIfPresent(LocalStagingPath);
            throw;
        }
        finally
        {
            if (refreshLock is not null)
            {
                await refreshLock.DisposeAsync();
            }

            permit?.Dispose();
        }
    }

    private async Task<ImportAnswerResult> ImportToChildSideAsync(
        Peer child,
        IncomingImportEnvelope envelope,
        CancellationToken cancellationToken)
    {
        DiscardOrphanedRelayFiles();
        string mailbox = FileSystemCredentialPairStore.MailboxPath(_storage.Options.ProfilesRoot, child.Side);
        Directory.CreateDirectory(mailbox);
        var importId = Guid.NewGuid();
        string claimedPath = Path.Combine(mailbox, RelayFilePrefix + importId.ToString("N") + ".claim");
        string exportPath = Path.Combine(mailbox, RelayFilePrefix + importId.ToString("N") + ".export");

        IDisposable? permit = null;
        try
        {
            permit = await _storage.Gate.TryAcquireAsync(TimeSpan.Zero, cancellationToken);
            if (permit is null)
            {
                return ImportAnswerResult.Failure("another credential change is in progress");
            }

            Result<Unit, string> staged = await WriteAndVerifyOwnerOnlyAsync(claimedPath, envelope.Plaintext, envelope.IncomingFingerprint, cancellationToken);
            if (staged.IsFailure)
            {
                return ImportAnswerResult.Failure(staged.Error);
            }

            Result<PeerDashboard, string> childDash = await child.Instance.ReadDashboardAsync(cancellationToken);
            if (childDash.IsFailure)
            {
                return ImportAnswerResult.Failure(childDash.Error);
            }

            ImportRequest childRequest = new(
                envelope.Email,
                child.InPeerNamespace(claimedPath),
                envelope.IncomingFingerprint,
                envelope.Account?.DeepClone().AsObject() ?? [],
                child.InPeerNamespace(exportPath));
            Result<ImportAnswer, string> childAnswer = await child.Instance.ImportAsync(childRequest, cancellationToken);
            if (childAnswer.IsFailure)
            {
                return ImportAnswerResult.Failure(childAnswer.Error);
            }

            AccountEmail? resolvedOutgoing = childAnswer.Value.Outgoing ?? childDash.Value.LiveAccount;
            PeerV2Protocol.SealedPayloadWire? sealedExport = null;
            if (childAnswer.Value.ExportedFingerprint is RefreshTokenFingerprint exportedFp)
            {
                CredentialPair? verifiedExport = await StagedImportCredentialPairStore.ReadFreshAsync(exportPath, cancellationToken);
                if (verifiedExport is null || verifiedExport.Fingerprint != exportedFp)
                {
                    _ = await child.Instance.AbortImportAsync(envelope.Email, CancellationToken.None);
                    return ImportAnswerResult.Failure("child side export failed native fingerprint verification");
                }

                string outgoingName = resolvedOutgoing?.Value ?? envelope.Email.Value;
                byte[] exportAad = PeerV2Protocol.ExportAad(outgoingName, child.Side.Value, exportedFp.Sha256Hex);
                Result<PeerV2Protocol.SealedPayloadWire, string> sealedResult =
                    await SealExportAsync(exportPath, envelope.Caller, exportAad, cancellationToken);
                if (sealedResult.IsFailure)
                {
                    _ = await child.Instance.AbortImportAsync(envelope.Email, CancellationToken.None);
                    return ImportAnswerResult.Failure(sealedResult.Error);
                }

                sealedExport = sealedResult.Value;
            }

            JsonObject? matchedOutgoingAccount = PeerV2Protocol.AccountBlockNaming(childDash.Value.LiveAccountBlock, resolvedOutgoing);
            ITimer timeoutTimer = _clock.CreateTimer(OnActiveImportTimedOut, importId, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ActiveImport installed = new(
                envelope.Email,
                child.Side,
                envelope.IncomingFingerprint,
                envelope.Account?.DeepClone().AsObject(),
                claimedPath)
            {
                Caller = envelope.Caller,
                Id = importId,
                Permit = permit,
                TimeoutTimer = timeoutTimer,
                StartedAt = _clock.GetUtcNow(),
                CommitBudget = envelope.CommitBudget,
                Outgoing = resolvedOutgoing,
                OutgoingFingerprint = childAnswer.Value.ExportedFingerprint,
                OutgoingAccount = matchedOutgoingAccount,
                ChildPeer = child,
                ChildExportPath = exportPath,
            };
            if (!TryInstallActive(installed))
            {
                timeoutTimer.Dispose();
                _ = await child.Instance.AbortImportAsync(envelope.Email, CancellationToken.None);
                return ImportAnswerResult.Failure("peer import handler is disposed");
            }

            permit = null;

            return ImportAnswerResult.Success(new PeerV2Protocol.PeerV2ImportAnswerView
            {
                Outgoing = installed.Outgoing?.Value,
                ExportedFingerprint = installed.OutgoingFingerprint?.Sha256Hex,
                OutgoingAccount = installed.OutgoingAccount?.DeepClone().AsObject(),
                SealedExport = sealedExport,
                AlreadyImported = childAnswer.Value.AlreadyImported,
            });
        }
        finally
        {
            try
            {
                if (permit is not null)
                {
                    StagedImportCredentialPairStore.DeleteIfPresent(claimedPath);
                    StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
                }
            }
            finally
            {
                permit?.Dispose();
            }
        }
    }
}
