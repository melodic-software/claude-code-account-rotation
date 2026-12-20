using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Fleet.Edge;

/// <summary>Storage dependencies for <see cref="TravelReserveCoordinator"/>.</summary>
internal sealed record TravelReserveStorage(
    FileSystemCredentialPairStore Pairs,
    ProfileFolderStore Profiles,
    ClaudeStateFile StateFile,
    CredentialMutationGate Gate,
    SwitchOptions Options)
{
    public ILoginSessionRunner? Logins { get; init; }

    public RecoveryFiles? Recovery { get; init; }

    public QuotaState? Quota { get; init; }
}

/// <summary>Result of checking out one parked slot into a remote edge machine's travel reserve.</summary>
internal sealed record TravelReserveCheckoutPayload(
    TravelReserveLease Lease,
    JsonObject? AccountBlock,
    SealedPeerPayload SealedCredentials);

/// <summary>Request to return a rotated travel-reserve credential pair back to the primary store.</summary>
internal sealed record TravelReserveCheckinRequest(
    AccountEmail Email,
    MachineId HolderMachine,
    SealedPeerPayload SealedReturn,
    RefreshTokenFingerprint ExpectedFingerprint);

/// <summary>Edge-side deposit parameters for storing a checked-out reserve pair locally.</summary>
internal sealed record EdgeReserveDeposit(
    AccountEmail Email,
    MachineId PrimaryMachine,
    SealedPeerPayload SealedCredentials,
    RefreshTokenFingerprint ExpectedFingerprint,
    JsonObject? AccountBlock = null);

/// <summary>Prepared encrypted checkin package leaving an edge machine back to the primary store.</summary>
internal sealed record EdgePreparedCheckin(
    AccountEmail Email,
    RefreshTokenFingerprint Fingerprint,
    SealedPeerPayload SealedCredentials);

/// <summary>
/// Coordinates single-holder travel-reserve checkouts and checkins between a
/// primary leader and an edge host, plus offline local switching on the edge
/// host across checked-out reserve slots.
/// </summary>
internal sealed partial class TravelReserveCoordinator
{
    public const string EdgeLeaseFileName = "reserve-lease.json";
    public const string CheckinDirectoryName = ".checkin";

    private readonly IPeerCrypto _crypto;
    private readonly TravelReserveStorage _storage;
    private readonly ClaudeCodeAccountRotationConfiguration _configuration;
    private readonly TimeProvider _clock;
    private readonly OAuthRefreshLock _refreshLock;
    private readonly LiveOwnerRecord _liveOwner;
    private readonly SwitchJournal _journal;
    private readonly ManagedLoginPolicyReader _policyReader;

    public TravelReserveCoordinator(
        IPeerCrypto crypto,
        TravelReserveStorage storage,
        ClaudeCodeAccountRotationConfiguration configuration,
        TimeProvider clock,
        ManagedLoginPolicyReader? policyReader = null)
    {
        ArgumentNullException.ThrowIfNull(crypto);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(clock);
        _crypto = crypto;
        _storage = storage;
        _configuration = configuration;
        _clock = clock;
        _refreshLock = new OAuthRefreshLock(storage.Options.LiveConfigDirectory, clock);
        _liveOwner = new LiveOwnerRecord(storage.Options.AppDataDirectory, clock, NullLogger<TravelReserveCoordinator>.Instance);
        _journal = new SwitchJournal(storage.Options.AppDataDirectory);
        _policyReader = policyReader ?? ManagedLoginPolicyReader.ForCurrentMachine();
    }

    public static byte[] CheckoutAad(AccountEmail email, RefreshTokenFingerprint fingerprint) =>
        Encoding.UTF8.GetBytes("travel-reserve-checkout:" + email.Value + ":" + fingerprint.Sha256Hex);

    public static byte[] CheckinAad(AccountEmail email, RefreshTokenFingerprint fingerprint) =>
        Encoding.UTF8.GetBytes("travel-reserve-checkin:" + email.Value + ":" + fingerprint.Sha256Hex);

