using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class LiveDirectorySwitch
{
    private sealed record IncomingSlot(ParkedProfile Profile, CredentialPair? Credentials, SlotState State);

    private sealed record OutgoingSlot(string? Path, bool InTransit, bool HoldsPair, RefreshTokenFingerprint? OlderFamily);

    private sealed record PlannedSwitch(
        SwitchPlan Plan,
        OAuthAccountBlock? LiveAccount,
        bool LiveHasPair,
        RefreshTokenFingerprint Incoming,
        RefreshTokenFingerprint? OlderFamily,
        DateTimeOffset PlannedAt);

    private async Task<Result<SwitchOutcome, SwitchRefusal>> SwitchUnderGateAsync(AccountEmail target, AccountEmail? expected, CancellationToken cancellationToken)
    {
        Result<LiveAccountState, SwitchRefusal> live = await ReadNamedLiveAsync(cancellationToken);
        if (live.IsFailure)
        {
            return Refuse(target, live.Error);
        }

        if (expected is not null && live.Value.Account?.Email != expected)
        {
            return Refuse(target, SwitchRefusal.LiveNameStale);
        }

        Result<PlannedSwitch, SwitchRefusal> planned = await PlanSwitchAsync(target, live.Value, cancellationToken);
        if (planned.IsFailure)
        {
            return Refuse(target, planned.Error);
        }

        SwitchPlan plan = planned.Value.Plan;
        if (_logins.IsRunningAgainst(plan.IncomingFolderPath)
            || (plan.OutgoingFolderPath is string outgoingFolderPath && _logins.IsRunningAgainst(outgoingFolderPath)))
        {
            return Refuse(target, SwitchRefusal.LoginInProgress);
        }

        Result<IAsyncDisposable, string> held = await _pairs.AcquireRefreshLockAsync(_options.RefreshLockWaitBound, cancellationToken);
        if (held.IsFailure)
        {
            LogLockRefused(target.Value, held.Error);
            return Result<SwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.RefreshLockPresent);
        }

        await using (held.Value)
        {
            if (await MovePairsUnderLockAsync(planned.Value, cancellationToken) is SwitchRefusal refusal)
            {
                return Refuse(target, refusal);
            }
        }

        return Result<SwitchOutcome, SwitchRefusal>.Success(await VerifySwitchAsync(plan));
    }

    private async Task<Result<LiveAccountState, SwitchRefusal>> ReadNamedLiveAsync(CancellationToken cancellationToken)
    {
        LiveAccountState live;
        try
        {
            live = await SnapshotLiveAsync(cancellationToken);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception) && _cliLogout?.LoggedOutAt is not null)
        {
            return Result<LiveAccountState, SwitchRefusal>.Failure(SwitchRefusal.CliLoggedOut);
        }

        if (_cliLogout?.LoggedOutAt is not null)
        {
            return Result<LiveAccountState, SwitchRefusal>.Failure(SwitchRefusal.CliLoggedOut);
        }

        if (await _journal.ReadOpenAsync(cancellationToken) is not null
            || await _owner.ResolveAsync(live.Fingerprint, live.Account, cancellationToken) is not LiveOwner recorded
            || live.Account?.Email == recorded.Email)
        {
            return Result<LiveAccountState, SwitchRefusal>.Success(live);
        }

        return await _repair.RepairUnderGateAsync(cancellationToken) is IdentityRepair.Repatched
            ? Result<LiveAccountState, SwitchRefusal>.Success(await SnapshotLiveAsync(cancellationToken))
            : Result<LiveAccountState, SwitchRefusal>.Failure(SwitchRefusal.LiveNameStale);
    }

    private async Task<Result<PlannedSwitch, SwitchRefusal>> PlanSwitchAsync(
        AccountEmail target,
        LiveAccountState live,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ParkedProfile> profiles = await _profiles.ListAsync(cancellationToken);
        if (profiles.FirstOrDefault(profile => profile.Email == target) is not ParkedProfile targetProfile)
        {
            return Result<PlannedSwitch, SwitchRefusal>.Failure(SwitchRefusal.TargetHasNoCredentials);
        }

        CredentialPair? liveCredentials = await _pairs.ReadLiveAsync(cancellationToken);
        ManagedLoginPolicy policy = await _policyReader.ReadAsync(cancellationToken);
        bool journalOpen = await HasUnsettledChangeAsync(cancellationToken);
        LiveOwner? liveOwner = await _owner.ResolveAsync(live.Fingerprint, live.Account, cancellationToken);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        WindowsHold hold = await new WindowsHoldResolver(_profiles, _owner, _slots.LocalMachine)
            .WithFamilyAsync(new WindowsHold(live.Account?.Email, liveCredentials?.Fingerprint), liveOwner, cancellationToken);

        Result<IncomingSlot, SwitchRefusal> picked = await PickIncomingSlotAsync(targetProfile, hold, now, cancellationToken);
        if (picked.IsFailure)
        {
            return Result<PlannedSwitch, SwitchRefusal>.Failure(picked.Error);
        }

        IncomingSlot incoming = picked.Value;
        bool targetStranded = _recovery.HasRecoveryFor(incoming.Profile.FolderPath);
        OutgoingSlot outgoing = await ReadOutgoingSlotAsync(hold, incoming.Profile.FolderPath, cancellationToken);
        Result<SwitchPlan, SwitchRefusal> planned = SwitchPlanner.Plan(new SwitchPlanningInput(
            live, incoming.Profile, liveCredentials, incoming.Credentials, policy, journalOpen, liveOwner?.Email, _options.ProfilesRoot, now, targetStranded,
            incoming.State, outgoing.InTransit, outgoing.HoldsPair,
            TargetLoginDead: _quota.IsLoginDead(target, incoming.Credentials?.Fingerprint, now),
            OutgoingFolderPathOverride: outgoing.Path,
            CaseInsensitivePaths: OperatingSystem.IsWindows()));
        return planned.IsFailure
            ? Result<PlannedSwitch, SwitchRefusal>.Failure(planned.Error)
            : Result<PlannedSwitch, SwitchRefusal>.Success(new PlannedSwitch(
                planned.Value,
                live.Account,
                liveCredentials is not null,
                incoming.Credentials!.Fingerprint,
                outgoing.OlderFamily,
                now));
    }

    private async Task<bool> HasUnsettledChangeAsync(CancellationToken cancellationToken)
    {
        string? strandedTemporary = StrandedCredentialTemporary();
        if (strandedTemporary is not null)
        {
            LogStrandedTemporary(strandedTemporary);
        }

        return await _journal.ReadOpenAsync(cancellationToken) is not null
            || _peerPendingPatch.Exists
            || QuarantineHoldsFiles()
            || strandedTemporary is not null;
    }

    private async Task<Result<IncomingSlot, SwitchRefusal>> PickIncomingSlotAsync(
        ParkedProfile target,
        WindowsHold hold,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SessionFamilySlotDetail> families = await TokenFamilySlotReader.ReadSlotsAsync(
            target.Email, target.FolderPath, hold, _slots, cancellationToken);
        SessionFamilySelector.SelectionContext selectionContext = new(_pairs, _recovery, _logins, _quota, now);
        SessionFamilySlotDetail? selected = await SessionFamilySelector.PickParkedAsync(
            target.Email, families, selectionContext, cancellationToken);
        if (selected is not null)
        {
            return Result<IncomingSlot, SwitchRefusal>.Success(new IncomingSlot(
                target with { FolderPath = selected.SlotPath, HasCredentials = selected.HasCredentials },
                await _pairs.ReadParkedAsync(selected.SlotPath, cancellationToken),
                SlotState.Parked));
        }

        MultiSessionAssignmentKind? assignment = hold.Account == target.Email
            ? null
            : MultiSessionPolicy.EvaluateAssignment([.. families.Select(static slot => slot.ToCoreSlot())], SideName.Windows).Kind;
        if (assignment == MultiSessionAssignmentKind.NeedsAdditionalSession)
        {
            return Result<IncomingSlot, SwitchRefusal>.Failure(SwitchRefusal.NoFreeSessionFamily);
        }

        SlotState state = assignment == MultiSessionAssignmentKind.BlockedInTransit ? SlotState.InTransit : SlotState.Parked;
        return Result<IncomingSlot, SwitchRefusal>.Success(new IncomingSlot(target, Credentials: null, state));
    }

    private async Task<OutgoingSlot> ReadOutgoingSlotAsync(WindowsHold hold, string incomingFolder, CancellationToken cancellationToken)
    {
        if (hold.Account is not AccountEmail account)
        {
            return new OutgoingSlot(Path: null, InTransit: false, HoldsPair: false, OlderFamily: null);
        }

        string slot = _sessionFamilies.SlotPathFor(account, hold.EffectiveSessionFamily);
        bool inTransit = _slots.HasTransitFile(slot);
        if (SwitchPlanner.SameDirectory(slot, incomingFolder, caseInsensitive: OperatingSystem.IsWindows()))
        {
            return new OutgoingSlot(slot, inTransit, HoldsPair: true, OlderFamily: null);
        }

        CredentialPair? parked = await _pairs.TryReadParkedAsync(slot, cancellationToken);
        return parked is not null && hold.Fingerprint is RefreshTokenFingerprint live && parked.Fingerprint != live
            ? new OutgoingSlot(slot, inTransit, HoldsPair: false, parked.Fingerprint)
            : new OutgoingSlot(slot, inTransit, File.Exists(Path.Combine(slot, FileSystemCredentialPairStore.FileName)), OlderFamily: null);
    }

    private async Task<SwitchRefusal?> MovePairsUnderLockAsync(PlannedSwitch planned, CancellationToken cancellationToken)
    {
        SwitchPlan plan = planned.Plan;
        CredentialPair? lockedLive = await _pairs.ReadLiveAsync(cancellationToken);
        if (planned.LiveHasPair != lockedLive is not null)
        {
            return SwitchRefusal.LiveIdentityUnverified;
        }

        if (planned.OlderFamily is RefreshTokenFingerprint olderFamily
            && plan.OutgoingFolderPath is string occupiedSlot
            && (lockedLive?.Fingerprint == olderFamily || !await SetAsideOlderFamilyAsync(occupiedSlot, olderFamily, cancellationToken)))
        {
            return SwitchRefusal.OutgoingSlotHoldsPair;
        }

        SwitchJournalEntry entry = new(
            plan.Outgoing, lockedLive?.Fingerprint, plan.OutgoingFolderPath,
            plan.Incoming, planned.Incoming, plan.IncomingFolderPath,
            SwitchStep.Planned, planned.PlannedAt);
        await _journal.WriteAsync(entry, cancellationToken);

        CancellationToken committed = CancellationToken.None;
        if (plan.Outgoing is AccountEmail outgoing && plan.OutgoingFolderPath is string outgoingFolder)
        {
            await _profiles.EnsureFolderAsync(outgoing, committed);
            if (planned.LiveAccount is not null)
            {
                await _profiles.WriteProfileAsync(_sessionFamilies.AccountFolderFor(outgoingFolder), planned.LiveAccount, committed);
            }

            await _pairs.MoveLiveToParkedAsync(outgoingFolder, committed);
        }

        await _slots.TakeAsync(plan.IncomingFolderPath, planned.Incoming, planned.PlannedAt, committed);

        await _pairs.MoveParkedToLiveAsync(plan.IncomingFolderPath, committed);
        await _journal.WriteAsync(entry with { StepReached = SwitchStep.Unparked }, committed);

        await _stateFile.PatchAccountBlockAndOnboardingAsync(plan.IncomingAccount, committed);
        await _journal.WriteAsync(entry with { StepReached = SwitchStep.Patched }, committed);

        await _owner.WriteAsync(
            planned.Incoming,
            plan.Incoming,
            plan.IncomingAccount,
            committed,
            _sessionFamilies.FamilyIdFor(plan.IncomingFolderPath));

        if (plan.OutgoingFolderPath is string parkedInto)
        {
            await _slots.ReleaseAsync(parkedInto, committed);
        }

        await _journal.ClearAsync(committed);
        return null;
    }

    private async Task<SwitchOutcome> VerifySwitchAsync(SwitchPlan plan)
    {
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

        return new SwitchOutcome(plan.Incoming, plan.Outgoing, verification, mismatch, _timeProvider.GetUtcNow());
    }

    private async Task<bool> SetAsideOlderFamilyAsync(string slot, RefreshTokenFingerprint fingerprint, CancellationToken cancellationToken)
    {
        string familyFingerprint = fingerprint.Sha256Hex[..12];
        string destinationDirectory = _options.SupersededDirectoryFor(slot, fingerprint);
        try
        {
            await _pairs.MoveParkedToQuarantineAsync(slot, destinationDirectory, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            LogOlderFamilyNotSetAside(slot, familyFingerprint, exception.Message);
            return false;
        }

        LogOlderFamilySetAside(slot, familyFingerprint, destinationDirectory);
        return true;
    }

    private async Task<LiveAccountState> SnapshotLiveAsync(CancellationToken cancellationToken)
    {
        OAuthAccountBlock? account = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        CredentialPair? pair = await _pairs.ReadLiveAsync(cancellationToken);
        return new LiveAccountState(
            Path.GetFullPath(_options.LiveConfigDirectory),
            _options.StateFilePath,
            account,
            pair is not null,
            pair?.Fingerprint,
            _pairs.FreshLockFileName(_secondaryLockGuardAge));
    }
}
