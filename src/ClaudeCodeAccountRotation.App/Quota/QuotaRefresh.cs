using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

/// <summary>
/// One refresh pass: every account that has credentials and is not paused, in
/// the order that reaches the least recently read first, one usage read each. A
/// paused account is read by no pass.
/// <para>
/// A parked account's access token is expired on nearly every read, because
/// nothing has used that account since it was parked, so the token refresh and
/// its compare-and-swap write-back are the normal path through here rather than
/// an exception. The token endpoint kills the old refresh token the moment it
/// answers 200, which is what sets the shape of everything below: the POST and
/// the write-back are one unit under the mutation gate and under
/// <see cref="CancellationToken.None"/>, bounded by the adapter's own timeout
/// and the write retry budget and never by a request's token or the host's
/// shutdown; a pair that changed underneath the gate is refused before any POST;
/// and a write-back that cannot land parks the rotated pair in the recovery
/// directory rather than dropping it.
/// </para>
/// <para>
/// Nothing here waits on a timer. The one-second spacing between reads goes
/// through an injected delay so a test can assert it without sleeping, and the
/// budget refuses rather than waiting.
/// </para>
/// </summary>
internal sealed partial class QuotaRefresh
{
    /// <summary>
    /// How long a gated credential unit waits for the mutation gate. Not zero,
    /// which is what production hands every other caller: the dashboard poll's
    /// identity repair takes the gate with a zero wait every ten seconds, so a
    /// zero wait here would skip accounts at random depending on which poll it
    /// collided with. Two seconds outlasts a repair and still refuses a real
    /// switch quickly.
    /// </summary>
    private static readonly TimeSpan _defaultGateWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// What a 429 costs when the host declines to say. Spike 02 measured the
    /// real lockout at 300 seconds, and an absent or zero <c>Retry-After</c>
    /// must not be read as "come straight back".
    /// </summary>
    private static readonly TimeSpan _lockoutFloor = TimeSpan.FromSeconds(300);

    /// <summary>One second between reads, so a pass does not arrive at the endpoint as a burst.</summary>
    private static readonly TimeSpan _spacing = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How many 400s in a row without <c>invalid_grant</c> one parked pair's
    /// refresh may get before its login is treated as dead. A 400 whose body
    /// this build cannot read as a refusal is retried, but not for ever: three
    /// passes of the same answer is a login the card should send to Log in again.
    /// </summary>
    internal const int BadRequestsBeforeDead = 3;

    /// <summary>
    /// How long a login marked dead by a run of unexplained 400s stays marked
    /// before its pair is tried again. Such a run may be the endpoint's fault
    /// rather than the login's, so the mark lapses; <c>invalid_grant</c> and a
    /// 401 mark for good.
    /// </summary>
    internal static readonly TimeSpan BadRequestMarkLifetime = TimeSpan.FromHours(6);

