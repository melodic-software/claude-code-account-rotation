using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record WslSwitchContext(
    WslHandOffServices HandOff,
    AccountFiles Files,
    SwitchGuards Guards,
    ILogger Logger,
    AppTelemetry? Telemetry = null)
{
    public required SessionFamilyStore SessionFamilies { get; init; }

    public required LiveOwnerRecord WindowsOwner { get; init; }
}

internal readonly record struct WslSwitchRequest(AccountEmail? Target, bool QuarantineForeignFamily, AccountEmail? Expected);

internal sealed partial class WslSwitchPlanner
{
    private readonly FileSystemCredentialPairStore _pairs;
    private readonly ProfileFolderStore _profiles;
    private readonly ClaudeStateFile _stateFile;
    private readonly SharedStoreSlots _slots;
    private readonly WslSwitchJournal _journal;
    private readonly SwitchJournal _windowsJournal;
    private readonly ILoginSessionRunner _logins;
    private readonly ManagedLoginPolicyReader _policyReader;
    private readonly RecoveryFiles _recovery;
    private readonly QuotaState _quota;
    private readonly SwitchOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly CliLogoutMonitor? _cliLogout;
    private readonly LiveOwnerRecord _windowsOwner;
    private readonly ILogger _logger;

    public WslSwitchPlanner(WslSwitchContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _pairs = context.HandOff.Pairs;
        _profiles = context.Files.Profiles;
        _stateFile = context.Files.StateFile;
        _slots = context.Files.Slots;
        _recovery = context.Files.Recovery;
        _journal = context.HandOff.Journals.HandOff;
        _windowsJournal = context.HandOff.Journals.Windows;
        _logins = context.Guards.Logins;
        _policyReader = context.Guards.PolicyReader;
        _quota = context.Guards.Quota;
        _options = context.Guards.Options;
        _timeProvider = context.Guards.Clock;
        _cliLogout = context.Guards.CliLogout;
        _windowsOwner = context.WindowsOwner;
        _logger = context.Logger;
    }

    public async Task<Result<WslSwitchJournalEntry, SwitchRefusal>> PlanAsync(
        Peer peer,
        PeerDashboard remote,
        WslSwitchRequest request,
        CancellationToken cancellationToken)
    {
        (AccountEmail? target, bool quarantineForeignFamily, AccountEmail? expected) = request;
        if (!_slots.Enabled)
        {
            return Refuse(SwitchRefusal.SideOffline);
        }

        remote = await TrustFingerprintAsync(peer.Side, remote, cancellationToken);
        if (expected is not null && remote.LiveAccount != expected)
        {
            return Refuse(SwitchRefusal.LiveNameStale);
        }

        if (await PlanBlockedByAsync(remote, target, cancellationToken) is SwitchRefusal blocked)
        {
            return Refuse(blocked);
        }

        WindowsHold hold = await WindowsHoldAsync(cancellationToken);
        Result<ArrivingFamily, SwitchRefusal> arriving = target is AccountEmail account
            ? await PlanArrivalAsync(account, peer.Side, hold, cancellationToken)
            : Result<ArrivingFamily, SwitchRefusal>.Success(default);
        if (arriving.IsFailure)
        {
            return Refuse(arriving.Error);
        }

        AccountEmail? loggedOut = remote.LiveLoginDead && remote.LiveFingerprint is null ? remote.LiveAccount : null;
        if (loggedOut is AccountEmail gone
            && _slots.HasTransitFile(await HeldSlotOrAccountFolderAsync(gone, peer.Side, cancellationToken)))
        {
            return Refuse(SwitchRefusal.SlotInTransit);
        }

        AccountEmail? outgoing = loggedOut is null ? remote.LiveAccount : null;
        Result<string?, SwitchRefusal> outgoingFolder = outgoing is AccountEmail leaving
            ? await PlanDepartureAsync(new DepartingFamily(leaving, peer.Side, remote.LiveFingerprint), hold, quarantineForeignFamily, cancellationToken)
            : Result<string?, SwitchRefusal>.Success(null);
        if (outgoingFolder.IsFailure)
        {
            return Refuse(outgoingFolder.Error);
        }

        return Result<WslSwitchJournalEntry, SwitchRefusal>.Success(new WslSwitchJournalEntry(
            peer.Side,
            target,
            arriving.Value.Fingerprint,
            arriving.Value.SlotPath,
            outgoing,
            remote.LiveFingerprint,
            outgoingFolder.Value,
            WslSwitchStep.Claimed,
            _timeProvider.GetUtcNow(),
            loggedOut is null ? remote.LiveAccountBlock : null,
            loggedOut));
    }

