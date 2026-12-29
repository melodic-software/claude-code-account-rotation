using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class QuotaRefresh
{
    internal const int BadRequestsBeforeDead = 3;

    internal static readonly TimeSpan BadRequestMarkLifetime = TimeSpan.FromHours(6);

    // The host shutdown timeout has to cover these waits, or a shutdown can cut off the write-back:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/usage-cards/PLAN.md?plain=1#L294-L298
    private static readonly TimeSpan[] _writeBackBackoff =
        [TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1)];

    private readonly QuotaRefreshContext _context;
    private readonly QuotaRefreshTelemetry _telemetry;
    private readonly QuotaRefreshCandidateSelector _candidates;
    private readonly QuotaRefreshRemoteReader _remote;
    private readonly ILogger<QuotaRefresh> _logger;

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
        _logger = logger;
        _context = new QuotaRefreshContext(files, calls, records, gate, logger);
        _telemetry = new QuotaRefreshTelemetry(_context);
        _candidates = new QuotaRefreshCandidateSelector(_context, _telemetry);
        _remote = new QuotaRefreshRemoteReader(_context, _telemetry, RecordReadAsync);
        _telemetry.AttachSubscriptions();
    }

    public async Task RunAsync(RefreshRequest request, CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(request);
        using System.Diagnostics.Activity? activity = _context.Calls.Telemetry?.StartActivity("quota.refresh_pass");
        Dictionary<RefreshOutcomeKind, int> summary = [];
        AppEventBus? eventBus = _context.Records.EventBus;
        bool emitRefreshState = eventBus is not null && !_context.Records.State.InProgress;
        if (emitRefreshState)
        {
            _ = eventBus!.Publish(AppEventTypes.RefreshState, new JsonObject
            {
                ["inProgress"] = true,
            });
        }

        try
        {
            await RunCandidatesAsync(request, summary, stopping);
            if (request.Account is null && request.ActiveAccounts is null && !stopping.IsCancellationRequested)
            {
                Roster freshRoster = await _context.Records.RosterFile.ReadAsync(stopping);
                await _telemetry.RecordAlertsAsync(freshRoster, stopping);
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
                _context.Records.State.RecordPassSummary(summary);
            }

            if (emitRefreshState)
            {
                _ = eventBus!.Publish(AppEventTypes.RefreshState, new JsonObject
                {
                    ["inProgress"] = false,
                });
            }
        }
    }

    public async Task<Result<Unit, SwitchRefusal>> RetryPausedLoginAsync(AccountEmail account, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _context.Calls.Clock.GetUtcNow();
        if (await _remote.FindPausedRetryCandidateAsync(account, now, cancellationToken) is not (string slotPath, CredentialPair pair))
        {
            return Result<Unit, SwitchRefusal>.Success(Unit.Value);
        }

        if (!_context.Records.State.TryBeginRun())
        {
            return Result<Unit, SwitchRefusal>.Failure(SwitchRefusal.RefreshInProgress);
        }

        try
        {
            if (_context.Records.State.LockedUntil(now) is not null || !_context.Records.Budget.TryReserve(account))
            {
                LogPausedRetryNotSent(account.Value, "the request budget or a rate-limit lockout refused it");
                return Result<Unit, SwitchRefusal>.Failure(SwitchRefusal.LoginRetryNotSent);
            }

            GatedRefresh refreshed = await RefreshUnderGateAsync(account, slotPath, pair);
            if (refreshed.Outcome is null)
            {
                _context.Records.State.ClearLoginDead(account, pair.Fingerprint);
                LogPausedRetrySucceeded(account.Value);
                return Result<Unit, SwitchRefusal>.Success(Unit.Value);
            }

            RefreshOutcome outcome = refreshed.Outcome;
            if (outcome.Kind == RefreshOutcomeKind.Skipped)
            {
                _context.Records.Budget.Release(account);
            }

            _context.Records.State.RecordOutcome(account, outcome);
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
            _context.Records.State.EndRun();
        }
    }

    private async Task RunCandidatesAsync(RefreshRequest request, Dictionary<RefreshOutcomeKind, int> summary, CancellationToken stopping)
    {
        (IReadOnlyList<QuotaRefreshCandidate> candidates, Roster roster) = await _candidates.CandidatesAsync(request, summary, stopping);
        bool ended = false;
        bool sentRead = false;
        foreach (QuotaRefreshCandidate candidate in candidates)
        {
            if (stopping.IsCancellationRequested || (request.ActiveAccounts is not null && ended))
            {
                break;
            }

            if (request.ActiveAccounts is not null && !_candidates.ActiveRefreshAllowed(roster, candidate))
            {
                continue;
            }

            QuotaRefreshTurn turn = ended ? new QuotaRefreshTurn(_context.LockedOut()) : await TurnAsync(candidate, sentRead, stopping);
            _telemetry.Record(candidate.Email, turn.Outcome, summary);
            ended |= turn.EndsPass;
            sentRead |= turn.SentRead;
        }
    }

    private async Task<QuotaRefreshTurn> TurnAsync(QuotaRefreshCandidate candidate, bool sentRead, CancellationToken stopping)
    {
        try
        {
            DateTimeOffset now = _context.Calls.Clock.GetUtcNow();
            if (_context.Records.State.LockedUntil(now) is not null)
            {
                return new QuotaRefreshTurn(_context.LockedOut());
            }

            if (candidate.Remote is Peer remote)
            {
                return await _remote.RemoteReadAsync(candidate, remote, sentRead, stopping);
            }

            if (candidate.RemoteMeshPeer is RemotePeerConfiguration meshPeer)
            {
                return await _remote.RemoteMeshReadAsync(candidate, meshPeer, sentRead, stopping);
            }

            if (!candidate.IsLive
                && candidate.FolderPath is string stranded
                && _context.Files.Recovery.HasRecoveryFor(stranded)
                && await RestoreUnderGateAsync(stranded) is RefreshOutcome blocked)
            {
                return new QuotaRefreshTurn(blocked);
            }

            CredentialPair? pair = candidate.IsLive
                ? await _context.Files.Pairs.ReadLiveAsync(stopping)
                : await _context.Files.Pairs.ReadParkedAsync(candidate.FolderPath!, stopping);
            if (pair is null)
            {
                return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin));
            }

            if (!candidate.IsLive && _context.Records.State.IsLoginDead(candidate.Email, pair.Fingerprint, now))
            {
                return new QuotaRefreshTurn(_context.Outcome(
                    RefreshOutcomeKind.LoginDead,
                    _context.Records.State.IsLoginRejected(candidate.Email, pair.Fingerprint) ? RefreshMessages.LoginDead : RefreshMessages.LoginPresumedDead));
            }

            if (pair.AccessTokenExpiresAt > now)
            {
                return await ReadAsync(candidate, pair, sentRead, retried: false, stopping);
            }

            return candidate.IsLive
                ? await _remote.ReadExpiredLiveViaCliAsync(candidate, pair, sentRead, stopping)
                : await RefreshThenReadAsync(candidate, pair, sentRead, stopping);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogTurnFailed(candidate.Email.Value, exception.GetType().Name);
            LogTurnFailedDetail(candidate.Email.Value, exception);
            return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedTransport));
        }
    }

    private async Task<QuotaRefreshTurn> RefreshThenReadAsync(QuotaRefreshCandidate candidate, CredentialPair expired, bool sentRead, CancellationToken stopping)
    {
        if (!_context.Records.Budget.TryReserve(candidate.Email))
        {
            return new QuotaRefreshTurn(_context.BudgetRefused(candidate.Email));
        }

        GatedRefresh refreshed = await RefreshUnderGateAsync(candidate.Email, candidate.FolderPath!, expired);
        if (refreshed.Outcome is not RefreshOutcome refused)
        {
            return await ReadAsync(candidate, refreshed.Pair!, sentRead, retried: true, stopping);
        }

        if (refused.Kind == RefreshOutcomeKind.Skipped)
        {
            _context.Records.Budget.Release(candidate.Email);
        }

        return new QuotaRefreshTurn(refused, refreshed.EndsPass);
    }

    private async Task<QuotaRefreshTurn> ReadAsync(QuotaRefreshCandidate candidate, CredentialPair pair, bool sentRead, bool retried, CancellationToken stopping)
    {
        stopping.ThrowIfCancellationRequested();
        if (!retried && !_context.Records.Budget.TryReserve(candidate.Email))
        {
            return new QuotaRefreshTurn(_context.BudgetRefused(candidate.Email));
        }

        if (sentRead)
        {
            await _context.PaceReadAsync(candidate.Email, releaseOnCancel: !retried, stopping);
        }

        LiveRead? live = candidate.IsLive
            ? await LiveUsageRead.ReadAsync(_context.Calls.LiveUsage, _context.Calls.Usage(), _context.LiveSeatOf(candidate.Email, pair), _logger, stopping)
            : null;
        Result<JsonDocument, UsageReadFailure> read = live?.Read ?? await _context.Calls.Usage().ReadUsageAsync(pair.AccessToken, stopping);
        if (read.IsFailure)
        {
            return await FailedReadAsync(candidate, read.Error, retried, stopping);
        }

        using JsonDocument body = read.Value;
        return await RecordReadAsync(candidate.Email, body.RootElement, live?.CapturedAt, RefreshMessages.Read);
    }

    private async Task<QuotaRefreshTurn> RecordReadAsync(AccountEmail account, JsonElement body, DateTimeOffset? capturedAt, string message)
    {
        Result<IReadOnlyList<UsageLimit>, string> limits = UsageResponseParser.ParseLimits(body);
        if (limits.IsFailure)
        {
            LogReadUnparsable(account.Value, limits.Error);
            return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedMalformed), SentRead: true);
        }

        UsageSnapshot snapshot = new(
            account,
            capturedAt ?? _context.Calls.Clock.GetUtcNow(),
            QuotaSource.OnDemandRefresh,
            limits.Value,
            UsageResponseParser.ParseExtraUsage(body));
        _context.Records.State.RecordSnapshot(snapshot);
        await _context.Records.Cache.SaveAsync(account, snapshot);
        await _telemetry.NotifySnapshotObservedAsync(account, snapshot);
        return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.Read, message), SentRead: true);
    }

    private async Task<QuotaRefreshTurn> FailedReadAsync(QuotaRefreshCandidate candidate, UsageReadFailure failure, bool retried, CancellationToken stopping)
    {
        switch (failure.Kind)
        {
            case UsageReadFailureKind.Unauthorized when candidate.IsLive:
                _context.Records.Budget.RecordUnauthorized(candidate.Email);
                return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.SessionWillRefresh, RefreshMessages.SessionWillRefresh), SentRead: true);

            case UsageReadFailureKind.Unauthorized when !retried:
                {
                    CredentialPair? current = await _context.Files.Pairs.ReadParkedAsync(candidate.FolderPath!, stopping);
                    if (current is null)
                    {
                        return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.NeedsLogin, RefreshMessages.NeedsLogin), SentRead: true);
                    }

                    GatedRefresh refreshed = await RefreshUnderGateAsync(candidate.Email, candidate.FolderPath!, current);
                    return refreshed.Outcome is RefreshOutcome refused
                        ? new QuotaRefreshTurn(refused, refreshed.EndsPass, SentRead: true)
                        : await ReadAsync(candidate, refreshed.Pair!, sentRead: false, retried: true, stopping);
                }

            case UsageReadFailureKind.Unauthorized:
                return new QuotaRefreshTurn(_context.Outcome(RefreshOutcomeKind.ReadFailed, RefreshMessages.ReadFailedUnauthorized), SentRead: true);

            case UsageReadFailureKind.RateLimited:
                return _telemetry.RateLimitedTurn(candidate.Email, failure.RetryAfter);

            default:
                _telemetry.LogUsageReadFailed(candidate.Email.Value, failure.Kind.ToString(), failure.Detail);
                return new QuotaRefreshTurn(
                    _context.Outcome(
                        RefreshOutcomeKind.ReadFailed,
                        failure.Kind == UsageReadFailureKind.MalformedBody ? RefreshMessages.ReadFailedMalformed : RefreshMessages.ReadFailedTransport),
                    SentRead: true);
        }
    }

    private async Task<RefreshOutcome?> RestoreUnderGateAsync(string folder)
    {
        using IDisposable? permit = await _context.Gate.Gate.TryAcquireAsync(_context.GateWait, CancellationToken.None);
        if (permit is null)
        {
            return _context.Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.MutationInProgress);
        }

        if (_context.Gate.Logins.IsRunningAgainst(folder))
        {
            return _context.Outcome(RefreshOutcomeKind.Skipped, RefreshMessages.LoginInProgress);
        }

        return await _context.Files.Recovery.RestoreAsync(folder, CancellationToken.None)
            ? null
            : _context.Outcome(RefreshOutcomeKind.Stranded, RefreshMessages.Stranded);
    }

    private async Task<GatedRefresh> RefreshUnderGateAsync(AccountEmail account, string folder, CredentialPair before)
    {
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _context.Gate.Gate.AcquireAsync(_context.GateWait, CancellationToken.None);
            }
            catch (TimeoutException)
            {
                return _context.Refused(RefreshOutcomeKind.Skipped, RefreshMessages.MutationInProgress);
            }

            if (_context.Gate.Logins.IsRunningAgainst(folder))
            {
                return _context.Refused(RefreshOutcomeKind.Skipped, RefreshMessages.LoginInProgress);
            }

            CredentialPair? current = await _context.Files.Pairs.ReadParkedAsync(folder, CancellationToken.None);
            if (current is null || current.Fingerprint != before.Fingerprint)
            {
                return _context.Refused(RefreshOutcomeKind.Skipped, RefreshMessages.PairChanged);
            }

            // Rotation invalidates the token this sends, so a cancellation before the write-back would lose the login:
            // https://www.rfc-editor.org/rfc/rfc9700#section-4.14.2
            Result<RefreshedTokens, UsageReadFailure> refreshed = await _context.Calls.Tokens().RefreshAsync(current.RefreshToken, CancellationToken.None);
            if (refreshed.IsSuccess)
            {
                _context.Records.State.ClearRefreshBadRequests(account, current.Fingerprint);
                CredentialPair rotated = Rotate(current, refreshed.Value);
                try
                {
                    return await WriteBackAsync(folder, current, rotated);
                }
#pragma warning disable CA1031 // The old refresh token is already spent, so any failure must still save the rotated pair; it is logged here.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    string name = _context.FolderName(folder);
                    LogWriteBackFailed(name, exception.GetType().Name);
                    LogWriteBackFailedDetail(name, exception);
                    return await StrandAsync(folder, current.Fingerprint, rotated);
                }
            }

            if (refreshed.Error.Kind == UsageReadFailureKind.RateLimited)
            {
                TimeSpan retryAfter = QuotaRefreshContext.Lockout(refreshed.Error.RetryAfter);
                DateTimeOffset until = _context.Calls.Clock.GetUtcNow() + retryAfter;
                _context.Records.State.TokenLockedUntil = until;
                LogTokenHostRateLimited((int)retryAfter.TotalSeconds);
                return new GatedRefresh(
                    _context.Outcome(RefreshOutcomeKind.RateLimited, RefreshMessages.RateLimited(retryAfter), until),
                    Pair: null,
                    EndsPass: true);
            }

            if (refreshed.Error.Kind == UsageReadFailureKind.RefreshBadRequest)
            {
                int run = _context.Records.State.RecordRefreshBadRequest(account, current.Fingerprint);
                LogRefreshBadRequest(account.Value, _context.FolderName(folder), refreshed.Error.Detail, run, BadRequestsBeforeDead);
                if (run < BadRequestsBeforeDead)
                {
                    return _context.Refused(RefreshOutcomeKind.TokenRefreshFailed, RefreshMessages.TokenRefreshFailed);
                }

                _context.Records.State.RecordLoginDead(account, current.Fingerprint, _context.Calls.Clock.GetUtcNow() + BadRequestMarkLifetime);
                LogLoginPresumedDead(account.Value, _context.FolderName(folder), run, (int)BadRequestMarkLifetime.TotalHours);
                return _context.Refused(RefreshOutcomeKind.LoginDead, RefreshMessages.LoginPresumedDead);
            }

            if (refreshed.Error.Kind == UsageReadFailureKind.LoginRejected)
            {
                _context.Records.State.RecordLoginDead(account, current.Fingerprint);
                LogLoginRejected(account.Value, _context.FolderName(folder), refreshed.Error.Detail);
                return _context.Refused(RefreshOutcomeKind.LoginDead, RefreshMessages.LoginDead);
            }

            LogTokenRefreshFailed(_context.FolderName(folder), refreshed.Error.Kind.ToString(), refreshed.Error.Detail);
            return _context.Refused(RefreshOutcomeKind.TokenRefreshFailed, RefreshMessages.TokenRefreshFailed);
        }
        finally
        {
            permit?.Dispose();
        }
    }

    private async Task<GatedRefresh> WriteBackAsync(string folder, CredentialPair current, CredentialPair rotated)
    {
        string name = _context.FolderName(folder);
        for (int attempt = 1; attempt <= _writeBackBackoff.Length; attempt++)
        {
            Exception transient;
            try
            {
                Result<Unit, string> written = await _context.Files.Pairs.WriteParkedAsync(folder, rotated, current.Fingerprint, CancellationToken.None);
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
            await _context.Calls.Pace(Jittered(_writeBackBackoff[attempt - 1]), CancellationToken.None);
        }

        return await StrandAsync(folder, current.Fingerprint, rotated);
    }

    private async Task<GatedRefresh> StrandAsync(string folder, RefreshTokenFingerprint expected, CredentialPair rotated)
    {
        if (await _context.Files.Recovery.WriteAsync(folder, expected, rotated, CancellationToken.None))
        {
            return _context.Refused(RefreshOutcomeKind.Stranded, RefreshMessages.Stranded);
        }

        LogLost(_context.FolderName(folder), expected.Sha256Hex[..12], rotated.Fingerprint.Sha256Hex[..12]);
        return _context.Refused(RefreshOutcomeKind.Lost, RefreshMessages.Lost);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage response for {Account} did not parse: {Reason}")]
    private partial void LogReadUnparsable(string account, string reason);
}
