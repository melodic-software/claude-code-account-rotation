using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>
/// Executes a switch: snapshot the live directory, plan, take Claude Code's own
/// refresh lock, journal the intent, park, unpark, patch the state file, clear
/// the journal, then verify with the CLI. Every step that moves a credential
/// runs under the one mutation gate and inside the refresh lock. Startup
/// reconciliation quarantines duplicate lineages and finishes or unwinds a
/// switch a crash left half done.
/// </summary>
internal sealed partial class LiveDirectorySwitch : IStaleIdentityRepair
{
    private static readonly TimeSpan _secondaryLockGuardAge = TimeSpan.FromSeconds(60);

    // The default AttributesToSkip skips Hidden, which .NET on Unix reports for every dot-named temporary here:
    // https://learn.microsoft.com/en-us/dotnet/api/system.io.fileattributes
    private static readonly EnumerationOptions _shallowSweep = new() { AttributesToSkip = FileAttributes.None };
    private static readonly EnumerationOptions _deepSweep = new()
    {
        AttributesToSkip = FileAttributes.None,
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
    };

    private readonly ICredentialPairStore _pairs;
    private readonly ClaudeStateFile _stateFile;
    private readonly ProfileFolderStore _profiles;
    private readonly SwitchJournal _journal;
    private readonly CredentialMutationGate _gate;
    private readonly ILoginSessionRunner _logins;
    private readonly IClaudeCliAuthStatus _authStatus;
    private readonly ManagedLoginPolicyReader _policyReader;
    private readonly RecoveryFiles _recovery;
    private readonly QuotaState _quota;
    private readonly SharedStoreSlots _slots;
    private readonly SwitchOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<LiveDirectorySwitch> _logger;
    private readonly Func<string, long?> _deviceId;
    private readonly Func<string, string, int>? _rename;
    private readonly CliLogoutMonitor? _cliLogout;
    private readonly string _quarantineDirectory;
    private readonly LiveOwnerRecord _owner;
    private readonly SessionFamilyStore _sessionFamilies;
    private readonly PeerV2PendingPatchStore _peerPendingPatch;
    private readonly StaleIdentityRepair _repair;

    public LiveDirectorySwitch(
        ICredentialPairStore pairs,
        ClaudeStateFile stateFile,
        ProfileFolderStore profiles,
        SwitchJournal journal,
        CredentialMutationGate gate,
        ILoginSessionRunner logins,
        IClaudeCliAuthStatus authStatus,
        ManagedLoginPolicyReader policyReader,
        RecoveryFiles recovery,
        QuotaState quota,
        SharedStoreSlots slots,
        SwitchOptions options,
        TimeProvider timeProvider,
        ILogger<LiveDirectorySwitch> logger,
        CliLogoutMonitor? cliLogout = null)
        : this(
            pairs,
            stateFile,
            profiles,
            journal,
            gate,
            logins,
            authStatus,
            policyReader,
            recovery,
            quota,
            slots,
            options,
            timeProvider,
            logger,
            deviceId: null,
            rename: null,
            cliLogout: cliLogout)
    {
    }

    internal LiveDirectorySwitch(
        ICredentialPairStore pairs,
        ClaudeStateFile stateFile,
        ProfileFolderStore profiles,
        SwitchJournal journal,
        CredentialMutationGate gate,
        ILoginSessionRunner logins,
        IClaudeCliAuthStatus authStatus,
        ManagedLoginPolicyReader policyReader,
        RecoveryFiles recovery,
        QuotaState quota,
        SharedStoreSlots slots,
        SwitchOptions options,
        TimeProvider timeProvider,
        ILogger<LiveDirectorySwitch> logger,
        Func<string, long?>? deviceId,
        Func<string, string, int>? rename = null,
        CliLogoutMonitor? cliLogout = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _pairs = pairs;
        _stateFile = stateFile;
        _profiles = profiles;
        _journal = journal;
        _gate = gate;
        _logins = logins;
        _authStatus = authStatus;
        _policyReader = policyReader;
        _recovery = recovery;
        _quota = quota;
        _slots = slots;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _deviceId = deviceId ?? SameVolume.DeviceId;
        _rename = rename;
        _cliLogout = cliLogout;
        _quarantineDirectory = options.QuarantineDirectory;
        _owner = new LiveOwnerRecord(options.AppDataDirectory, timeProvider, logger);
        _sessionFamilies = new SessionFamilyStore(options.ProfilesRoot);
        _peerPendingPatch = new PeerV2PendingPatchStore(options.AppDataDirectory);
        _repair = new StaleIdentityRepair(
            gate,
            stateFile,
            _owner,
            async cancellationToken => (await pairs.ReadLiveAsync(cancellationToken))?.Fingerprint,
            async (owner, cancellationToken) =>
            {
                string folder = Path.Combine(options.ProfilesRoot, ProfileFolderName.FromEmail(owner));
                return Directory.Exists(folder) ? await profiles.ReadAccountAsync(folder, cancellationToken) : null;
            },
            transactionOpen: _ => Task.FromResult(_peerPendingPatch.Exists),
            logger);
    }