    public async Task<PeerDashboard> TrustFingerprintAsync(SideName side, PeerDashboard remote, CancellationToken cancellationToken)
    {
        if (!_slots.Enabled || remote.LiveFingerprint is not RefreshTokenFingerprint fingerprint)
        {
            return remote;
        }

        foreach (ParkedProfile profile in await _profiles.ListAsync(cancellationToken))
        {
            foreach (string slotPath in SessionFamilyStore.AllSlotPaths(profile.FolderPath))
            {
                if (File.Exists(Path.Combine(slotPath, FileSystemCredentialPairStore.FileName))
                    || await HolderRecordFile.ReadAsync(slotPath, cancellationToken) is not HolderRecord record
                    || !_slots.IsLocalSideHolder(record, side)
                    || record.Fingerprint != fingerprint)
                {
                    continue;
                }

                if (profile.Email == remote.LiveAccount)
                {
                    return remote;
                }

                LogSideNameStale(side.Value, remote.LiveAccount?.Value ?? "(none)", profile.Email.Value, fingerprint.Sha256Hex[..12]);
                return remote with { LiveAccount = profile.Email, LiveAccountBlock = profile.Account?.Raw.DeepClone() as JsonObject };
            }
        }

        return remote;
    }

    public async Task<bool> CliLogoutStandsAsync(CancellationToken cancellationToken)
    {
        if (_cliLogout is null)
        {
            return false;
        }

        _ = await ReadLiveUnlessLoggedOutAsync(cancellationToken);
        return _cliLogout.LoggedOutAt is not null;
    }

    public async Task<WindowsHold> WindowsHoldAsync(CancellationToken cancellationToken)
    {
        CredentialPair? live = await ReadLiveUnlessLoggedOutAsync(cancellationToken);
        OAuthAccountBlock? account = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        return await new WindowsHoldResolver(_profiles, _windowsOwner, _slots.LocalMachine).ResolveAsync(account, live?.Fingerprint, cancellationToken);
    }

