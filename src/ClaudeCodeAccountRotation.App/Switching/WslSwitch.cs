using System.Globalization;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>
/// What a completed hand-off moved: the account now live on that side, and the
/// one parked back. <c>QuarantinedAt</c> names the file instead when the pair
/// that came back was a superseded family the store may not hold, which is the
/// escape hatch's one sanctioned outcome; <c>ParkedAs</c> is then null, because
/// nothing was parked.
/// </summary>
/// <param name="Now">
/// The account now live on that side, or null after a release, which leaves it
/// holding nothing.
/// </param>
/// <param name="LoggedOut">
/// The account the CLI on that side had logged out of, which nothing parked
/// and which now needs a login, or null.
/// </param>
internal sealed record WslSwitchOutcome(SideName Side, AccountEmail? Now, AccountEmail? ParkedAs, DateTimeOffset At, string? QuarantinedAt = null, AccountEmail? LoggedOut = null);

/// <summary>
/// What the leader's own crash table found and did at start, or on a poll.
/// <see cref="Decided"/> is
/// false when the pass did not run at all because a hand-off held the gate, or
/// stopped at a credential gate something else held, so
/// its null <see cref="Banner"/> means "no answer", not "nothing standing".
/// </summary>
internal sealed record WslReconciliation(string Outcome, string? Banner, bool Decided = true);

/// <summary>
/// One line of side state for the page: is it up, what does it hold, whether
/// this leader can start it, and the usage its own sessions last observed.
/// <para>
/// <see cref="Usage"/> is that side's rate-limits tee: between Refresh
/// clicks, which ask that side to read (design 12), it is the only new source of
/// figures for an account it holds. It is null when that side is offline or has
/// no snapshot to give.
/// </para>
/// <para>
/// <see cref="LoginExpiresAt"/> is when the login behind that side's live pair
/// runs out, and is the only source for the one number the operator plans the
/// month around: the 28-day window is fixed, a refresh does not move it, and an
/// account this side holds has no local file left to read it from. Null on the
/// same terms as the tee.
/// </para>
/// <para>
/// <see cref="LiveLoginDead"/> is that side answering that the CLI there
/// logged out: its live file holds no login, whatever account its state file
/// still names.
/// </para>
/// </summary>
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

/// <summary>
/// The leader's coordinator for a switch of the <b>other</b> side of this
/// machine: design 9.1's L1 to L4, with the leader half of design 9.3's crash
/// table.
/// <para>
/// The step that earns the class is <b>L3b, the export gate</b>. The follower
/// stops after F4 with the outgoing pair copied into the mailbox and its own
/// live pair still in place; before the leader may send the commit that
/// destroys that last local copy, it reads the exported file <b>natively</b>,
/// on the store's own volume, and requires the fingerprint the follower named.
/// A mismatch, a short read, or an absent file aborts the import, unclaims the
/// slot, and refuses the switch with nothing swapped on either side. This is
/// the only check in the design that does not go through the 9P layer whose
/// durability section 3 could not measure.
/// </para>
/// <para>
/// <c>Cancel</c> is never offered blind. Every path that unclaims does so only
/// after the follower has answered a definite "not imported", because a
/// follower that has already swapped holds the incoming pair live and the
/// outgoing pair only as the export: taking the claim back then would create a
/// second holder of one lineage and strand the other.
/// </para>
/// </summary>
internal sealed partial class WslSwitch : IDisposable
{
    /// <summary>How long the leader waits for the follower's F1 to F4. Design 9.1's L3a bound.</summary>
    public static readonly TimeSpan ImportTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// When an in-transit hand-off stops being a state that is still settling
    /// and starts being one the operator is asked to decide about. Design 9.4's
    /// last row. It changes what the banner says and nothing else: no path
    /// clears, retries differently, or gives up on a hand-off because of it.
    /// </summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromHours(24);

    /// <summary>
    /// One hand-off at a time. The mutation gate is not enough on its own: it
    /// is released across L3, deliberately, so the rest of the tool keeps
    /// working while the other side does its copies — and a dashboard poll
    /// landing in that window would otherwise run the crash table against a
    /// journal whose own switch is still using it, and re-issue L3a beside it.
    /// </summary>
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

    public WslSwitch(
        PeerRegistry peers,
        FileSystemCredentialPairStore pairs,
        ProfileFolderStore profiles,
        ClaudeStateFile stateFile,
        SharedStoreSlots slots,
        WslSwitchJournal journal,
        SwitchJournal windowsJournal,
        ILoginSessionRunner logins,
        ManagedLoginPolicyReader policyReader,
        RecoveryFiles recovery,
        QuotaState quota,
        CredentialMutationGate gate,
        SwitchOptions options,
        TimeProvider timeProvider,
        ILogger<WslSwitch> logger,
        CliLogoutMonitor? cliLogout = null)
    {
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(windowsJournal);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _peers = peers;
        _pairs = pairs;
        _profiles = profiles;
        _stateFile = stateFile;
        _slots = slots;
        _journal = journal;
        _windowsJournal = windowsJournal;
        _logins = logins;
        _policyReader = policyReader;
        _recovery = recovery;
        _quota = quota;
        _gate = gate;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _cliLogout = cliLogout;
        _sessionFamilies = new SessionFamilyStore(options.ProfilesRoot);
        _windowsOwner = new LiveOwnerRecord(options.AppDataDirectory, timeProvider, logger);
    }

    public void Dispose() => _handOff.Dispose();

