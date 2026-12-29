using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Routing;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefresh
{
    // The dashboard poll's identity repair also takes this gate, so a zero wait here would skip accounts at random:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/usage-cards/PLAN.md?plain=1#L261-L263
    private static readonly TimeSpan _defaultGateWait = TimeSpan.FromSeconds(2);

    // Measured on the usage endpoint: about 8 reads in 5 minutes, then a 300 s lockout:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/claude-subscription-rotation/PLAN.md?plain=1#L48
    private static readonly TimeSpan _lockoutFloor = TimeSpan.FromSeconds(300);

    private static readonly TimeSpan _spacing = TimeSpan.FromSeconds(1);

    internal const int BadRequestsBeforeDead = 3;

    internal static readonly TimeSpan BadRequestMarkLifetime = TimeSpan.FromHours(6);

    // The host shutdown timeout has to cover these waits, or a shutdown can cut off the write-back:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/usage-cards/PLAN.md?plain=1#L294-L298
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
    private readonly LiveOwnerRecord? _liveOwner;
    private readonly IPeerTransport? _peerTransport;
    private readonly RemotePeerRegistry? _remotePeers;
    private readonly PeerTelemetryCache? _peerTelemetry;
    private readonly FleetRuntimeConfig? _fleetRuntimeConfig;
    private readonly AppTelemetry? _telemetry;
    private readonly AppEventBus? _eventBus;
    private readonly CiLaneAttributionStore? _attribution;
    private readonly FleetHolderReader _holderReader;

    public QuotaRefresh(
        AccountFiles files,
        RefreshCalls calls,
        RefreshRecords records,
        RefreshGate gate,
        ILogger<QuotaRefresh> logger)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(logger);
        FleetPeers peers = calls.Peers ?? new FleetPeers();
        _pairs = files.Pairs;
        _profiles = files.Profiles;
        _stateFile = files.StateFile;
        _slots = files.Slots;
        _recovery = files.Recovery;
        _usage = calls.Usage;
        _tokens = calls.Tokens;
        _pace = calls.Pace;
        _timeProvider = calls.Clock;
        _liveUsage = calls.LiveUsage;
        _rosterFile = records.RosterFile;
        _state = records.State;
        _cache = records.Cache;
        _budget = records.Budget;
        _attribution = records.Attribution;
        _notifier = records.Notifier;
        _holderReader = records.HolderReader;
        _gate = gate.Gate;
        _logins = gate.Logins;
        _executor = gate.Repair;
        _liveOwner = gate.LiveOwner;
        _gateWait = gate.Wait ?? _defaultGateWait;
        _peers = peers.Local;
        _peerTransport = peers.Transport;
        _remotePeers = peers.Remote;
        _peerTelemetry = peers.Telemetry;
        _fleetRuntimeConfig = peers.RuntimeConfig;
        _logger = logger;
        _telemetry = calls.Telemetry;
        _eventBus = records.EventBus;

        if (_eventBus is not null)
        {
            _rosterFile.AttachEventBus(_eventBus);
            _state.AttachEventBus(_eventBus);
        }

        if (_attribution is not null)
        {
            _rosterFile.RegisterChangeObserver(OnRosterChangedForAttribution);
        }
    }

    public async Task RunAsync(RefreshRequest request, CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(request);
        using System.Diagnostics.Activity? activity = _telemetry?.StartActivity("quota.refresh_pass");
        Dictionary<RefreshOutcomeKind, int> summary = [];
        bool emitRefreshState = _eventBus is not null && !_state.InProgress;
        if (emitRefreshState)
        {
            _ = _eventBus!.Publish(AppEventTypes.RefreshState, new JsonObject
            {
                ["inProgress"] = true,
            });
        }

        try
        {
            await RunCandidatesAsync(request, summary, stopping);
            if (request.Account is null && request.ActiveAccounts is null && !stopping.IsCancellationRequested)
            {
                Roster freshRoster = await _rosterFile.ReadAsync(stopping);
                await RecordAlertsAsync(freshRoster, stopping);
            }
        }
        catch (OperationCanceledException exception) when (stopping.IsCancellationRequested)
        {
            _ = exception;
        }
#pragma warning disable CA1031 // A failed pass must still record its summary and leave the worker running; the failure is logged.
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

            if (emitRefreshState)
            {
                _ = _eventBus!.Publish(AppEventTypes.RefreshState, new JsonObject
                {
                    ["inProgress"] = false,
                });
            }
        }
    }

    private async Task RunCandidatesAsync(RefreshRequest request, Dictionary<RefreshOutcomeKind, int> summary, CancellationToken stopping)
    {
        (IReadOnlyList<Candidate> candidates, Roster roster) = await CandidatesAsync(request, summary, stopping);
        bool ended = false;
        bool sentRead = false;
        foreach (Candidate candidate in candidates)
        {
            if (stopping.IsCancellationRequested || (request.ActiveAccounts is not null && ended))
            {
                break;
            }

            if (request.ActiveAccounts is not null && !ActiveRefreshAllowed(roster, candidate))
            {
                continue;
            }

            Turn turn = ended ? new Turn(LockedOut()) : await TurnAsync(candidate, sentRead, stopping);
            Record(candidate.Email, turn.Outcome, summary);
            ended |= turn.EndsPass;
            sentRead |= turn.SentRead;
        }
    }

    private bool ActiveRefreshAllowed(Roster roster, Candidate candidate)
    {
        RosterEntry? entry = roster.Find(candidate.Email);
        if (entry is { HasTokenHalf: true })
        {
            return _fleetRuntimeConfig?.CiAutomation.ActiveRefreshEnabled == true;
        }

        if (entry is { BacksCiRole: true })
        {
            return _fleetRuntimeConfig?.CiAutomation.ActiveRefreshEnabled == true
                || (_fleetRuntimeConfig?.LocalAutomation.Enabled == true
                    && (candidate.IsLive || candidate.Remote is not null || candidate.LiveOnly));
        }

        return _fleetRuntimeConfig?.LocalAutomation.Enabled == true;
    }

    public async Task<Result<Unit, SwitchRefusal>> RetryPausedLoginAsync(AccountEmail account, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (await FindPausedRetryCandidateAsync(account, now, cancellationToken) is not (string slotPath, CredentialPair pair))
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

            GatedRefresh refreshed = await RefreshUnderGateAsync(account, slotPath, pair);
            if (refreshed.Outcome is null)
            {
                _state.ClearLoginDead(account, pair.Fingerprint);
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

    private async Task RecordAlertsAsync(Roster roster, CancellationToken stopping)
    {
        RosterUsage usage = new(
            roster,
            _state.MergedLimitsFor,
            _timeProvider.GetUtcNow(),
            _state.DisqualifyingFailureFor);
        IReadOnlyList<UsageAlert> alerts = UsageAlerts.Evaluate(usage);
        IReadOnlyList<UsageAlert>? previous = _state.Alerts?.Alerts;
        _state.RecordAlerts(alerts, usage.Now);
        if (_eventBus is not null && !AlertsEquivalent(previous, alerts))
        {
            _ = _eventBus.Publish(AppEventTypes.AlertsChanged, new JsonObject
            {
                ["count"] = alerts.Count,
            });
        }

        if (_notifier is not null)
        {
            IReadOnlyList<FleetHolder> activeHolders = await _holderReader.ReadActiveHoldersAsync(stopping);
            await _notifier.NotifyAsync(alerts, usage, stopping, activeHolders, SpareRules);
        }
    }

    private static bool AlertsEquivalent(IReadOnlyList<UsageAlert>? previous, IReadOnlyList<UsageAlert> current) =>
        previous is not null && previous.SequenceEqual(current);

    private void OnRosterChangedForAttribution(Roster before, Roster after, bool rolesChanged)
    {
        if (!rolesChanged || _attribution is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _attribution.HandleRoleTransitionAsync(
                    before,
                    after,
                    email => _state.MergedFor(email)?.Merged ?? _state.LatestFor(email),
                    CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogAttributionTransitionFailed(exception.GetType().Name);
            }
        }, CancellationToken.None);
    }

    private async Task<RefreshTokenFingerprint?> LiveFingerprintAsync(CancellationToken stopping) =>
        (await _pairs.TryReadLiveAsync(stopping))?.Fingerprint;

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

            if (candidate.RemoteMeshPeer is RemotePeerConfiguration meshPeer)
            {
                return await RemoteMeshReadAsync(candidate, meshPeer, sentRead, stopping);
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

            if (pair.AccessTokenExpiresAt > now)
            {
                return await ReadAsync(candidate, pair, sentRead, retried: false, stopping);
            }

            return candidate.IsLive
                ? await ReadExpiredLiveViaCliAsync(candidate, pair, sentRead, stopping)
                : await RefreshThenReadAsync(candidate, pair, sentRead, stopping);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogTurnFailed(candidate.Email.Value, exception.GetType().Name);
            LogTurnFailedDetail(candidate.Email.Value, exception);
            return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedTransport));
        }
    }

    private async Task<Turn> RefreshThenReadAsync(Candidate candidate, CredentialPair expired, bool sentRead, CancellationToken stopping)
    {
        if (!_budget.TryReserve(candidate.Email))
        {
            return new Turn(BudgetRefused(candidate.Email));
        }

        GatedRefresh refreshed = await RefreshUnderGateAsync(candidate.Email, candidate.FolderPath!, expired);
        if (refreshed.Outcome is not RefreshOutcome refused)
        {
            return await ReadAsync(candidate, refreshed.Pair!, sentRead, retried: true, stopping);
        }

        if (refused.Kind == RefreshOutcomeKind.Skipped)
        {
            _budget.Release(candidate.Email);
        }

        return new Turn(refused, refreshed.EndsPass);
    }

    private async Task<Turn> ReadAsync(Candidate candidate, CredentialPair pair, bool sentRead, bool retried, CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        if (!retried && !_budget.TryReserve(candidate.Email))
        {
            return new Turn(BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await PaceReadAsync(candidate.Email, releaseOnCancel: !retried, stopping);
        }

        LiveRead? live = candidate.IsLive
            ? await LiveUsageRead.ReadAsync(_liveUsage, _usage(), LiveSeatOf(candidate.Email, pair), _logger, stopping)
            : null;
        Result<JsonDocument, UsageReadFailure> read = live?.Read ?? await _usage().ReadUsageAsync(pair.AccessToken, stopping);
        if (read.IsFailure)
        {
            return await FailedReadAsync(candidate, read.Error, retried, stopping);
        }

        using JsonDocument body = read.Value;
        return await RecordReadAsync(candidate.Email, body.RootElement, live?.CapturedAt, RefreshMessages.Read);
    }

    private async Task PaceReadAsync(AccountEmail account, bool releaseOnCancel, CancellationToken stopping)
    {
        try
        {
            await _pace(_spacing, stopping);
        }
        catch (OperationCanceledException) when (releaseOnCancel)
        {
            _budget.Release(account);
            throw;
        }
    }

    private async Task<Turn> RecordReadAsync(AccountEmail account, JsonElement body, DateTimeOffset? capturedAt, string message)
    {
        Result<IReadOnlyList<UsageLimit>, string> limits = UsageResponseParser.ParseLimits(body);
        if (limits.IsFailure)
        {
            LogReadUnparsable(account.Value, limits.Error);
            return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedMalformed), SentRead: true);
        }

        UsageSnapshot snapshot = new(
            account,
            capturedAt ?? _timeProvider.GetUtcNow(),
            QuotaSource.OnDemandRefresh,
            limits.Value,
            UsageResponseParser.ParseExtraUsage(body));
        _state.RecordSnapshot(snapshot);
        await _cache.SaveAsync(account, snapshot);
        await NotifySnapshotObservedAsync(account, snapshot);
        return new Turn(Outcome(RefreshOutcomeKind.Read, message), SentRead: true);
    }

    private Turn RateLimitedTurn(AccountEmail account, TimeSpan? retryAfterHeader)
    {
        TimeSpan retryAfter = Lockout(retryAfterHeader);
        DateTimeOffset until = _timeProvider.GetUtcNow() + retryAfter;
        _budget.RecordLockout(account, retryAfter);
        _state.UsageLockedUntil = until;
        LogRateLimited(account.Value, (int)retryAfter.TotalSeconds);
        return new Turn(
            Outcome(RefreshOutcomeKind.RateLimited, RefreshMessages.RateLimited(retryAfter), until),
            EndsPass: true,
            SentRead: true);
    }

    private LiveUsageSeat LiveSeatOf(AccountEmail email, CredentialPair pair) => new(email, pair.AccessToken, LiveAccountAsync);

    private async Task<AccountEmail?> LiveAccountAsync(CancellationToken cancellationToken) =>
        (await _stateFile.ReadAccountBlockAsync(cancellationToken))?.Email;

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
                        : await ReadAsync(candidate, refreshed.Pair!, sentRead: false, retried: true, stopping);
                }

            case UsageReadFailureKind.Unauthorized:
                return new Turn(Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedUnauthorized), SentRead: true);

            case UsageReadFailureKind.RateLimited:
                return RateLimitedTurn(candidate.Email, failure.RetryAfter);

            default:
                LogReadFailed(candidate.Email.Value, failure.Kind.ToString(), failure.Detail);
                return new Turn(
                    Outcome(
                        RefreshOutcomeKind.ReadFailed,
                        failure.Kind == UsageReadFailureKind.MalformedBody ? RefreshMessages.ReadFailedMalformed : RefreshMessages.ReadFailedTransport),
                    SentRead: true);
        }
    }

    private async Task<RefreshOutcome?> RestoreUnderGateAsync(string folder)
    {
        using IDisposable? permit = await _gate.TryAcquireAsync(_gateWait, CancellationToken.None);
        if (permit is null)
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

            // Rotation invalidates the token this sends, so a cancellation before the write-back would lose the login:
            // https://www.rfc-editor.org/rfc/rfc9700#section-4.14.2
            Result<RefreshedTokens, UsageReadFailure> refreshed = await _tokens().RefreshAsync(current.RefreshToken, CancellationToken.None);
            if (refreshed.IsSuccess)
            {
                _state.ClearRefreshBadRequests(account, current.Fingerprint);
                CredentialPair rotated = Rotate(current, refreshed.Value);
                try
                {
                    return await WriteBackAsync(folder, current, rotated);
                }
#pragma warning disable CA1031 // The old refresh token is already spent, so any failure must still save the rotated pair; it is logged here.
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

    private async Task<GatedRefresh> WriteBackAsync(string folder, CredentialPair current, CredentialPair rotated)
    {
        string name = FolderName(folder);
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
                        LogRotated(name, current.Fingerprint.Sha256Hex[..12], rotated.Fingerprint.Sha256Hex[..12]);
                    }

                    return new GatedRefresh(Outcome: null, rotated);
                }

                LogWriteBackRefused(name, written.Error);
                return await StrandAsync(folder, current.Fingerprint, rotated);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                transient = exception;
            }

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

    private static TimeSpan Jittered(TimeSpan backoff) =>
        backoff * (1.0 + (RandomNumberGenerator.GetInt32(-200, 201) / 1000.0));

    private static TimeSpan Lockout(TimeSpan? retryAfter)
    {
        if (retryAfter is not TimeSpan wait || wait <= TimeSpan.Zero)
        {
            return _lockoutFloor;
        }

        return wait > AnthropicEndpoints.MaximumRetryAfter
            ? AnthropicEndpoints.MaximumRetryAfter
            : wait;
    }

    private string FolderName(string folderPath) =>
        SessionFamilyStore.SlotKey(_profiles.ProfilesRoot, folderPath);

    private RefreshOutcome Outcome(RefreshOutcomeKind kind, string message, DateTimeOffset? retryAt = null) =>
        new(kind, message, retryAt, _timeProvider.GetUtcNow());

    private GatedRefresh Refused(RefreshOutcomeKind kind, string message) =>
        new(Outcome(kind, message), Pair: null);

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

    private DateTimeOffset? LastReadAt(AccountEmail account) =>
        _state.LatestFor(account) is { Source: QuotaSource.OnDemandRefresh or QuotaSource.Cached } snapshot
            ? snapshot.CapturedAt
            : null;

    private void Record(AccountEmail account, RefreshOutcome outcome, Dictionary<RefreshOutcomeKind, int> summary)
    {
        _state.RecordOutcome(account, outcome);
        RecordOutcomeTelemetry(account, outcome);
        summary[outcome.Kind] = summary.GetValueOrDefault(outcome.Kind) + 1;
    }

    private sealed record Candidate(
        AccountEmail Email,
        string? FolderPath,
        bool IsLive,
        Peer? Remote = null,
        RefreshTokenFingerprint? Expected = null,
        RemotePeerConfiguration? RemoteMeshPeer = null,
        bool LiveOnly = false);

    private sealed record Turn(RefreshOutcome Outcome, bool EndsPass = false, bool SentRead = false);

    private sealed record GatedRefresh(RefreshOutcome? Outcome, CredentialPair? Pair, bool EndsPass = false);
}
