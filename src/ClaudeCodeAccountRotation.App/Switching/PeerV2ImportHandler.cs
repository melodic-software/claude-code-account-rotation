using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>Dependencies for <see cref="PeerV2ImportHandler"/>.</summary>
internal sealed record PeerV2ImportStorage(
    SwitchOptions Options,
    ClaudeStateFile StateFile,
    CredentialMutationGate Gate,
    PeerRegistry LocalPeers)
{
    public ManagedLoginPolicyReader? PolicyReader { get; init; }

    public ILoginSessionRunner? Logins { get; init; }
}

/// <summary>
/// Server-side handler for <c>/api/peer/v2/*</c> dashboard and two-phase sealed
/// credential hand-offs, supporting both this machine's local live side and
/// hierarchical relay to a configured local child side (such as WSL).
/// </summary>
internal sealed partial class PeerV2ImportHandler : IAsyncDisposable
{
    internal const string RelayFilePrefix = "peer-v2-relay-";
    internal const string OtherPeerOwnershipError = "open import belongs to another peer";

    private readonly IPeerCrypto _crypto;
    private readonly PeerV2ImportStorage _storage;
    private readonly ClaudeCodeAccountRotationConfiguration _configuration;
    private readonly FleetRuntimeConfig? _runtimeConfig;
    private readonly TimeProvider _clock;
    private readonly OAuthRefreshLock _refreshLock;
    private readonly PeerV2PendingPatchStore _pendingPatchStore;
    private readonly PeerV2ImportReceiptStore _receiptStore;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly Lock _activeLock = new();

    private ActiveImport? _active;
    private PeerV2PendingPatch? _pendingPatch;
    private CompletedImport? _lastCompleted;
    private bool _disposed;

    public PeerV2ImportHandler(
        IPeerCrypto crypto,
        PeerV2ImportStorage storage,
        ClaudeCodeAccountRotationConfiguration configuration,
        TimeProvider clock,
        FleetRuntimeConfig? runtimeConfig = null)
    {
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(clock);
        _crypto = crypto;
        _storage = storage;
        _configuration = configuration;
        _runtimeConfig = runtimeConfig;
        _clock = clock;
        _refreshLock = new OAuthRefreshLock(storage.Options.LiveConfigDirectory, clock);
        _pendingPatchStore = new PeerV2PendingPatchStore(storage.Options.AppDataDirectory);
        _receiptStore = new PeerV2ImportReceiptStore(storage.Options.AppDataDirectory);
    }

    public TimeSpan CommitBudget { get; init; } = RemotePeerPolicy.DefaultCommitBudget;

    public bool HasPendingWork
    {
        get
        {
            lock (_activeLock)
            {
                return _active is not null || _pendingPatch is not null || _pendingPatchStore.Exists;
            }
        }
    }

