using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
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
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record WslSwitchOutcome(SideName Side, AccountEmail? Now, AccountEmail? ParkedAs, DateTimeOffset At, string? QuarantinedAt = null, AccountEmail? LoggedOut = null);

internal sealed record WslReconciliation(string Outcome, string? Banner, bool Decided = true);

internal sealed record WslSideState(
    SideName Side,
    bool Online,
    AccountEmail? LiveAccount,
    string Detail,
    bool CanStart = false,
    StatuslineSnapshot? Usage = null,
    DateTimeOffset? LoginExpiresAt = null,
    bool LiveLoginDead = false,
    string? VersionDrift = null,
    string? Version = null);

internal sealed partial class WslSwitch : IDisposable
{
    public static readonly TimeSpan ImportTimeout = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan StuckAfter = TimeSpan.FromHours(24);

    private readonly SemaphoreSlim _handOff = new(1, 1);

    private readonly PeerRegistry _peers;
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
    private readonly CredentialMutationGate _gate;
    private readonly SwitchOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WslSwitch> _logger;
    private readonly CliLogoutMonitor? _cliLogout;
    private readonly SessionFamilyStore _sessionFamilies;
    private readonly LiveOwnerRecord _windowsOwner;
    private readonly AppTelemetry? _telemetry;

    public WslSwitch(
        PeerRegistry peers,
        FileSystemCredentialPairStore pairs,
        AccountFiles files,
        SwitchGuards guards,
        WslSwitchJournals journals,
        ILogger<WslSwitch> logger,
        AppTelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(journals);
        ArgumentNullException.ThrowIfNull(logger);
        _peers = peers;
        _pairs = pairs;
        _profiles = files.Profiles;
        _stateFile = files.StateFile;
        _slots = files.Slots;
        _recovery = files.Recovery;
        _journal = journals.HandOff;
        _windowsJournal = journals.Windows;
        _logins = guards.Logins;
        _policyReader = guards.PolicyReader;
        _quota = guards.Quota;
        _gate = guards.Gate;
        _options = guards.Options;
        _timeProvider = guards.Clock;
        _cliLogout = guards.CliLogout;
        _logger = logger;
        _sessionFamilies = new SessionFamilyStore(_options.ProfilesRoot);
        _windowsOwner = new LiveOwnerRecord(_options.AppDataDirectory, _timeProvider, logger);
        _telemetry = telemetry;
    }

    public void Dispose() => _handOff.Dispose();

    public Task<Result<WslSwitchOutcome, SwitchRefusal>> SwitchToAsync(
        SideName side, AccountEmail target, bool quarantineForeignFamily, CancellationToken cancellationToken) =>
        SwitchToAsync(side, target, quarantineForeignFamily, null, cancellationToken);

    public async Task<Result<WslSwitchOutcome, SwitchRefusal>> SwitchToAsync(
        SideName side,
        AccountEmail target,
        bool quarantineForeignFamily,
        AccountEmail? expected,
        CancellationToken cancellationToken)
    {
        using Activity? activity = _telemetry?.StartActivity("wsl.switch");
        activity?.SetTag("wsl.side", side.Value);
        long started = Stopwatch.GetTimestamp();

        if (!await _handOff.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            LogRefused(side.Value, target.Value, SwitchRefusal.MutationInProgress);
            _telemetry?.RecordSwitch(side.Value, succeeded: false, Stopwatch.GetElapsedTime(started).TotalMilliseconds, nameof(SwitchRefusal.MutationInProgress));
            return RefuseSwitch(SwitchRefusal.MutationInProgress);
        }

        try
        {
            Result<WslSwitchOutcome, SwitchRefusal> result = await SwitchUnderHandOffAsync(side, target, quarantineForeignFamily, expected, cancellationToken);
            _telemetry?.RecordSwitch(
                side.Value,
                result.IsSuccess,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                result.IsFailure ? result.Error.ToString() : null);
            return result;
        }
        finally
        {
            _handOff.Release();
        }
    }