    public async Task<Result<SwitchOutcome, SwitchRefusal>> SwitchToAsync(AccountEmail target, CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                LogRefused(target.Value, SwitchRefusal.MutationInProgress);
                return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.MutationInProgress);
            }

            if (_quota.InProgress)
            {
                LogRefused(target.Value, SwitchRefusal.RefreshInProgress);
                return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.RefreshInProgress);
            }

            return await SwitchUnderGateAsync(target, cancellationToken);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    /// <summary>
    /// Restores the state file's <c>oauthAccount</c> block when a running session has
    /// written its in-memory block back over the switch's patch (observed on the
    /// real machine within minutes of a switch). The owner record decides: a block
    /// naming another account and stamped before the record was written is stale,
    /// and the owner's block, kept in its profile folder since it was parked, is
    /// patched in again; a block stamped after the record is a real login and is
    /// adopted instead. The watcher and the dashboard run it with a zero gate wait
    /// so it never delays a switch; a refresh pass waits as long as its own gated
    /// units do, because a repair it loses leaves the live account unread.
    /// </summary>
    public Task<IdentityRepair> RepairStaleIdentityAsync(CancellationToken cancellationToken) =>
        RepairStaleIdentityAsync(TimeSpan.Zero, cancellationToken);

    /// <inheritdoc cref="RepairStaleIdentityAsync(CancellationToken)"/>
    public Task<IdentityRepair> RepairStaleIdentityAsync(TimeSpan gateWait, CancellationToken cancellationToken) =>
        _repair.RepairAsync(gateWait, cancellationToken);

    public async Task<ReconciliationReport> ReconcileAsync(CancellationToken cancellationToken)
    {
        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
        (IReadOnlyList<string> sweptTemporaries, IReadOnlyList<string> stranded) = await SweepTemporariesAsync(cancellationToken);
        IReadOnlyList<string> quarantined = [.. sweptTemporaries, .. await QuarantineDuplicateLineagesAsync(cancellationToken)];
        (string journalOutcome, bool journalBlocks) = await ReconcileJournalAsync(cancellationToken);
        bool quarantineBlocks = QuarantineHoldsFiles();
        string? banner;
        if (stranded.Count > 0)
        {
            banner = "A credential pair was left in a temporary file that could not be moved to safety: " + string.Join(", ", stranded) + "; move or delete it before switching.";
        }
        else if (quarantineBlocks)
        {
            banner = "A duplicate credential lineage was quarantined under " + _quarantineDirectory + "; delete them under Old credentials, or restore them, before switching.";
        }
        else
        {
            banner = journalBlocks ? "An earlier switch could not be reconciled: " + journalOutcome : null;
        }
        return new ReconciliationReport(quarantined, journalOutcome, quarantineBlocks || journalBlocks || stranded.Count > 0, banner);
    }

    private async Task<Result<SwitchOutcome, SwitchRefusal>> SwitchUnderGateAsync(AccountEmail target, CancellationToken cancellationToken)
    {
        LiveAccountState live;
        try
        {
            live = await SnapshotLiveAsync(cancellationToken);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception))
        {
            if (_cliLogout?.LoggedOutAt is not null)
            {
                LogRefused(target.Value, SwitchRefusal.CliLoggedOut);
                return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.CliLoggedOut);
            }

            throw;
        }

        if (_cliLogout?.LoggedOutAt is not null)
        {
            LogRefused(target.Value, SwitchRefusal.CliLoggedOut);
            return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.CliLoggedOut);
        }

        if (await _journal.ReadOpenAsync(cancellationToken) is null
            && await _owner.ResolveAsync(live.Fingerprint, live.Account, cancellationToken) is LiveOwner recorded
            && live.Account?.Email != recorded.Email)
        {
            if (await _repair.RepairUnderGateAsync(cancellationToken) is not IdentityRepair.Repatched)
            {
                LogRefused(target.Value, SwitchRefusal.LiveNameStale);
                return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LiveNameStale);
            }

            live = await SnapshotLiveAsync(cancellationToken);
        }

        IReadOnlyList<ParkedProfile> profiles = await _profiles.ListAsync(cancellationToken);
        ParkedProfile? targetProfile = profiles.FirstOrDefault(profile => profile.Email == target);
        if (targetProfile is null)
        {
            LogRefused(target.Value, SwitchRefusal.TargetHasNoCredentials);
            return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.TargetHasNoCredentials);
        }

        CredentialPair? liveCredentials = await _pairs.ReadLiveAsync(cancellationToken);
        CredentialPair? targetCredentials = null;
        ManagedLoginPolicy policy = await _policyReader.ReadAsync(cancellationToken);
        string? strandedTemporary = StrandedCredentialTemporary();
        if (strandedTemporary is not null)
        {
            LogStrandedTemporary(strandedTemporary);
        }

        bool journalOpen = await _journal.ReadOpenAsync(cancellationToken) is not null
            || _peerPendingPatch.Exists
            || QuarantineHoldsFiles()
            || strandedTemporary is not null;
        LiveOwner? liveOwnerRecord = await _owner.ResolveAsync(live.Fingerprint, live.Account, cancellationToken);
        AccountEmail? liveOwner = liveOwnerRecord?.Email;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        SessionFamilyId outgoingFamily = await ResolveOutgoingFamilyAsync(live.Account?.Email, liveCredentials?.Fingerprint, liveOwnerRecord, cancellationToken);
        WindowsHold windowsHold = new(live.Account?.Email, liveCredentials?.Fingerprint, outgoingFamily);

        IReadOnlyList<SessionFamilySlotDetail> targetFamilies = await SessionFamilyStore.ReadSlotsAsync(
            target, targetProfile.FolderPath, windowsHold, _slots, cancellationToken);
        SessionFamilySelector.SelectionContext selectionContext = new(_pairs, _recovery, _logins, _quota, now);
        SessionFamilySlotDetail? selectedIncoming = await SessionFamilySelector.PickParkedAsync(
            target, targetFamilies, selectionContext, cancellationToken);

        SlotState effectiveTargetSlot = SlotState.Parked;
        ParkedProfile planningTarget = targetProfile;
        if (selectedIncoming is not null)
        {
            planningTarget = targetProfile with { FolderPath = selectedIncoming.SlotPath, HasCredentials = selectedIncoming.HasCredentials };
            targetCredentials = await _pairs.ReadParkedAsync(selectedIncoming.SlotPath, cancellationToken);
        }
        else if (live.Account?.Email != target)
        {
            MultiSessionAssignmentDecision assignment = MultiSessionPolicy.EvaluateAssignment(
                [.. targetFamilies.Select(static slot => slot.ToCoreSlot())],
                SideName.Windows);
            if (assignment.Kind == MultiSessionAssignmentKind.NeedsAdditionalSession)
            {
                LogRefused(target.Value, SwitchRefusal.NoFreeSessionFamily);
                return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.NoFreeSessionFamily);
            }

            if (assignment.Kind == MultiSessionAssignmentKind.BlockedInTransit)
            {
                effectiveTargetSlot = SlotState.InTransit;
            }
        }

        bool targetStranded = _recovery.HasRecoveryFor(planningTarget.FolderPath);

        string? outgoingSlot = live.Account?.Email is AccountEmail outgoingAccount
            ? _sessionFamilies.SlotPathFor(outgoingAccount, outgoingFamily)
            : null;
        bool outgoingInTransit = outgoingSlot is not null && _slots.HasTransitFile(outgoingSlot);

        bool targetIsOutgoingSlot = outgoingSlot is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(outgoingSlot)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(planningTarget.FolderPath)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        CredentialPair? olderFamily = outgoingSlot is null || targetIsOutgoingSlot ? null : await ReadOutgoingSlotAsync(outgoingSlot, cancellationToken);
        bool setAsideOlderFamily = olderFamily is not null && liveCredentials is not null && olderFamily.Fingerprint != liveCredentials.Fingerprint;
        bool outgoingSlotHoldsPair = outgoingSlot is not null
            && !setAsideOlderFamily
            && (targetIsOutgoingSlot || File.Exists(Path.Combine(outgoingSlot, FileSystemCredentialPairStore.FileName)));

        Result<SwitchPlan, SwitchRefusal> planned = SwitchPlanner.Plan(new SwitchPlanningInput(
            live, planningTarget, liveCredentials, targetCredentials, policy, journalOpen, liveOwner, _options.ProfilesRoot, now, targetStranded,
            effectiveTargetSlot, outgoingInTransit, outgoingSlotHoldsPair,
            TargetLoginDead: _quota.IsLoginDead(target, targetCredentials?.Fingerprint, now),
            OutgoingFolderPathOverride: outgoingSlot));
        if (planned.IsFailure)
        {
            LogRefused(target.Value, planned.Error);
            return Result<SwitchOutcome, SwitchRefusal>.Failure(planned.Error);
        }

        SwitchPlan plan = planned.Value;
        if (_logins.IsRunningAgainst(plan.IncomingFolderPath)
            || (plan.OutgoingFolderPath is string outgoingFolderPath && _logins.IsRunningAgainst(outgoingFolderPath)))
        {
            LogRefused(target.Value, SwitchRefusal.LoginInProgress);
            return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LoginInProgress);
        }

        Result<IAsyncDisposable, string> held = await _pairs.AcquireRefreshLockAsync(_options.RefreshLockWaitBound, cancellationToken);
        if (held.IsFailure)
        {
            LogLockRefused(target.Value, held.Error);
            return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.RefreshLockPresent);
        }

        await using (held.Value)
        {
            CredentialPair? lockedLive = await _pairs.ReadLiveAsync(cancellationToken);
            if ((liveCredentials is null) != (lockedLive is null))
            {
                LogRefused(target.Value, SwitchRefusal.LiveIdentityUnverified);
                return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LiveIdentityUnverified);
            }

            if (setAsideOlderFamily
                && plan.OutgoingFolderPath is string occupiedSlot
                && (lockedLive?.Fingerprint == olderFamily!.Fingerprint || !await SetAsideOlderFamilyAsync(occupiedSlot, olderFamily.Fingerprint, cancellationToken)))
            {
                LogRefused(target.Value, SwitchRefusal.OutgoingSlotHoldsPair);
                return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.OutgoingSlotHoldsPair);
            }

            SwitchJournalEntry entry = new(
                plan.Outgoing, lockedLive?.Fingerprint, plan.OutgoingFolderPath,
                plan.Incoming, targetCredentials!.Fingerprint, plan.IncomingFolderPath,
                SwitchStep.Planned, now);
            await _journal.WriteAsync(entry, cancellationToken);

            CancellationToken committed = CancellationToken.None;
            if (plan.Outgoing is AccountEmail outgoing && plan.OutgoingFolderPath is string outgoingFolder)
            {
                await _profiles.EnsureFolderAsync(outgoing, committed);
                if (live.Account is not null)
                {
                    await _profiles.WriteProfileAsync(_sessionFamilies.AccountFolderFor(outgoingFolder), live.Account, committed);
                }

                await _pairs.MoveLiveToParkedAsync(outgoingFolder, committed);
            }

            await _slots.TakeAsync(plan.IncomingFolderPath, targetCredentials.Fingerprint, now, committed);

            await _pairs.MoveParkedToLiveAsync(plan.IncomingFolderPath, committed);
            await _journal.WriteAsync(entry with { StepReached = SwitchStep.Unparked }, committed);

            await _stateFile.PatchAccountBlockAsync(plan.IncomingAccount, committed);
            await _journal.WriteAsync(entry with { StepReached = SwitchStep.Patched }, committed);

            await _owner.WriteAsync(
                targetCredentials.Fingerprint,
                plan.Incoming,
                plan.IncomingAccount,
                committed,
                _sessionFamilies.FamilyIdFor(plan.IncomingFolderPath));

            if (plan.OutgoingFolderPath is string parkedInto)
            {
                await _slots.ReleaseAsync(parkedInto, committed);
            }

            await _journal.ClearAsync(committed);
        }

        Result<ClaudeAuthStatus, string> verification = await _authStatus.ReadAsync(null, CancellationToken.None);
        bool mismatch = verification.IsSuccess
            && verification.Value.Email is string reported
            && !string.Equals(reported.Trim(), plan.Incoming.Value, StringComparison.OrdinalIgnoreCase);
        LogSwitched(plan.Outgoing?.Value, plan.Incoming.Value, mismatch);
        if (verification.IsSuccess && !verification.Value.LoggedIn)
        {
            LogNoLoginAfterSwitch(plan.Incoming.Value);
        }
        else if (verification.IsSuccess && string.IsNullOrWhiteSpace(verification.Value.Email))
        {
            LogNoAccountAfterSwitch(plan.Incoming.Value);
        }

        return Result<SwitchOutcome, SwitchRefusal>.Success(new SwitchOutcome(plan.Incoming, plan.Outgoing, verification, mismatch, _timeProvider.GetUtcNow()));
    }

    /// <summary>The pair in the slot the live pair would be parked in, or null when the slot is empty or its file cannot be read as a pair.</summary>
    private async Task<CredentialPair?> ReadOutgoingSlotAsync(string slot, CancellationToken cancellationToken)
    {
        try
        {
            return await _pairs.ReadParkedAsync(slot, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Moves the older family out of the slot the live pair is about to be parked
    /// in, into the superseded quarantine: a second, distinct family of an account
    /// that is kept and named on the page, never used, and does not stop the
    /// machine. The directory is named after the slot and the lineage, as a
    /// hand-off's quarantine is. False when the quarantine could not take it,
    /// and nothing has moved then.
    /// </summary>
    private async Task<SessionFamilyId> ResolveOutgoingFamilyAsync(
        AccountEmail? liveAccount,
        RefreshTokenFingerprint? liveFingerprint,
        LiveOwner? liveOwner,
        CancellationToken cancellationToken)
    {
        if (liveOwner is { SessionFamily: SessionFamilyId recorded } && liveOwner.Email == liveAccount)
        {
            return recorded;
        }

        if (liveAccount is AccountEmail account)
        {
            string accountFolder = _profiles.FolderPathFor(account);
            if (Directory.Exists(accountFolder)
                && await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, SideName.Windows, liveFingerprint, cancellationToken, _slots.LocalMachine) is string heldSlot)
            {
                return _sessionFamilies.FamilyIdFor(heldSlot);
            }
        }

        return SessionFamilyId.Default;
    }

    private async Task<bool> SetAsideOlderFamilyAsync(string slot, RefreshTokenFingerprint fingerprint, CancellationToken cancellationToken)
    {
        string lineage = fingerprint.Sha256Hex[..12];
        string destinationDirectory = Path.Combine(
            _options.SupersededQuarantineDirectory,
            SessionFamilyStore.SlotKey(_options.ProfilesRoot, slot) + "-" + lineage);
        try
        {
            await _pairs.MoveParkedToQuarantineAsync(slot, destinationDirectory, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            LogOlderFamilyNotSetAside(slot, lineage, exception.Message);
            return false;
        }

        LogOlderFamilySetAside(slot, lineage, destinationDirectory);
        return true;
    }

    private async Task<LiveAccountState> SnapshotLiveAsync(CancellationToken cancellationToken)
    {
        OAuthAccountBlock? account = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        CredentialPair? pair = await _pairs.ReadLiveAsync(cancellationToken);
        return new LiveAccountState(
            _options.LiveConfigDirectory,
            _options.StateFilePath,
            account,
            pair is not null,
            pair?.Fingerprint,
            _pairs.FreshLockFileName(_secondaryLockGuardAge));
    }

    /// <summary>
    /// Clears this writer's own temporary files, which a crash between the temp
    /// write and the rename leaves behind. A temp that parses as a credential
    /// pair is the dangerous one: it holds a refresh token that neither the
    /// lineage scan nor the single-holder check would ever match, because both
    /// look only for <c>.credentials.json</c>, and after a write-back it may
    /// hold the only live token of its lineage. Those move to quarantine, where
    /// the operator can see them and the lineage scan does not; any other
    /// leftover temp is deleted. Nothing of this tool's can be in flight here:
    /// the sweep runs at startup, under the mutation gate, and the instance lock
    /// rules out a second copy of the tool.
    /// </summary>
    private async Task<(IReadOnlyList<string> Quarantined, IReadOnlyList<string> Stranded)> SweepTemporariesAsync(CancellationToken cancellationToken)
    {
        List<string> quarantined = [];
        List<string> stranded = [];
        foreach (string path in TemporaryFiles())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await SweepOneAsync(path, cancellationToken) is string destination)
                {
                    quarantined.Add(destination);
                    continue;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogStrandedTemporary(path);
                stranded.Add(path);
            }
        }

        return (quarantined, stranded);
    }

    /// <summary>
    /// Deals with one temporary file: returns its quarantine path when it held a
    /// credential pair, null when it was deleted as ordinary residue. Refuses,
    /// by throwing, to move a pair anywhere it would have to be copied.
    /// </summary>
    private async Task<string?> SweepOneAsync(string path, CancellationToken cancellationToken)
    {
        if (!IsCredentialTemporary(path))
        {
            await AtomicBytesFile.DeleteWithRetryAsync(path, cancellationToken);
            return null;
        }

        string stamp = _timeProvider.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        string destinationDirectory = Path.Combine(_quarantineDirectory, stamp + "-temp-" + Path.GetFileName(Path.GetDirectoryName(path)!));
        string destination = Path.Combine(destinationDirectory, Path.GetFileName(path));
        if (File.Exists(destination) || !OnOneVolume(path, destination))
        {
            throw new IOException("Refusing to move " + path + " to " + destination + ": a credential pair moves by rename or not at all.");
        }

        Directory.CreateDirectory(destinationDirectory);
        if (OperatingSystem.IsWindows())
        {
            await AtomicBytesFile.MoveIntoPlaceWithRetryAsync(path, destination, cancellationToken);
        }
        else
        {
            // Not File.Move: across volumes, which a bind mount can be, it copies and then deletes the source:
            // https://learn.microsoft.com/en-us/dotnet/api/system.io.file.move
            int renamed = SameVolume.MoveByRename(path, destination, _rename);
            if (renamed != 0)
            {
                throw new IOException("Refusing to move " + path + " to " + destination + ": a credential pair moves by rename or not at all.");
            }
        }
        LogQuarantined(path, destination, "credential temporary");
        return destination;
    }

    /// <summary>
    /// This writer's temp names only: <c>.&lt;name&gt;.&lt;32 hex&gt;.tmp</c>, as
    /// <see cref="AtomicBytesFile"/> forms them. The CLI's own in-flight temps do
    /// not match that shape and are never touched.
    /// </summary>
    private IEnumerable<string> TemporaryFiles()
    {
        List<string> roots = [_options.LiveConfigDirectory, .. ProfileFolders()];
        foreach (string root in roots.Where(Directory.Exists))
        {
            foreach (string path in ListTemporaries(root, _shallowSweep))
            {
                yield return path;
            }
        }

        if (Directory.Exists(_options.AppDataDirectory))
        {
            foreach (string path in ListTemporaries(_options.AppDataDirectory, _deepSweep)
                .Where(path => !path.StartsWith(_quarantineDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                yield return path;
            }
        }
    }

    /// <summary>
    /// One root's temporaries, materialized under its own guard. Listing is lazy,
    /// so an unlistable directory would otherwise throw from a <c>foreach</c>
    /// header far away. Per root rather than per sweep on purpose: a permission
    /// on one profile folder must not silently cost the live directory its sweep
    /// and let a switch proceed over a stranded credential temporary.
    /// </summary>
    private IReadOnlyList<string> ListTemporaries(string root, EnumerationOptions options)
    {
        try
        {
            return [.. Directory.EnumerateFiles(root, ".*.tmp", options).Where(IsOwnTemporary)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogSweepIncomplete(root, exception.Message);
            return [];
        }
    }

    private List<string> ProfileFolders()
    {
        try
        {
            if (!Directory.Exists(_options.ProfilesRoot))
            {
                return [];
            }

            List<string> slots = [];
            foreach (string folder in Directory.EnumerateDirectories(_options.ProfilesRoot))
            {
                slots.AddRange(SessionFamilyStore.AllSlotPaths(folder));
            }

            return slots;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogSweepIncomplete(_options.ProfilesRoot, exception.Message);
            return [];
        }
    }

    private static bool IsOwnTemporary(string path) => OwnTemporaryName().IsMatch(Path.GetFileName(path));

    [GeneratedRegex(@"^\..+\.[0-9a-f]{32}\.tmp$", RegexOptions.CultureInvariant)]
    private static partial Regex OwnTemporaryName();

    /// <summary>
    /// Whether a temporary file was being written as a credential pair, decided
    /// by the name it was going to take, never by parsing what is in it. A crash
    /// can stop the write anywhere: a truncated temp holds bytes that are not
    /// valid JSON and can still be the only copy of a rotated refresh token, so
    /// parsing would delete exactly the file worth keeping.
    /// </summary>
    private static bool IsCredentialTemporary(string path)
    {
        string name = Path.GetFileName(path);
        const int SuffixLength = 32 + 1 + 4;
        return name.Length > SuffixLength + 1
            && name[1..^SuffixLength].EndsWith(FileSystemCredentialPairStore.FileName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a rename stays on one volume. The store's rename uses the same
    /// helper, so the two gates cannot drift back to comparing path roots.
    /// </summary>
    private bool OnOneVolume(string first, string second) => SameVolume.OnOneVolume(first, second, _deviceId);

    private async Task<IReadOnlyList<string>> QuarantineDuplicateLineagesAsync(CancellationToken cancellationToken)
    {
        List<(string Path, bool IsLive, RefreshTokenFingerprint Fingerprint)> holders = [];
        string livePath = Path.Combine(_options.LiveConfigDirectory, FileSystemCredentialPairStore.FileName);
        if (await ReadForLineageScanAsync(_options.LiveConfigDirectory, live: true, cancellationToken) is CredentialPair live)
        {
            holders.Add((livePath, true, live.Fingerprint));
        }

        if (Directory.Exists(_options.ProfilesRoot))
        {
            foreach (string folder in Directory.EnumerateDirectories(_options.ProfilesRoot))
            {
                foreach (string slot in SessionFamilyStore.AllSlotPaths(folder))
                {
                    if (await ReadForLineageScanAsync(slot, live: false, cancellationToken) is CredentialPair parked)
                    {
                        holders.Add((Path.Combine(slot, FileSystemCredentialPairStore.FileName), false, parked.Fingerprint));
                    }
                }
            }
        }

        List<string> quarantined = [];
        foreach (IGrouping<RefreshTokenFingerprint, (string Path, bool IsLive, RefreshTokenFingerprint Fingerprint)> lineage in holders.GroupBy(static holder => holder.Fingerprint))
        {
            (string Path, bool IsLive, RefreshTokenFingerprint Fingerprint)[] copies = [.. lineage];
            if (copies.Length < 2)
            {
                continue;
            }

            (string Path, bool IsLive, RefreshTokenFingerprint Fingerprint) kept = copies.FirstOrDefault(static copy => copy.IsLive, copies[0]);
            foreach ((string path, _, _) in copies.Where(copy => !string.Equals(copy.Path, kept.Path, StringComparison.Ordinal)))
            {
                string stamp = _timeProvider.GetUtcNow().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
                string folder = Path.GetDirectoryName(path)!;
                string destinationDirectory = Path.Combine(_quarantineDirectory, stamp + "-" + SessionFamilyStore.SlotKey(_options.ProfilesRoot, folder));
                await _pairs.MoveParkedToQuarantineAsync(folder, destinationDirectory, cancellationToken);
                string destination = Path.Combine(destinationDirectory, FileSystemCredentialPairStore.FileName);
                quarantined.Add(destination);
                LogQuarantined(path, destination, lineage.Key.Sha256Hex[..12]);
            }
        }

        return quarantined;
    }

    /// <summary>
    /// One credential file for the duplicate scan, or null when it is absent or
    /// unreadable. Quarantine moves a second copy of a fingerprint. A file this
    /// read cannot parse is not a duplicate that can be proved, and it is not
    /// disposable, so it stays where it is. Skipping it is what keeps a torn
    /// parked pair from failing host startup.
    /// </summary>
    private async Task<CredentialPair?> ReadForLineageScanAsync(string folder, bool live, CancellationToken cancellationToken)
    {
        try
        {
            return live
                ? await _pairs.ReadLiveAsync(cancellationToken)
                : await _pairs.ReadParkedAsync(folder, cancellationToken);
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            if (!live || !CliLogoutMonitor.IsTokenAbsence(exception))
            {
                LogUnreadableCredential(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), exception.Message);
            }

            return null;
        }
    }

    private async Task<(string Outcome, bool Blocks)> ReconcileJournalAsync(CancellationToken cancellationToken)
    {
        SwitchJournalEntry? entry = await _journal.ReadOpenAsync(cancellationToken);
        if (entry is null)
        {
            return ("no open journal", false);
        }

        RefreshTokenFingerprint? liveFingerprint = (await _pairs.ReadLiveAsync(cancellationToken))?.Fingerprint;
        string incomingFolder = entry.IncomingFolderPath;
        RefreshTokenFingerprint? incomingParkedFingerprint = (await _pairs.ReadParkedAsync(incomingFolder, cancellationToken))?.Fingerprint;
        RefreshTokenFingerprint? outgoingParkedFingerprint = entry.OutgoingFolderPath is string outgoingFolderPath
            ? (await _pairs.ReadParkedAsync(outgoingFolderPath, cancellationToken))?.Fingerprint
            : null;
        bool incomingStillParked = incomingParkedFingerprint == entry.IncomingFingerprint;
        bool outgoingParked = entry.OutgoingFolderPath is not null && outgoingParkedFingerprint == entry.OutgoingFingerprint;

        bool unparkFinished = liveFingerprint == entry.IncomingFingerprint
            || (liveFingerprint is not null && incomingParkedFingerprint is null && (entry.OutgoingFolderPath is null || outgoingParked));

        if (unparkFinished && liveFingerprint is RefreshTokenFingerprint liveNow)
        {
            OAuthAccountBlock? current = await _stateFile.ReadAccountBlockAsync(cancellationToken);
            if (current?.Email != entry.Incoming)
            {
                OAuthAccountBlock? incomingAccount = await _profiles.ReadAccountAsync(_sessionFamilies.AccountFolderFor(incomingFolder), cancellationToken);
                if (incomingAccount is null)
                {
                    return ("the unpark of " + entry.Incoming.Value + " completed but its account block is missing from " + incomingFolder + ", so the state file was not patched", true);
                }

                await _stateFile.PatchAccountBlockAsync(incomingAccount, cancellationToken);
                current = incomingAccount;
            }

            await _owner.WriteAsync(liveNow, entry.Incoming, current, cancellationToken, _sessionFamilies.FamilyIdFor(incomingFolder));
            await _journal.ClearAsync(cancellationToken);
            LogReconciled("completed", entry.Incoming.Value);
            return ("completed the switch to " + entry.Incoming.Value, false);
        }

        if (liveFingerprint is null && outgoingParked && incomingStillParked && entry.OutgoingFolderPath is string parkedFolder)
        {
            Result<IAsyncDisposable, string> held = await _pairs.AcquireRefreshLockAsync(_options.RefreshLockWaitBound, cancellationToken);
            if (held.IsFailure)
            {
                LogReconciled("deferred", entry.Outgoing?.Value ?? "(none)");
                return ("the switch to " + entry.Incoming.Value + " is parked but not unwound yet: " + held.Error + "; restart once the session's refresh has finished", true);
            }

            await using (held.Value)
            {
                await _pairs.MoveParkedToLiveAsync(parkedFolder, cancellationToken);
                await _journal.ClearAsync(cancellationToken);
            }

            LogReconciled("unwound", entry.Outgoing?.Value ?? "(none)");
            return ("unwound the switch; " + (entry.Outgoing?.Value ?? "the previous pair") + " is live again", false);
        }

        bool liveIsOutgoing = liveFingerprint == entry.OutgoingFingerprint
            || (liveFingerprint is not null && entry.OutgoingFingerprint is not null && outgoingParkedFingerprint is null);
        bool nothingMoved = (liveIsOutgoing || (liveFingerprint is null && entry.OutgoingFingerprint is null)) && incomingStillParked;
        if (nothingMoved)
        {
            await _journal.ClearAsync(cancellationToken);
            LogReconciled("cleared", entry.Incoming.Value);
            return ("cleared a journal written before any move", false);
        }

        LogReconciled("unresolved", entry.Incoming.Value);
        return ("the live pair matches neither side of the journaled switch to " + entry.Incoming.Value + "; resolve by hand under " + _options.AppDataDirectory, true);
    }

    /// <summary>
    /// The first credential-bearing temporary still sitting where a crashed write
    /// left it, or null. The startup sweep moves these to quarantine; one that is
    /// still here could not be moved, and it holds a refresh token that no
    /// single-holder check matches, so no switch may run over it.
    /// </summary>
    private string? StrandedCredentialTemporary() =>
        TemporaryFiles().FirstOrDefault(IsCredentialTemporary);

    /// <summary>
    /// Whether the quarantine holds a file that has to be resolved before any
    /// switch may run, which is what a duplicate lineage is: one refresh token
    /// in two places, and no way to tell which copy a session is using.
    /// <para>
    /// The superseded subtree is the one thing under here that is not that. A
    /// superseded family is a second, distinct family the operator deliberately
    /// made with the escape hatch and has already been told about on every poll
    /// since; it violates no invariant this class enforces, so it is kept and
    /// named but it does not stop the machine switching.
    /// </para>
    /// </summary>
    private bool QuarantineHoldsFiles() =>
        Directory.Exists(_quarantineDirectory)
        && Directory.EnumerateFiles(_quarantineDirectory, "*", SearchOption.AllDirectories)
            .Any(path => !path.StartsWith(_options.SupersededQuarantineDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    [LoggerMessage(Level = LogLevel.Information, Message = "switched {From} -> {To} (cli mismatch: {Mismatch})")]
    private partial void LogSwitched(string? from, string to, bool mismatch);

    [LoggerMessage(Level = LogLevel.Warning, Message = "claude auth status reports no login after the switch to {To}")]
    private partial void LogNoLoginAfterSwitch(string to);

    [LoggerMessage(Level = LogLevel.Warning, Message = "claude auth status names no account after the switch to {To}")]
    private partial void LogNoAccountAfterSwitch(string to);

    [LoggerMessage(Level = LogLevel.Warning, Message = "switch to {Target} refused: {Refusal}")]
    private partial void LogRefused(string target, SwitchRefusal refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "switch to {Target} refused: refresh lock not acquired ({Detail})")]
    private partial void LogLockRefused(string target, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "quarantined a duplicate credential lineage {Fingerprint}: {Source} -> {Destination}")]
    private partial void LogQuarantined(string source, string destination, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "set aside the older credential family {Fingerprint} found in {Slot}, whose account is live from a login made outside this tool: moved to {Destination}")]
    private partial void LogOlderFamilySetAside(string slot, string fingerprint, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the older credential family {Fingerprint} in {Slot} could not be set aside, so the live pair has nowhere to be parked: {Reason}")]
    private partial void LogOlderFamilyNotSetAside(string slot, string fingerprint, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "skipped an unreadable credential file in {Folder} during startup reconciliation: {Reason}")]
    private partial void LogUnreadableCredential(string folder, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "a temporary file at {Source} holds a credential pair and could not be moved to quarantine; it stays where it is and switching is blocked")]
    private partial void LogStrandedTemporary(string source);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the stale-temporary sweep could not list {Root}, so that directory was skipped this start: {Detail}")]
    private partial void LogSweepIncomplete(string root, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "journal reconciliation {Outcome} for {Incoming}")]
    private partial void LogReconciled(string outcome, string incoming);
}