    public async Task<Result<TravelReserveCheckoutPayload, string>> CheckoutAsync(
        AccountEmail email,
        MachineId holderMachine,
        CancellationToken cancellationToken,
        PeerScope? callerScope = null)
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
                return Result<TravelReserveCheckoutPayload, string>.Failure("another credential change is in progress");
            }

            string folder = _storage.Profiles.FolderPathFor(email);
            if (_storage.Logins?.IsRunningAgainst(folder) == true)
            {
                return Result<TravelReserveCheckoutPayload, string>.Failure("a login session is running against " + email.Value + "; finish it before checkout");
            }

            if (_storage.Recovery?.HasRecoveryFor(folder) == true)
            {
                return Result<TravelReserveCheckoutPayload, string>.Failure("stranded refresh recovery exists for " + email.Value + "; restore it before checkout");
            }

            await ReconcileSlotOrphanLockedAsync(folder, cancellationToken);
            Result<TravelReserveCheckoutPayload, string>? resumed =
                await TryResumeUnacknowledgedCheckoutAsync(email, holderMachine, folder, cancellationToken);
            if (resumed is Result<TravelReserveCheckoutPayload, string> resumedResult)
            {
                return resumedResult;
            }

            (int activeCount, int maxSlots) = await ResolveCheckoutQuotaAsync(holderMachine, callerScope, cancellationToken);

            SlotState state = await ResolveSlotStateAsync(email, folder, cancellationToken);
            Result<Unit, string> eligible = TravelReserveRules.CanCheckout(state, activeCount, maxSlots);
            if (eligible.IsFailure)
            {
                return Result<TravelReserveCheckoutPayload, string>.Failure(eligible.Error);
            }

            CredentialPair? parked = await _storage.Pairs.ReadParkedAsync(folder, cancellationToken);
            if (parked is null)
            {
                return Result<TravelReserveCheckoutPayload, string>.Failure("target slot has no parked credentials");
            }

            OAuthAccountBlock? account = await _storage.Profiles.ReadAccountAsync(folder, cancellationToken);
            string slotPairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
            string transitPath = ReserveClaimedPath(holderMachine, folder);
            Directory.CreateDirectory(ReserveMailboxPath(holderMachine));

            DateTimeOffset now = _clock.GetUtcNow();
            TravelReserveLease lease = new(email, holderMachine, parked.Fingerprint, now);
            bool rollbackNeeded = true;
            try
            {
                await HolderRecordFile.WriteAsync(folder, lease.ToHolderRecord(), CancellationToken.None);
                RenameOnSameVolume(slotPairPath, transitPath);

                byte[] pairBytes = await SharedFileReader.ReadAllBytesAsync(transitPath, cancellationToken);
                try
                {
                    Result<SealedPeerPayload, string> sealedPair =
                        _crypto.Seal(pairBytes, holderMachine, CheckoutAad(email, parked.Fingerprint));
                    if (sealedPair.IsFailure)
                    {
                        await RollbackCheckoutAsync(transitPath, slotPairPath, folder);
                        rollbackNeeded = false;
                        return Result<TravelReserveCheckoutPayload, string>.Failure(sealedPair.Error);
                    }

                    rollbackNeeded = false;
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
            catch
            {
                if (rollbackNeeded)
                {
                    await RollbackCheckoutAsync(transitPath, slotPairPath, folder);
                }

                throw;
            }
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public async Task<Result<Unit, string>> AcknowledgeCheckoutAsync(
        AccountEmail email,
        MachineId holderMachine,
        CancellationToken cancellationToken)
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
                return Result<Unit, string>.Failure("another credential change is in progress");
            }

            string folder = _storage.Profiles.FolderPathFor(email);
            HolderRecord? holder = await HolderRecordFile.ReadAsync(folder, cancellationToken);
            if (holder is null
                || holder.Side != TravelReserveRules.ReserveSide
                || holder.Machine != holderMachine)
            {
                return Result<Unit, string>.Failure("slot is not checked out to travel reserve on " + holderMachine.Value);
            }

            StagedImportCredentialPairStore.DeleteIfPresent(ReserveClaimedPath(holderMachine, folder));
            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public async Task<Result<RefreshTokenFingerprint, string>> CheckinAsync(
        TravelReserveCheckinRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _storage.Gate.AcquireAsync(_storage.Options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<RefreshTokenFingerprint, string>.Failure("another credential change is in progress");
            }

            string folder = _storage.Profiles.FolderPathFor(request.Email);
            if (_storage.Logins?.IsRunningAgainst(folder) == true)
            {
                return Result<RefreshTokenFingerprint, string>.Failure("a login session is running against " + request.Email.Value + "; finish it before checkin");
            }

            string slotPairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
            HolderRecord? holder = await HolderRecordFile.ReadAsync(folder, cancellationToken);
            if (holder is null
                || holder.Side != TravelReserveRules.ReserveSide
                || holder.Machine != request.HolderMachine)
            {
                if (await TryVerifyAlreadyCheckedInByReceiptAsync(request, folder, cancellationToken) is RefreshTokenFingerprint receiptMatch)
                {
                    return Result<RefreshTokenFingerprint, string>.Success(receiptMatch);
                }

                if (holder is null
                    && await TryVerifyAlreadyCheckedInByParkedSlotAsync(request, folder, slotPairPath, cancellationToken) is RefreshTokenFingerprint alreadyParked)
                {
                    return Result<RefreshTokenFingerprint, string>.Success(alreadyParked);
                }

                return Result<RefreshTokenFingerprint, string>.Failure("slot is not checked out to travel reserve on " + request.HolderMachine.Value);
            }

            if (await SupersededFamilyFile.ReadAsync(folder, cancellationToken) is not null)
            {
                return Result<RefreshTokenFingerprint, string>.Failure("ForeignFamily: slot was superseded while in travel reserve");
            }

            if (File.Exists(slotPairPath))
            {
                if (await TryCompletePartiallyCommittedCheckinAsync(request, folder, slotPairPath, cancellationToken) is RefreshTokenFingerprint completed)
                {
                    return Result<RefreshTokenFingerprint, string>.Success(completed);
                }

                return Result<RefreshTokenFingerprint, string>.Failure("ForeignFamily: slot already holds a credential pair");
            }

            Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(
                request.SealedReturn,
                request.HolderMachine,
                CheckinAad(request.Email, request.ExpectedFingerprint));
            if (unsealed.IsFailure)
            {
                return Result<RefreshTokenFingerprint, string>.Failure("could not unseal returned travel-reserve pair: " + unsealed.Error);
            }

            string incomingPath = ReserveIncomingPath(request.HolderMachine, folder);
            byte[] plaintext = unsealed.Value.ToArray();
            try
            {
                Directory.CreateDirectory(ReserveMailboxPath(request.HolderMachine));
                AtomicBytesFile.WriteOwnerOnly(incomingPath, plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            CredentialPair? verified = await StagedImportCredentialPairStore.ReadFreshAsync(incomingPath, cancellationToken);
            if (verified is null || verified.Fingerprint != request.ExpectedFingerprint)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(incomingPath);
                return Result<RefreshTokenFingerprint, string>.Failure("returned travel-reserve pair failed SHA-256 verification");
            }

            RenameOnSameVolume(incomingPath, slotPairPath);
            StagedImportCredentialPairStore.DeleteIfPresent(ReserveClaimedPath(request.HolderMachine, folder));
            await HolderRecordFile.DeleteAsync(folder, CancellationToken.None);
            await RecordCheckinReceiptLockedAsync(request.Email, request.HolderMachine, verified.Fingerprint, CancellationToken.None);
            return Result<RefreshTokenFingerprint, string>.Success(verified.Fingerprint);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public async Task<bool> IsStillReservedByAsync(
        AccountEmail email,
        MachineId holderMachine,
        CancellationToken cancellationToken)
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
                return false;
            }

            string folder = _storage.Profiles.FolderPathFor(email);
            HolderRecord? holder = await HolderRecordFile.ReadAsync(folder, cancellationToken);
            if (holder is null
                || holder.Side != TravelReserveRules.ReserveSide
                || holder.Machine != holderMachine)
            {
                return false;
            }

            if (File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName)))
            {
                return false;
            }

            return await SupersededFamilyFile.ReadAsync(folder, cancellationToken) is null;
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public async Task<IReadOnlyList<TravelReserveLease>> ListPrimaryReserveLeasesAsync(CancellationToken cancellationToken)
    {
        List<TravelReserveLease> leases = [];
        foreach (ParkedProfile profile in await _storage.Profiles.ListAsync(cancellationToken))
        {
            HolderRecord? record = await HolderRecordFile.ReadAsync(profile.FolderPath, cancellationToken);
            if (record is not null
                && record.Side == TravelReserveRules.ReserveSide
                && record.Machine is MachineId machine)
            {
                leases.Add(new TravelReserveLease(profile.Email, machine, record.Fingerprint, record.Since));
            }
        }

        return leases;
    }

    public async Task<Result<Unit, string>> CanAcceptLocalReserveSlotAsync(
        AccountEmail email,
        CancellationToken cancellationToken)
    {
        int maxSlots = _configuration.Machine?.TravelReserve?.MaxSlots ?? TravelReserveConfiguration.DefaultMaxSlots;
        if (maxSlots <= 0)
        {
            return Result<Unit, string>.Failure("travel reserve is disabled on this edge host (maxSlots is 0)");
        }

        if (await ResolveLiveEmailWithStateFallbackAsync(cancellationToken) == email)
        {
            return Result<Unit, string>.Failure(email.Value + " is already live on this edge host");
        }

        string folder = _storage.Profiles.FolderPathFor(email);
        if (_storage.Logins?.IsRunningAgainst(folder) == true)
        {
            return Result<Unit, string>.Failure("a login session is running against " + email.Value + "; finish it before storing reserve credentials");
        }

        if (_storage.Recovery?.HasRecoveryFor(folder) == true)
        {
            return Result<Unit, string>.Failure("stranded refresh recovery exists for " + email.Value + "; restore it before storing reserve credentials");
        }

        string pairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
        if (File.Exists(pairPath) || File.Exists(LocalCheckinPairPath(email)))
        {
            return Result<Unit, string>.Failure("local reserve slot already holds a credential pair for " + email.Value);
        }

        int currentCount = await CountLocalReserveSlotsAsync(cancellationToken);
        if (currentCount >= maxSlots)
        {
            return Result<Unit, string>.Failure("edge travel reserve is full (" + currentCount + "/" + maxSlots + " slots in use)");
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    public async Task<Result<Unit, string>> StoreLocalReserveAsync(
        EdgeReserveDeposit deposit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deposit);
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _storage.Gate.AcquireAsync(_storage.Options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<Unit, string>.Failure("another credential change is in progress");
            }

            Result<Unit, string> capacity = await CanAcceptLocalReserveSlotAsync(deposit.Email, cancellationToken);
            if (capacity.IsFailure)
            {
                return capacity;
            }

            await _storage.Profiles.EnsureFolderAsync(deposit.Email, cancellationToken);
            string folder = _storage.Profiles.FolderPathFor(deposit.Email);
            string pairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);

            Result<ReadOnlyMemory<byte>, string> unsealed = _crypto.Unseal(
                deposit.SealedCredentials,
                deposit.PrimaryMachine,
                CheckoutAad(deposit.Email, deposit.ExpectedFingerprint));
            if (unsealed.IsFailure)
            {
                return Result<Unit, string>.Failure("could not unseal travel-reserve pair: " + unsealed.Error);
            }

            string incomingPath = pairPath + FileSystemCredentialPairStore.IncomingSuffix;
            byte[] plaintext = unsealed.Value.ToArray();
            try
            {
                AtomicBytesFile.WriteOwnerOnly(incomingPath, plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            CredentialPair? verified = await StagedImportCredentialPairStore.ReadFreshAsync(incomingPath, cancellationToken);
            if (verified is null || verified.Fingerprint != deposit.ExpectedFingerprint)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(incomingPath);
                return Result<Unit, string>.Failure("stored travel-reserve pair failed SHA-256 verification");
            }

            if (deposit.AccountBlock is JsonObject block)
            {
                await _storage.Profiles.WriteProfileAsync(folder, OAuthAccountBlock.FromJson(block), CancellationToken.None);
            }

            string leasePath = Path.Combine(folder, EdgeLeaseFileName);
            JsonObject marker = new()
            {
                ["primaryMachine"] = deposit.PrimaryMachine.Value,
                ["checkedOutAt"] = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            };
            await AtomicJsonFile.WriteAsync(leasePath, marker, CancellationToken.None);
            try
            {
                RenameOnSameVolume(incomingPath, pairPath);
            }
            catch
            {
                StagedImportCredentialPairStore.DeleteIfPresent(leasePath);
                StagedImportCredentialPairStore.DeleteIfPresent(incomingPath);
                throw;
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public async Task<Result<AccountEmail, string>> SwitchLocalWithReserveAsync(
        AccountEmail target,
        CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        IAsyncDisposable? refreshLock = null;
        try
        {
            try
            {
                permit = await _storage.Gate.AcquireAsync(_storage.Options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<AccountEmail, string>.Failure("another credential change is in progress");
            }

            Result<IAsyncDisposable, string> acquiredLock =
                await _refreshLock.AcquireAsync(_storage.Options.RefreshLockWaitBound, cancellationToken);
            if (acquiredLock.IsFailure)
            {
                return Result<AccountEmail, string>.Failure(acquiredLock.Error);
            }

            refreshLock = acquiredLock.Value;

            if (await _journal.ReadOpenAsync(cancellationToken) is not null)
            {
                return Result<AccountEmail, string>.Failure("a previous switch journal is open; reconcile before switching");
            }

            if (new PeerV2PendingPatchStore(_storage.Options.AppDataDirectory).Exists)
            {
                return Result<AccountEmail, string>.Failure("a previous peer import state-file patch is pending; reconcile before switching");
            }

            ManagedLoginPolicy policy = await _policyReader.ReadAsync(cancellationToken);
            if (policy.BlocksSwitching)
            {
                return Result<AccountEmail, string>.Failure(policy.Unreadable
                    ? "managed login policy is unreadable (" + policy.Source + "); refusing to switch"
                    : "managed login policy sets forceLoginOrgUUID (" + policy.Source + "); refusing to switch");
            }

            if (File.Exists(LocalCheckinPairPath(target)))
            {
                return Result<AccountEmail, string>.Failure(target.Value + " has a travel-reserve checkin in flight and cannot be switched live");
            }

            string targetFolder = _storage.Profiles.FolderPathFor(target);
            if (_storage.Logins?.IsRunningAgainst(targetFolder) == true)
            {
                return Result<AccountEmail, string>.Failure("a login session is running against " + target.Value + "; finish it before switching");
            }

            if (_storage.Recovery?.HasRecoveryFor(targetFolder) == true)
            {
                return Result<AccountEmail, string>.Failure("stranded refresh recovery exists for " + target.Value + "; restore it before switching");
            }

            CredentialPair? incoming = await _storage.Pairs.ReadParkedAsync(targetFolder, cancellationToken);
            if (incoming is null)
            {
                return Result<AccountEmail, string>.Failure("no local reserve pair for " + target.Value);
            }

            DateTimeOffset now = _clock.GetUtcNow();
            if ((incoming.LoginExpiresAt is DateTimeOffset expiresAt && expiresAt <= now)
                || _storage.Quota?.IsLoginDead(target, incoming.Fingerprint, now) == true)
            {
                return Result<AccountEmail, string>.Failure("local reserve login for " + target.Value + " has expired or requires login");
            }

            OAuthAccountBlock? incomingBlock = await _storage.Profiles.ReadAccountAsync(targetFolder, cancellationToken);
            if (incomingBlock is null || incomingBlock.Email is null)
            {
                return Result<AccountEmail, string>.Failure("local reserve folder has no account block for " + target.Value);
            }

            OAuthAccountBlock? stateBlock = await _storage.StateFile.ReadAccountBlockAsync(cancellationToken);
            CredentialPair? livePair = await _storage.Pairs.ReadLiveAsync(cancellationToken);
            LiveOwner? recordedOwner = await _liveOwner.ResolveAsync(livePair?.Fingerprint, stateBlock, cancellationToken);
            AccountEmail? resolvedLiveEmail = recordedOwner?.Email ?? stateBlock?.Email;
            OAuthAccountBlock? resolvedLiveBlock = recordedOwner?.Account ?? stateBlock;
            if (resolvedLiveEmail == target)
            {
                return Result<AccountEmail, string>.Failure(target.Value + " is already live on this edge machine");
            }

            AccountEmail? outgoingEmail = null;
            string? outgoingFolder = null;
            if (livePair is not null)
            {
                if (resolvedLiveEmail is not AccountEmail outgoing)
                {
                    return Result<AccountEmail, string>.Failure("live identity is unverified; refusing to overwrite live credential pair");
                }

                if (livePair.Fingerprint == incoming.Fingerprint)
                {
                    return Result<AccountEmail, string>.Failure("target reserve slot shares the live refresh token");
                }

                await _storage.Profiles.EnsureFolderAsync(outgoing, cancellationToken);
                outgoingEmail = outgoing;
                outgoingFolder = _storage.Profiles.FolderPathFor(outgoing);
                if (_storage.Logins?.IsRunningAgainst(outgoingFolder) == true)
                {
                    return Result<AccountEmail, string>.Failure("a login session is running against " + outgoing.Value + "; finish it before switching");
                }

                if (File.Exists(Path.Combine(outgoingFolder, FileSystemCredentialPairStore.FileName)))
                {
                    return Result<AccountEmail, string>.Failure("outgoing slot already holds a credential pair");
                }
            }

            SwitchJournalEntry journalEntry = new(
                outgoingEmail,
                livePair?.Fingerprint,
                outgoingFolder,
                target,
                incoming.Fingerprint,
                targetFolder,
                SwitchStep.Planned,
                _clock.GetUtcNow());
            await _journal.WriteAsync(journalEntry, cancellationToken);

            CancellationToken committed = CancellationToken.None;
            if (outgoingFolder is not null)
            {
                if (resolvedLiveBlock is not null)
                {
                    await _storage.Profiles.WriteProfileAsync(outgoingFolder, resolvedLiveBlock, committed);
                }

                await _storage.Pairs.MoveLiveToParkedAsync(outgoingFolder, committed);
            }

            await _storage.Pairs.MoveParkedToLiveAsync(targetFolder, committed);
            await _journal.WriteAsync(journalEntry with { StepReached = SwitchStep.Unparked }, committed);
            await _storage.StateFile.PatchAccountBlockAndOnboardingAsync(incomingBlock, committed);
            await _journal.WriteAsync(journalEntry with { StepReached = SwitchStep.Patched }, committed);
            await _liveOwner.WriteAsync(incoming.Fingerprint, target, incomingBlock, committed);
            await _journal.ClearAsync(committed);
            return Result<AccountEmail, string>.Success(target);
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

    public async Task<Result<EdgePreparedCheckin, string>> PrepareLocalCheckinAsync(
        AccountEmail email,
        MachineId primaryMachine,
        CancellationToken cancellationToken)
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
                return Result<EdgePreparedCheckin, string>.Failure("another credential change is in progress");
            }

            if (await ResolveLiveEmailWithStateFallbackAsync(cancellationToken) == email)
            {
                return Result<EdgePreparedCheckin, string>.Failure(email.Value + " is currently live on this edge host; switch away before checkin");
            }

            string folder = _storage.Profiles.FolderPathFor(email);
            if (_storage.Logins?.IsRunningAgainst(folder) == true)
            {
                return Result<EdgePreparedCheckin, string>.Failure("a login session is running against " + email.Value + "; finish it before checkin");
            }

            if (_storage.Recovery?.HasRecoveryFor(folder) == true)
            {
                return Result<EdgePreparedCheckin, string>.Failure("stranded refresh recovery exists for " + email.Value + "; restore it before checkin");
            }

            Result<Unit, string> leaseValid = await VerifyEdgeReserveLeaseAsync(folder, primaryMachine, cancellationToken);
            if (leaseValid.IsFailure)
            {
                return Result<EdgePreparedCheckin, string>.Failure(leaseValid.Error);
            }

            string slotPairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
            string checkinPairPath = LocalCheckinPairPath(email);
            if (!File.Exists(checkinPairPath))
            {
                CredentialPair? parked = await StagedImportCredentialPairStore.ReadFreshAsync(slotPairPath, cancellationToken);
                if (parked is null)
                {
                    return Result<EdgePreparedCheckin, string>.Failure("no local reserve pair found for " + email.Value);
                }

                Directory.CreateDirectory(LocalCheckinDirectoryPath(email));
                RenameOnSameVolume(slotPairPath, checkinPairPath);
            }

            CredentialPair? staged = await StagedImportCredentialPairStore.ReadFreshAsync(checkinPairPath, cancellationToken);
            if (staged is null)
            {
                return Result<EdgePreparedCheckin, string>.Failure("staged checkin pair is unreadable for " + email.Value);
            }

            byte[] pairBytes = await SharedFileReader.ReadAllBytesAsync(checkinPairPath, cancellationToken);
            try
            {
                Result<SealedPeerPayload, string> sealedPair =
                    _crypto.Seal(pairBytes, primaryMachine, CheckinAad(email, staged.Fingerprint));
                if (sealedPair.IsFailure)
                {
                    return Result<EdgePreparedCheckin, string>.Failure(sealedPair.Error);
                }

                return Result<EdgePreparedCheckin, string>.Success(
                    new EdgePreparedCheckin(email, staged.Fingerprint, sealedPair.Value));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pairBytes);
            }
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public async Task<Result<Unit, string>> CompleteLocalCheckinCleanupAsync(
        AccountEmail email,
        RefreshTokenFingerprint checkedInFingerprint,
        CancellationToken cancellationToken)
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
                return Result<Unit, string>.Failure("another credential change is in progress");
            }

            string folder = _storage.Profiles.FolderPathFor(email);
            string checkinPairPath = LocalCheckinPairPath(email);
            CredentialPair? staged = await StagedImportCredentialPairStore.ReadFreshAsync(checkinPairPath, cancellationToken);
            if (staged is not null && staged.Fingerprint == checkedInFingerprint)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(checkinPairPath);
                TryDeleteEmptyDirectory(LocalCheckinDirectoryPath(email));
            }

            string pairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
            CredentialPair? current = await StagedImportCredentialPairStore.ReadFreshAsync(pairPath, cancellationToken);
            if (current is not null && current.Fingerprint == checkedInFingerprint)
            {
                StagedImportCredentialPairStore.DeleteIfPresent(pairPath);
            }

            if (File.Exists(checkinPairPath) || File.Exists(pairPath))
            {
                return Result<Unit, string>.Failure("reserved slot credentials changed before checkin cleanup completed");
            }

            StagedImportCredentialPairStore.DeleteIfPresent(Path.Combine(folder, EdgeLeaseFileName));
            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public async Task<Result<Unit, string>> AbortLocalCheckinAsync(
        AccountEmail email,
        CancellationToken cancellationToken)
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
                return Result<Unit, string>.Failure("another credential change is in progress");
            }

            string checkinPairPath = LocalCheckinPairPath(email);
            string folder = _storage.Profiles.FolderPathFor(email);
            string slotPairPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
            if (File.Exists(checkinPairPath) && !File.Exists(slotPairPath))
            {
                await _storage.Profiles.EnsureFolderAsync(email, CancellationToken.None);
                RenameOnSameVolume(checkinPairPath, slotPairPath);
                TryDeleteEmptyDirectory(LocalCheckinDirectoryPath(email));
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    internal string LocalCheckinDirectoryPath(AccountEmail email) =>
        Path.Combine(
            Path.GetFullPath(_storage.Options.ProfilesRoot),
            CheckinDirectoryName,
            Path.GetFileName(Path.TrimEndingDirectorySeparator(_storage.Profiles.FolderPathFor(email))));

    internal string LocalCheckinPairPath(AccountEmail email) =>
        Path.Combine(LocalCheckinDirectoryPath(email), FileSystemCredentialPairStore.FileName);

    private static void TryDeleteEmptyDirectory(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
        {
            Directory.Delete(path);
        }
    }

    public Task<IReadOnlyList<AccountEmail>> ListLocalReserveSlotsAsync(CancellationToken cancellationToken) =>
        ListActiveLocalReserveSlotsAsync(cancellationToken);

    public Task<int> CountLocalReserveSlotsAsync(CancellationToken cancellationToken) =>
        CountActiveLocalReserveSlotsAsync(cancellationToken);

    internal string ReserveMailboxPath(MachineId machine) =>
        Path.Combine(
            Path.GetFullPath(_storage.Options.ProfilesRoot),
            FileSystemCredentialPairStore.TransitDirectoryName,
            machine.Value,
            TravelReserveRules.ReserveSide.Value);

    internal string ReserveClaimedPath(MachineId machine, string folderPath) =>
        Path.Combine(
            ReserveMailboxPath(machine),
            FileSystemCredentialPairStore.ClaimedFileName(Path.GetFileName(Path.TrimEndingDirectorySeparator(folderPath))));

    internal string ReserveIncomingPath(MachineId machine, string folderPath) =>
        ReserveClaimedPath(machine, folderPath) + FileSystemCredentialPairStore.IncomingSuffix;

    private static RefreshTokenFingerprint? TryReadFingerprintFromBytes(ReadOnlySpan<byte> plaintextSpan)
    {
        byte[] copy = plaintextSpan.ToArray();
        try
        {
            if (JsonNode.Parse(copy) is not JsonObject raw)
            {
                return null;
            }

            return CredentialPair.FromJson(raw).Match(static pair => (RefreshTokenFingerprint?)pair.Fingerprint, static _ => null);
        }
        catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    private async Task<int> CountActiveReserveLeasesAsync(MachineId holderMachine, CancellationToken cancellationToken)
    {
        int count = 0;
        foreach (ParkedProfile profile in await _storage.Profiles.ListAsync(cancellationToken))
        {
            HolderRecord? record = await HolderRecordFile.ReadAsync(profile.FolderPath, cancellationToken);
            if (record is not null
                && record.Side == TravelReserveRules.ReserveSide
                && record.Machine == holderMachine)
            {
                count++;
            }
        }

        return count;
    }

    private async Task<SlotState> ResolveSlotStateAsync(AccountEmail email, string folder, CancellationToken cancellationToken)
    {
        if (await ResolveLiveEmailWithStateFallbackAsync(cancellationToken) == email)
        {
            return SlotState.HeldHere;
        }

        bool hasPair = File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName));
        HolderRecord? holder = await HolderRecordFile.ReadAsync(folder, cancellationToken);
        bool inTransit = HasAnyTransitFile(folder);
        return SlotStateRule.Resolve(hasPair, holder, SideName.Windows, inTransit, _configuration.Machine?.Id);
    }

    private bool HasAnyTransitFile(string folderPath)
    {
        string transitRoot = Path.Combine(Path.GetFullPath(_storage.Options.ProfilesRoot), FileSystemCredentialPairStore.TransitDirectoryName);
        if (!Directory.Exists(transitRoot))
        {
            return false;
        }

        string claimedName = FileSystemCredentialPairStore.ClaimedFileName(Path.GetFileName(Path.TrimEndingDirectorySeparator(folderPath)));
        string incomingName = claimedName + FileSystemCredentialPairStore.IncomingSuffix;
        return Directory.EnumerateFiles(transitRoot, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .Any(name => string.Equals(name, claimedName, StringComparison.Ordinal)
                || string.Equals(name, incomingName, StringComparison.Ordinal));
    }

    private static async Task RollbackCheckoutAsync(string transitPath, string slotPairPath, string folder)
    {
        if (File.Exists(transitPath) && !File.Exists(slotPairPath))
        {
            RenameOnSameVolume(transitPath, slotPairPath);
        }

        await HolderRecordFile.DeleteAsync(folder, CancellationToken.None);
    }

    private static void RenameOnSameVolume(string sourcePath, string destinationPath)
    {
        int result = SameVolume.MoveByRename(sourcePath, destinationPath, rename: null);
        if (result != 0)
        {
            throw new IOException("Refusing cross-volume or failed rename (" + result + ") from " + sourcePath + " to " + destinationPath);
        }
    }
}