    public async Task<PeerV2Protocol.PeerV2DashboardView> ReadDashboardAsync(CancellationToken cancellationToken)
    {
        MachineConfiguration machine = _runtimeConfig?.Machine ?? _configuration.Machine ?? MachineConfiguration.Default;
        string machineLabel = _runtimeConfig is not null
            ? _runtimeConfig.DashboardMachineLabel
            : FleetRuntimeConfig.ResolveDisplayLabel(machine.Label);
        List<PeerV2Protocol.PeerV2SideView> sides = [];

        CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
        OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(cancellationToken);
        LiveOwner? resolvedOwner = livePair is null
            ? null
            : await new LiveOwnerRecord(_storage.Options.AppDataDirectory, _clock, NullLogger.Instance)
                .ResolveAsync(livePair.Fingerprint, stateBlock, cancellationToken);
        AccountEmail? effectiveEmail = resolvedOwner?.Email ?? stateBlock?.Email;
        OAuthAccountBlock? effectiveBlock = ResolveEffectiveAccountBlock(resolvedOwner, stateBlock);
        sides.Add(new PeerV2Protocol.PeerV2SideView
        {
            Side = LocalSideName.Value,
            Online = true,
            LiveAccount = effectiveEmail?.Value,
            LiveFingerprint = livePair?.Fingerprint.Sha256Hex,
            LiveAccountBlock = effectiveBlock?.Raw.DeepClone().AsObject(),
            Detail = effectiveEmail is null ? "online, holding nothing" : "online",
        });

        foreach (Peer child in _storage.LocalPeers.All)
        {
            Result<PeerDashboard, string> childDashboard = await child.Instance.ReadDashboardAsync(cancellationToken);
            if (childDashboard.IsSuccess)
            {
                PeerDashboard view = childDashboard.Value;
                sides.Add(new PeerV2Protocol.PeerV2SideView
                {
                    Side = child.Side.Value,
                    Online = true,
                    LiveAccount = view.LiveAccount?.Value,
                    LiveFingerprint = view.LiveFingerprint?.Sha256Hex,
                    LiveAccountBlock = view.LiveAccountBlock?.DeepClone().AsObject(),
                    Detail = view.LiveAccount is null ? "online, holding nothing" : "online",
                });
            }
            else
            {
                sides.Add(new PeerV2Protocol.PeerV2SideView
                {
                    Side = child.Side.Value,
                    Online = false,
                    Detail = "offline: " + childDashboard.Error,
                });
            }
        }

        return new PeerV2Protocol.PeerV2DashboardView
        {
            ProtocolVersion = ProtocolVersion.Current.Value,
            AppVersion = AppComposition.Version,
            MachineId = machine.Id.Value,
            MachineLabel = machineLabel,
            MachineRole = machine.Role.ToString().ToLowerInvariant(),
            Sides = sides,
        };
    }

