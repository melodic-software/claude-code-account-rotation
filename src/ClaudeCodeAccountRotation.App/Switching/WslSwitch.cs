using System.Diagnostics;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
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

    internal const string DeadLoginSuffix = "-login-rejected";

    private readonly SemaphoreSlim _handOff = new(1, 1);

    private readonly PeerRegistry _peers;
    private readonly FileSystemCredentialPairStore _pairs;
    private readonly ProfileFolderStore _profiles;
    private readonly SharedStoreSlots _slots;
    private readonly WslSwitchJournal _journal;
    private readonly QuotaState _quota;
    private readonly CredentialMutationGate _gate;
    private readonly SwitchOptions _options;
    private readonly ILogger<WslSwitch> _logger;
    private readonly SessionFamilyStore _sessionFamilies;
    private readonly AppTelemetry? _telemetry;
    private readonly WslSwitchPlanner _planner;
    private readonly WslSwitchParkReconciler _reconciler;

    public WslSwitch(
        WslHandOffServices handOff,
        AccountFiles files,
        SwitchGuards guards,
        ILogger<WslSwitch> logger,
        AppTelemetry? telemetry = null)
    {
        ArgumentNullException.ThrowIfNull(handOff);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(guards);
        ArgumentNullException.ThrowIfNull(logger);
        _peers = handOff.Peers;
        _pairs = handOff.Pairs;
        _profiles = files.Profiles;
        _slots = files.Slots;
        _journal = handOff.Journals.HandOff;
        _quota = guards.Quota;
        _gate = guards.Gate;
        _options = guards.Options;
        _logger = logger;
        _sessionFamilies = new SessionFamilyStore(_options.ProfilesRoot);
        _telemetry = telemetry;
        WslSwitchContext context = new(handOff, files, guards, logger, telemetry)
        {
            SessionFamilies = _sessionFamilies,
            WindowsOwner = new LiveOwnerRecord(_options.AppDataDirectory, guards.Clock, logger),
        };
        _planner = new WslSwitchPlanner(context);
        _reconciler = new WslSwitchParkReconciler(context, _planner);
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

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> SwitchUnderHandOffAsync(
        SideName side,
        AccountEmail? target,
        bool quarantineForeignFamily,
        AccountEmail? expected,
        CancellationToken cancellationToken)
    {
        string named = target?.Value ?? "nothing";
        if (target is not null && await _planner.CliLogoutStandsAsync(cancellationToken))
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
            peer, dashboard.Value, new WslSwitchRequest(target, quarantineForeignFamily, expected), cancellationToken);
        if (claimed.IsFailure)
        {
            LogRefused(side.Value, named, claimed.Error);
            return RefuseSwitch(claimed.Error);
        }

        return await HandOffAsync(peer, claimed.Value, cancellationToken);
    }

    private async Task<WslReconciliation> ReconcileUnderHandOffAsync(CancellationToken cancellationToken)
    {
        WslSwitchJournalEntry? entry = await _journal.ReadOpenAsync(cancellationToken);
        if (entry is null)
        {
            return await _reconciler.ReconcileOrphansAsync(cancellationToken);
        }

        if (_peers.For(entry.Side) is not Peer peer)
        {
            return _reconciler.InTransitBanner(entry, "no peer is configured for " + entry.Side.Value);
        }

        if (entry.StepReached is WslSwitchStep.Claimed or WslSwitchStep.ExportVerified)
        {
            Result<PeerDashboard, string> reachable = await peer.Instance.ReadDashboardAsync(cancellationToken);
            if (reachable.IsFailure)
            {
                return _reconciler.InTransitBanner(entry, "the side is not answering");
            }

            if (Incompatible(reachable.Value) is string mismatch)
            {
                LogIncompatible(entry.Side.Value, mismatch);
                return _reconciler.InTransitBanner(entry, "the side is incompatible (" + mismatch + ")");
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
            : _reconciler.InTransitBanner(standing, WslSwitchParkReconciler.Stalled(resumed.Error, standing), resumed.Error);
    }

    private async Task<WslSideState> ReadSideAsync(Peer peer, CancellationToken cancellationToken)
    {
        bool canStart = peer.Host is not null;
        Result<PeerDashboard, string> dashboard = await peer.Instance.ReadDashboardAsync(cancellationToken);
        if (dashboard.IsFailure)
        {
            return new WslSideState(peer.Side, Online: false, null, "offline: " + dashboard.Error, canStart);
        }

        PeerDashboard live = await _planner.TrustFingerprintAsync(peer.Side, dashboard.Value, cancellationToken);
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
        WslSwitchRequest request,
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

            Result<WslSwitchJournalEntry, SwitchRefusal> planned = await _planner.PlanAsync(peer, remote, request, cancellationToken);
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

            await _reconciler.JournalAsync(entry, CancellationToken.None);
            LogClaimed(peer.Side.Value, entry.Incoming?.Value ?? "nothing", entry.Outgoing?.Value ?? "none");
            return Result<WslSwitchJournalEntry, SwitchRefusal>.Success(entry);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> HandOffAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        switch (entry.StepReached)
        {
            case WslSwitchStep.Claimed:
                return await ImportAsync(peer, entry, cancellationToken);
            case WslSwitchStep.ExportVerified:
                return await ResumeAfterVerificationAsync(peer, entry, whenStillOpen: null, cancellationToken);
            case WslSwitchStep.Imported:
                return await _reconciler.ParkAsync(peer, entry, cancellationToken);
            default:
                await _journal.ClearAsync(CancellationToken.None);
                return Result<WslSwitchOutcome, SwitchRefusal>.Success(_reconciler.Outcome(entry));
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
            return await _reconciler.ParkAsync(peer, await ImportedAsync(entry, done, CancellationToken.None), CancellationToken.None);
        }

        return await CheckAndCommitAsync(peer, entry, answer.ExportedFingerprint);
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> CheckAndCommitAsync(Peer peer, WslSwitchJournalEntry entry, RefreshTokenFingerprint? exported)
    {
        if (await ExportProblemAsync(peer, entry, exported) is string problem)
        {
            LogGateRefused(peer.Side.Value, entry.Subject.Value, problem);
            return await AbortAndUnclaimAsync(peer, entry, CancellationToken.None);
        }

        if (exported is RefreshTokenFingerprint passed)
        {
            LogGatePassed(peer.Side.Value, passed.Sha256Hex[..12]);
        }

        WslSwitchJournalEntry verified = entry with { StepReached = WslSwitchStep.ExportVerified, OutgoingFingerprint = exported };
        await _reconciler.JournalAsync(verified, CancellationToken.None);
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

    private async Task<string?> ExportProblemAsync(Peer peer, WslSwitchJournalEntry entry, RefreshTokenFingerprint? named)
    {
        if (named is not RefreshTokenFingerprint exported)
        {
            return entry.Outgoing is null && !File.Exists(ExportPathFor(entry, peer.Side))
                ? null
                : "the side has an outgoing login but named no exported pair";
        }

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
        await _reconciler.JournalAsync(imported, CancellationToken.None);
        return await _reconciler.ParkAsync(peer, imported, CancellationToken.None);
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> CommitAsync(Peer peer, WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        Result<ImportResult, string> committed = await peer.Instance.CommitImportAsync(entry.Subject, cancellationToken);
        if (committed.IsFailure)
        {
            LogCommitFailed(peer.Side.Value, entry.Subject.Value, committed.Error);
            return await ResumeAfterVerificationAsync(peer, entry, SwitchRefusal.CommitNotConfirmed, cancellationToken);
        }

        return await _reconciler.ParkAsync(peer, await ImportedAsync(entry, committed.Value, CancellationToken.None), CancellationToken.None);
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
        await _reconciler.JournalAsync(imported, cancellationToken);
        return imported;
    }

    private async Task<Result<WslSwitchOutcome, SwitchRefusal>> ResumeAfterVerificationAsync(Peer peer, WslSwitchJournalEntry entry, SwitchRefusal? whenStillOpen, CancellationToken cancellationToken)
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
            await _reconciler.JournalAsync(imported, CancellationToken.None);
            return await _reconciler.ParkAsync(peer, imported, CancellationToken.None);
        }

        if (status.JournalStep == ImportStep.Exported)
        {
            return whenStillOpen is SwitchRefusal refusal
                ? RefuseSwitch(refusal)
                : await CheckAndCommitAsync(peer, entry, entry.OutgoingFingerprint);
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
            return await ResumeAfterVerificationAsync(peer, entry, SwitchRefusal.AbortNotConfirmed, cancellationToken);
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

    private string ExportPathFor(WslSwitchJournalEntry entry, SideName side) =>
        _pairs.ExportPathFor(entry.OutgoingFolderPath ?? entry.IncomingFolderPath!, side);

    private static Result<WslSwitchJournalEntry, SwitchRefusal> Refuse(SwitchRefusal refusal) =>
        Result<WslSwitchJournalEntry, SwitchRefusal>.Failure(refusal);

    private static Result<WslSwitchOutcome, SwitchRefusal> RefuseSwitch(SwitchRefusal refusal) =>
        Result<WslSwitchOutcome, SwitchRefusal>.Failure(refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "claimed {Incoming} for {Side}; {Outgoing} is expected back")]
    private partial void LogClaimed(string side, string incoming, string outgoing);

    [LoggerMessage(Level = LogLevel.Information, Message = "the export gate passed: the exported pair reads {Fingerprint} natively on this volume ({Side})")]
    private partial void LogGatePassed(string side, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the export gate refused the switch of {Incoming} to {Side}: {Reason}; nothing was swapped")]
    private partial void LogGateRefused(string side, string incoming, string reason);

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side is not answering: {Reason}")]
    private partial void LogSideUnreachable(string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side is incompatible and was sent no import: {Reason}")]
    private partial void LogIncompatible(string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side exported {Answered} where this hand-off planned to park {Planned}; the switch is refused rather than parking one account's pair in another's slot")]
    private partial void LogOutgoingChanged(string side, string planned, string answered);

    [LoggerMessage(Level = LogLevel.Information, Message = "switch of {Side} to {Target} refused: {Refusal}")]
    private partial void LogRefused(string side, string target, SwitchRefusal refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "release of the {Side} side refused: {Refusal}")]
    private partial void LogReleaseRefused(string side, SwitchRefusal refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "the hand-off of {Incoming} to {Side} was cancelled by the operator: {Detail}")]
    private partial void LogCancelled(string side, string incoming, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cancel refused for {Incoming}: the {Side} side did not answer ({Reason}); the claim stands")]
    private partial void LogCancelRefused(string side, string incoming, string reason);
}
