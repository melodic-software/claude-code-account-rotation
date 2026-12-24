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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using CommitAnswer = ClaudeCodeAccountRotation.Core.Result<
    ClaudeCodeAccountRotation.App.Switching.PeerV2Protocol.PeerV2CommitResultView,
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

internal sealed partial class PeerV2ImportHandler : IAsyncDisposable
{
    internal const string RelayFilePrefix = "peer-v2-relay-";
    internal const string OtherPeerOwnershipError = "open import belongs to another peer";

    private readonly IPeerCrypto _crypto;
    private readonly PeerV2ImportStorage _storage;
    private readonly ClaudeCodeAccountRotationConfiguration _configuration;
    private readonly FleetRuntimeConfig? _runtimeConfig;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly OAuthRefreshLock _refreshLock;
    private readonly LiveOwnerRecord _liveOwner;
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
        _logger = storage.Logger ?? NullLogger.Instance;
        _refreshLock = new OAuthRefreshLock(storage.Options.LiveConfigDirectory, clock);
        _liveOwner = new LiveOwnerRecord(storage.Options.AppDataDirectory, clock, NullLogger.Instance);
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
        string machineLabel = _runtimeConfig is null
            ? FleetRuntimeConfig.ResolveDisplayLabel(machine.Label)
            : _runtimeConfig.DashboardMachineLabel;
        List<PeerV2Protocol.PeerV2SideView> sides = [];

        CredentialPair? livePair = await StagedImportCredentialPairStore.ReadFreshAsync(LiveCredentialPath, cancellationToken);
        (AccountEmail? effectiveEmail, OAuthAccountBlock? effectiveBlock) =
            await ResolveLiveIdentityAsync(livePair?.Fingerprint, cancellationToken);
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

        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (await CommitOfPendingPatchLockedAsync(caller, email.Value, targetSide) is { } settled)
            {
                return settled;
            }

            if (TryClaimActiveForCommit() is not ActiveImport active)
            {
                return await RepeatedCommitLockedAsync(caller, email.Value, targetSide, cancellationToken);
            }

            if (OwnershipProblem(active, caller, email.Value, targetSide, "commit") is string problem)
            {
                RestoreActiveAfterMismatch(active);
                return CommitAnswer.Failure(problem);
            }

            if (_clock.GetUtcNow() - active.StartedAt > active.CommitBudget)
            {
                await AbortClaimedAsync(active, CancellationToken.None);
                return CommitAnswer.Failure("commit arrived after commit budget elapsed; import aborted");
            }

            return active.ChildPeer is null
                ? await CommitLocalSideLockedAsync(active, cancellationToken)
                : await CommitChildSideLockedAsync(active, cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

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
        if (await LoadPendingPatchLockedAsync() is not PeerV2PendingPatch pending)
        {
            return null;
        }

        if (pending.Caller != caller)
        {
            return CommitAnswer.Failure(OtherPeerOwnershipError);
        }

        PendingPatchRecovery recovery = await RecoverPendingPatchWithGateLockedAsync(pending);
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
        if (_lastCompleted is CompletedImport done && MatchesCompleted(done, caller, email, side))
        {
            if (await IsLastCompletedStillLiveAsync(done, cancellationToken))
            {
                return CommitAnswer.Success(done.ToCommitResult(alreadyImported: true));
            }

            _lastCompleted = null;
        }

        return CommitAnswer.Failure("not imported: no export waiting for commit");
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
                if (OwnershipProblem(active, caller, email.Value, targetSide, "abort") is string problem)
                {
                    RestoreActiveAfterMismatch(active);
                    return Result<Unit, string>.Failure(problem);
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

    public ValueTask DisposeAsync()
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
            UnwindActiveImport(active);
        }

        _sync.Dispose();
        return ValueTask.CompletedTask;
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
                OutgoingFingerprint = active.OutgoingFingerprint,
                OutgoingAccount = active.OutgoingAccount?.DeepClone().AsObject(),
                Swapped = false,
            };
            await _pendingPatchStore.WriteAsync(pending, CancellationToken.None);

            Directory.CreateDirectory(Path.GetDirectoryName(LiveCredentialPath)!);
            DateTime swappedAt = _clock.GetUtcNow().UtcDateTime;
            File.Move(active.StagingPath, LiveCredentialPath, overwrite: true);
            swapped = true;
            File.SetLastWriteTimeUtc(LiveCredentialPath, swappedAt);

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
                try
                {
                    if (pending is not null)
                    {
                        await _pendingPatchStore.ClearAsync(CancellationToken.None);
                    }
                }
                finally
                {
                    await AbortClaimedAsync(active, CancellationToken.None);
                }
            }

            throw;
        }
        finally
        {
            if (swapped)
            {
                active.TimeoutTimer?.Dispose();
                await active.ReleaseLocksAsync();
            }
        }
    }
}