    public async Task<Result<PeerV2Protocol.PeerV2ImportAnswerView, string>> ImportAsync(
        MachineId caller,
        PeerV2Protocol.PeerV2ImportRequestBody body,
        CancellationToken cancellationToken,
        TimeSpan? commitBudget = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        Result<AccountEmail, string> email = AccountEmail.Parse(body.Email ?? string.Empty);
        if (email.IsFailure)
        {
            return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(email.Error);
        }

        if (string.IsNullOrWhiteSpace(body.Fingerprint))
        {
            return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure("fingerprint is required");
        }

        if (ValidateIncomingAccountBlock(body.Account, email.Value) is string accountRefusal)
        {
            return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(accountRefusal);
        }

        SideName targetSide = ResolveTargetSide(body.TargetSide);
        Peer? configuredChild = _storage.LocalPeers.For(targetSide);
        if (configuredChild is null && targetSide != LocalSideName)
        {
            return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(
                "unknown target side '" + targetSide.Value + "' on this machine");
        }

        RefreshTokenFingerprint expected = new(body.Fingerprint.Trim());

        Result<SealedPeerPayload, string> wirePayload = PeerV2Protocol.FromWire(body.SealedCredentials);
        if (wirePayload.IsFailure)
        {
            return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(wirePayload.Error);
        }

        await _sync.WaitAsync(cancellationToken);
        ITimer? timerToArm = null;
        TimeSpan effectiveBudget = commitBudget is { Ticks: > 0 } customBudget ? customBudget : CommitBudget;
        if (configuredChild is not null && effectiveBudget > FollowerImport.DefaultCommitBudget)
        {
            effectiveBudget = FollowerImport.DefaultCommitBudget;
        }

        try
        {
            if (GetActive() is not null)
            {
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure("another peer import is already in flight");
            }

            if (await LoadPendingPatchLockedAsync() is PeerV2PendingPatch pending)
            {
                PendingPatchRecovery recovery = await RecoverPendingPatchWithGateLockedAsync(pending);
                if (recovery.Error is string recoveryError)
                {
                    return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(recoveryError);
                }

                if (recovery.Completed is CompletedImport recovered
                    && MatchesCompleted(recovered, caller, email.Value, targetSide)
                    && (recovered.IncomingFingerprint == expected || pending.IncomingFingerprint == expected))
                {
                    return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Success(new PeerV2Protocol.PeerV2ImportAnswerView
                    {
                        Outgoing = recovered.Outgoing?.Value,
                        ExportedFingerprint = recovered.OutgoingFingerprint?.Sha256Hex,
                        OutgoingAccount = recovered.OutgoingAccount?.DeepClone().AsObject(),
                        AlreadyImported = true,
                    });
                }
            }

            if (_lastCompleted is CompletedImport done
                && MatchesCompleted(done, caller, email.Value, targetSide)
                && done.IncomingFingerprint == expected)
            {
                if (await IsLastCompletedStillLiveAsync(done, cancellationToken))
                {
                    return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Success(new PeerV2Protocol.PeerV2ImportAnswerView
                    {
                        Outgoing = done.Outgoing?.Value,
                        ExportedFingerprint = done.OutgoingFingerprint?.Sha256Hex,
                        OutgoingAccount = done.OutgoingAccount?.DeepClone().AsObject(),
                        AlreadyImported = true,
                    });
                }

                _lastCompleted = null;
            }

            byte[] importAad = PeerV2Protocol.ImportAad(email.Value.Value, targetSide.Value, expected.Sha256Hex);
            Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(wirePayload.Value, caller, importAad);
            if (unsealed.IsFailure)
            {
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure("could not unseal incoming credentials: " + unsealed.Error);
            }

            byte[] plaintext = unsealed.Value.ToArray();
            try
            {
                Result<CredentialPair, string> parsedPair = ParseAndVerifyPair(plaintext, expected);
                if (parsedPair.IsFailure)
                {
                    return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(parsedPair.Error);
                }

                Result<Unit, string> removed = await _receiptStore.RemoveAsync(caller, email.Value, targetSide, expected, cancellationToken);
                if (removed.IsFailure)
                {
                    return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(removed.Error);
                }
                IncomingImportEnvelope envelope = new(caller, targetSide, email.Value, body, plaintext)
                {
                    CommitBudget = effectiveBudget,
                };
                Result<PeerV2Protocol.PeerV2ImportAnswerView, string> answer = configuredChild is not null
                    ? await ImportToChildSideAsync(configuredChild, envelope, cancellationToken)
                    : await ImportToLocalSideAsync(envelope, cancellationToken);
                if (answer.IsSuccess)
                {
                    timerToArm = GetActive()?.TimeoutTimer;
                }

                return answer;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            _sync.Release();
            _ = timerToArm?.Change(effectiveBudget, Timeout.InfiniteTimeSpan);
        }
    }

    public async Task<Result<PeerV2Protocol.PeerV2CommitResultView, string>> CommitAsync(
        MachineId caller,
        PeerV2Protocol.PeerV2CommitBody body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        Result<AccountEmail, string> email = AccountEmail.Parse(body.Email ?? string.Empty);
        if (email.IsFailure)
        {
            return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(email.Error);
        }

        SideName targetSide = ResolveTargetSide(body.TargetSide);

        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (await LoadPendingPatchLockedAsync() is PeerV2PendingPatch pending)
            {
                if (pending.Caller != caller)
                {
                    return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(OtherPeerOwnershipError);
                }

                PendingPatchRecovery recovery = await RecoverPendingPatchWithGateLockedAsync(pending);
                if (recovery.Error is string recoveryError)
                {
                    return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(recoveryError);
                }

                if (recovery.Completed is CompletedImport done)
                {
                    if (done.Email != email.Value || done.Side != targetSide)
                    {
                        return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure("open post-swap reconciliation does not match commit target");
                    }

                    return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Success(new PeerV2Protocol.PeerV2CommitResultView
                    {
                        Outgoing = done.Outgoing?.Value,
                        OutgoingFingerprint = done.OutgoingFingerprint?.Sha256Hex,
                        OutgoingAccount = done.OutgoingAccount?.DeepClone().AsObject(),
                        AlreadyImported = true,
                    });
                }
            }

            if (TryClaimActiveForCommit() is not ActiveImport active)
            {
                if (_lastCompleted is CompletedImport done && MatchesCompleted(done, caller, email.Value, targetSide))
                {
                    if (await IsLastCompletedStillLiveAsync(done, cancellationToken))
                    {
                        return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Success(new PeerV2Protocol.PeerV2CommitResultView
                        {
                            Outgoing = done.Outgoing?.Value,
                            OutgoingFingerprint = done.OutgoingFingerprint?.Sha256Hex,
                            OutgoingAccount = done.OutgoingAccount?.DeepClone().AsObject(),
                            AlreadyImported = true,
                        });
                    }

                    _lastCompleted = null;
                }

                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure("not imported: no export waiting for commit");
            }

            if (active.Caller != caller)
            {
                RestoreActiveAfterMismatch(active);
                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(OtherPeerOwnershipError);
            }

            if (active.Email != email.Value || active.Side != targetSide)
            {
                RestoreActiveAfterMismatch(active);
                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure("open import does not match commit target");
            }

            if (_clock.GetUtcNow() - active.StartedAt > active.CommitBudget)
            {
                await AbortClaimedAsync(active, CancellationToken.None);
                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure("commit arrived after commit budget elapsed; import aborted");
            }

            return active.ChildPeer is not null
                ? await CommitChildSideLockedAsync(active, cancellationToken)
                : await CommitLocalSideLockedAsync(active, cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task<Result<Unit, string>> AbortAsync(
        MachineId caller,
        PeerV2Protocol.PeerV2CommitBody body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        Result<AccountEmail, string> email = AccountEmail.Parse(body.Email ?? string.Empty);
        if (email.IsFailure)
        {
            return Result<Unit, string>.Failure(email.Error);
        }

        SideName targetSide = ResolveTargetSide(body.TargetSide);

        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (await LoadPendingPatchLockedAsync() is PeerV2PendingPatch pending
                && pending.Side == targetSide
                && pending.Caller != caller)
            {
                return Result<Unit, string>.Failure(OtherPeerOwnershipError);
            }

            if (TryClaimActiveForCommit() is ActiveImport active)
            {
                if (active.Caller != caller)
                {
                    RestoreActiveAfterMismatch(active);
                    return Result<Unit, string>.Failure(OtherPeerOwnershipError);
                }

                if (active.Email != email.Value || active.Side != targetSide)
                {
                    RestoreActiveAfterMismatch(active);
                    return Result<Unit, string>.Failure("open import does not match abort target");
                }

                await AbortClaimedAsync(active, cancellationToken);
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task<Result<PeerV2Protocol.PeerV2ImportStatusView, string>> StatusAsync(
        MachineId caller,
        AccountEmail? email,
        SideName? side,
        CancellationToken cancellationToken,
        RefreshTokenFingerprint? fingerprint = null)
    {
        SideName targetSide = side ?? LocalSideName;
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (await LoadPendingPatchLockedAsync() is PeerV2PendingPatch pending && pending.Side == targetSide)
            {
                if (pending.Caller != caller)
                {
                    return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Failure(OtherPeerOwnershipError);
                }

                if (email is null || pending.Email == email.Value)
                {
                    PendingPatchRecovery recovery = await RecoverPendingPatchWithGateLockedAsync(pending);
                    if (recovery.Error is string recoveryError)
                    {
                        return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Failure(recoveryError);
                    }
                }
            }

            if (GetActive() is ActiveImport active && active.Side == targetSide)
            {
                if (active.Caller != caller)
                {
                    return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Failure(OtherPeerOwnershipError);
                }

                if (email is null || active.Email == email.Value)
                {
                    return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Success(new PeerV2Protocol.PeerV2ImportStatusView
                    {
                        Imported = false,
                        JournalStep = ImportStep.Exported.ToString(),
                        LiveFingerprint = active.OutgoingFingerprint?.Sha256Hex,
                        LiveAccountBlock = active.OutgoingAccount?.DeepClone().AsObject(),
                        Detail = "import exported and waiting for commit",
                    });
                }
            }

            if (email is AccountEmail queriedEmail)
            {
                Result<PeerV2ImportReceipt?, string> receipt =
                    await _receiptStore.FindAsync(caller, queriedEmail, targetSide, fingerprint, cancellationToken);
                if (receipt.IsFailure)
                {
                    return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Failure(receipt.Error);
                }

                if (receipt.Value is not null)
                {
                    return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Success(new PeerV2Protocol.PeerV2ImportStatusView
                    {
                        Imported = true,
                        JournalStep = null,
                        Detail = "imported (confirmed by durable receipt)",
                    });
                }
            }

            if (_storage.LocalPeers.For(targetSide) is Peer child)
            {
                if (email is not AccountEmail targetEmail)
                {
                    return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Failure("email is required to query child side " + targetSide.Value);
                }

                Result<ImportStatus, string> childStatus = await child.Instance.ImportStatusAsync(targetEmail, cancellationToken);
                if (childStatus.IsFailure)
                {
                    return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Failure(
                        "child side " + targetSide.Value + " is unreachable: " + childStatus.Error);
                }

                ImportStatus s = childStatus.Value;
                bool childImported = s.Imported && (fingerprint is null || s.LiveFingerprint == fingerprint);
                return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Success(new PeerV2Protocol.PeerV2ImportStatusView
                {
                    Imported = childImported,
                    JournalStep = s.JournalStep?.ToString(),
                    LiveFingerprint = s.LiveFingerprint?.Sha256Hex,
                    LiveAccountBlock = s.LiveAccount?.Raw.DeepClone().AsObject(),
                    Detail = childImported ? s.Detail : "not imported",
                });
            }

            if (targetSide != LocalSideName)
            {
                return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Failure(
                    "unknown target side '" + targetSide.Value + "' on this machine");
            }

            CredentialPair? live = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
            OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(cancellationToken);
            LiveOwner? resolvedOwner = live is null
                ? null
                : await new LiveOwnerRecord(_storage.Options.AppDataDirectory, _clock, NullLogger.Instance)
                    .ResolveAsync(live.Fingerprint, stateBlock, cancellationToken);
            AccountEmail? effectiveEmail = resolvedOwner?.Email ?? stateBlock?.Email;
            OAuthAccountBlock? effectiveBlock = ResolveEffectiveAccountBlock(resolvedOwner, stateBlock);
            bool matchedCompleted = live is not null
                && email is AccountEmail completedEmail
                && _lastCompleted is CompletedImport done
                && MatchesCompleted(done, caller, completedEmail, targetSide)
                && done.IncomingFingerprint == live.Fingerprint;
            bool fingerprintMatches = live is not null && (fingerprint is null || live.Fingerprint == fingerprint);
            bool imported = fingerprintMatches
                && email is AccountEmail wanted
                && (effectiveEmail == wanted || matchedCompleted);
            return Result<PeerV2Protocol.PeerV2ImportStatusView, string>.Success(new PeerV2Protocol.PeerV2ImportStatusView
            {
                Imported = imported,
                JournalStep = null,
                LiveFingerprint = live?.Fingerprint.Sha256Hex,
                LiveAccountBlock = effectiveBlock?.Raw.DeepClone().AsObject(),
                Detail = imported ? "imported and live" : "not imported",
            });
        }
        finally
        {
            _sync.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        ActiveImport? active;
        lock (_activeLock)
        {
            _disposed = true;
            active = _active;
            _active = null;
        }

        if (active is not null)
        {
            active.TimeoutTimer?.Dispose();
            StagedImportCredentialPairStore.DeleteIfPresent(active.StagingPath);
            if (active.RefreshLock is IAsyncDisposable refreshLock)
            {
                await refreshLock.DisposeAsync();
            }

            active.Permit.Dispose();
        }

        _sync.Dispose();
    }

    private string LiveCredentialPath => Path.Combine(Path.GetFullPath(_storage.Options.LiveConfigDirectory), FileSystemCredentialPairStore.FileName);

    private string LocalStagingPath => Path.Combine(Path.GetFullPath(_storage.Options.LiveConfigDirectory), StagedImportCredentialPairStore.StagingFileName);

    internal static SideName LocalSideName
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return SideName.Windows;
            }

            if (OperatingSystem.IsMacOS())
            {
                return new SideName("macos");
            }

            if (OperatingSystem.IsLinux())
            {
                return new SideName("linux");
            }

            return new SideName("local");
        }
    }

    internal static SideName ResolveTargetSide(string? side) =>
        string.IsNullOrWhiteSpace(side)
        || string.Equals(side.Trim(), "local", StringComparison.OrdinalIgnoreCase)
            ? LocalSideName
            : new SideName(side.Trim());

    internal static bool IsOwnershipRefusal(string error) =>
        string.Equals(error, OtherPeerOwnershipError, StringComparison.Ordinal);

    private async Task<Result<PeerV2Protocol.PeerV2ImportAnswerView, string>> ImportToLocalSideAsync(
        IncomingImportEnvelope envelope,
        CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        IAsyncDisposable? refreshLock = null;
        try
        {
            try
            {
                permit = await _storage.Gate.AcquireAsync(TimeSpan.Zero, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure("another credential change is in progress");
            }

            if (_storage.PolicyReader is ManagedLoginPolicyReader policyReader)
            {
                ManagedLoginPolicy policy = await policyReader.ReadAsync(cancellationToken);
                if (policy.BlocksSwitching)
                {
                    string reason = policy.Unreadable
                        ? "managed login policy is unreadable (" + policy.Source + "); refusing peer import"
                        : "managed login policy enforces forceLoginOrgUUID (" + policy.Source + "); refusing peer import";
                    return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(reason);
                }
            }

            if (await new SwitchJournal(_storage.Options.AppDataDirectory).ReadOpenAsync(cancellationToken) is not null)
            {
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(
                    "an unreconciled local switch journal is open; refusing peer import until resolved");
            }

            Result<IAsyncDisposable, string> acquiredLock =
                await _refreshLock.AcquireAsync(_storage.Options.RefreshLockWaitBound, cancellationToken);
            if (acquiredLock.IsFailure)
            {
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(acquiredLock.Error);
            }

            refreshLock = acquiredLock.Value;

            RefreshTokenFingerprint incomingFp = new(envelope.Body.Fingerprint!.Trim());
            Result<Unit, string> staged = await WriteAndVerifyOwnerOnlyAsync(LocalStagingPath, envelope.Plaintext, incomingFp, cancellationToken);
            if (staged.IsFailure)
            {
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(staged.Error);
            }

            CredentialPair? outgoingPair = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
            OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(cancellationToken);
            LiveOwner? resolvedOwner = await new LiveOwnerRecord(_storage.Options.AppDataDirectory, _clock, NullLogger.Instance)
                .ResolveAsync(outgoingPair?.Fingerprint, stateBlock, cancellationToken);
            AccountEmail? outgoingEmail = resolvedOwner?.Email ?? stateBlock?.Email;
            OAuthAccountBlock? outgoingBlock = ResolveEffectiveAccountBlock(resolvedOwner, stateBlock);
            PeerV2Protocol.SealedPayloadWire? sealedExport = null;

            if (outgoingPair is not null)
            {
                byte[] outgoingBytes = await SharedFileReader.ReadAllBytesAsync(LiveCredentialPath, cancellationToken);
                try
                {
                    string outgoingLabel = outgoingEmail?.Value ?? envelope.Email.Value;
                    byte[] exportAad = PeerV2Protocol.ExportAad(outgoingLabel, envelope.TargetSide.Value, outgoingPair.Fingerprint.Sha256Hex);
                    Result<SealedPeerPayload, string> sealedResult = _crypto.Seal(outgoingBytes, envelope.Caller, exportAad);
                    if (sealedResult.IsFailure)
                    {
                        StagedImportCredentialPairStore.DeleteIfPresent(LocalStagingPath);
                        return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(sealedResult.Error);
                    }

                    sealedExport = PeerV2Protocol.ToWire(sealedResult.Value);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(outgoingBytes);
                }
            }

            var importId = Guid.NewGuid();
            ITimer timeoutTimer = _clock.CreateTimer(OnActiveImportTimedOut, importId, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ActiveImport installed = new(
                envelope.Email,
                envelope.TargetSide,
                incomingFp,
                envelope.Body.Account?.DeepClone().AsObject(),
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
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure("peer import handler is disposed");
            }

            permit = null;
            refreshLock = null;

            return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Success(new PeerV2Protocol.PeerV2ImportAnswerView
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

    private async Task<Result<PeerV2Protocol.PeerV2ImportAnswerView, string>> ImportToChildSideAsync(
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
            try
            {
                permit = await _storage.Gate.AcquireAsync(TimeSpan.Zero, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure("another credential change is in progress");
            }

            RefreshTokenFingerprint incomingFp = new(envelope.Body.Fingerprint!.Trim());
            Result<Unit, string> staged = await WriteAndVerifyOwnerOnlyAsync(claimedPath, envelope.Plaintext, incomingFp, cancellationToken);
            if (staged.IsFailure)
            {
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(staged.Error);
            }

            Result<PeerDashboard, string> childDash = await child.Instance.ReadDashboardAsync(cancellationToken);
            if (childDash.IsFailure)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(claimedPath);
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(childDash.Error);
            }

            AccountEmail? childOutgoing = childDash.Value.LiveAccount;

            ImportRequest childRequest = new(
                envelope.Email,
                child.InPeerNamespace(claimedPath),
                incomingFp,
                envelope.Body.Account?.DeepClone().AsObject() ?? [],
                child.InPeerNamespace(exportPath));
            Result<ImportAnswer, string> childAnswer = await child.Instance.ImportAsync(childRequest, cancellationToken);
            if (childAnswer.IsFailure)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(claimedPath);
                StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(childAnswer.Error);
            }

            PeerV2Protocol.SealedPayloadWire? sealedExport = null;
            if (childAnswer.Value.ExportedFingerprint is RefreshTokenFingerprint exportedFp)
            {
                CredentialPair? verifiedExport = await StagedImportCredentialPairStore.ReadFreshAsync(exportPath, cancellationToken);
                if (verifiedExport is null || verifiedExport.Fingerprint != exportedFp)
                {
                    _ = await child.Instance.AbortImportAsync(envelope.Email, CancellationToken.None);
                    StagedImportCredentialPairStore.DeleteIfPresent(claimedPath);
                    StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
                    return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure("child side export failed native fingerprint verification");
                }

                byte[] exportBytes = await SharedFileReader.ReadAllBytesAsync(exportPath, cancellationToken);
                try
                {
                    string outgoingName = childAnswer.Value.Outgoing?.Value ?? childOutgoing?.Value ?? envelope.Email.Value;
                    byte[] exportAad = PeerV2Protocol.ExportAad(outgoingName, child.Side.Value, exportedFp.Sha256Hex);
                    Result<SealedPeerPayload, string> sealedResult = _crypto.Seal(exportBytes, envelope.Caller, exportAad);
                    if (sealedResult.IsFailure)
                    {
                        _ = await child.Instance.AbortImportAsync(envelope.Email, CancellationToken.None);
                        StagedImportCredentialPairStore.DeleteIfPresent(claimedPath);
                        StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
                        return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure(sealedResult.Error);
                    }

                    sealedExport = PeerV2Protocol.ToWire(sealedResult.Value);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(exportBytes);
                }
            }

            AccountEmail? resolvedOutgoing = childAnswer.Value.Outgoing ?? childOutgoing;
            JsonObject? matchedOutgoingAccount = MatchingAccountBlock(childDash.Value.LiveAccountBlock, resolvedOutgoing);
            ITimer timeoutTimer = _clock.CreateTimer(OnActiveImportTimedOut, importId, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ActiveImport installed = new(
                envelope.Email,
                child.Side,
                incomingFp,
                envelope.Body.Account?.DeepClone().AsObject(),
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
                StagedImportCredentialPairStore.DeleteIfPresent(claimedPath);
                StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
                return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Failure("peer import handler is disposed");
            }

            permit = null;

            return Result<PeerV2Protocol.PeerV2ImportAnswerView, string>.Success(new PeerV2Protocol.PeerV2ImportAnswerView
            {
                Outgoing = installed.Outgoing?.Value,
                ExportedFingerprint = installed.OutgoingFingerprint?.Sha256Hex,
                OutgoingAccount = installed.OutgoingAccount?.DeepClone().AsObject(),
                SealedExport = sealedExport,
                AlreadyImported = childAnswer.Value.AlreadyImported,
            });
        }
        catch
        {
            StagedImportCredentialPairStore.DeleteIfPresent(claimedPath);
            StagedImportCredentialPairStore.DeleteIfPresent(exportPath);
            throw;
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private async Task<Result<PeerV2Protocol.PeerV2CommitResultView, string>> CommitLocalSideLockedAsync(
        ActiveImport active,
        CancellationToken cancellationToken)
    {
        bool swapped = false;
        PeerV2PendingPatch? pending = null;
        try
        {
            bool liveExists = File.Exists(LiveCredentialPath);
            CredentialPair? currentLive = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
            if ((active.OutgoingFingerprint is null && liveExists)
                || currentLive?.Fingerprint != active.OutgoingFingerprint)
            {
                await AbortClaimedAsync(active, CancellationToken.None);
                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure("live pair rotated during import; commit aborted");
            }

            pending = new PeerV2PendingPatch(
                active.Email,
                active.Side,
                active.IncomingFingerprint,
                active.IncomingAccount?.DeepClone().AsObject() ?? new JsonObject(),
                active.Outgoing)
            {
                Caller = active.Caller,
                OutgoingFingerprint = currentLive?.Fingerprint ?? active.OutgoingFingerprint,
                OutgoingAccount = active.OutgoingAccount?.DeepClone().AsObject(),
                Swapped = false,
            };
            await _pendingPatchStore.WriteAsync(pending, CancellationToken.None);

            Directory.CreateDirectory(Path.GetDirectoryName(LiveCredentialPath)!);
            File.Move(active.StagingPath, LiveCredentialPath, overwrite: true);
            File.SetLastWriteTimeUtc(LiveCredentialPath, _clock.GetUtcNow().UtcDateTime);
            swapped = true;

            pending = pending with { Swapped = true };
            await _pendingPatchStore.WriteAsync(pending, CancellationToken.None);
            _pendingPatch = pending;
            Result<CompletedImport, string> patched = await TryCompletePendingPatchLockedAsync(pending, active.IncomingFingerprint);
            if (patched.IsFailure)
            {
                return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Failure(patched.Error);
            }

            return Result<PeerV2Protocol.PeerV2CommitResultView, string>.Success(new PeerV2Protocol.PeerV2CommitResultView
            {
                Outgoing = active.Outgoing?.Value,
                OutgoingFingerprint = active.OutgoingFingerprint?.Sha256Hex,
                OutgoingAccount = active.OutgoingAccount?.DeepClone().AsObject(),
                AlreadyImported = false,
            });
        }
        catch
        {
            if (!swapped)
            {
                if (pending is not null)
                {
                    await _pendingPatchStore.ClearAsync(CancellationToken.None);
                }

                await AbortClaimedAsync(active, CancellationToken.None);
            }

            throw;
        }
        finally
        {
            if (swapped)
            {
                active.TimeoutTimer?.Dispose();
                if (active.RefreshLock is IAsyncDisposable refreshLock)
                {
                    await refreshLock.DisposeAsync();
                }

                active.Permit.Dispose();
            }
        }
    }
}
