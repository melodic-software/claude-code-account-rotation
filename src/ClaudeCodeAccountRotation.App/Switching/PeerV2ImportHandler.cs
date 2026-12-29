using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using CommitAnswer = ClaudeCodeAccountRotation.Core.Result<
    ClaudeCodeAccountRotation.App.Adapters.Peers.PeerV2Protocol.PeerV2CommitResultView,
    string>;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record PeerV2ImportStorage(
    SwitchOptions Options,
    ClaudeStateFile StateFile,
    CredentialMutationGate Gate,
    PeerRegistry LocalPeers)
{
    public ManagedLoginPolicyReader? PolicyReader { get; init; }

    public ILoginSessionRunner? Logins { get; init; }

    public ILogger? Logger { get; init; }
}

internal sealed class PeerV2ImportHandler : IAsyncDisposable
{
    internal const string RelayFilePrefix = "peer-v2-relay-";
    internal const string OtherPeerOwnershipError = "open import belongs to another peer";

    private readonly PeerV2ImportRuntime _runtime;
    private readonly PeerV2ImportSlots _slots;
    private readonly PeerV2ImportSession _session;
    private readonly PeerV2ImportExecutor _executor;
    private readonly PeerV2ImportStatusReader _statusReader;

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
        _runtime = new PeerV2ImportRuntime(crypto, storage, configuration, clock, runtimeConfig)
        {
            RefreshLock = new OAuthRefreshLock(storage.Options.LiveConfigDirectory, clock),
            LiveOwner = new LiveOwnerRecord(storage.Options.AppDataDirectory, clock, NullLogger.Instance),
            PendingPatchStore = new PeerV2PendingPatchStore(storage.Options.AppDataDirectory),
            ReceiptStore = new PeerV2ImportReceiptStore(storage.Options.AppDataDirectory),
            Sync = new SemaphoreSlim(1, 1),
        };
        _slots = new PeerV2ImportSlots(_runtime);
        _session = new PeerV2ImportSession(_runtime, _slots);
        _executor = new PeerV2ImportExecutor(_runtime, _slots, _session);
        _statusReader = new PeerV2ImportStatusReader(_runtime, _slots, _session);
    }

    public TimeSpan CommitBudget { get; init; } = RemotePeerPolicy.DefaultCommitBudget;

    public bool HasPendingWork => _session.HasPendingWork;

    public async Task<PeerV2Protocol.PeerV2DashboardView> ReadDashboardAsync(CancellationToken cancellationToken)
    {
        MachineConfiguration machine = _runtime.RuntimeConfig?.Machine ?? _runtime.Configuration.Machine ?? MachineConfiguration.Default;
        string machineLabel = _runtime.RuntimeConfig is null
            ? FleetRuntimeConfig.ResolveDisplayLabel(machine.Label)
            : _runtime.RuntimeConfig.DashboardMachineLabel;
        List<PeerV2Protocol.PeerV2SideView> sides = [];

        CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(_runtime.LiveCredentialPath, cancellationToken);
        (AccountEmail? effectiveEmail, OAuthAccountBlock? effectiveBlock) =
            await _slots.ResolveLiveIdentityAsync(livePair?.Fingerprint, cancellationToken);
        sides.Add(new PeerV2Protocol.PeerV2SideView
        {
            Side = LocalSideName.Value,
            Online = true,
            LiveAccount = effectiveEmail?.Value,
            LiveFingerprint = livePair?.Fingerprint.Sha256Hex,
            LiveAccountBlock = effectiveBlock?.Raw.DeepClone().AsObject(),
            Detail = effectiveEmail is null ? "online, holding nothing" : "online",
        });

        foreach (Peer child in _runtime.Storage.LocalPeers.All)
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
            AppVersion = AppVersion.Current,
            MachineId = machine.Id.Value,
            MachineLabel = machineLabel,
            MachineRole = machine.Role.ToString().ToLowerInvariant(),
            Sides = sides,
        };
    }

    public Task<Result<PeerV2Protocol.PeerV2ImportAnswerView, string>> ImportAsync(
        MachineId caller,
        PeerV2Protocol.PeerV2ImportRequestBody body,
        CancellationToken cancellationToken,
        TimeSpan? commitBudget = null)
    {
        TimeSpan budget = commitBudget is { Ticks: > 0 } custom ? custom : CommitBudget;
        return _executor.ImportAsync(caller, body, budget, cancellationToken);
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
            return CommitAnswer.Failure(email.Error);
        }

        SideName targetSide = ResolveTargetSide(body.TargetSide);

        await _runtime.Sync.WaitAsync(cancellationToken);
        try
        {
            if (await CommitOfPendingPatchLockedAsync(caller, email.Value, targetSide) is { } settled)
            {
                return settled;
            }

            if (_session.TryClaimActiveForCommit() is not ActiveImport active)
            {
                return await RepeatedCommitLockedAsync(caller, email.Value, targetSide, cancellationToken);
            }

            if (OwnershipProblem(active, caller, email.Value, targetSide, "commit") is string problem)
            {
                _session.RestoreActiveAfterMismatch(active);
                return CommitAnswer.Failure(problem);
            }

            if (_runtime.Clock.GetUtcNow() - active.StartedAt > active.CommitBudget)
            {
                await PeerV2ImportSession.AbortClaimedAsync(active, CancellationToken.None);
                return CommitAnswer.Failure("commit arrived after commit budget elapsed; import aborted");
            }

            return active.ChildPeer is null
                ? await CommitLocalSideLockedAsync(active, cancellationToken)
                : await _session.CommitChildSideLockedAsync(active, cancellationToken);
        }
        finally
        {
            _runtime.Sync.Release();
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

        await _runtime.Sync.WaitAsync(cancellationToken);
        try
        {
            if (await _session.LoadPendingPatchLockedAsync() is PeerV2PendingPatch pending
                && pending.Side == targetSide
                && pending.Caller != caller)
            {
                return Result<Unit, string>.Failure(OtherPeerOwnershipError);
            }

            if (_session.TryClaimActiveForCommit() is ActiveImport active)
            {
                if (OwnershipProblem(active, caller, email.Value, targetSide, "abort") is string problem)
                {
                    _session.RestoreActiveAfterMismatch(active);
                    return Result<Unit, string>.Failure(problem);
                }

                await PeerV2ImportSession.AbortClaimedAsync(active, cancellationToken);
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            _runtime.Sync.Release();
        }
    }

    public Task<Result<PeerV2Protocol.PeerV2ImportStatusView, string>> StatusAsync(
        MachineId caller,
        AccountEmail? email,
        SideName? side,
        CancellationToken cancellationToken,
        RefreshTokenFingerprint? fingerprint = null) =>
        _statusReader.StatusAsync(new PeerV2ImportStatusQuery(caller, email, side ?? LocalSideName, fingerprint), cancellationToken);

    public Task<Result<string, string>> RecoverPendingPatchAsync(CancellationToken cancellationToken) =>
        _session.RecoverPendingPatchAsync(cancellationToken);

    public Task<int> ReconcileUntrackedReceiptHoldersAsync(CancellationToken cancellationToken) =>
        _slots.ReconcileUntrackedReceiptHoldersAsync(cancellationToken);

    public void DiscardOrphanedRelayFiles() => _session.DiscardOrphanedRelayFiles();

    public ValueTask DisposeAsync()
    {
        _session.DisposeActive();
        _runtime.Sync.Dispose();
        return ValueTask.CompletedTask;
    }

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

    internal static string UnknownTargetSide(SideName side) =>
        "unknown target side '" + side.Value + "' on this machine";

    internal static bool IsOwnershipRefusal(string error) =>
        string.Equals(error, OtherPeerOwnershipError, StringComparison.Ordinal);

    internal static string? ValidateIncomingAccountBlock(JsonObject? account, AccountEmail expectedEmail) =>
        PeerV2ImportSession.ValidateIncomingAccountBlock(account, expectedEmail);

    private static string? OwnershipProblem(ActiveImport active, MachineId caller, AccountEmail email, SideName side, string action)
    {
        if (active.Caller != caller)
        {
            return OtherPeerOwnershipError;
        }

        return active.Email == email && active.Side == side
            ? null
            : "open import does not match " + action + " target";
    }

    private async Task<CommitAnswer?> CommitOfPendingPatchLockedAsync(MachineId caller, AccountEmail email, SideName side)
    {
        if (await _session.LoadPendingPatchLockedAsync() is not PeerV2PendingPatch pending)
        {
            return null;
        }

        if (pending.Caller != caller)
        {
            return CommitAnswer.Failure(OtherPeerOwnershipError);
        }

        PendingPatchRecovery recovery = await _session.RecoverPendingPatchWithGateLockedAsync(pending);
        if (recovery.Error is string recoveryError)
        {
            return CommitAnswer.Failure(recoveryError);
        }

        if (recovery.Completed is not CompletedImport done)
        {
            return null;
        }

        return done.Email == email && done.Side == side
            ? CommitAnswer.Success(done.ToCommitResult(alreadyImported: true))
            : CommitAnswer.Failure("open post-swap reconciliation does not match commit target");
    }

    private async Task<CommitAnswer> RepeatedCommitLockedAsync(
        MachineId caller,
        AccountEmail email,
        SideName side,
        CancellationToken cancellationToken)
    {
        if (_session.LastCompleted is CompletedImport done && PeerV2ImportSession.MatchesCompleted(done, caller, email, side))
        {
            if (await _session.IsLastCompletedStillLiveAsync(done, cancellationToken))
            {
                return CommitAnswer.Success(done.ToCommitResult(alreadyImported: true));
            }

            _session.ClearLastCompleted();
        }

        return CommitAnswer.Failure("not imported: no export waiting for commit");
    }

    private async Task<Result<PeerV2Protocol.PeerV2CommitResultView, string>> CommitLocalSideLockedAsync(
        ActiveImport active,
        CancellationToken cancellationToken)
    {
        bool swapped = false;
        bool aborted = false;
        PeerV2PendingPatch? pending = null;
        try
        {
            bool liveExists = File.Exists(_runtime.LiveCredentialPath);
            CredentialPair? currentLive = await StagedImportCredentialPairStore.ReadFreshAsync(_runtime.LiveCredentialPath, cancellationToken);
            if ((active.OutgoingFingerprint is null && liveExists)
                || currentLive?.Fingerprint != active.OutgoingFingerprint)
            {
                aborted = true;
                await PeerV2ImportSession.AbortClaimedAsync(active, CancellationToken.None);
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
                OutgoingFingerprint = active.OutgoingFingerprint,
                OutgoingAccount = active.OutgoingAccount?.DeepClone().AsObject(),
                Swapped = false,
            };
            await _runtime.PendingPatchStore.WriteAsync(pending, CancellationToken.None);

            Directory.CreateDirectory(Path.GetDirectoryName(_runtime.LiveCredentialPath)!);
            DateTime swappedAt = _runtime.Clock.GetUtcNow().UtcDateTime;
            File.Move(active.StagingPath, _runtime.LiveCredentialPath, overwrite: true);
            swapped = true;
            File.SetLastWriteTimeUtc(_runtime.LiveCredentialPath, swappedAt);

            pending = pending with { Swapped = true };
            await _runtime.PendingPatchStore.WriteAsync(pending, CancellationToken.None);
            _session.SetPendingPatch(pending);
            Result<CompletedImport, string> patched = await _session.TryCompletePendingPatchLockedAsync(pending, active.IncomingFingerprint);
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
            if (!swapped && !aborted)
            {
                if (pending is not null)
                {
                    await _runtime.PendingPatchStore.ClearAsync(CancellationToken.None);
                }

                aborted = true;
                await PeerV2ImportSession.AbortClaimedAsync(active, CancellationToken.None);
            }

            throw;
        }
        finally
        {
            if (!aborted)
            {
                active.TimeoutTimer?.Dispose();
                await active.ReleaseLocksAsync();
            }
        }
    }
}