    public async Task<string> HeldSlotOrAccountFolderAsync(AccountEmail account, SideName side, CancellationToken cancellationToken)
    {
        string accountFolder = _profiles.FolderPathFor(account);
        return await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, side, fingerprint: null, _slots.LocalMachine, cancellationToken)
            ?? accountFolder;
    }

    public async Task<bool> ForeignFamilyAsync(
        AccountEmail account,
        string folderPath,
        WindowsHold hold,
        SideName side,
        CancellationToken cancellationToken) =>
        await _slots.ReadSupersededAsync(account, folderPath, ProfileFolderStore.HasCredentials(folderPath), hold, cancellationToken)
            is { Stale: false } superseded && _slots.IsLocalSideHolder(superseded.Record, side);

    private readonly record struct ArrivingFamily(string? SlotPath, RefreshTokenFingerprint? Fingerprint);

    private readonly record struct DepartingFamily(AccountEmail Account, SideName Side, RefreshTokenFingerprint? Fingerprint);

    private async Task<SwitchRefusal?> PlanBlockedByAsync(PeerDashboard remote, AccountEmail? target, CancellationToken cancellationToken)
    {
        if (target is null && remote.LiveAccount is null)
        {
            return SwitchRefusal.NothingToRelease;
        }

        if (target is not null && remote.LiveAccount == target)
        {
            return SwitchRefusal.AlreadyOnTarget;
        }

        if (await _journal.ReadOpenAsync(cancellationToken) is not null
            || await _windowsJournal.ReadOpenAsync(cancellationToken) is not null)
        {
            return SwitchRefusal.LiveIdentityUnverified;
        }

        return (await _policyReader.ReadAsync(cancellationToken)).RefusalOrNull();
    }

    private async Task<Result<ArrivingFamily, SwitchRefusal>> PlanArrivalAsync(
        AccountEmail arriving,
        SideName side,
        WindowsHold hold,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ParkedProfile> profiles = await _profiles.ListAsync(cancellationToken);
        if (profiles.FirstOrDefault(profile => profile.Email == arriving) is not ParkedProfile found)
        {
            return RefuseArrival(SwitchRefusal.TargetHasNoCredentials);
        }

        IReadOnlyList<SessionFamilySlotDetail> families = await TokenFamilySlotReader.ReadSlotsAsync(
            arriving, found.FolderPath, hold, _slots, cancellationToken);
        SessionFamilySelector.SelectionContext selectionContext = new(_pairs, _recovery, _logins, _quota, _timeProvider.GetUtcNow());
        SessionFamilySlotDetail? selected = await SessionFamilySelector.PickParkedAsync(
            arriving, families, selectionContext, cancellationToken);
        if (selected is null)
        {
            return RefuseArrival(NoParkedFamilyRefusal(families, side));
        }

        if (found.Account?.Email is null)
        {
            return RefuseArrival(SwitchRefusal.TargetHasNoAccountBlock);
        }

        if (_recovery.HasRecoveryFor(selected.SlotPath))
        {
            return RefuseArrival(SwitchRefusal.TargetStrandedInRecovery);
        }

        if (_logins.IsRunningAgainst(selected.SlotPath))
        {
            return RefuseArrival(SwitchRefusal.LoginInProgress);
        }

        if (await _pairs.ReadParkedAsync(selected.SlotPath, cancellationToken) is not CredentialPair pair)
        {
            return RefuseArrival(SwitchRefusal.TargetHasNoCredentials);
        }

        return (pair.LoginExpiresAt is DateTimeOffset expiry && expiry <= _timeProvider.GetUtcNow())
            || _quota.IsLoginDead(arriving, pair.Fingerprint, _timeProvider.GetUtcNow())
                ? RefuseArrival(SwitchRefusal.TargetLoginExpired)
                : Result<ArrivingFamily, SwitchRefusal>.Success(new ArrivingFamily(selected.SlotPath, pair.Fingerprint));
    }

    private static SwitchRefusal NoParkedFamilyRefusal(IReadOnlyList<SessionFamilySlotDetail> families, SideName side) =>
        MultiSessionPolicy.EvaluateAssignment([.. families.Select(static slot => slot.ToCoreSlot())], side).Kind switch
        {
            MultiSessionAssignmentKind.BlockedInTransit => SwitchRefusal.SlotInTransit,
            MultiSessionAssignmentKind.NeedsAdditionalSession => SwitchRefusal.NoFreeSessionFamily,
            MultiSessionAssignmentKind.AlreadyActiveOnTarget => SwitchRefusal.AlreadyOnTarget,
            _ => SwitchRefusal.TargetHasNoCredentials,
        };

    private static Result<ArrivingFamily, SwitchRefusal> RefuseArrival(SwitchRefusal refusal) =>
        Result<ArrivingFamily, SwitchRefusal>.Failure(refusal);

    private async Task<Result<string?, SwitchRefusal>> PlanDepartureAsync(
        DepartingFamily departing,
        WindowsHold hold,
        bool quarantineForeignFamily,
        CancellationToken cancellationToken)
    {
        (AccountEmail outgoing, SideName side, RefreshTokenFingerprint? liveFingerprint) = departing;
        string accountFolder = _profiles.FolderPathFor(outgoing);
        string folder = await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(accountFolder, side, liveFingerprint, _slots.LocalMachine, cancellationToken)
            ?? accountFolder;
        bool slotHoldsPair = ProfileFolderStore.HasCredentials(folder);

        bool foreign = await ForeignFamilyAsync(outgoing, folder, hold, side, cancellationToken);
        if (foreign && !quarantineForeignFamily)
        {
            return RefuseDeparture(SwitchRefusal.ForeignFamily);
        }

        CredentialPair? deadParked = null;
        if (slotHoldsPair && !foreign)
        {
            deadParked = await DeadParkedPairAsync(outgoing, folder, liveFingerprint, cancellationToken);
            if (deadParked is null)
            {
                LogSideLiveAccountAmbiguous(side.Value, outgoing.Value, liveFingerprint?.Sha256Hex[..12] ?? "none");
                return RefuseDeparture(SwitchRefusal.SideLiveAccountAmbiguous);
            }
        }

        if (_slots.HasTransitFile(folder))
        {
            return RefuseDeparture(SwitchRefusal.SlotInTransit);
        }

        if (liveFingerprint is null)
        {
            return RefuseDeparture(SwitchRefusal.LiveIdentityUnverified);
        }

        return deadParked is not null && !await SetAsideDeadLoginAsync(side, outgoing, folder, deadParked.Fingerprint)
            ? RefuseDeparture(SwitchRefusal.SideLiveAccountAmbiguous)
            : Result<string?, SwitchRefusal>.Success(folder);
    }

    private static Result<string?, SwitchRefusal> RefuseDeparture(SwitchRefusal refusal) =>
        Result<string?, SwitchRefusal>.Failure(refusal);

    private async Task<CredentialPair?> DeadParkedPairAsync(
        AccountEmail outgoing,
        string folder,
        RefreshTokenFingerprint? sideFingerprint,
        CancellationToken cancellationToken)
    {
        if (_logins.IsRunningAgainst(folder))
        {
            return null;
        }

        CredentialPair? parked = await _pairs.TryReadParkedAsync(folder, cancellationToken);
        return parked is not null && parked.Fingerprint != sideFingerprint && _quota.IsLoginRejected(outgoing, parked.Fingerprint)
            ? parked
            : null;
    }

    private async Task<bool> SetAsideDeadLoginAsync(
        SideName side,
        AccountEmail outgoing,
        string folder,
        RefreshTokenFingerprint fingerprint)
    {
        string familyFingerprint = fingerprint.Sha256Hex[..12];
        string destination = _options.SupersededDirectoryFor(folder, fingerprint) + WslSwitch.DeadLoginSuffix;
        try
        {
            await _pairs.MoveParkedToQuarantineAsync(folder, destination, CancellationToken.None);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            LogDeadLoginNotSetAside(side.Value, outgoing.Value, familyFingerprint, exception.Message);
            return false;
        }

        LogDeadLoginSetAside(side.Value, outgoing.Value, familyFingerprint, destination);
        return true;
    }

    private async Task<CredentialPair?> ReadLiveUnlessLoggedOutAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _pairs.ReadLiveAsync(cancellationToken);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception) && _cliLogout?.LoggedOutAt is not null)
        {
            return null;
        }
    }

    private static Result<WslSwitchJournalEntry, SwitchRefusal> Refuse(SwitchRefusal refusal) =>
        Result<WslSwitchJournalEntry, SwitchRefusal>.Failure(refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side names {Named} as live, but its pair {Fingerprint} is the one this store handed it for {Holder}, which is taken as live there")]
    private partial void LogSideNameStale(string side, string named, string holder, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side names {Named} as live, but that account's slot here still holds a parked pair and the side's pair {Fingerprint} matches no holder record; nothing can say which account would leave")]
    private partial void LogSideLiveAccountAmbiguous(string side, string named, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on {Outgoing} with a pair this store never handed out, and the pair parked here ({FamilyFingerprint}) is a login the token endpoint refused; it was quarantined at {Destination} and the pair on {Side} is parked in its place")]
    private partial void LogDeadLoginSetAside(string side, string outgoing, string familyFingerprint, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on {Outgoing} and the dead login parked here ({FamilyFingerprint}) could not be quarantined: {Reason}")]
    private partial void LogDeadLoginNotSetAside(string side, string outgoing, string familyFingerprint, string reason);
}