    public async Task<Result<WslSwitchOutcome, SwitchRefusal>> ReleaseAsync(
        SideName side,
        bool quarantineForeignFamily,
        CancellationToken cancellationToken)
    {
        if (!await _handOff.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            LogReleaseRefused(side.Value, SwitchRefusal.MutationInProgress);
            return RefuseSwitch(SwitchRefusal.MutationInProgress);
        }

        try
        {
            return await SwitchUnderHandOffAsync(side, target: null, quarantineForeignFamily, null, cancellationToken);
        }
        finally
        {
            _handOff.Release();
        }
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> SwitchUnderHandOffAsync(
        SideName side,
        AccountEmail? target,
        bool quarantineForeignFamily,
        AccountEmail? expected,
        CancellationToken cancellationToken)
    {
        string named = target?.Value ?? "nothing";
        if (target is not null && await CliLogoutStandsAsync(cancellationToken))
        {
            LogRefused(side.Value, named, SwitchRefusal.CliLoggedOut);
            return RefuseSwitch(SwitchRefusal.CliLoggedOut);
        }

        if (_peers.For(side) is not Peer peer)
        {
            LogRefused(side.Value, named, SwitchRefusal.SideOffline);
            return RefuseSwitch(SwitchRefusal.SideOffline);
        }

        Result<PeerDashboard, string> dashboard = await peer.Instance.ReadDashboardAsync(cancellationToken);
        if (dashboard.IsFailure)
        {
            LogSideUnreachable(side.Value, dashboard.Error);
            return RefuseSwitch(SwitchRefusal.SideOffline);
        }

        if (Incompatible(dashboard.Value) is string mismatch)
        {
            LogIncompatible(side.Value, mismatch);
            return RefuseSwitch(SwitchRefusal.SideOffline);
        }

        Result<WslSwitchJournalEntry, SwitchRefusal> claimed = await ClaimAsync(
            peer, dashboard.Value, target, quarantineForeignFamily, expected, cancellationToken);
        if (claimed.IsFailure)
        {
            LogRefused(side.Value, named, claimed.Error);
            return RefuseSwitch(claimed.Error);
        }

        return await HandOffAsync(peer, claimed.Value, cancellationToken);
    }

    public async Task<WslReconciliation> ReconcileAsync(CancellationToken cancellationToken)
    {
        if (!await _handOff.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            return new WslReconciliation("a hand-off is in flight; nothing to reconcile", null, Decided: false);
        }

        try
        {
            return await ReconcileUnderHandOffAsync(cancellationToken);
        }
        catch (TimeoutException)
        {
            return new WslReconciliation("the credential gate is busy; the next poll tries again", null, Decided: false);
        }
        finally
        {
            _handOff.Release();
        }
    }

    private async Task<WslReconciliation> ReconcileUnderHandOffAsync(CancellationToken cancellationToken)
    {
        WslSwitchJournalEntry? entry = await _journal.ReadOpenAsync(cancellationToken);
        if (entry is null)
        {
            return await ReconcileOrphansAsync(cancellationToken);
        }

        if (_peers.For(entry.Side) is not Peer peer)
        {
            return InTransitBanner(entry, "no peer is configured for " + entry.Side.Value);
        }

        if (entry.StepReached is WslSwitchStep.Claimed or WslSwitchStep.ExportVerified)
        {
            Result<PeerDashboard, string> reachable = await peer.Instance.ReadDashboardAsync(cancellationToken);
            if (reachable.IsFailure)
            {
                return InTransitBanner(entry, "the side is not answering");
            }

            if (Incompatible(reachable.Value) is string mismatch)
            {
                LogIncompatible(entry.Side.Value, mismatch);
                return InTransitBanner(entry, "the side is incompatible (" + mismatch + ")");
            }
        }

        Result<WslSwitchOutcome, SwitchRefusal> resumed = await HandOffAsync(peer, entry, cancellationToken);
        if (resumed.IsSuccess)
        {
            return new WslReconciliation(
                "the hand-off of " + (resumed.Value.Now?.Value ?? resumed.Value.ParkedAs?.Value ?? resumed.Value.LoggedOut?.Value ?? "nothing")
                    + (entry.IsRelease ? " from " : " to ") + resumed.Value.Side.Value + " was finished from " + entry.StepReached
                    + (resumed.Value.QuarantinedAt is string file ? "; a superseded family was quarantined at " + file : string.Empty),
                null);
        }

        WslSwitchJournalEntry? standing = await _journal.ReadOpenAsync(cancellationToken);
        return standing is null
            ? new WslReconciliation("the hand-off of " + entry.Subject.Value + " was unwound from " + entry.StepReached + ": " + resumed.Error, null)
            : InTransitBanner(standing, Stalled(resumed.Error, standing));
    }

    private static string Stalled(SwitchRefusal refusal, WslSwitchJournalEntry entry) => refusal switch
    {
        SwitchRefusal.SideOffline => "the side stopped answering mid-hand-off",
        SwitchRefusal.ExportNotVerified =>
            "that side has already imported it and exported a pair for an account other than " + (entry.Outgoing?.Value ?? "none")
                + ", so nothing here can name a slot for it; the exported pair is in the mailbox and no code path will park it",
        SwitchRefusal.LiveIdentityUnverified => "the pair that came back could not be put anywhere; it is in the mailbox",
        _ => "the hand-off was refused with " + refusal,
    };

    private async Task<WslReconciliation> ReconcileOrphansAsync(CancellationToken cancellationToken)
    {
        List<string> acted = [];
        List<string> standing = [];
        foreach (Peer peer in _peers.All)
        {
            string mailbox = FileSystemCredentialPairStore.MailboxPath(_options.ProfilesRoot, peer.Side);
            if (!Directory.Exists(mailbox))
            {
                continue;
            }

            await foreach ((string said, string? unresolvedSlot) in SettleOrphansAsync(peer, mailbox, cancellationToken))
            {
                acted.Add(said);
                if (unresolvedSlot is not null)
                {
                    standing.Add(unresolvedSlot);
                }
            }
        }

        if (acted.Count == 0)
        {
            return new WslReconciliation("no hand-off in flight", null);
        }

        return new WslReconciliation(
            string.Join("; ", acted),
            standing.Count == 0
                ? null
                : "A pair for " + string.Join(", ", standing) + " is in a mailbox under " + _options.ProfilesRoot
                    + " with no hand-off recorded for it; nothing clears that by itself.");
    }

    private async IAsyncEnumerable<(string Said, string? UnresolvedSlot)> SettleOrphansAsync(
        Peer peer,
        string mailbox,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (string path in Directory.EnumerateFiles(mailbox))
        {
            string name = Path.GetFileName(path);
            if (!SessionFamilyStore.TryResolveMailboxSlot(_options.ProfilesRoot, name, out string folder, out AccountEmail email, out bool isExport))
            {
                continue;
            }

            string slotLabel = SessionFamilyStore.SlotKey(_options.ProfilesRoot, folder);
            (string said, bool resolved) = isExport
                ? await ParkOrphanExportAsync(peer, folder, slotLabel, cancellationToken)
                : await UnclaimOrphanAsync(peer, folder, email, slotLabel, cancellationToken);
            yield return (said, resolved ? null : slotLabel);
        }
    }

    private async Task<(string Said, bool Resolved)> ParkOrphanExportAsync(Peer peer, string folder, string folderName, CancellationToken cancellationToken)
    {
        Result<RefreshTokenFingerprint, string> exported = await _pairs.ReadExportedFingerprintAsync(folder, peer.Side, cancellationToken);
        if (exported.IsFailure)
        {
            LogParkRefused(folderName, exported.Error);
            return ("an export for " + folderName + " is in the mailbox and could not be read: " + exported.Error, false);
        }

        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
        Result<Unit, string> promoted = await _pairs.PromoteFromMailboxAsync(folder, peer.Side, exported.Value, cancellationToken);
        if (promoted.IsFailure)
        {
            LogParkRefused(folderName, promoted.Error);
            return ("an export for " + folderName + " could not be parked: " + promoted.Error, false);
        }

        await _slots.ReleaseAsync(folder, cancellationToken);
        LogOrphanParked(folderName);
        return ("an export for " + folderName + " with no journal was parked back into its slot", true);
    }

    private async Task<(string Said, bool Resolved)> UnclaimOrphanAsync(Peer peer, string folder, AccountEmail email, string slotLabel, CancellationToken cancellationToken)
    {
        Result<ImportStatus, string> asked = await peer.Instance.ImportStatusAsync(email, cancellationToken);
        if (asked.IsFailure || asked.Value.Imported)
        {
            return ("a claim of " + slotLabel + " with no journal was left alone: "
                + (asked.IsFailure ? asked.Error : "that side says it is imported, so its export is what settles this"), false);
        }

        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
        await _pairs.UnclaimFromMailboxAsync(folder, peer.Side, cancellationToken);
        await _slots.ReleaseAsync(folder, cancellationToken);
        LogOrphanUnclaimed(slotLabel);
        return ("a claim of " + slotLabel + " with no journal was put back: " + asked.Value.Detail, true);
    }

    public async Task<Result<string, string>> CancelAsync(CancellationToken cancellationToken)
    {
        if (!await _handOff.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            return Result<string, string>.Failure("a hand-off is running right now; try again in a moment");
        }

        try
        {
            if (await _journal.ReadOpenAsync(cancellationToken) is not WslSwitchJournalEntry entry)
            {
                return Result<string, string>.Failure("no hand-off is in transit, so there is nothing to cancel");
            }

            if (_peers.For(entry.Side) is not Peer peer)
            {
                return Result<string, string>.Failure(
                    "no peer is configured for " + entry.Side.Value + ", so it cannot be asked whether it imported " + entry.Subject.Value);
            }

            if (entry.StepReached is not (WslSwitchStep.Claimed or WslSwitchStep.ExportVerified))
            {
                return Result<string, string>.Failure(
                    "the " + entry.Side.Value + " side has already imported " + entry.Subject.Value + "; the hand-off finishes rather than cancels");
            }

            if (entry is { IsRelease: true, LoggedOut: not null })
            {
                return Result<string, string>.Failure(
                    "the logout of " + entry.Subject.Value + " from " + entry.Side.Value + " finishes rather than cancels; it is asked again when that side answers");
            }

            Result<ImportStatus, string> asked = await peer.Instance.ImportStatusAsync(entry.Subject, cancellationToken);
            if (asked.IsFailure)
            {
                LogCancelRefused(entry.Side.Value, entry.Subject.Value, asked.Error);
                return Result<string, string>.Failure(
                    "the " + entry.Side.Value + " side is not answering (" + asked.Error
                        + "), so it has not said whether it imported " + entry.Subject.Value + "; the claim stands");
            }

            if (asked.Value.Imported)
            {
                return Result<string, string>.Failure(
                    "the " + entry.Side.Value + " side says " + entry.Subject.Value + " is imported there; the hand-off finishes rather than cancels");
            }

            if (asked.Value.JournalStep == ImportStep.Exported)
            {
                return Result<string, string>.Failure(
                    "the " + entry.Side.Value + " side still has the import of " + entry.Subject.Value + " open; it has not answered whether it imported the pair");
            }

            _ = await UnclaimAsync(peer, entry, SwitchRefusal.PeerDidNotImport, CancellationToken.None);
            LogCancelled(entry.Side.Value, entry.Subject.Value, asked.Value.Detail);
            return Result<string, string>.Success(entry.IsRelease
                ? "the hand-off of " + entry.Subject.Value + " from " + entry.Side.Value
                    + " was cancelled; that side still holds it and its slot still says so"
                : "the hand-off of " + entry.Subject.Value + " to " + entry.Side.Value + " was cancelled and its pair is back in its slot");
        }
        finally
        {
            _handOff.Release();
        }
    }

    public async Task<bool> HandOffInFlightAsync(CancellationToken cancellationToken) =>
        await _journal.ReadOpenAsync(cancellationToken) is not null;

    public async Task<WslSideState> ReadSideAsync(SideName side, CancellationToken cancellationToken) =>
        _peers.For(side) is Peer peer
            ? await ReadSideAsync(peer, cancellationToken)
            : new WslSideState(side, Online: false, null, "not configured");

    public async Task<IReadOnlyList<WslSideState>> ReadSidesAsync(CancellationToken cancellationToken)
    {
        List<WslSideState> sides = [];
        foreach (Peer peer in _peers.All)
        {
            sides.Add(await ReadSideAsync(peer, cancellationToken));
        }

        return sides;
    }

    private async Task<WslSideState> ReadSideAsync(Peer peer, CancellationToken cancellationToken)
    {
        bool canStart = peer.Host is not null;
        Result<PeerDashboard, string> dashboard = await peer.Instance.ReadDashboardAsync(cancellationToken);
        if (dashboard.IsFailure)
        {
            return new WslSideState(peer.Side, Online: false, null, "offline: " + dashboard.Error, canStart);
        }

        PeerDashboard live = await TrustFingerprintAsync(peer.Side, dashboard.Value, cancellationToken);
        if (Incompatible(live) is string mismatch)
        {
            return new WslSideState(peer.Side, Online: false, live.LiveAccount, "incompatible: " + mismatch, canStart, Version: live.Version);
        }

        string? drift = VersionDrift(live);
        string detail = live.LiveAccount is null ? "online, holding nothing" : "online";
        if (drift is not null)
        {
            detail += " (version drift: " + drift + ")";
        }

        return new WslSideState(
            peer.Side,
            Online: true,
            live.LiveAccount,
            detail,
            canStart,
            live.Tee,
            live.LoginExpiresAt,
            live.LiveLoginDead,
            drift,
            live.Version);
    }

    private async Task<PeerDashboard> TrustFingerprintAsync(SideName side, PeerDashboard remote, CancellationToken cancellationToken)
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

    private static string? Incompatible(PeerDashboard remote)
    {
        ProtocolVersion peerProtocol = remote.EffectiveProtocolVersion;
        return ProtocolVersion.Current.IsCompatibleWith(peerProtocol)
            ? null
            : "the side reports wire protocol " + peerProtocol
                + " and this leader supports " + ProtocolVersion.MinimumCompatible
                + " through " + ProtocolVersion.Current;
    }

    private static string? VersionDrift(PeerDashboard remote) =>
        string.Equals(remote.Version, AppVersion.Current, StringComparison.Ordinal)
            ? null
            : "the side reports version " + (remote.Version ?? "(none)") + " and this one is " + AppVersion.Current;

    private async Task<Result<WslSwitchJournalEntry, SwitchRefusal>> ClaimAsync(
        Peer peer,
        PeerDashboard remote,
        AccountEmail? target,
        bool quarantineForeignFamily,
        AccountEmail? expected,
        CancellationToken cancellationToken)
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
                return Refuse(SwitchRefusal.MutationInProgress);
            }