    /// <summary>
    /// L1 to L4, with the gate taken for L1-L2, released across the hand-off,
    /// and taken again for L4.
    /// <para>
    /// <paramref name="quarantineForeignFamily"/> is the operator's second
    /// click, and it overrides exactly one refusal: the
    /// <see cref="SwitchRefusal.ForeignFamily"/> this side raises when the
    /// account the other side is live on has a superseded family. It grants no
    /// other permission, and it is deliberately not written into the journal —
    /// L4 decides what to do with an export from the files, so a hand-off that
    /// was started before the escape hatch ran still quarantines what it must.
    /// </para>
    /// </summary>
    public async Task<Result<WslSwitchOutcome, SwitchRefusal>> SwitchToAsync(
        SideName side,
        AccountEmail target,
        bool quarantineForeignFamily,
        CancellationToken cancellationToken)
    {
        if (!await _handOff.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            LogRefused(side.Value, target.Value, SwitchRefusal.MutationInProgress);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.MutationInProgress);
        }

        try
        {
            return await SwitchUnderHandOffAsync(side, target, quarantineForeignFamily, cancellationToken);
        }
        finally
        {
            _handOff.Release();
        }
    }

    /// <summary>
    /// The park-back: that side gives up the pair it holds and takes nothing in
    /// its place, so the account is in the store again and either side may have
    /// it. It is the same hand-off with its incoming half empty, and it runs the
    /// same L1 to L4 — the same journal, the same crash table, the same export
    /// gate with its native read-back, the same 20 s commit budget on the other
    /// side, the same park by rename.
    /// <para>
    /// Three places the direction genuinely differs, each of them because there
    /// is no incoming pair. <b>Nothing is claimed at L2</b>: the account coming
    /// back is already that side's and its slot already carries the record that
    /// says so, so the journal is the only thing L2 writes. <b>Nothing is
    /// unclaimed</b> when the hand-off is refused or cancelled: the holder
    /// record is that side's live statement and taking it away would leave a
    /// pair live over there with nothing in the store saying where it is, so a
    /// release's unwind clears the journal and no more. And the pair the gate
    /// verifies is the <i>only</i> pair this hand-off moves, where a switch
    /// moves one each way.
    /// </para>
    /// </summary>
    public async Task<Result<WslSwitchOutcome, SwitchRefusal>> ReleaseAsync(
        SideName side,
        bool quarantineForeignFamily,
        CancellationToken cancellationToken)
    {
        if (!await _handOff.WaitAsync(TimeSpan.Zero, cancellationToken))
        {
            LogReleaseRefused(side.Value, SwitchRefusal.MutationInProgress);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.MutationInProgress);
        }

        try
        {
            return await SwitchUnderHandOffAsync(side, target: null, quarantineForeignFamily, cancellationToken);
        }
        finally
        {
            _handOff.Release();
        }
    }

    /// <summary>
    /// L1's reads and the dispatch into the hand-off, for both directions. A
    /// null <paramref name="target"/> is a release: nothing arrives on that
    /// side.
    /// </summary>
    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> SwitchUnderHandOffAsync(
        SideName side,
        AccountEmail? target,
        bool quarantineForeignFamily,
        CancellationToken cancellationToken)
    {
        string named = target?.Value ?? "nothing";
        if (target is not null && await CliLogoutStandsAsync(cancellationToken))
        {
            LogRefused(side.Value, named, SwitchRefusal.CliLoggedOut);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.CliLoggedOut);
        }

        if (_peers.For(side) is not Peer peer)
        {
            LogRefused(side.Value, named, SwitchRefusal.SideOffline);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
        }

        Result<PeerDashboard, string> dashboard = await peer.Instance.ReadDashboardAsync(cancellationToken);
        if (dashboard.IsFailure)
        {
            LogSideUnreachable(side.Value, dashboard.Error);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
        }

        if (Incompatible(dashboard.Value) is string mismatch)
        {
            LogIncompatible(side.Value, mismatch);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
        }

        Result<WslSwitchJournalEntry, SwitchRefusal> claimed = await ClaimAsync(peer, dashboard.Value, target, quarantineForeignFamily, cancellationToken);
        if (claimed.IsFailure)
        {
            LogRefused(side.Value, named, claimed.Error);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(claimed.Error);
        }

        return await HandOffAsync(peer, claimed.Value, cancellationToken);
    }

    /// <summary>
    /// The leader's own crash table, design 9.3's second half. Run at start and
    /// on every dashboard read, so a hand-off whose follower died while this
    /// process stayed up is finished by the next poll rather than by a restart.
    /// </summary>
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

    /// <summary>Why a refusal left the hand-off standing, in the words the banner needs.</summary>
    private static string Stalled(SwitchRefusal refusal, WslSwitchJournalEntry entry) => refusal switch
    {
        SwitchRefusal.SideOffline => "the side stopped answering mid-hand-off",
        SwitchRefusal.ExportNotVerified =>
            "that side has already imported it and exported a pair for an account other than " + (entry.Outgoing?.Value ?? "none")
                + ", so nothing here can name a slot for it; the exported pair is in the mailbox and no code path will park it",
        SwitchRefusal.LiveIdentityUnverified => "the pair that came back could not be put anywhere; it is in the mailbox",
        _ => "the hand-off was refused with " + refusal,
    };

    /// <summary>
    /// Design 9.3's last leader row: <b>no journal, but a file under the
    /// mailbox</b>. It is reached when the process died between the claim's
    /// rename and its own journal write, and it is the one crash point where a
    /// pair sits in a mailbox with nothing at all pointing at it — so the rule
    /// is read off the file's own name, which is the slot it came from.
    /// <para>
    /// A <i>claim</i> is treated as the <c>Claimed</c> row: the side is asked,
    /// and only a definite "not imported" puts it back. A journal write is
    /// what precedes L3a, so a claim with no journal has almost certainly
    /// never been offered to anyone — but "almost certainly" is not what a
    /// credential is put back on, and the side answers for itself.
    /// </para>
    /// <para>
    /// An <i>export</i> is treated as the <c>Imported</c> row: the other side
    /// has already swapped, so this pair exists here and nowhere else, and L4
    /// parks it by its own fingerprint. There is no journal fingerprint left
    /// to compare it against, which is why the rename's refusal to overwrite
    /// an occupied slot is the check that matters here.
    /// </para>
    /// </summary>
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
                acted.Add(said);
                if (!resolved)
                {
                    standing.Add(slotLabel);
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

    /// <summary>
    /// The operator's <c>Cancel</c> on a hand-off that is standing: takes the
    /// claim back so the account is usable again.
    /// <para>
    /// It is never blind, and this is the whole of its safety. A claim is taken
    /// back only after that side has answered a definite "not imported" about
    /// this very account, decided from its files rather than from its journal
    /// being clear. Every other answer refuses and changes nothing: a side that
    /// does not answer at all, a side that says it has imported the pair, a side
    /// still holding the two-call import open, and a hand-off already past the
    /// commit, which finishes rather than cancels. A cancel granted on silence
    /// would take back a slot whose pair is live on the other side and strand
    /// the outgoing account's export.
    /// </para>
    /// </summary>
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

    /// <summary>Whether a hand-off's journal is open, so the crash table may still finish it.</summary>
    public async Task<bool> HandOffInFlightAsync(CancellationToken cancellationToken) =>
        await _journal.ReadOpenAsync(cancellationToken) is not null;

    /// <summary>The one line of side state the page shows. A side that does not answer is offline, not an error.</summary>
    public async Task<WslSideState> ReadSideAsync(SideName side, CancellationToken cancellationToken) =>
        _peers.For(side) is Peer peer
            ? await ReadSideAsync(peer, cancellationToken)
            : new WslSideState(side, Online: false, null, "not configured");

    /// <summary>
    /// Every configured side, in one pass: what the page's side lines and its
    /// per-card chips are both built from. Empty when <c>peers[]</c> is, which
    /// is the lane's rollback.
    /// </summary>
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
        if (dashboard.IsSuccess)
        {
            dashboard = Result<PeerDashboard, string>.Success(await TrustFingerprintAsync(peer.Side, dashboard.Value, cancellationToken));
        }

        return dashboard.Match(
            live =>
            {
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
            },
            reason => new WslSideState(peer.Side, Online: false, null, "offline: " + reason, canStart));
    }

    /// <summary>
    /// The other side's dashboard with its live account taken from its pair
    /// rather than from its state file, where the two disagree. A Claude Code
    /// session running on that side since before a hand-off writes its older
    /// identity back over the one the import put there, so the name the side
    /// reports can be stale while its pair is exactly the one this store handed
    /// it. A slot whose holder record names that side and that pair's
    /// fingerprint, and which holds no pair of its own, is the account that is
    /// really live there: the name and the block are taken from that slot.
    /// A rotated pair matches no record and the side's own word stands.
    /// </summary>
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

    /// <summary>Why this leader will not hand a pair to that follower, or null when it will.</summary>
    private static string? Incompatible(PeerDashboard remote)
    {
        ProtocolVersion peerProtocol = remote.EffectiveProtocolVersion;
        return ProtocolVersion.Current.IsCompatibleWith(peerProtocol)
            ? null
            : "the side reports wire protocol " + peerProtocol
                + " and this leader supports " + ProtocolVersion.MinimumCompatible
                + " through " + ProtocolVersion.Current;
    }

    /// <summary>
    /// Non-blocking application version mismatch when the wire protocol is
    /// compatible: switching keeps working while the status view surfaces the
    /// release drift.
    /// </summary>
    private static string? VersionDrift(PeerDashboard remote) =>
        string.Equals(remote.Version, Hosting.AppComposition.Version, StringComparison.Ordinal)
            ? null
            : "the side reports version " + (remote.Version ?? "(none)") + " and this one is " + Hosting.AppComposition.Version;

    /// <summary>L1's guards and L2's claim, both under the leader's mutation gate.</summary>
    private async Task<Result<WslSwitchJournalEntry, SwitchRefusal>> ClaimAsync(
        Peer peer,
        PeerDashboard remote,
        AccountEmail? target,
        bool quarantineForeignFamily,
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

            Result<WslSwitchJournalEntry, SwitchRefusal> planned = await PlanAsync(peer, remote, target, quarantineForeignFamily, cancellationToken);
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

    /// <summary>
    /// L1. The Core planner is not reused: it decides a switch of <i>this</i>
    /// side's live directory, and every one of its live-pair comparisons would
    /// be against the wrong operating system. What is shared is the vocabulary
    /// — the same <see cref="SwitchRefusal"/> values mean the same things — so
    /// the page needs no second set of sentences.
    /// </summary>
    private async Task<Result<WslSwitchJournalEntry, SwitchRefusal>> PlanAsync(
        Peer peer,
        PeerDashboard remote,
        AccountEmail? target,
        bool quarantineForeignFamily,
        CancellationToken cancellationToken)
    {
        if (!_slots.Enabled)
        {
            return Refuse(SwitchRefusal.SideOffline);
        }

        remote = await TrustFingerprintAsync(peer.Side, remote, cancellationToken);
        if (target is null && remote.LiveAccount is null)
        {
            return Refuse(SwitchRefusal.NothingToRelease);
        }

        if (target is not null && remote.LiveAccount == target)
        {
            return Refuse(SwitchRefusal.AlreadyOnTarget);
        }

        if (await _journal.ReadOpenAsync(cancellationToken) is not null
            || await _windowsJournal.ReadOpenAsync(cancellationToken) is not null)
        {
            return Refuse(SwitchRefusal.LiveIdentityUnverified);
        }

        ManagedLoginPolicy policy = await _policyReader.ReadAsync(cancellationToken);
        if (policy.Unreadable)
        {
            return Refuse(SwitchRefusal.ManagedPolicyUnreadable);
        }

        if (policy.BlocksSwitching)
        {
            return Refuse(SwitchRefusal.SwitchingBlockedByManagedPolicy);
        }

        WindowsHold hold = await WindowsHoldAsync(cancellationToken);

        string? incomingSlotPath = null;
        CredentialPair? pair = null;
        if (target is AccountEmail arriving)
        {
            IReadOnlyList<ParkedProfile> profiles = await _profiles.ListAsync(cancellationToken);
            if (profiles.FirstOrDefault(profile => profile.Email == arriving) is not ParkedProfile found)
            {
                return Refuse(SwitchRefusal.TargetHasNoCredentials);
            }

            IReadOnlyList<SessionFamilySlotDetail> families = await SessionFamilyStore.ReadSlotsAsync(
                arriving, found.FolderPath, hold, _slots, cancellationToken);
            SessionFamilySelector.SelectionContext selectionContext = new(_pairs, _recovery, _logins, _quota, _timeProvider.GetUtcNow());
            SessionFamilySlotDetail? selected = await SessionFamilySelector.PickParkedAsync(
                arriving, families, selectionContext, cancellationToken);

            if (selected is null)
            {
                MultiSessionAssignmentDecision decision = MultiSessionPolicy.EvaluateAssignment(
                    [.. families.Select(static slot => slot.ToCoreSlot())],
                    peer.Side);
                return decision.Kind switch
                {
                    MultiSessionAssignmentKind.BlockedInTransit => Refuse(SwitchRefusal.SlotInTransit),
                    MultiSessionAssignmentKind.NeedsAdditionalSession => Refuse(SwitchRefusal.NoFreeSessionFamily),
                    MultiSessionAssignmentKind.AlreadyActiveOnTarget => Refuse(SwitchRefusal.AlreadyOnTarget),
                    _ => Refuse(SwitchRefusal.TargetHasNoCredentials),
                };
            }

            incomingSlotPath = selected.SlotPath;

            if (found.Account is not OAuthAccountBlock incomingAccount || incomingAccount.Email is null)
            {
                return Refuse(SwitchRefusal.TargetHasNoAccountBlock);
            }

            if (_recovery.HasRecoveryFor(incomingSlotPath))
            {
                return Refuse(SwitchRefusal.TargetStrandedInRecovery);
            }

            if (_logins.IsRunningAgainst(incomingSlotPath))
            {
                return Refuse(SwitchRefusal.LoginInProgress);
            }

            pair = await _pairs.ReadParkedAsync(incomingSlotPath, cancellationToken);
            if (pair is null)
            {
                return Refuse(SwitchRefusal.TargetHasNoCredentials);
            }

            if ((pair.LoginExpiresAt is DateTimeOffset expiry && expiry <= _timeProvider.GetUtcNow())
                || _quota.IsLoginDead(arriving, pair.Fingerprint, _timeProvider.GetUtcNow()))
            {
                return Refuse(SwitchRefusal.TargetLoginExpired);
            }
        }

        AccountEmail? loggedOut = remote.LiveLoginDead && remote.LiveFingerprint is null ? remote.LiveAccount : null;
        if (loggedOut is AccountEmail gone)
        {
            string goneAccountFolder = _profiles.FolderPathFor(gone);
            string goneSlot = await SessionFamilyStore.FindHeldSlotForSideAsync(goneAccountFolder, peer.Side, fingerprint: null, cancellationToken, _slots.LocalMachine)
                ?? goneAccountFolder;
            if (_slots.HasTransitFile(goneSlot))
            {
                return Refuse(SwitchRefusal.SlotInTransit);
            }
        }

        string? outgoingFolder = null;
        if (loggedOut is null && remote.LiveAccount is AccountEmail outgoing)
        {
            string outgoingAccountFolder = _profiles.FolderPathFor(outgoing);
            outgoingFolder = await SessionFamilyStore.FindHeldOrSupersededSlotForSideAsync(outgoingAccountFolder, peer.Side, remote.LiveFingerprint, cancellationToken, _slots.LocalMachine)
                ?? outgoingAccountFolder;
            bool outgoingSlotHoldsPair = File.Exists(Path.Combine(outgoingFolder, FileSystemCredentialPairStore.FileName));

            bool foreign = await ForeignFamilyAsync(outgoing, outgoingFolder, outgoingSlotHoldsPair, hold, peer.Side, cancellationToken);
            if (foreign && !quarantineForeignFamily)
            {
                return Refuse(SwitchRefusal.ForeignFamily);
            }

            CredentialPair? deadParked = null;
            if (outgoingSlotHoldsPair && !foreign)
            {
                deadParked = await DeadParkedPairAsync(outgoing, outgoingFolder, remote.LiveFingerprint, cancellationToken);
                if (deadParked is null)
                {
                    LogSideLiveAccountAmbiguous(peer.Side.Value, outgoing.Value, remote.LiveFingerprint?.Sha256Hex[..12] ?? "none");
                    return Refuse(SwitchRefusal.SideLiveAccountAmbiguous);
                }
            }

            if (_slots.HasTransitFile(outgoingFolder))
            {
                return Refuse(SwitchRefusal.SlotInTransit);
            }

            if (remote.LiveFingerprint is null)
            {
                return Refuse(SwitchRefusal.LiveIdentityUnverified);
            }

            if (deadParked is not null && !await SetAsideDeadLoginAsync(peer.Side, outgoing, outgoingFolder, deadParked.Fingerprint))
            {
                return Refuse(SwitchRefusal.SideLiveAccountAmbiguous);
            }
        }

        return Result<WslSwitchJournalEntry, SwitchRefusal>.Success(new WslSwitchJournalEntry(
            peer.Side,
            target,
            pair?.Fingerprint,
            incomingSlotPath,
            loggedOut is null ? remote.LiveAccount : null,
            remote.LiveFingerprint,
            outgoingFolder,
            WslSwitchStep.Claimed,
            _timeProvider.GetUtcNow(),
            loggedOut is null ? remote.LiveAccountBlock : null,
            loggedOut));
    }

    /// <summary>
    /// L3a to L4, entered at whatever step the journal names. One method for
    /// the first run and for every resumption, so the crash table and the happy
    /// path cannot drift apart.
    /// </summary>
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

    /// <summary>L3a, then the gate of L3b, then L3c.</summary>
    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> ImportAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        _pairs.EnsureMailbox(peer.Side);

        ImportRequest request;
        if (entry.IncomingFolderPath is string incomingFolder
            && entry.Incoming is AccountEmail incoming
            && entry.IncomingFingerprint is RefreshTokenFingerprint arriving)
        {
            request = new ImportRequest(
                incoming,
                peer.InPeerNamespace(_pairs.ClaimedPathFor(incomingFolder, peer.Side)),
                arriving,
                (await _profiles.ReadAccountAsync(_sessionFamilies.AccountFolderFor(incomingFolder), cancellationToken))?.Raw ?? [],
                peer.InPeerNamespace(ExportPathFor(entry, peer.Side)));
        }
        else if (entry.LoggedOut is not null)
        {
            return await LogOutAsync(peer, entry, cancellationToken);
        }
        else if (entry.OutgoingFingerprint is RefreshTokenFingerprint leaving)
        {
            request = new ImportRequest(entry.Subject, null, leaving, null, peer.InPeerNamespace(ExportPathFor(entry, peer.Side)));
        }
        else
        {
            LogRefused(peer.Side.Value, entry.Subject.Value, SwitchRefusal.LiveIdentityUnverified);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LiveIdentityUnverified);
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(ImportTimeout);
        Result<ImportAnswer, string> answered;
        try
        {
            answered = await peer.Instance.ImportAsync(request, bounded.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            answered = Result<ImportAnswer, string>.Failure("the side did not answer within " + ImportTimeout.TotalSeconds + " s");
        }

        if (answered.IsFailure)
        {
            LogHandOffStalled(peer.Side.Value, entry.Subject.Value, answered.Error);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
        }

        ImportAnswer answer = answered.Value;

        AccountEmail? answered_outgoing = answer.AlreadyImported ? answer.Result?.Outgoing : answer.Outgoing;
        if (answered_outgoing != entry.Outgoing)
        {
            LogOutgoingChanged(peer.Side.Value, entry.Outgoing?.Value ?? "none", answered_outgoing?.Value ?? "none");
            return answer.AlreadyImported
                ? Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.ExportNotVerified)
                : await AbortAndUnclaimAsync(peer, entry, SwitchRefusal.ExportNotVerified, CancellationToken.None);
        }

        if (answer.AlreadyImported && answer.Result is ImportResult done)
        {
            return await ParkAsync(peer, await ImportedAsync(entry, done, CancellationToken.None), CancellationToken.None);
        }

        if (answer.ExportedFingerprint is RefreshTokenFingerprint exported)
        {
            if (entry.OutgoingFolderPath is not string outgoingFolder)
            {
                LogGateRefused(peer.Side.Value, entry.Subject.Value, "the side exported a pair but named no outgoing account at plan time");
                return await AbortAndUnclaimAsync(peer, entry, SwitchRefusal.ExportNotVerified, CancellationToken.None);
            }

            CrashInjection.CorruptIfConfigured(_options.CorruptExportBeforeGate, _pairs.ExportPathFor(outgoingFolder, peer.Side));
            Result<RefreshTokenFingerprint, string> native = await _pairs.ReadExportedFingerprintAsync(outgoingFolder, peer.Side, CancellationToken.None);
            if (native.IsFailure || native.Value != exported)
            {
                LogGateRefused(
                    peer.Side.Value,
                    entry.Subject.Value,
                    native.IsFailure ? native.Error : "the export reads " + native.Value.Sha256Hex[..12] + " natively but the side named " + exported.Sha256Hex[..12]);
                return await AbortAndUnclaimAsync(peer, entry, SwitchRefusal.ExportNotVerified, CancellationToken.None);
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

    /// <summary>
    /// L3 for a release of a dead login: that side removes the logged-out file
    /// and forgets the account, then L4 drops the holder record.
    /// <para>
    /// Only a definite "not logged out" unwinds: a live pair is here again, or
    /// a file that is neither a pair nor a logout. It leaves the holder record
    /// alone, because that side may be using the account again. A
    /// failure is not an answer: the journal stays at <c>Claimed</c> and the
    /// next poll asks again, which that side answers the same way from any
    /// partial state. Clearing it on silence would leave a record naming a side
    /// that holds nothing, which no later hand-off could clear.
    /// </para>
    /// </summary>
    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> LogOutAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        Result<LogOutAnswer, string> answered = await peer.Instance.LogOutAsync(entry.Subject, cancellationToken);
        if (answered.IsFailure)
        {
            LogHandOffStalled(peer.Side.Value, entry.Subject.Value, answered.Error);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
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

    /// <summary>L3c: the commit the gate has earned, and the park that follows it.</summary>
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

    /// <summary>
    /// The <c>Imported</c> journal write, carrying what the commit's answer
    /// taught the leader: which pair left the other side and the account block
    /// that has to go into its <c>profile.json</c>. Written before the park so
    /// a crash in between leaves the park doable from the journal alone.
    /// </summary>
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

    /// <summary>
    /// Design 9.3's three <c>ExportVerified</c> rows, collapsed into the one
    /// question that separates them: what does the follower say about <i>this
    /// account's</i> import, decided from its files?
    /// <para>
    /// A cleared follower journal is never read as "nothing happened". That is
    /// the leader-crashed-after-the-commit case, and unclaiming on it would
    /// take back a slot whose pair is already live on the other side and
    /// strand the outgoing account's export.
    /// </para>
    /// </summary>
    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> ResumeAfterVerificationAsync(Peer peer, WslSwitchJournalEntry entry, bool mayCommit, CancellationToken cancellationToken)
    {
        Result<ImportStatus, string> asked = await peer.Instance.ImportStatusAsync(entry.Subject, cancellationToken);
        if (asked.IsFailure)
        {
            LogHandOffStalled(peer.Side.Value, entry.Subject.Value, asked.Error);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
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
                : Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.SideOffline);
        }

        LogNotImported(peer.Side.Value, entry.Subject.Value, status.Detail);
        return await UnclaimAsync(peer, entry, SwitchRefusal.PeerDidNotImport, CancellationToken.None);
    }

    /// <summary>L4, under the gate: the export becomes the outgoing account's parked pair.</summary>
    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> ParkAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);

        if (entry.Outgoing is AccountEmail outgoing && entry.OutgoingFolderPath is string folder && entry.OutgoingFingerprint is RefreshTokenFingerprint fingerprint)
        {
            await _profiles.EnsureFolderAsync(outgoing, cancellationToken);

            bool slotHoldsPair = File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName));

            string quarantined = QuarantinePathFor(folder, fingerprint);
            if (!File.Exists(_pairs.ExportPathFor(folder, peer.Side)) && File.Exists(quarantined))
            {
                await _slots.ClearSupersededAsync(folder, cancellationToken);
                await JournalAsync(entry with { StepReached = WslSwitchStep.Parked }, cancellationToken);
                await _journal.ClearAsync(cancellationToken);
                LogQuarantineAlreadyDone(outgoing.Value, quarantined);
                return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry) with { ParkedAs = null, QuarantinedAt = quarantined });
            }

            if (await ForeignFamilyAsync(outgoing, folder, slotHoldsPair, await WindowsHoldAsync(cancellationToken), peer.Side, cancellationToken))
            {
                return await QuarantineForeignFamilyAsync(peer, entry, outgoing, folder, quarantined, cancellationToken);
            }

            if (entry.OutgoingAccount is not null)
            {
                await _profiles.WriteProfileAsync(_sessionFamilies.AccountFolderFor(folder), OAuthAccountBlock.FromJson(entry.OutgoingAccount), cancellationToken);
            }

            if (await _pairs.ReadParkedAsync(folder, cancellationToken) is CredentialPair parked && parked.Fingerprint == fingerprint)
            {
                LogParkAlreadyDone(outgoing.Value);
            }
            else
            {
                Result<Unit, string> promoted = await _pairs.PromoteFromMailboxAsync(folder, peer.Side, fingerprint, cancellationToken);
                if (promoted.IsFailure)
                {
                    LogParkRefused(outgoing.Value, promoted.Error);
                    return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LiveIdentityUnverified);
                }
            }

            await _slots.ReleaseAsync(folder, cancellationToken);
        }

        if (entry.LoggedOut is AccountEmail loggedOut)
        {
            string loggedOutAccountFolder = _profiles.FolderPathFor(loggedOut);
            string loggedOutFolder = await SessionFamilyStore.FindHeldSlotForSideAsync(loggedOutAccountFolder, entry.Side, fingerprint: null, cancellationToken, _slots.LocalMachine)
                ?? loggedOutAccountFolder;
            if (_slots.IsLocalSideHolder(await HolderRecordFile.ReadAsync(loggedOutFolder, cancellationToken), entry.Side))
            {
                await _slots.ReleaseAsync(loggedOutFolder, cancellationToken);
            }
        }

        await JournalAsync(entry with { StepReached = WslSwitchStep.Parked }, cancellationToken);
        await _journal.ClearAsync(cancellationToken);
        LogSwitched(peer.Side.Value, entry.Subject.Value, entry.Outgoing?.Value ?? "none");
        return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry));
    }

    /// <summary>
    /// L4 for a family the store may not take back: the export is moved out of
    /// the mailbox into <c>quarantine/superseded/</c>, where it is neither
    /// promoted nor deleted, and the superseded record that sanctioned it goes.
    /// The switch itself completes — the incoming pair is live on that side and
    /// nothing is served by refusing it afterwards — and the banner names the
    /// file the operator has to decide about.
    /// <para>
    /// Three things this deliberately does not do. It does not release the
    /// slot's holder record, which may be this side's own statement that it
    /// holds the fresh family live. It does not write the outgoing account's
    /// block over <c>profile.json</c>, which the fresh login wrote and which
    /// describes the family that is actually in the slot. And it does not leave
    /// the export in the mailbox, which would leave the account reading
    /// <c>in-transit</c> for ever.
    /// </para>
    /// </summary>
    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> QuarantineForeignFamilyAsync(
        Peer peer,
        WslSwitchJournalEntry entry,
        AccountEmail outgoing,
        string folder,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        Result<string, string> quarantined = await _pairs.MoveExportToQuarantineAsync(
            folder,
            peer.Side,
            Path.GetDirectoryName(destinationPath)!,
            cancellationToken);
        if (quarantined.IsFailure)
        {
            LogParkRefused(outgoing.Value, quarantined.Error);
            return Result<WslSwitchOutcome, SwitchRefusal>.Failure(SwitchRefusal.LiveIdentityUnverified);
        }

        await _slots.ClearSupersededAsync(folder, cancellationToken);
        await JournalAsync(entry with { StepReached = WslSwitchStep.Parked }, cancellationToken);
        await _journal.ClearAsync(cancellationToken);
        LogFamilyQuarantined(peer.Side.Value, outgoing.Value, quarantined.Value);
        return Result<WslSwitchOutcome, SwitchRefusal>.Success(Outcome(entry) with { ParkedAs = null, QuarantinedAt = quarantined.Value });
    }

    /// <summary>The gate's refusal: unwind the follower's import first, then take the claim back.</summary>
    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> AbortAndUnclaimAsync(
        Peer peer,
        WslSwitchJournalEntry entry,
        SwitchRefusal refusal,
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

        return await UnclaimAsync(peer, entry, refusal, cancellationToken);
    }

    /// <summary>
    /// L2 reversed: the pair goes back into its slot and the record goes with
    /// it.
    /// <para>
    /// A release claimed nothing, so there is nothing to put back and the
    /// journal is all that goes. Its holder record must <b>stay</b>: it is the
    /// store's statement that the other side is live on that account, which is
    /// still true of a release that did not happen, and dropping it would leave
    /// a pair live over there with nothing here saying where it is — the card
    /// would read <c>needs login</c> for an account whose only family is on the
    /// other side.
    /// </para>
    /// </summary>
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
        return Result<WslSwitchOutcome, SwitchRefusal>.Failure(refusal);
    }

    /// <summary>
    /// The pair parked in the outgoing account's slot when the token endpoint
    /// has refused its refresh token outright (<c>invalid_grant</c> or a 401,
    /// never a run of unexplained 400s, which may be the endpoint's own fault)
    /// and it is not the pair that side reports,
    /// or null when it is alive, unknown, unreadable, the side's own lineage, or
    /// a login is writing the folder.
    /// </summary>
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

        CredentialPair? parked;
        try
        {
            parked = await _pairs.ReadParkedAsync(folder, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return parked is not null && parked.Fingerprint != sideFingerprint && _quota.IsLoginRejected(outgoing, parked.Fingerprint)
            ? parked
            : null;
    }

    /// <summary>
    /// Moves a dead parked pair into the superseded quarantine, named after the
    /// slot and the lineage with a suffix that says why, where the page names it
    /// and nothing uses it. False when the quarantine could not take it, and
    /// nothing has moved then.
    /// </summary>
    private async Task<bool> SetAsideDeadLoginAsync(
        SideName side,
        AccountEmail outgoing,
        string folder,
        RefreshTokenFingerprint fingerprint)
    {
        string lineage = fingerprint.Sha256Hex[..12];
        string destination = Path.Combine(
            _options.SupersededQuarantineDirectory,
            SessionFamilyStore.SlotKey(_options.ProfilesRoot, folder) + "-" + lineage + DeadLoginSuffix);
        try
        {
            await _pairs.MoveParkedToQuarantineAsync(folder, destination, CancellationToken.None);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            LogDeadLoginNotSetAside(side.Value, outgoing.Value, lineage, exception.Message);
            return false;
        }

        LogDeadLoginSetAside(side.Value, outgoing.Value, lineage, destination);
        return true;
    }

    /// <summary>
    /// The suffix on a quarantine directory holding a pair whose login the
    /// token endpoint refused, so the page can say it is dead rather than a
    /// second family.
    /// </summary>
    internal const string DeadLoginSuffix = "-login-rejected";

    /// <summary>
    /// Where a superseded family of this account ends up, named after the slot
    /// and the lineage rather than the moment. Deterministic on purpose: it is
    /// what lets a crash between the move and the journal write be seen
    /// on the next pass instead of leaving the hand-off open for ever, and it
    /// says which family it is rather than only when it arrived.
    /// <para>
    /// Two different families of one account get two directories. The same
    /// family arriving twice gets one, and the second move is refused by the
    /// store's own rename — which is right: an export and a quarantined file
    /// holding one refresh token is the duplicate nothing here may create.
    /// </para>
    /// </summary>
    private string QuarantinePathFor(string folder, RefreshTokenFingerprint fingerprint) => Path.Combine(
        _options.SupersededQuarantineDirectory,
        SessionFamilyStore.SlotKey(_options.ProfilesRoot, folder) + "-" + fingerprint.Sha256Hex[..12],
        FileSystemCredentialPairStore.FileName);

    /// <summary>
    /// Whether <paramref name="side"/> holds a second token family for this
    /// account: the slot carries a superseded record naming that side, and the
    /// files still bear it out. The single derivation, used by L1 to refuse and
    /// by L4 to decide where the export goes, so the refusal and the quarantine
    /// can never disagree about what is foreign. A login on the side's own CLI
    /// reaches it through the same record, which the refresh writes when that
    /// side releases an account it was handed.
    /// </summary>
    private async Task<bool> ForeignFamilyAsync(
        AccountEmail account,
        string folderPath,
        bool slotHoldsPair,
        WindowsHold hold,
        SideName side,
        CancellationToken cancellationToken) =>
        await _slots.ReadSupersededAsync(account, folderPath, slotHoldsPair, hold, cancellationToken)
            is { Stale: false } superseded && _slots.IsLocalSideHolder(superseded.Record, side);

    /// <summary>
    /// Whether a recorded CLI logout still stands, after one live read so a
    /// pair that has come back clears it first. A file that lacks tokens and
    /// was never a pair still throws: that is not a logout.
    /// </summary>
    private async Task<bool> CliLogoutStandsAsync(CancellationToken cancellationToken)
    {
        if (_cliLogout is null)
        {
            return false;
        }

        try
        {
            _ = await _pairs.ReadLiveAsync(cancellationToken);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception) && _cliLogout.LoggedOutAt is not null)
        {
            _ = exception;
        }

        return _cliLogout.LoggedOutAt is not null;
    }

    private async Task<WindowsHold> WindowsHoldAsync(CancellationToken cancellationToken)
    {
        CredentialPair? live;
        try
        {
            live = await _pairs.ReadLiveAsync(cancellationToken);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception) && _cliLogout?.LoggedOutAt is not null)
        {
            live = null;
        }

        OAuthAccountBlock? account = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        return await WindowsHoldResolver.ResolveAsync(account, live?.Fingerprint, _profiles, _windowsOwner, cancellationToken, _slots.LocalMachine);
    }

    private string ExportPathFor(WslSwitchJournalEntry entry, SideName side) =>
        entry.OutgoingFolderPath is string folder
            ? _pairs.ExportPathFor(folder, side)
            : _pairs.ExportPathFor(entry.IncomingFolderPath!, side);

    /// <summary>
    /// One journal write with the crash hook on both sides of it. The
    /// before-journal timing is the one that matters: it leaves the step's disk
    /// effect done and the journal one step behind, which is the torn state
    /// every row of the crash table has to be decided by the files for.
    /// </summary>
    private async Task JournalAsync(WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        CrashInjection.KillIfConfigured(_options.FailAfterStep, entry.StepReached, beforeJournal: true);
        await _journal.WriteAsync(entry, cancellationToken);
        CrashInjection.KillIfConfigured(_options.FailAfterStep, entry.StepReached, beforeJournal: false);
    }

    /// <summary>
    /// The line the page carries for a hand-off nothing could finish, and
    /// design 9.4's last row: past <see cref="StuckAfter"/> it says how long,
    /// because a state that has stood for a day is one the operator is being
    /// asked to decide about rather than one that is still settling. Nothing
    /// clears it on a timer; a later poll that resolves the hand-off writes
    /// null over it, and until then it stands.
    /// </summary>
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side names {Named} as live, but its pair {Fingerprint} is the one this store handed it for {Holder}, which is taken as live there")]
    private partial void LogSideNameStale(string side, string named, string holder, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side names {Named} as live, but that account's slot here still holds a parked pair and the side's pair {Fingerprint} matches no holder record; nothing can say which account would leave")]
    private partial void LogSideLiveAccountAmbiguous(string side, string named, string fingerprint);

    [LoggerMessage(Level = LogLevel.Information, Message = "claimed {Incoming} for {Side}; {Outgoing} is expected back")]
    private partial void LogClaimed(string side, string incoming, string outgoing);

    [LoggerMessage(Level = LogLevel.Information, Message = "the export gate passed: the exported pair reads {Fingerprint} natively on this volume ({Side})")]
    private partial void LogGatePassed(string side, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the export gate refused the switch of {Incoming} to {Side}: {Reason}; nothing was swapped")]
    private partial void LogGateRefused(string side, string incoming, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "switched {Side} to {Incoming}; {Outgoing} parked back into the store")]
    private partial void LogSwitched(string side, string incoming, string outgoing);

    [LoggerMessage(Level = LogLevel.Information, Message = "the claim of {Incoming} for {Side} was taken back; the slot holds its pair again")]
    private partial void LogUnclaimed(string side, string incoming);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the hand-off of {Incoming} to {Side} is waiting: {Reason}; the claim stands until that side answers")]
    private partial void LogHandOffStalled(string side, string incoming, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the commit of {Incoming} to {Side} did not answer ({Reason}); asking what happened rather than unclaiming")]
    private partial void LogCommitFailed(string side, string incoming, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Side} reports {Incoming} not imported: {Detail}")]
    private partial void LogNotImported(string side, string incoming, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Side} did not log out {Account}: {Detail}; its holder record stays")]
    private partial void LogNotLoggedOut(string side, string account, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} refused the abort of {Incoming} ({Reason}); the swap may have run, so nothing is unclaimed")]
    private partial void LogAbortRefused(string side, string incoming, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "the slot for {Outgoing} already holds the pair this hand-off was parking; only the journal was left to finish")]
    private partial void LogParkAlreadyDone(string outgoing);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the export for {Outgoing} could not be parked: {Reason}; it stays in the mailbox")]
    private partial void LogParkRefused(string outgoing, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side is not answering: {Reason}")]
    private partial void LogSideUnreachable(string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side is incompatible and was sent no import: {Reason}")]
    private partial void LogIncompatible(string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side exported {Answered} where this hand-off planned to park {Planned}; the switch is refused rather than parking one account's pair in another's slot")]
    private partial void LogOutgoingChanged(string side, string planned, string answered);

    [LoggerMessage(Level = LogLevel.Information, Message = "an export for {Account} was in the mailbox with no journal; it is parked back in its slot")]
    private partial void LogOrphanParked(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "a claim of {Account} was in the mailbox with no journal and that side says it never imported it; it is back in its slot")]
    private partial void LogOrphanUnclaimed(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "switch of {Side} to {Target} refused: {Refusal}")]
    private partial void LogRefused(string side, string target, SwitchRefusal refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "release of the {Side} side refused: {Refusal}")]
    private partial void LogReleaseRefused(string side, SwitchRefusal refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "a superseded family of {Outgoing} came back from {Side} and was quarantined at {Destination}; it is never promoted and never deleted")]
    private partial void LogFamilyQuarantined(string side, string outgoing, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on {Outgoing} with a pair this store never handed out, and the pair parked here ({Lineage}) is a login the token endpoint refused; it was quarantined at {Destination} and the pair on {Side} is parked in its place")]
    private partial void LogDeadLoginSetAside(string side, string outgoing, string lineage, string destination);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on {Outgoing} and the dead login parked here ({Lineage}) could not be quarantined: {Reason}")]
    private partial void LogDeadLoginNotSetAside(string side, string outgoing, string lineage, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "the superseded family of {Outgoing} is already quarantined at {Destination}; only the journal was left to finish")]
    private partial void LogQuarantineAlreadyDone(string outgoing, string destination);

    [LoggerMessage(Level = LogLevel.Information, Message = "the hand-off of {Incoming} to {Side} was cancelled by the operator: {Detail}")]
    private partial void LogCancelled(string side, string incoming, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cancel refused for {Incoming}: the {Side} side did not answer ({Reason}); the claim stands")]
    private partial void LogCancelRefused(string side, string incoming, string reason);
}
