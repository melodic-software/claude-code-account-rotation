using System.Globalization;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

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
    private readonly CliLogoutMonitor? _cliLogout;
    private readonly string _quarantineDirectory;
    private readonly LiveOwnerRecord _owner;
    private readonly SessionFamilyStore _sessionFamilies;
    private readonly PeerV2PendingPatchStore _peerPendingPatch;
    private readonly StaleIdentityRepair _repair;

    public LiveDirectorySwitch(
        AccountFiles files,
        SwitchGuards guards,
        SwitchJournal journal,
        IClaudeCliAuthStatus authStatus,
        ILogger<LiveDirectorySwitch> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(guards);
        _pairs = files.Pairs;
        _stateFile = files.StateFile;
        _profiles = files.Profiles;
        _slots = files.Slots;
        _recovery = files.Recovery;
        _gate = guards.Gate;
        _logins = guards.Logins;
        _policyReader = guards.PolicyReader;
        _quota = guards.Quota;
        _options = guards.Options;
        _timeProvider = guards.Clock;
        _cliLogout = guards.CliLogout;
        _journal = journal;
        _authStatus = authStatus;
        _logger = logger;
        _quarantineDirectory = _options.QuarantineDirectory;
        _owner = new LiveOwnerRecord(_options.AppDataDirectory, _timeProvider, logger);
        _sessionFamilies = new SessionFamilyStore(_options.ProfilesRoot);
        _peerPendingPatch = new PeerV2PendingPatchStore(_options.AppDataDirectory);
        _repair = new StaleIdentityRepair(
            _gate,
            _stateFile,
            _owner,
            new LiveIdentityReads(
                async cancellationToken => (await _pairs.ReadLiveAsync(cancellationToken))?.Fingerprint,
                async (owner, cancellationToken) =>
                {
                    string folder = Path.Combine(_options.ProfilesRoot, ProfileFolderName.FromEmail(owner));
                    return Directory.Exists(folder) ? await _profiles.ReadAccountAsync(folder, cancellationToken) : null;
                },
                TransactionOpen: _ => Task.FromResult(_peerPendingPatch.Exists)),
            logger);
    }

    internal Func<string, long?> DeviceId { get; init; } = SameVolume.DeviceId;

    internal Func<string, string, int>? Rename { get; init; }

    public Task<Result<SwitchOutcome, SwitchRefusal>> SwitchToAsync(AccountEmail target, CancellationToken cancellationToken) =>
        SwitchToAsync(target, null, cancellationToken);

    public async Task<Result<SwitchOutcome, SwitchRefusal>> SwitchToAsync(
        AccountEmail target, AccountEmail? expected, CancellationToken cancellationToken)
    {
        using IDisposable? permit = await _gate.TryAcquireAsync(_options.MutationGateTimeout, cancellationToken);
        if (permit is null)
        {
            return Refuse(target, SwitchRefusal.MutationInProgress);
        }

        return _quota.InProgress
            ? Refuse(target, SwitchRefusal.RefreshInProgress)
            : await SwitchUnderGateAsync(target, expected, cancellationToken);
    }

    private Result<SwitchOutcome, SwitchRefusal> Refuse(AccountEmail target, SwitchRefusal refusal)
    {
        LogRefused(target.Value, refusal);
        return Result<SwitchOutcome, SwitchRefusal>.Failure(refusal);
    }

    public Task<IdentityRepair> RepairStaleIdentityAsync(CancellationToken cancellationToken) =>
        RepairStaleIdentityAsync(TimeSpan.Zero, cancellationToken);

    public Task<IdentityRepair> RepairStaleIdentityAsync(TimeSpan gateWait, CancellationToken cancellationToken) =>
        _repair.RepairAsync(gateWait, cancellationToken);

    public async Task<ReconciliationReport> ReconcileAsync(CancellationToken cancellationToken)
    {
        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
        (IReadOnlyList<string> sweptTemporaries, IReadOnlyList<string> stranded) = await SweepTemporariesAsync(cancellationToken);
        IReadOnlyList<string> quarantined = [.. sweptTemporaries, .. await QuarantineDuplicateTokenFamiliesAsync(cancellationToken)];
        (string journalOutcome, bool journalBlocks) = await ReconcileJournalAsync(cancellationToken);
        bool quarantineBlocks = QuarantineHoldsFiles();
        string? banner;
        if (stranded.Count > 0)
        {
            banner = "A credential pair was left in a temporary file that could not be moved to safety: " + string.Join(", ", stranded) + "; move or delete it before switching.";
        }
        else if (quarantineBlocks)
        {
            banner = "Credential files are in quarantine under " + _quarantineDirectory + "; restore them, or delete them under Old credentials, before switching.";
        }
        else
        {
            banner = journalBlocks ? "An earlier switch could not be reconciled: " + journalOutcome : null;
        }
        return new ReconciliationReport(quarantined, journalOutcome, quarantineBlocks || journalBlocks || stranded.Count > 0, banner);
    }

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
            int renamed = SameVolume.MoveByRename(path, destination, Rename);
            if (renamed != 0)
            {
                throw new IOException("Refusing to move " + path + " to " + destination + ": a credential pair moves by rename or not at all.");
            }
        }
        LogQuarantined(path, destination, "credential temporary");
        return destination;
    }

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

    // Decided by name, never by parsing: a temporary that a crash truncated can be the only copy of a rotated refresh token:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/CHANGELOG.md?plain=1#L661-L663
    private static bool IsCredentialTemporary(string path)
    {
        string name = Path.GetFileName(path);
        const int SuffixLength = 32 + 1 + 4;
        return name.Length > SuffixLength + 1
            && name[1..^SuffixLength].EndsWith(FileSystemCredentialPairStore.FileName, StringComparison.OrdinalIgnoreCase);
    }

    private bool OnOneVolume(string first, string second) => SameVolume.OnOneVolume(first, second, DeviceId);

    private async Task<IReadOnlyList<string>> QuarantineDuplicateTokenFamiliesAsync(CancellationToken cancellationToken)
    {
        List<(string Path, bool IsLive, RefreshTokenFingerprint Fingerprint)> holders = [];
        string livePath = Path.Combine(_options.LiveConfigDirectory, FileSystemCredentialPairStore.FileName);
        if (await ReadForTokenFamilyScanAsync(_options.LiveConfigDirectory, live: true, cancellationToken) is CredentialPair live)
        {
            holders.Add((livePath, true, live.Fingerprint));
        }

        if (Directory.Exists(_options.ProfilesRoot))
        {
            foreach (string folder in Directory.EnumerateDirectories(_options.ProfilesRoot))
            {
                foreach (string slot in SessionFamilyStore.AllSlotPaths(folder))
                {
                    if (await ReadForTokenFamilyScanAsync(slot, live: false, cancellationToken) is CredentialPair parked)
                    {
                        holders.Add((Path.Combine(slot, FileSystemCredentialPairStore.FileName), false, parked.Fingerprint));
                    }
                }
            }
        }

        List<string> quarantined = [];
        foreach (IGrouping<RefreshTokenFingerprint, (string Path, bool IsLive, RefreshTokenFingerprint Fingerprint)> tokenFamily in holders.GroupBy(static holder => holder.Fingerprint))
        {
            (string Path, bool IsLive, RefreshTokenFingerprint Fingerprint)[] copies = [.. tokenFamily];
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
                LogQuarantined(path, destination, tokenFamily.Key.Sha256Hex[..12]);
            }
        }

        return quarantined;
    }

    private async Task<CredentialPair?> ReadForTokenFamilyScanAsync(string folder, bool live, CancellationToken cancellationToken)
    {
        try
        {
            return live
                ? await _pairs.ReadLiveAsync(cancellationToken)
                : await _pairs.ReadParkedAsync(folder, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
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

        JournaledPairs pairs = new(
            entry,
            (await _pairs.ReadLiveAsync(cancellationToken))?.Fingerprint,
            (await _pairs.ReadParkedAsync(entry.IncomingFolderPath, cancellationToken))?.Fingerprint,
            entry.OutgoingFolderPath is string outgoingFolderPath
                ? (await _pairs.ReadParkedAsync(outgoingFolderPath, cancellationToken))?.Fingerprint
                : null);
        if (pairs.UnparkFinished && pairs.Live is RefreshTokenFingerprint liveNow)
        {
            return await CompleteUnparkAsync(entry, liveNow, cancellationToken);
        }

        if (pairs.BothParked && entry.OutgoingFolderPath is string parkedFolder)
        {
            return await UnwindParkAsync(entry, parkedFolder, cancellationToken);
        }

        if (pairs.NothingMoved)
        {
            await _journal.ClearAsync(cancellationToken);
            LogReconciled("cleared", entry.Incoming.Value);
            return ("cleared a journal written before any move", false);
        }

        LogReconciled("unresolved", entry.Incoming.Value);
        return ("the live pair matches neither side of the journaled switch to " + entry.Incoming.Value + "; resolve by hand under " + _options.AppDataDirectory, true);
    }

    private sealed record JournaledPairs(
        SwitchJournalEntry Entry,
        RefreshTokenFingerprint? Live,
        RefreshTokenFingerprint? IncomingParked,
        RefreshTokenFingerprint? OutgoingParked)
    {
        public bool UnparkFinished => Live == Entry.IncomingFingerprint
            || (Live is not null && IncomingParked is null && (Entry.OutgoingFolderPath is null || OutgoingIsParked));

        public bool BothParked => Live is null && OutgoingIsParked && IncomingIsParked;

        public bool NothingMoved => IncomingIsParked && (LiveIsOutgoing || (Live is null && Entry.OutgoingFingerprint is null));

        private bool IncomingIsParked => IncomingParked == Entry.IncomingFingerprint;

        private bool OutgoingIsParked => Entry.OutgoingFolderPath is not null && OutgoingParked == Entry.OutgoingFingerprint;

        private bool LiveIsOutgoing => Live == Entry.OutgoingFingerprint
            || (Live is not null && Entry.OutgoingFingerprint is not null && OutgoingParked is null);
    }

    private async Task<(string Outcome, bool Blocks)> CompleteUnparkAsync(
        SwitchJournalEntry entry,
        RefreshTokenFingerprint live,
        CancellationToken cancellationToken)
    {
        string incomingFolder = entry.IncomingFolderPath;
        OAuthAccountBlock? current = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        if (current?.Email != entry.Incoming)
        {
            OAuthAccountBlock? incomingAccount = await _profiles.ReadAccountAsync(_sessionFamilies.AccountFolderFor(incomingFolder), cancellationToken);
            if (incomingAccount is null)
            {
                return ("the unpark of " + entry.Incoming.Value + " completed but its account block is missing from " + incomingFolder + ", so the state file was not patched", true);
            }

            await _stateFile.PatchAccountBlockAndOnboardingAsync(incomingAccount, cancellationToken);
            current = incomingAccount;
        }

        await _owner.WriteAsync(live, entry.Incoming, current, cancellationToken, _sessionFamilies.FamilyIdFor(incomingFolder));
        await _journal.ClearAsync(cancellationToken);
        LogReconciled("completed", entry.Incoming.Value);
        return ("completed the switch to " + entry.Incoming.Value, false);
    }

    private async Task<(string Outcome, bool Blocks)> UnwindParkAsync(
        SwitchJournalEntry entry,
        string parkedFolder,
        CancellationToken cancellationToken)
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

    private string? StrandedCredentialTemporary() =>
        TemporaryFiles().FirstOrDefault(IsCredentialTemporary);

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "quarantined a credential file ({Fingerprint}): {Source} -> {Destination}")]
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
