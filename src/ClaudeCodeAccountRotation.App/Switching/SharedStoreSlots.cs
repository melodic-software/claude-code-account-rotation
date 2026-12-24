using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class SharedStoreSlots
{
    internal const string LegacyReserveSideName = "reserve";

    private readonly string _profilesRoot;
    private readonly CredentialMutationGate _gate;
    private readonly ILoginSessionRunner _logins;
    private readonly ILogger<SharedStoreSlots> _logger;

    public SharedStoreSlots(
        string profilesRoot,
        bool enabled,
        CredentialMutationGate gate,
        ILoginSessionRunner logins,
        ILogger<SharedStoreSlots> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesRoot);
        _profilesRoot = Path.GetFullPath(profilesRoot);
        Enabled = enabled;
        _gate = gate;
        _logins = logins;
        _logger = logger;
    }

    public bool Enabled { get; }

    public MachineId? LocalMachine { get; init; }

    internal bool IsLocalMachineHolder(HolderRecord record) =>
        SlotStateRule.IsLocalMachine(record, LocalMachine);

    internal bool IsLocalSideHolder(HolderRecord? record, SideName side) =>
        SlotStateRule.IsHeldBy(record, side, LocalMachine);

    public async Task<SlotSnapshot?> ReadAsync(
        AccountEmail account,
        string folderPath,
        bool slotHoldsPair,
        WindowsHold live,
        CancellationToken cancellationToken,
        SessionFamilyId? familyId = null)
    {
        HolderRecord? record = await HolderRecordFile.ReadAsync(folderPath, cancellationToken);
        bool remoteHolder = IsRemoteMachineHolder(record);
        if (!Enabled && !remoteHolder)
        {
            return null;
        }

        bool inTransit = HasTransitFile(folderPath);
        SessionFamilyId effectiveFamily = familyId ?? SessionFamilyStore.FamilyIdFor(_profilesRoot, folderPath);
        SlotState state = SlotStateRule.Resolve(slotHoldsPair, record, SideName.Windows, inTransit, LocalMachine);
        bool sameWindowsFamily = live.Account == account && live.EffectiveSessionFamily == effectiveFamily;
        bool fingerprintMatches = record is not null && live.Fingerprint is RefreshTokenFingerprint fingerprint && record.Fingerprint == fingerprint;
        bool windowsHoldsIt = sameWindowsFamily || fingerprintMatches;

        return state switch
        {
            SlotState.Parked when record is not null => new SlotSnapshot(SlotState.Parked, StaleRecord: true, record),
            SlotState.HeldHere when !windowsHoldsIt => new SlotSnapshot(SlotState.NeverLoggedIn, StaleRecord: true, record),
            SlotState.NeverLoggedIn when windowsHoldsIt => new SlotSnapshot(SlotState.HeldHere, StaleRecord: false, record),
            SlotState.InTransit => new SlotSnapshot(state, StaleRecord: false, record, HasReturningExport(folderPath)),
            _ => new SlotSnapshot(state, StaleRecord: false, record),
        };
    }

    public async Task DropStaleRecordAsync(
        AccountEmail account,
        string folderPath,
        SlotSnapshot observed,
        WindowsHold live,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observed);
        if (!Enabled && !IsRemoteMachineHolder(observed.Record))
        {
            return;
        }

        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(TimeSpan.Zero, cancellationToken);
            }
            catch (TimeoutException)
            {
                return;
            }

            bool holdsPair = File.Exists(Path.Combine(folderPath, FileSystemCredentialPairStore.FileName));
            if (await ReadAsync(account, folderPath, holdsPair, live, cancellationToken) is not { StaleRecord: true } current
                || current.Record != observed.Record)
            {
                return;
            }

            await HolderRecordFile.DeleteAsync(folderPath, cancellationToken);
            if (holdsPair)
            {
                LogRecordDroppedForPair(account.Value);
            }
            else
            {
                LogRecordDroppedForFingerprint(account.Value);
            }
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public Task TakeAsync(string folderPath, RefreshTokenFingerprint fingerprint, DateTimeOffset since, CancellationToken cancellationToken) =>
        TakeAsync(folderPath, fingerprint, since, SideName.Windows, cancellationToken);

    public Task TakeAsync(string folderPath, RefreshTokenFingerprint fingerprint, DateTimeOffset since, SideName side, CancellationToken cancellationToken)
    {
        if (!Enabled)
        {
            return Task.CompletedTask;
        }

        SessionFamilyId family = SessionFamilyStore.FamilyIdFor(_profilesRoot, folderPath);
        SessionFamilyId? recordedFamily = family.IsDefault ? null : family;
        return HolderRecordFile.WriteAsync(folderPath, new HolderRecord(side, fingerprint, since, SessionFamily: recordedFamily), cancellationToken);
    }

    public async Task<SupersededFamily?> ReadSupersededAsync(
        AccountEmail account,
        string folderPath,
        bool slotHoldsPair,
        WindowsHold live,
        CancellationToken cancellationToken)
    {
        if (await SupersededFamilyFile.ReadAsync(folderPath, cancellationToken) is not HolderRecord record
            || (!Enabled && !IsRemoteMachineHolder(record)))
        {
            return null;
        }

        return new SupersededFamily(
            record,
            Stale: !slotHoldsPair && live.Account != account && !_logins.IsRunningAgainst(folderPath));
    }

    public Task SupersedeAsync(string folderPath, HolderRecord record, CancellationToken cancellationToken) =>
        Enabled || IsRemoteMachineHolder(record)
            ? SupersededFamilyFile.WriteAsync(folderPath, record, cancellationToken)
            : Task.CompletedTask;

    public Task ClearSupersededAsync(string folderPath, CancellationToken cancellationToken) =>
        Enabled ? SupersededFamilyFile.DeleteAsync(folderPath, cancellationToken) : Task.CompletedTask;

    public async Task DropStaleSupersededAsync(
        AccountEmail account,
        string folderPath,
        SupersededFamily observed,
        WindowsHold live,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(observed);
        if (!Enabled && !IsRemoteMachineHolder(observed.Record))
        {
            return;
        }

        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(TimeSpan.Zero, cancellationToken);
            }
            catch (TimeoutException)
            {
                return;
            }

            bool holdsPair = File.Exists(Path.Combine(folderPath, FileSystemCredentialPairStore.FileName));
            if (await ReadSupersededAsync(account, folderPath, holdsPair, live, cancellationToken) is not { Stale: true } current
                || current.Record != observed.Record)
            {
                return;
            }

            await SupersededFamilyFile.DeleteAsync(folderPath, cancellationToken);
            LogSupersededDropped(account.Value);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    public Task ReleaseAsync(string folderPath, CancellationToken cancellationToken) =>
        Enabled ? HolderRecordFile.DeleteAsync(folderPath, cancellationToken) : Task.CompletedTask;

    public bool HasTransitFile(string folderPath) => MailboxHolds(folderPath, "*");

    public bool HasReturningExport(string folderPath) => MailboxHolds(folderPath, FileSystemCredentialPairStore.IncomingSuffix);

    private bool MailboxHolds(string folderPath, string suffix) =>
        Enabled && SessionFamilyStore.MailboxHolds(_profilesRoot, folderPath, suffix);

    private bool IsRemoteMachineHolder(HolderRecord? record) =>
        record is not null
        && !string.Equals(record.Side.Value, LegacyReserveSideName, StringComparison.OrdinalIgnoreCase)
        && !IsLocalMachineHolder(record);

    [LoggerMessage(Level = LogLevel.Information, Message = "holder record dropped: slot holds a pair ({Account})")]
    private partial void LogRecordDroppedForPair(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "holder record dropped: this side does not hold that pair ({Account})")]
    private partial void LogRecordDroppedForFingerprint(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "superseded record dropped: this side holds no family for that account ({Account})")]
    private partial void LogSupersededDropped(string account);
}

internal sealed record SupersededFamily(HolderRecord Record, bool Stale);

internal readonly record struct WindowsHold(
    AccountEmail? Account,
    RefreshTokenFingerprint? Fingerprint,
    SessionFamilyId? SessionFamily = null)
{
    public SessionFamilyId EffectiveSessionFamily => SessionFamily ?? SessionFamilyId.Default;
}

internal sealed record SlotSnapshot(SlotState State, bool StaleRecord, HolderRecord? Record, bool Returning = false);