            if (_quota.InProgress)
            {
                return Refuse(SwitchRefusal.RefreshInProgress);
            }

            Result<WslSwitchJournalEntry, SwitchRefusal> planned = await PlanAsync(peer, remote, target, quarantineForeignFamily, expected, cancellationToken);
            if (planned.IsFailure)
            {
                return planned;
            }

            WslSwitchJournalEntry entry = planned.Value;

            if (entry.Incoming is not null
                && entry.IncomingFolderPath is string incomingFolder
                && entry.IncomingFingerprint is RefreshTokenFingerprint arriving)
            {
                await _slots.TakeAsync(incomingFolder, arriving, entry.StartedAt, peer.Side, CancellationToken.None);
                await _pairs.ClaimToMailboxAsync(incomingFolder, peer.Side, CancellationToken.None);
            }

            await JournalAsync(entry, CancellationToken.None);
            LogClaimed(peer.Side.Value, entry.Incoming?.Value ?? "nothing", entry.Outgoing?.Value ?? "none");
            return Result<WslSwitchJournalEntry, SwitchRefusal>.Success(entry);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private async Task<string> HeldSlotOrAccountFolderAsync(AccountEmail account, SideName side, CancellationToken cancellationToken)
    {
        string accountFolder = _profiles.FolderPathFor(account);
        return await SessionFamilyStore.FindHeldSlotForSideAsync(accountFolder, side, fingerprint: null, _slots.LocalMachine, cancellationToken)
            ?? accountFolder;
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> HandOffAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        switch (entry.StepReached)
        {
            case WslSwitchStep.Claimed:
                return await ImportAsync(peer, entry, cancellationToken);
            case WslSwitchStep.ExportVerified:
                return await ResumeAfterVerificationAsync(peer, entry, mayCommit: true, cancellationToken);
            case WslSwitchStep.Imported:
                return await ParkAsync(peer, entry, cancellationToken);
            default:
                await _journal.ClearAsync(CancellationToken.None);
                return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry));
        }
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> ImportAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        _pairs.EnsureMailbox(peer.Side);

        ImportRequest? arrival = await ArrivalRequestAsync(peer, entry, cancellationToken);
        if (arrival is null && entry.LoggedOut is not null)
        {
            return await LogOutAsync(peer, entry, cancellationToken);
        }

        if ((arrival ?? ReleaseRequest(peer, entry)) is not ImportRequest request)
        {
            LogRefused(peer.Side.Value, entry.Subject.Value, SwitchRefusal.LiveIdentityUnverified);
            return RefuseSwitch(SwitchRefusal.LiveIdentityUnverified);
        }

        Result<ImportAnswer, string> answered = await AskToImportAsync(peer, request, cancellationToken);
        if (answered.IsFailure)
        {
            LogHandOffStalled(peer.Side.Value, entry.Subject.Value, answered.Error);
            return RefuseSwitch(SwitchRefusal.SideOffline);
        }

        ImportAnswer answer = answered.Value;

        AccountEmail? answered_outgoing = answer.AlreadyImported ? answer.Result?.Outgoing : answer.Outgoing;
        if (answered_outgoing != entry.Outgoing)
        {
            LogOutgoingChanged(peer.Side.Value, entry.Outgoing?.Value ?? "none", answered_outgoing?.Value ?? "none");
            return answer.AlreadyImported
                ? RefuseSwitch(SwitchRefusal.ExportNotVerified)
                : await AbortAndUnclaimAsync(peer, entry, CancellationToken.None);
        }

        if (answer.AlreadyImported && answer.Result is ImportResult done)
        {
            return await ParkAsync(peer, await ImportedAsync(entry, done, CancellationToken.None), CancellationToken.None);
        }

        if (answer.ExportedFingerprint is RefreshTokenFingerprint exported)
        {
            if (await ExportProblemAsync(peer, entry, exported) is string problem)
            {
                LogGateRefused(peer.Side.Value, entry.Subject.Value, problem);
                return await AbortAndUnclaimAsync(peer, entry, CancellationToken.None);
            }

            LogGatePassed(peer.Side.Value, exported.Sha256Hex[..12]);
        }

        WslSwitchJournalEntry verified = entry with
        {
            StepReached = WslSwitchStep.ExportVerified,
            OutgoingFingerprint = answer.ExportedFingerprint ?? entry.OutgoingFingerprint,
        };
        await JournalAsync(verified, CancellationToken.None);
        return await CommitAsync(peer, verified, CancellationToken.None);
    }

    private async Task<ImportRequest?> ArrivalRequestAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken) =>
        entry.IncomingFolderPath is string incomingFolder
        && entry.Incoming is AccountEmail incoming
        && entry.IncomingFingerprint is RefreshTokenFingerprint arriving
            ? new ImportRequest(
                incoming,
                peer.InPeerNamespace(_pairs.ClaimedPathFor(incomingFolder, peer.Side)),
                arriving,
                (await _profiles.ReadAccountAsync(_sessionFamilies.AccountFolderFor(incomingFolder), cancellationToken))?.Raw ?? [],
                peer.InPeerNamespace(ExportPathFor(entry, peer.Side)))
            : null;

    private ImportRequest? ReleaseRequest(Peer peer, WslSwitchJournalEntry entry) =>
        entry.OutgoingFingerprint is RefreshTokenFingerprint leaving
            ? new ImportRequest(entry.Subject, null, leaving, null, peer.InPeerNamespace(ExportPathFor(entry, peer.Side)))
            : null;

    private static async Task<Result<ImportAnswer, string>> AskToImportAsync(Peer peer, ImportRequest request, CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(ImportTimeout);
        try
        {
            return await peer.Instance.ImportAsync(request, bounded.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result<ImportAnswer, string>.Failure("the side did not answer within " + ImportTimeout.TotalSeconds + " s");
        }
    }

    private async Task<string?> ExportProblemAsync(Peer peer, WslSwitchJournalEntry entry, RefreshTokenFingerprint exported)
    {
        if (entry.OutgoingFolderPath is not string outgoingFolder)
        {
            return "the side exported a pair but named no outgoing account at plan time";
        }

        CrashInjection.CorruptIfConfigured(_options.CorruptExportBeforeGate, _pairs.ExportPathFor(outgoingFolder, peer.Side));
        // The commit destroys that side's last copy, and its fsync over 9P proves no durability, so read the export here first:
        // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/cross-os-rotation/design/design-resolution.md#92-follower-steps-two-calls-under-the-followers-gate-and-the-wsl-live-dirs-oauth_refreshlock-from-f2-on
        Result<RefreshTokenFingerprint, string> native = await _pairs.ReadExportedFingerprintAsync(outgoingFolder, peer.Side, CancellationToken.None);
        if (native.IsFailure)
        {
            return native.Error;
        }

        return native.Value == exported
            ? null
            : "the export reads " + native.Value.Sha256Hex[..12] + " natively but the side named " + exported.Sha256Hex[..12];
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> LogOutAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        Result<LogOutAnswer, string> answered = await peer.Instance.LogOutAsync(entry.Subject, cancellationToken);
        if (answered.IsFailure)
        {
            LogHandOffStalled(peer.Side.Value, entry.Subject.Value, answered.Error);
            return RefuseSwitch(SwitchRefusal.SideOffline);
        }

        if (!answered.Value.LoggedOut)
        {
            LogNotLoggedOut(peer.Side.Value, entry.Subject.Value, answered.Value.Detail);
            return await UnclaimAsync(peer, entry, SwitchRefusal.SideLoggedInAgain, CancellationToken.None);
        }

        WslSwitchJournalEntry imported = entry with { StepReached = WslSwitchStep.Imported };
        await JournalAsync(imported, CancellationToken.None);
        return await ParkAsync(peer, imported, CancellationToken.None);
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> CommitAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        Result<ImportResult, string> committed = await peer.Instance.CommitImportAsync(entry.Subject, cancellationToken);
        if (committed.IsFailure)
        {
            LogCommitFailed(peer.Side.Value, entry.Subject.Value, committed.Error);
            return await ResumeAfterVerificationAsync(peer, entry, mayCommit: false, cancellationToken);
        }

        return await ParkAsync(peer, await ImportedAsync(entry, committed.Value, CancellationToken.None), CancellationToken.None);
    }

    private async Task<WslSwitchJournalEntry> ImportedAsync(WslSwitchJournalEntry entry, ImportResult result, CancellationToken cancellationToken)
    {
        JsonObject? handedBack = result.OutgoingAccount is JsonObject block
            && OAuthAccountBlock.FromJson(block).Email == entry.Outgoing
            ? block
            : null;
        WslSwitchJournalEntry imported = entry with
        {
            StepReached = WslSwitchStep.Imported,
            OutgoingFingerprint = result.OutgoingFingerprint ?? entry.OutgoingFingerprint,
            OutgoingAccount = handedBack ?? entry.OutgoingAccount,
        };
        await JournalAsync(imported, cancellationToken);
        return imported;
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> ResumeAfterVerificationAsync(Peer peer, WslSwitchJournalEntry entry, bool mayCommit, CancellationToken cancellationToken)
    {
        Result<ImportStatus, string> asked = await peer.Instance.ImportStatusAsync(entry.Subject, cancellationToken);
        if (asked.IsFailure)
        {
            LogHandOffStalled(peer.Side.Value, entry.Subject.Value, asked.Error);
            return RefuseSwitch(SwitchRefusal.SideOffline);
        }

        ImportStatus status = asked.Value;
        if (status.Imported)
        {
            WslSwitchJournalEntry imported = entry with { StepReached = WslSwitchStep.Imported };
            await JournalAsync(imported, CancellationToken.None);
            return await ParkAsync(peer, imported, CancellationToken.None);
        }

        if (status.JournalStep == ImportStep.Exported)
        {
            return mayCommit
                ? await CommitAsync(peer, entry, cancellationToken)
                : RefuseSwitch(SwitchRefusal.SideOffline);
        }

        // Only a definite "not imported" allows this: a side that swapped holds the pair live, and its export is the only outgoing pair:
        // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/cross-os-rotation/design/design-resolution.md#93-crash-matrix
        LogNotImported(peer.Side.Value, entry.Subject.Value, status.Detail);
        return await UnclaimAsync(peer, entry, SwitchRefusal.PeerDidNotImport, CancellationToken.None);
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> AbortAndUnclaimAsync(
        Peer peer,
        WslSwitchJournalEntry entry,
        CancellationToken cancellationToken)
    {
        Result<Unit, string> aborted = await peer.Instance.AbortImportAsync(entry.Subject, cancellationToken);
        if (aborted.IsFailure)
        {
            LogAbortRefused(peer.Side.Value, entry.Subject.Value, aborted.Error);
            WslSwitchJournalEntry verified = entry with { StepReached = WslSwitchStep.ExportVerified };
            await JournalAsync(verified, cancellationToken);
            return await ResumeAfterVerificationAsync(peer, verified, mayCommit: true, cancellationToken);
        }

        return await UnclaimAsync(peer, entry, SwitchRefusal.ExportNotVerified, cancellationToken);
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> UnclaimAsync(
        Peer peer,
        WslSwitchJournalEntry entry,
        SwitchRefusal refusal,
        CancellationToken cancellationToken)
    {
        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
        if (entry.IncomingFolderPath is string incomingFolder)
        {
            await _pairs.UnclaimFromMailboxAsync(incomingFolder, peer.Side, cancellationToken);
            await _slots.ReleaseAsync(incomingFolder, cancellationToken);
        }

        await _journal.ClearAsync(cancellationToken);
        LogUnclaimed(peer.Side.Value, entry.Subject.Value);
        return RefuseSwitch(refusal);
    }

    private async Task<bool> CliLogoutStandsAsync(CancellationToken cancellationToken)
    {
        if (_cliLogout is null)
        {
            return false;
        }

        _ = await ReadLiveUnlessLoggedOutAsync(cancellationToken);
        return _cliLogout.LoggedOutAt is not null;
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

    private async Task<WindowsHold> WindowsHoldAsync(CancellationToken cancellationToken)
    {
        CredentialPair? live = await ReadLiveUnlessLoggedOutAsync(cancellationToken);
        OAuthAccountBlock? account = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        return await new WindowsHoldResolver(_profiles, _windowsOwner, _slots.LocalMachine).ResolveAsync(account, live?.Fingerprint, cancellationToken);
    }

    private string ExportPathFor(WslSwitchJournalEntry entry, SideName side) =>
        _pairs.ExportPathFor(entry.OutgoingFolderPath ?? entry.IncomingFolderPath!, side);

    private async Task JournalAsync(WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        CrashInjection.KillIfConfigured(_options.FailAfterStep, entry.StepReached, beforeJournal: true);
        await _journal.WriteAsync(entry, cancellationToken);
        CrashInjection.KillIfConfigured(_options.FailAfterStep, entry.StepReached, beforeJournal: false);
    }

    private async Task FinishJournalAsync(WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        await JournalAsync(entry with { StepReached = WslSwitchStep.Parked }, cancellationToken);
        await _journal.ClearAsync(cancellationToken);
    }

    private WslReconciliation InTransitBanner(WslSwitchJournalEntry entry, string why)
    {
        TimeSpan age = _timeProvider.GetUtcNow() - entry.StartedAt;
        string stuck = age < StuckAfter
            ? string.Empty
            : " It has been in transit for " + ((int)age.TotalHours).ToString(CultureInfo.InvariantCulture)
                + " hours: nothing clears an in-transit state by itself, so it stands until that side answers or you cancel it.";
        string direction = entry.IsRelease ? " from " : " to ";
        string holds = entry.IsRelease
            ? " it stays with that side until it answers."
            : " it stays claimed until that side answers.";
        return new WslReconciliation(
            "the hand-off of " + entry.Subject.Value + direction + entry.Side.Value + " is at " + entry.StepReached + " and " + why,
            entry.Subject.Value + " is in transit" + direction + entry.Side.Value + " (" + why + ");" + holds + stuck);
    }

    private WslSwitchOutcome Outcome(WslSwitchJournalEntry entry) =>
        new(entry.Side, entry.Incoming, entry.Outgoing, _timeProvider.GetUtcNow(), LoggedOut: entry.LoggedOut);

    private static Result<WslSwitchJournalEntry, SwitchRefusal> Refuse(SwitchRefusal refusal) =>
        Result<WslSwitchJournalEntry, SwitchRefusal>.Failure(refusal);

    private static Result<WslSwitchOutcome, SwitchRefusal> RefuseSwitch(SwitchRefusal refusal) =>
        Result<WslSwitchOutcome, SwitchRefusal>.Failure(refusal);
}