    /// <summary>
    /// Three write-back attempts and the wait after each, jittered. The wait
    /// after the last attempt is counted too: 1.75 s of pacing is what the host's
    /// shutdown budget is computed from, so the drain covers the unit's worst
    /// case whether or not the final wait buys another try.
    /// </summary>
    private static readonly TimeSpan[] _writeBackBackoff =
        [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)];

    private readonly ICredentialPairStore _pairs;
    private readonly ProfileFolderStore _profiles;
    private readonly RosterFile _rosterFile;
    private readonly ClaudeStateFile _stateFile;
    private readonly IStaleIdentityRepair _executor;
    private readonly Func<IUsageEndpointClient> _usage;
    private readonly Func<ITokenRefreshClient> _tokens;
    private readonly RefreshBudget _budget;
    private readonly QuotaState _state;
    private readonly UsageSnapshotCache _cache;
    private readonly CredentialMutationGate _gate;
    private readonly ILoginSessionRunner _logins;
    private readonly RecoveryFiles _recovery;
    private readonly SharedStoreSlots _slots;
    private readonly TimeProvider _timeProvider;
    private readonly Func<TimeSpan, CancellationToken, Task> _pace;
    private readonly ILogger<QuotaRefresh> _logger;
    private readonly TimeSpan _gateWait;
    private readonly PeerRegistry? _peers;
    private readonly UsageAlertNotifier? _notifier;
    private readonly ILiveUsageReader? _liveUsage;

    public QuotaRefresh(
        ICredentialPairStore pairs,
        ProfileFolderStore profiles,
        RosterFile rosterFile,
        ClaudeStateFile stateFile,
        IStaleIdentityRepair executor,
        Func<IUsageEndpointClient> usage,
        Func<ITokenRefreshClient> tokens,
        RefreshBudget budget,
        QuotaState state,
        UsageSnapshotCache cache,
        CredentialMutationGate gate,
        ILoginSessionRunner logins,
        RecoveryFiles recovery,
        SharedStoreSlots slots,
        TimeProvider timeProvider,
        Func<TimeSpan, CancellationToken, Task> pace,
        ILogger<QuotaRefresh> logger,
        TimeSpan? gateWait = null,
        PeerRegistry? peers = null,
        UsageAlertNotifier? notifier = null,
        ILiveUsageReader? liveUsage = null)
    {
        _peers = peers;
        _liveUsage = liveUsage;
        _notifier = notifier;
        _pairs = pairs;
        _profiles = profiles;
        _rosterFile = rosterFile;
        _stateFile = stateFile;
        _executor = executor;
        _usage = usage;
        _tokens = tokens;
        _budget = budget;
        _state = state;
        _cache = cache;
        _gate = gate;
        _logins = logins;
        _recovery = recovery;
        _slots = slots;
        _timeProvider = timeProvider;
        _pace = pace;
        _logger = logger;
        _gateWait = gateWait ?? _defaultGateWait;
    }

    /// <summary>
    /// Runs one pass to completion and records what each account came to. Never
    /// throws: the worker that drives it must survive any single account's bad
    /// day, so a failure inside one turn becomes that account's outcome.
    /// <paramref name="stopping"/> is consulted only between accounts and by the
    /// usage read, never by the gated refresh unit.
    /// </summary>
    public async Task RunAsync(RefreshRequest request, CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(request);
        Dictionary<RefreshOutcomeKind, int> summary = [];
        try
        {
            (IReadOnlyList<Candidate> candidates, Roster roster) = await CandidatesAsync(request, summary, stopping);
            bool ended = false;
            bool sentRead = false;
            foreach (Candidate candidate in candidates)
            {
                if (stopping.IsCancellationRequested)
                {
                    break;
                }

                Turn turn = ended ? new Turn(LockedOut()) : await TurnAsync(candidate, sentRead, stopping);
                Record(candidate.Email, turn.Outcome, summary);
                ended |= turn.EndsPass;
                sentRead |= turn.SentRead;
            }

            if (request.Account is null && !stopping.IsCancellationRequested)
            {
                await RecordAlertsAsync(roster, stopping);
            }
        }
        catch (OperationCanceledException exception) when (stopping.IsCancellationRequested)
        {
            _ = exception;
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogPassFailed(exception.GetType().Name);
            LogPassFailedDetail(exception);
        }
        finally
        {
            if (request.IsAll)
            {
                _state.RecordPassSummary(summary);
            }
        }
    }

    /// <summary>
    /// The one retry a switch makes of a target whose login is paused: its
    /// parked pair holds the lapsing mark a run of unexplained 400s leaves. Run
    /// before the switch takes the mutation gate, through the same gated token
    /// unit and write-back a pass uses, and under the same rules: no pass may be
    /// running, no lockout may stand, and the account's request budget must
    /// allow it. A pair with no mark, or with the permanent one, sends nothing:
    /// the planner decides those. So does every folder a pass would not refresh
    /// from its own pair: one the roster pauses, one stranded in recovery (its
    /// file holds a refresh token already spent), the live account's, and a slot
    /// the other side holds or one in transit.
    /// </summary>
    /// <returns>
    /// Success when the switch may go on: nothing to retry, or the retry rotated
    /// the pair and the mark is gone. <see cref="SwitchRefusal.TargetLoginExpired"/>
    /// when the endpoint refused it again, and
    /// <see cref="SwitchRefusal.LoginRetryNotSent"/> when no answer was had.
    /// </returns>
    public async Task<Result<Unit, SwitchRefusal>> RetryPausedLoginAsync(AccountEmail account, CancellationToken cancellationToken)
    {
        if ((await _profiles.ListAsync(cancellationToken)).FirstOrDefault(profile => profile.Email == account) is not { HasCredentials: true } profile)
        {
            return Result<Unit, SwitchRefusal>.Success(Unit.Value);
        }

        CredentialPair? pair;
        try
        {
            pair = await _pairs.ReadParkedAsync(profile.FolderPath, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return Result<Unit, SwitchRefusal>.Success(Unit.Value);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (pair is null || !_state.IsLoginDead(account, pair.Fingerprint, now) || _state.IsLoginRejected(account, pair.Fingerprint))
        {
            return Result<Unit, SwitchRefusal>.Success(Unit.Value);
        }

        AccountEmail? liveEmail = (await _stateFile.ReadAccountBlockAsync(cancellationToken))?.Email;
        if (liveEmail == account
            || _recovery.HasRecoveryFor(profile.FolderPath)
            || (await _rosterFile.ReadAsync(cancellationToken)).Find(account) is { Paused: true }
            || await _slots.ReadAsync(account, profile.FolderPath, profile.HasCredentials, new WindowsHold(liveEmail, await LiveFingerprintAsync(cancellationToken)), cancellationToken)
                is { State: SlotState.HeldElsewhere or SlotState.InTransit })
        {
            return Result<Unit, SwitchRefusal>.Success(Unit.Value);
        }

        if (!_state.TryBeginRun())
        {
            return Result<Unit, SwitchRefusal>.Failure(SwitchRefusal.RefreshInProgress);
        }

        try
        {
            if (_state.LockedUntil(now) is not null || !_budget.TryReserve(account))
            {
                LogPausedRetryNotSent(account.Value, "the request budget or a rate-limit lockout refused it");
                return Result<Unit, SwitchRefusal>.Failure(SwitchRefusal.LoginRetryNotSent);
            }

            GatedRefresh refreshed = await RefreshUnderGateAsync(account, profile.FolderPath, pair);
            if (refreshed.Outcome is null)
            {
                _state.ClearLoginDead(account);
                LogPausedRetrySucceeded(account.Value);
                return Result<Unit, SwitchRefusal>.Success(Unit.Value);
            }

            RefreshOutcome outcome = refreshed.Outcome;
            if (outcome.Kind == RefreshOutcomeKind.Skipped)
            {
                _budget.Release(account);
            }

            _state.RecordOutcome(account, outcome);
            switch (outcome.Kind)
            {
                case RefreshOutcomeKind.LoginDead:
                case RefreshOutcomeKind.Lost:
                    return Result<Unit, SwitchRefusal>.Failure(SwitchRefusal.TargetLoginExpired);
                case RefreshOutcomeKind.Stranded:
                    return Result<Unit, SwitchRefusal>.Failure(SwitchRefusal.TargetStrandedInRecovery);
                default:
                    LogPausedRetryNotSent(account.Value, outcome.Message);
                    return Result<Unit, SwitchRefusal>.Failure(SwitchRefusal.LoginRetryNotSent);
            }
        }
        finally
        {
            _state.EndRun();
        }
    }

    /// <summary>
    /// Who this pass reads, in order, and the outcome of everyone it decided not
    /// to read before it started. The live account is whatever the state file
    /// says after a stale-identity repair; a repair that could not run leaves the
    /// live identity unverified, and reading a pair whose owner is in doubt would
    /// put another account's numbers on the card.
    /// </summary>
    private async Task<(IReadOnlyList<Candidate> Candidates, Roster Roster)> CandidatesAsync(
        RefreshRequest request,
        Dictionary<RefreshOutcomeKind, int> summary,
        CancellationToken stopping)
    {
        IdentityRepair? repair;
        try
        {
            repair = await _executor.RepairStaleIdentityAsync(_gateWait, stopping);
        }
        catch (InvalidDataException exception) when (CliLogoutMonitor.IsTokenAbsence(exception))
        {
            repair = null;
        }

        RefreshTokenFingerprint? liveFingerprint = repair is null ? null : await LiveFingerprintAsync(stopping);
        AccountEmail? liveEmail = (await _stateFile.ReadAccountBlockAsync(stopping))?.Email;
        IReadOnlyList<ParkedProfile> parked = await _profiles.ListAsync(stopping);
        Roster roster = await _rosterFile.ReadAsync(stopping);
        bool Wanted(AccountEmail email)
        {
            if (request.Accounts is { } named)
            {
                return named.Contains(email);
            }

            if (request.CiRoles)
            {
                return roster.Find(email) is { BacksCiRole: true };
            }

            return request.Account is null || request.Account == email;
        }
        WindowsHold hold = new(liveEmail, liveFingerprint);

        List<Candidate> candidates = [];
        if (liveEmail is AccountEmail live && Wanted(live))
        {
            if (repair is null)
            {
                Record(live, Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.CliLoggedOut), summary);
            }
            else if (repair is IdentityRepair.Busy)
            {
                LogLiveRepairBusy(live.Value);
                Record(live, Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.LiveIdentityBusy), summary);
            }
            else if (repair is IdentityRepair.NoProfileBlock)
            {
                Record(live, Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.LiveIdentityUnverified), summary);
            }
            else
            {
                candidates.Add(new Candidate(live, parked.FirstOrDefault(profile => profile.Email == live)?.FolderPath, IsLive: true));
            }
        }

        foreach (ParkedProfile profile in parked)
        {
            if (profile.Email == liveEmail || !Wanted(profile.Email))
            {
                continue;
            }

            if (await _slots.ReadAsync(profile.Email, profile.FolderPath, profile.HasCredentials, hold, stopping)
                is { State: SlotState.HeldElsewhere or SlotState.InTransit } away)
            {
                if (away is { State: SlotState.HeldElsewhere, Record: HolderRecord record }
                    && _peers?.For(record.Side) is Peer peer
                    && roster.Find(profile.Email) is not { Paused: true })
                {
                    candidates.Add(new Candidate(profile.Email, profile.FolderPath, IsLive: false, peer, record.Fingerprint));
                }
                else
                {
                    Record(
                        profile.Email,
                        Outcome(RefreshOutcomeKind.HeldElsewhere, away.State == SlotState.InTransit ? RefreshMessages.InTransit : RefreshMessages.HeldElsewhere),
                        summary);
                }

                continue;
            }

            if (roster.Find(profile.Email) is { Paused: true })
            {
                Record(profile.Email, Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.Paused), summary);
            }
            else if (!profile.HasCredentials)
            {
                Record(profile.Email, Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin), summary);
            }
            else
            {
                candidates.Add(new Candidate(profile.Email, profile.FolderPath, IsLive: false));
            }
        }

        foreach (AccountEmail email in roster.Entries
            .Select(static entry => entry.Email)
            .Where(email => Wanted(email) && email != liveEmail && !parked.Any(profile => profile.Email == email)))
        {
            Record(email, Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin), summary);
        }

        IReadOnlyList<RefreshCandidate> order = RefreshOrder.Order(
            [.. candidates.Select(candidate => new RefreshCandidate(candidate.Email, LastReadAt(candidate.Email)))]);
        return ([.. order.Select(ordered => candidates.First(candidate => candidate.Email == ordered.Email))], roster);
    }

    /// <summary>
    /// The alerts for every account on <paramref name="roster"/>, from the
    /// merge its card is built from (<see cref="QuotaState.MergedFor"/>), and a
    /// desktop notification for each one not yet fired in its window.
    /// </summary>
    private async Task RecordAlertsAsync(Roster roster, CancellationToken stopping)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        IReadOnlyList<UsageAlert> alerts = UsageAlerts.Evaluate(roster, LimitsFor, now);
        _state.RecordAlerts(alerts, now);
        if (_notifier is not null)
        {
            await _notifier.NotifyAsync(alerts, roster, LimitsFor, now, stopping);
        }
    }

    private IReadOnlyList<UsageLimit> LimitsFor(AccountEmail email) =>
        _state.MergedFor(email)?.Rows.Select(static row => row.Limit).ToList() ?? [];

    /// <summary>The live pair's fingerprint, or null when there is no pair to name: absent, logged out, or torn.</summary>
    private async Task<RefreshTokenFingerprint?> LiveFingerprintAsync(CancellationToken stopping)
    {
        try
        {
            return (await _pairs.ReadLiveAsync(stopping))?.Fingerprint;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// One account's turn. The order of the guards is the whole of the safety
    /// argument: nothing is sent while a lockout stands, a stranded folder is
    /// restored before its pair is read at all, the live pair is never refreshed,
    /// a parked pair known to be expired skips the doomed read, and the budget's
    /// reservation is taken only when a request is about to leave.
    /// </summary>
    private async Task<Turn> TurnAsync(Candidate candidate, bool sentRead, CancellationToken stopping)
    {
        try
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_state.LockedUntil(now) is not null)
            {
                return new Turn(LockedOut());
            }

            if (candidate.Remote is Peer remote)
            {
                return await RemoteReadAsync(candidate, remote, sentRead, stopping);
            }

            if (!candidate.IsLive
                && candidate.FolderPath is string stranded
                && _recovery.HasRecoveryFor(stranded)
                && await RestoreUnderGateAsync(stranded) is RefreshOutcome blocked)
            {
                return new Turn(blocked);
            }

            CredentialPair? pair = candidate.IsLive
                ? await _pairs.ReadLiveAsync(stopping)
                : await _pairs.ReadParkedAsync(candidate.FolderPath!, stopping);
            if (pair is null)
            {
                return new Turn(Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin));
            }

            if (!candidate.IsLive && _state.IsLoginDead(candidate.Email, pair.Fingerprint, now))
            {
                return new Turn(Outcome(
                    RefreshOutcomeKind.LoginDead,
                    _state.IsLoginRejected(candidate.Email, pair.Fingerprint) ? RefreshMessages.LoginDead : RefreshMessages.LoginPresumedDead));
            }

            if (pair.AccessTokenExpiresAt <= now)
            {
                if (candidate.IsLive)
                {
                    return new Turn(Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefresh));
                }

                if (!_budget.TryReserve(candidate.Email))
                {
                    return new Turn(BudgetRefused(candidate.Email));
                }

                GatedRefresh refreshed = await RefreshUnderGateAsync(candidate.Email, candidate.FolderPath!, pair);
                if (refreshed.Outcome is RefreshOutcome refused)
                {
                    if (refused.Kind == RefreshOutcomeKind.Skipped)
                    {
                        _budget.Release(candidate.Email);
                    }

                    return new Turn(refused, refreshed.EndsPass);
                }

                return await ReadAsync(candidate, refreshed.Pair!, sentRead, retried: true, stopping, reserved: true);
            }

            return await ReadAsync(candidate, pair, sentRead, retried: false, stopping);
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogTurnFailed(candidate.Email.Value, exception.GetType().Name);
            LogTurnFailedDetail(candidate.Email.Value, exception);
            return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedTransport));
        }
    }

    /// <summary>
    /// The usage read, and the one retry a 401 on a parked pair earns. The
    /// retry goes back through <see cref="RefreshBudget.TryReserve"/> rather than
    /// riding the first reservation, because the budget refunded that one itself
    /// and its rule for a token the endpoint keeps rejecting is the one that
    /// should decide, not this method.
    /// </summary>
    private async Task<Turn> ReadAsync(Candidate candidate, CredentialPair pair, bool sentRead, bool retried, CancellationToken stopping, bool reserved = false)
    {
        stopping.ThrowIfCancellationRequested();
        if (!reserved && !_budget.TryReserve(candidate.Email))
        {
            return new Turn(BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            try
            {
                await _pace(_spacing, stopping);
            }
            catch (OperationCanceledException) when (!reserved)
            {
                _budget.Release(candidate.Email);
                throw;
            }
        }

        LiveRead? live = candidate.IsLive
            ? await LiveUsageRead.ReadAsync(_liveUsage, _usage(), pair.AccessToken, candidate.Email, LiveAccountAsync, _logger, stopping)
            : null;
        Result<JsonDocument, UsageReadFailure> read = live?.Read ?? await _usage().ReadUsageAsync(pair.AccessToken, stopping);
        if (read.IsFailure)
        {
            return await FailedReadAsync(candidate, read.Error, retried, stopping);
        }

        using JsonDocument body = read.Value;
        Result<IReadOnlyList<UsageLimit>, string> limits = UsageResponseParser.ParseLimits(body.RootElement);
        if (limits.IsFailure)
        {
            LogReadUnparsable(candidate.Email.Value, limits.Error);
            return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedMalformed), SentRead: true);
        }

        UsageSnapshot snapshot = new(
            candidate.Email,
            live?.CapturedAt ?? _timeProvider.GetUtcNow(),
            QuotaSource.OnDemandRefresh,
            limits.Value,
            UsageResponseParser.ParseExtraUsage(body.RootElement));
        _state.RecordSnapshot(snapshot);
        await _cache.SaveAsync(candidate.Email, snapshot);
        return new Turn(Outcome(RefreshOutcomeKind.Read, RefreshMessages.Read), SentRead: true);
    }

    /// <summary>The account this side's state file names as live, which is whose figures the CLI reads.</summary>
    private async Task<AccountEmail?> LiveAccountAsync(CancellationToken cancellationToken) =>
        (await _stateFile.ReadAccountBlockAsync(cancellationToken))?.Email;

    /// <summary>
    /// The read of a pair another side holds, made by that side with its own
    /// live access token. Every guard a local read passes is kept: the lockout
    /// was checked by the caller, the budget is reserved here, the spacing is
    /// paced here, and a 429 that side relays sets this side's usage lockout.
    /// Nothing refreshes a token: an expired one is that session's to renew.
    /// </summary>
    private async Task<Turn> RemoteReadAsync(Candidate candidate, Peer peer, bool sentRead, CancellationToken stopping)
    {
        if (!_budget.TryReserve(candidate.Email))
        {
            return new Turn(BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            try
            {
                await _pace(_spacing, stopping);
            }
            catch (OperationCanceledException)
            {
                _budget.Release(candidate.Email);
                throw;
            }
        }

        Result<PeerUsageRead, string> asked = await peer.Instance.ReadUsageAsync(candidate.Email, candidate.Expected, stopping);
        if (asked.IsFailure)
        {
            _budget.Release(candidate.Email);
            LogRemoteUnreachable(candidate.Email.Value, peer.Side.Value, asked.Error);
            return new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.SideUnreachable(peer.Side)));
        }

        PeerUsageRead read = asked.Value;
        switch (read.Outcome)
        {
            case PeerUsageOutcome.Read when read.Body is JsonObject answer:
                {
                    using var body = JsonDocument.Parse(answer.ToJsonString());
                    Result<IReadOnlyList<UsageLimit>, string> limits = UsageResponseParser.ParseLimits(body.RootElement);
                    if (limits.IsFailure)
                    {
                        LogReadUnparsable(candidate.Email.Value, limits.Error);
                        return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedMalformed), SentRead: true);
                    }

                    UsageSnapshot snapshot = new(
                        candidate.Email,
                        _timeProvider.GetUtcNow(),
                        QuotaSource.OnDemandRefresh,
                        limits.Value,
                        UsageResponseParser.ParseExtraUsage(body.RootElement));
                    _state.RecordSnapshot(snapshot);
                    await _cache.SaveAsync(candidate.Email, snapshot);
                    return new Turn(Outcome(RefreshOutcomeKind.Read, RefreshMessages.ReadBy(peer.Side)), SentRead: true);
                }

            case PeerUsageOutcome.SessionWillRefresh:
                _budget.RecordUnauthorized(candidate.Email);
                return new Turn(Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefreshOn(peer.Side)), SentRead: true);

            case PeerUsageOutcome.NotHeld:
                _budget.Release(candidate.Email);
                LogRemoteNotHeld(candidate.Email.Value, peer.Side.Value, read.Detail);
                return read.Detail == PeerUsageRead.NotOwnedDetail(candidate.Email) && await DropReplacedHolderAsync(candidate, peer, stopping)
                    ? new Turn(Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin))
                    : new Turn(Outcome(RefreshOutcomeKind.HeldElsewhere, RefreshMessages.NotHeldBy(peer.Side)));

            case PeerUsageOutcome.RateLimited:
                {
                    TimeSpan retryAfter = Lockout(read.RetryAfter);
                    DateTimeOffset until = _timeProvider.GetUtcNow() + retryAfter;
                    _budget.RecordLockout(candidate.Email, retryAfter);
                    _state.UsageLockedUntil = until;
                    LogRateLimited(candidate.Email.Value, (int)retryAfter.TotalSeconds);
                    return new Turn(
                        Outcome(RefreshOutcomeKind.RateLimited, RefreshMessages.RateLimited(retryAfter), until),
                        EndsPass: true,
                        SentRead: true);
                }

            default:
                LogReadFailed(candidate.Email.Value, read.Outcome.ToString(), read.Detail);
                return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedTransport), SentRead: true);
        }
    }

    /// <summary>
    /// The holder record of an account whose pair a login on <paramref name="peer"/>'s
    /// own CLI overwrote. That side has released the account and reports another
    /// one live, so no family of the account is left anywhere and the record only
    /// keeps the slot from being logged in again. Dropped under the gate, and
    /// only while it is still the record the read was asked about, the slot holds
    /// no pair, and nothing is in transit or logging in for it.
    /// <para>
    /// The login that replaced it is a second family of the account now live
    /// there whenever that account's first family is still parked here and was
    /// not refused by the token endpoint. It is recorded as superseded by that
    /// side before the drop, which is what the switch's foreign-family check
    /// reads: a hand-off of that side then quarantines it instead of parking it
    /// over the first. A refused parked pair is left to the switch, which sets
    /// it aside and keeps the side's login.
    /// </para>
    /// </summary>
    private async Task<bool> DropReplacedHolderAsync(Candidate candidate, Peer peer, CancellationToken stopping)
    {
        Result<PeerDashboard, string> side = await peer.Instance.ReadDashboardAsync(stopping);
        if (candidate.FolderPath is not string folder
            || side.IsFailure
            || side.Value.LiveAccount is not AccountEmail replacement
            || replacement == candidate.Email
            || side.Value.LiveFingerprint is not RefreshTokenFingerprint replacing)
        {
            return false;
        }

        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_gateWait, CancellationToken.None);
            }
            catch (TimeoutException)
            {
                return false;
            }

            if (await HolderRecordFile.ReadAsync(folder, stopping) is not HolderRecord record
                || record.Side != peer.Side
                || record.Fingerprint != candidate.Expected
                || File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName))
                || _slots.HasTransitFile(folder)
                || _logins.IsRunningAgainst(folder))
            {
                return false;
            }

            await RecordSecondFamilyAsync(replacement, replacing, peer.Side, stopping);
            await _slots.ReleaseAsync(folder, CancellationToken.None);
            LogReplacedHolderDropped(candidate.Email.Value, peer.Side.Value, replacement.Value);
            return true;
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private async Task RecordSecondFamilyAsync(AccountEmail account, RefreshTokenFingerprint family, SideName side, CancellationToken stopping)
    {
        if ((await _profiles.ListAsync(stopping)).FirstOrDefault(profile => profile.Email == account) is not ParkedProfile slot
            || !slot.HasCredentials
            || File.Exists(SupersededFamilyFile.PathIn(slot.FolderPath))
            || _logins.IsRunningAgainst(slot.FolderPath))
        {
            return;
        }

        CredentialPair? parked;
        try
        {
            parked = await _pairs.ReadParkedAsync(slot.FolderPath, stopping);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            LogSecondFamilyNotRecorded(account.Value, side.Value, exception);
            return;
        }

        if (parked is null || parked.Fingerprint == family || _state.IsLoginRejected(account, parked.Fingerprint))
        {
            return;
        }

        await _slots.SupersedeAsync(slot.FolderPath, new HolderRecord(side, family, _timeProvider.GetUtcNow()), CancellationToken.None);
        LogSecondFamilyRecorded(account.Value, side.Value, family.Sha256Hex[..12]);
    }

    private async Task<Turn> FailedReadAsync(Candidate candidate, UsageReadFailure failure, bool retried, CancellationToken stopping)
    {
        switch (failure.Kind)
        {
            case UsageReadFailureKind.Unauthorized when candidate.IsLive:
                _budget.RecordUnauthorized(candidate.Email);
                return new Turn(Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefresh), SentRead: true);

            case UsageReadFailureKind.Unauthorized when !retried:
                {
                    CredentialPair? current = await _pairs.ReadParkedAsync(candidate.FolderPath!, stopping);
                    if (current is null)
                    {
                        return new Turn(Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin), SentRead: true);
                    }

                    GatedRefresh refreshed = await RefreshUnderGateAsync(candidate.Email, candidate.FolderPath!, current);
                    return refreshed.Outcome is RefreshOutcome refused
                        ? new Turn(refused, refreshed.EndsPass, SentRead: true)
                        : await ReadAsync(candidate, refreshed.Pair!, sentRead: false, retried: true, stopping, reserved: true);
                }

            case UsageReadFailureKind.Unauthorized:
                return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedUnauthorized), SentRead: true);

            case UsageReadFailureKind.RateLimited:
                {
                    TimeSpan retryAfter = Lockout(failure.RetryAfter);
                    DateTimeOffset until = _timeProvider.GetUtcNow() + retryAfter;
                    _budget.RecordLockout(candidate.Email, retryAfter);
                    _state.UsageLockedUntil = until;
                    LogRateLimited(candidate.Email.Value, (int)retryAfter.TotalSeconds);
                    return new Turn(
                        Outcome(RefreshOutcomeKind.RateLimited, RefreshMessages.RateLimited(retryAfter), until),
                        EndsPass: true,
                        SentRead: true);
                }

            default:
                LogReadFailed(candidate.Email.Value, failure.Kind.ToString(), failure.Detail);
                return new Turn(
                    Outcome(
                        RefreshOutcomeKind.ReadFailed,
                        failure.Kind == UsageReadFailureKind.MalformedBody ? RefreshMessages.ReadFailedMalformed : RefreshMessages.ReadFailedTransport),
                    SentRead: true);
        }
    }

    /// <summary>
    /// The restore of a stranded folder, under the same gate and the same login
    /// check as the write-back that stranded it. A restore rewrites a credential
    /// file by compare-and-swap, so it is a credential mutation like any other:
    /// outside the gate it could land between a switch's journal write and its
    /// unpark, and against a login in flight it would rewrite the folder the
    /// child is about to be judged on by digest. The gate is taken here rather
    /// than inside <see cref="RecoveryFiles"/> because the removal route already
    /// holds it when it restores, and this gate is not re-entrant.
    /// </summary>
    /// <returns>
    /// Null when the folder is no longer stranded and the turn may go on, or the
    /// outcome that stopped it. The file is kept in every refusal.
    /// </returns>
    private async Task<RefreshOutcome?> RestoreUnderGateAsync(string folder)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_gateWait, CancellationToken.None);
            }
            catch (TimeoutException)
            {
                return Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.MutationInProgress);
            }

            if (_logins.IsRunningAgainst(folder))
            {
                return Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.LoginInProgress);
            }

            return await _recovery.RestoreAsync(folder, CancellationToken.None)
                ? null
                : Outcome(RefreshOutcomeKind.Stranded, RefreshMessages.Stranded);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    /// <summary>
    /// The token POST and the write-back, as one unit under the mutation gate and
    /// under <see cref="CancellationToken.None"/>. Neither half may be abandoned
    /// once the endpoint has answered: the old refresh token is dead from that
    /// moment, so a cancellation between the POST and the write would strand the
    /// only working lineage. Everything the unit decides on is read under the
    /// gate, never before it.
    /// </summary>
    private async Task<GatedRefresh> RefreshUnderGateAsync(AccountEmail account, string folder, CredentialPair before)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_gateWait, CancellationToken.None);
            }
            catch (TimeoutException)
            {
                return Refused(RefreshOutcomeKind.Skipped, RefreshMessages.MutationInProgress);
            }

            if (_logins.IsRunningAgainst(folder))
            {
                return Refused(RefreshOutcomeKind.Skipped, RefreshMessages.LoginInProgress);
            }

            CredentialPair? current = await _pairs.ReadParkedAsync(folder, CancellationToken.None);
            if (current is null || current.Fingerprint != before.Fingerprint)
            {
                return Refused(RefreshOutcomeKind.Skipped, RefreshMessages.PairChanged);
            }

            Result<RefreshedTokens, UsageReadFailure> refreshed = await _tokens().RefreshAsync(current.RefreshToken, CancellationToken.None);
            if (refreshed.IsSuccess)
            {
                _state.ClearRefreshBadRequests(account);
                CredentialPair rotated = Rotate(current, refreshed.Value);
                try
                {
                    return await WriteBackAsync(folder, current, rotated);
                }
#pragma warning disable CA1031 // Do not catch general exception types
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    string name = FolderName(folder);
                    LogWriteBackFailed(name, exception.GetType().Name);
                    LogWriteBackFailedDetail(name, exception);
                    return await StrandAsync(folder, current.Fingerprint, rotated);
                }
            }

            if (refreshed.Error.Kind == UsageReadFailureKind.RateLimited)
            {
                TimeSpan retryAfter = Lockout(refreshed.Error.RetryAfter);
                DateTimeOffset until = _timeProvider.GetUtcNow() + retryAfter;
                _state.TokenLockedUntil = until;
                LogTokenHostRateLimited((int)retryAfter.TotalSeconds);
                return new GatedRefresh(
                    Outcome(RefreshOutcomeKind.RateLimited, RefreshMessages.RateLimited(retryAfter), until),
                    Pair: null,
                    EndsPass: true);
            }

            if (refreshed.Error.Kind == UsageReadFailureKind.RefreshBadRequest)
            {
                int run = _state.RecordRefreshBadRequest(account, current.Fingerprint);
                LogRefreshBadRequest(account.Value, FolderName(folder), refreshed.Error.Detail, run, BadRequestsBeforeDead);
                if (run < BadRequestsBeforeDead)
                {
                    return Refused(RefreshOutcomeKind.TokenRefreshFailed, RefreshMessages.TokenRefreshFailed);
                }

                _state.RecordLoginDead(account, current.Fingerprint, _timeProvider.GetUtcNow() + BadRequestMarkLifetime);
                LogLoginPresumedDead(account.Value, FolderName(folder), run, (int)BadRequestMarkLifetime.TotalHours);
                return Refused(RefreshOutcomeKind.LoginDead, RefreshMessages.LoginPresumedDead);
            }

            if (refreshed.Error.Kind == UsageReadFailureKind.LoginRejected)
            {
                _state.RecordLoginDead(account, current.Fingerprint);
                LogLoginRejected(account.Value, FolderName(folder), refreshed.Error.Detail);
                return Refused(RefreshOutcomeKind.LoginDead, RefreshMessages.LoginDead);
            }

            LogTokenRefreshFailed(FolderName(folder), refreshed.Error.Kind.ToString(), refreshed.Error.Detail);
            return Refused(RefreshOutcomeKind.TokenRefreshFailed, RefreshMessages.TokenRefreshFailed);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    /// <summary>
    /// Lands the rotated pair, or parks it where the next start can. A
    /// <see cref="Result"/> failure from the store is deterministic — the only
    /// two it has are "no parked pair" and "not the pair being replaced", and
    /// both will say the same thing in a second — so it strands at once rather
    /// than spending the retry budget on a settled answer. An exception is the
    /// transient case: a file locked by a virus scanner, a folder momentarily
    /// unwritable, a credential file read back mid-write by whoever is writing it.
    /// </summary>
    private async Task<GatedRefresh> WriteBackAsync(string folder, CredentialPair current, CredentialPair rotated)
    {
        for (int attempt = 1; attempt <= _writeBackBackoff.Length; attempt++)
        {
            Exception transient;
            try
            {
                Result<Unit, string> written = await _pairs.WriteParkedAsync(folder, rotated, current.Fingerprint, CancellationToken.None);
                if (written.IsSuccess)
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        // CA1873 does not see through the guard to a source-generated instance log method:
                        // https://github.com/dotnet/roslyn-analyzers/issues/7690
#pragma warning disable CA1873 // Evaluation of this argument may be expensive
                        LogRotated(FolderName(folder), current.Fingerprint.Sha256Hex[..12], rotated.Fingerprint.Sha256Hex[..12]);
#pragma warning restore CA1873
                    }

                    return new GatedRefresh(Outcome: null, rotated);
                }

                LogWriteBackRefused(FolderName(folder), written.Error);
                return await StrandAsync(folder, current.Fingerprint, rotated);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                transient = exception;
            }

            string name = FolderName(folder);
            LogWriteBackRetried(name, attempt, transient.GetType().Name);
            LogWriteBackRetriedDetail(name, attempt, transient);
            await _pace(Jittered(_writeBackBackoff[attempt - 1]), CancellationToken.None);
        }

        return await StrandAsync(folder, current.Fingerprint, rotated);
    }

    private async Task<GatedRefresh> StrandAsync(string folder, RefreshTokenFingerprint expected, CredentialPair rotated)
    {
        if (await _recovery.WriteAsync(folder, expected, rotated, CancellationToken.None))
        {
            return Refused(RefreshOutcomeKind.Stranded, RefreshMessages.Stranded);
        }

        LogLost(FolderName(folder), expected.Sha256Hex[..12], rotated.Fingerprint.Sha256Hex[..12]);
        return Refused(RefreshOutcomeKind.Lost, RefreshMessages.Lost);
    }

    /// <summary>
    /// The rotated pair: the file's own bytes with four values replaced, so every
    /// sibling key the CLI wrote (the subscription type, anything a later version
    /// adds) survives the rewrite untouched. <c>refreshTokenExpiresAt</c> is kept
    /// as it was when the response omitted <c>refresh_token_expires_in</c>;
    /// writing nothing there would tell the page the login expired in 1970, and
    /// dropping the key would lose the only record of when it really does.
    /// </summary>
    private static CredentialPair Rotate(CredentialPair current, RefreshedTokens tokens)
    {
        JsonObject raw = current.Raw.DeepClone().AsObject();
        JsonObject oauth = raw["claudeAiOauth"]!.AsObject();
        oauth["accessToken"] = tokens.AccessToken;
        oauth["refreshToken"] = tokens.RefreshToken;
        oauth["expiresAt"] = tokens.AccessTokenExpiresAt.ToUnixTimeMilliseconds();
        if (tokens.LoginExpiresAt is DateTimeOffset loginExpiry)
        {
            oauth["refreshTokenExpiresAt"] = loginExpiry.ToUnixTimeMilliseconds();
        }

        return CredentialPair.FromJson(raw).Value;
    }

    /// <summary>
    /// The backoff with up to a fifth either way, from the cryptographic source
    /// rather than <see cref="Random"/>: the value is not security-sensitive, but
    /// it is the only randomness in the app and one source is one thing to reason
    /// about.
    /// </summary>
    private static TimeSpan Jittered(TimeSpan backoff) =>
        backoff * (1.0 + (RandomNumberGenerator.GetInt32(-200, 201) / 1000.0));

    /// <summary>A 429's wait, floored: an absent or zero <c>Retry-After</c> is not an invitation to come straight back.</summary>
    private static TimeSpan Lockout(TimeSpan? retryAfter) =>
        retryAfter is TimeSpan wait && wait > TimeSpan.Zero ? wait : _lockoutFloor;

    private static string FolderName(string folderPath) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath)));

    private RefreshOutcome Outcome(RefreshOutcomeKind kind, string message, DateTimeOffset? retryAt = null) =>
        new(kind, message, retryAt, _timeProvider.GetUtcNow());

    private GatedRefresh Refused(RefreshOutcomeKind kind, string message) =>
        new(Outcome(kind, message), Pair: null);

    /// <summary>What every candidate after a 429 reports: rate limited, with the same countdown, and nothing sent.</summary>
    private RefreshOutcome LockedOut()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset until = _state.LockedUntil(now) ?? now;
        return Outcome(RefreshOutcomeKind.RateLimited, RefreshMessages.RateLimited(until - now), until);
    }

    private RefreshOutcome BudgetRefused(AccountEmail account)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        TimeSpan? wait = _budget.GapRemaining(account) ?? _budget.LockedOutFor(account);
        string message = _state.LatestFor(account) is { Source: QuotaSource.OnDemandRefresh or QuotaSource.Cached } latest
            ? RefreshMessages.ReadRecently(now - latest.CapturedAt)
            : RefreshMessages.BudgetSpent;
        return Outcome(RefreshOutcomeKind.BudgetRefused, message, wait is TimeSpan remaining ? now + remaining : null);
    }

    /// <summary>
    /// When this account's numbers were last actually taken from the endpoint,
    /// which is what decides whose turn it is. A tee observation does not count:
    /// it cost the endpoint nothing and so says nothing about fairness.
    /// </summary>
    private DateTimeOffset? LastReadAt(AccountEmail account) =>
        _state.LatestFor(account) is { Source: QuotaSource.OnDemandRefresh or QuotaSource.Cached } snapshot
            ? snapshot.CapturedAt
            : null;

    private void Record(AccountEmail account, RefreshOutcome outcome, Dictionary<RefreshOutcomeKind, int> summary)
    {
        _state.RecordOutcome(account, outcome);
        summary[outcome.Kind] = summary.GetValueOrDefault(outcome.Kind) + 1;
    }

    /// <summary>
    /// One account the pass will read, and which pair it reads: the live one,
    /// a parked one, or, with <paramref name="Remote"/> set, the one that side
    /// holds, expected to be <paramref name="Expected"/> or its rotation.
    /// </summary>
    private sealed record Candidate(AccountEmail Email, string? FolderPath, bool IsLive, Peer? Remote = null, RefreshTokenFingerprint? Expected = null);

    /// <summary>How one account's turn ended, and what it cost the pass.</summary>
    private sealed record Turn(RefreshOutcome Outcome, bool EndsPass = false, bool SentRead = false);

    /// <summary>Either a rotated pair to read with, or the outcome that stopped the unit.</summary>
    private sealed record GatedRefresh(RefreshOutcome? Outcome, CredentialPair? Pair, bool EndsPass = false);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the live account {Account} was not read: a credential change held the gate past the pass's wait")]
    private partial void LogLiveRepairBusy(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the refresh pass could not be built ({Failure})")]
    private partial void LogPassFailed(string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the refresh pass could not be built")]
    private partial void LogPassFailedDetail(Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the refresh of {Account} failed unexpectedly ({Failure})")]
    private partial void LogTurnFailed(string account, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the refresh of {Account} failed unexpectedly")]
    private partial void LogTurnFailedDetail(string account, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "rotated the credential pair for {Folder} ({Previous} to {Rotated})")]
    private partial void LogRotated(string folder, string previous, string rotated);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the write-back for {Folder} was refused by the store: {Reason}")]
    private partial void LogWriteBackRefused(string folder, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "write-back attempt {Attempt} for {Folder} failed ({Failure})")]
    private partial void LogWriteBackRetried(string folder, int attempt, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "write-back attempt {Attempt} for {Folder} failed")]
    private partial void LogWriteBackRetriedDetail(string folder, int attempt, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the write-back for {Folder} failed unexpectedly and the rotated pair is being stranded ({Failure})")]
    private partial void LogWriteBackFailed(string folder, string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "the write-back for {Folder} failed unexpectedly")]
    private partial void LogWriteBackFailedDetail(string folder, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "the rotated credential pair for {Folder} is lost (replacing {Previous}, rotated to {Rotated}); log that account in again")]
    private partial void LogLost(string folder, string previous, string rotated);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the token refresh for {Folder} failed ({Kind}): {Detail}")]
    private partial void LogTokenRefreshFailed(string folder, string kind, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the token refresh of {Account} in {Folder} was refused without invalid_grant: {Detail} ({Count} of {Limit} in a row before the login is treated as dead)")]
    private partial void LogRefreshBadRequest(string account, string folder, string detail, int count, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the login of {Account} in {Folder} is treated as dead after {Count} unexplained 400s in a row; its pair is tried again in {Hours} h unless it is logged in again first")]
    private partial void LogLoginPresumedDead(string account, string folder, int count, int hours);

    [LoggerMessage(Level = LogLevel.Information, Message = "the paused login of {Account} was retried before a switch and its refresh succeeded")]
    private partial void LogPausedRetrySucceeded(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the paused login of {Account} could not be retried before a switch: {Reason}")]
    private partial void LogPausedRetryNotSent(string account, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the login of {Account} in {Folder} is dead: {Detail}; no refresh is sent for it until it is logged in again")]
    private partial void LogLoginRejected(string account, string folder, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the token host is rate limiting; no refresh for {Seconds} s")]
    private partial void LogTokenHostRateLimited(int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage host is rate limiting {Account}; no read for {Seconds} s")]
    private partial void LogRateLimited(string account, int seconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage read for {Account} failed ({Kind}): {Detail}")]
    private partial void LogReadFailed(string account, string kind, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage response for {Account} did not parse: {Reason}")]
    private partial void LogReadUnparsable(string account, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage read of {Account} through {Side} could not be made: {Reason}")]
    private partial void LogRemoteUnreachable(string account, string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} did not read {Account}: {Reason}")]
    private partial void LogRemoteNotHeld(string account, string side, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "holder record for {Account} dropped: {Side} released it and is live on {Replacement}, so no family of it is left; log it in again")]
    private partial void LogReplacedHolderDropped(string account, string side, string replacement);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Side} is live on a second token family of {Account} ({Fingerprint}) made by its own CLI login; a switch of that side quarantines it")]
    private partial void LogSecondFamilyRecorded(string account, string side, string fingerprint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the parked pair of {Account} could not be read, so the login on {Side} was not recorded as a second family")]
    private partial void LogSecondFamilyNotRecorded(string account, string side, Exception exception);
}
