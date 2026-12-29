using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed partial class ClaudeCliLoginSessionRunner : ILoginSessionRunner, ISessionFamilyLoginRunner, IDisposable
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan CompletedSessionRetention = SessionLifetime;

    internal static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan GateWait = TimeSpan.FromSeconds(30);

    internal const string BusyMessage = "another credential change is in progress; try the login again in a moment";

    private static readonly TimeSpan _replyBudget = TimeSpan.FromSeconds(45);

    private const string RejectedMessage = "That code was rejected. Copy the whole code from the browser and paste it again.";
    private const string ExpiredMessage = "This login expired after ten minutes. Start it again.";
    private const string CancelledMessage = "This login was cancelled. Start it again.";
    private const string AlreadyRunningPhrase = " is already running";
    private const string EndedMessage = "The login ended without writing a credential file. Start it again.";
    private const string ResidueKeptMessage = "The login wrote credentials but named no account, so the folder was left exactly as it is.";
    private const string EndedKeptMessage =
        "The login ended without writing new credentials; the earlier login in that folder was left as it was. Start it again.";
    private const string ExpiredKeptMessage =
        "This login expired after ten minutes; the earlier login in that folder was left as it was. Start it again.";
    private const string UnreadablePairAtStartReason =
        "the credentials already in that folder could not be read, so a new login there could not be told apart from them; try again in a moment";
    private const string UnreadablePairMessage =
        "The credentials in that folder could not be read after the login ended, so what it wrote could not be told from what was"
        + " there before, and nothing was deleted. Remove the account from the roster, which logs it out and deletes its folder, before switching to it.";
    private const string UnjudgedKeptMessage =
        "What kind of account signed in could not be checked, and the folder held a login before this one, so its credentials were"
        + " left in place rather than deleted. Remove the account from the roster, which logs it out and deletes its folder, before switching to it.";

    internal const string RefusedPrefix = "That login was refused: ";
    internal const string UnreadableTierReason =
        "the CLI did not report what kind of account signed in, and a tier that cannot be read is refused rather than admitted";
    internal const string UnnamedAddressReason =
        "the CLI did not report which address signed in, and a login that cannot be tied to this row is refused rather than admitted";
    private const string PickMaxRetry = " Log in again and pick the Max account at the sign-in step.";
    private const string LoggedOutSuffix =
        ". The credentials it wrote were logged out with `claude auth logout` and deleted, so nothing joined the rotation; that refresh token may still stay valid server-side until its login expires.";
    private const string LogoutFailedSuffix =
        ". The credentials it wrote were deleted, but `claude auth logout` failed, so that refresh token stays valid until its login expires.";
    private const string NotDeletedSuffix =
        ". The credentials it wrote could not be deleted; remove the account from the roster before switching to anything.";
    private const string OtherAccountNotLoggedOut =
        " `claude auth logout` is never run against another account's login, so that refresh token stays valid until its login expires.";
    private const string OtherAccountDeletedSuffix =
        ". The credentials it wrote were deleted, so nothing joined the rotation." + OtherAccountNotLoggedOut;
    private const string RestoredSuffix =
        ". The credentials it wrote were removed, and the login that folder held before was put back." + OtherAccountNotLoggedOut;
    private const string NotRestoredSuffix =
        ". The login that folder held before could not be put back; remove the account from the roster before switching to anything.";
    private const string UnjudgedMessage =
        "Another credential change held the lock, so what kind of account signed in could not be checked."
        + " Remove the account from the roster, which logs it out and deletes its folder, before switching to it.";
    private const string FaultedMessage =
        "Judging what kind of account signed in failed, so the credentials in that folder were left in place."
        + " Remove the account from the roster, which logs it out and deletes its folder, before switching to it.";
    private const string NoUrlMessage = "the CLI printed no sign-in URL; run `claude auth login` by hand once to see what it says";
    private const string PumpFaultedMessage = "The login stopped unexpectedly. Start it again.";

    private readonly LoginChildFactory _start;
    private readonly ProfileFolderStore _profiles;
    private readonly ClaudeStateFile _stateFile;
    private readonly CredentialMutationGate _gate;
    private readonly IClaudeCliAuthStatus _authStatus;
    private readonly IClaudeCliLogout _logout;
    private readonly TimeProvider _clock;
    private readonly ILogger<ClaudeCliLoginSessionRunner> _logger;
    private readonly SubscriptionTierPolicy _tierPolicy;
    private readonly ClaudeCliSessionFamilyStarter _sessionFamilyStarter;
    private readonly ConcurrentDictionary<string, ClaudeCliLoginSession> _sessions = new(StringComparer.Ordinal);
    private int _disposed;

    public ClaudeCliLoginSessionRunner(
        LoginCommands commands,
        LoginFolders folders,
        CredentialMutationGate gate,
        TimeProvider clock,
        ILogger<ClaudeCliLoginSessionRunner> logger)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _start = commands.Start;
        _authStatus = commands.AuthStatus;
        _logout = commands.Logout;
        _profiles = folders.Profiles;
        _stateFile = folders.StateFile;
        _gate = gate;
        _clock = clock;
        _logger = logger;
        _tierPolicy = commands.TierPolicy ?? SubscriptionTierPolicy.Default;
        _sessionFamilyStarter = new ClaudeCliSessionFamilyStarter(
            commands,
            folders,
            gate,
            new LoginSessionCallbacks(ClearConflictAsync, RunningAgainst, FindPending, StartAndLaunch, SignInSnapshotAsync));
    }

    public static string[] Arguments(AccountEmail email) => ["auth", "login", "--email", email.Value];

    public static bool IsAlreadyRunningError(string error) =>
        error.Contains(AlreadyRunningPhrase, StringComparison.Ordinal);

    public Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken) =>
        StartAsync(email, folderPath, replace: false, cancellationToken);

    public async Task<Result<LoginSession, string>> StartAsync(
        AccountEmail email,
        string folderPath,
        bool replace,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        string folder = Path.GetFullPath(folderPath);
        if (replace && await ClearConflictAsync(() => RunningAgainst(folder), cancellationToken) is string clearError)
        {
            return Result<LoginSession, string>.Failure(clearError);
        }

        ClaudeCliLoginSession session;
        using (IDisposable? permit = await _gate.TryAcquireAsync(GateWait, cancellationToken))
        {
            if (permit is null)
            {
                return Result<LoginSession, string>.Failure(BusyMessage);
            }

            if (RunningAgainst(folder) is ClaudeCliLoginSession running)
            {
                return Result<LoginSession, string>.Failure(FolderAlreadyRunningMessage(running.Email));
            }

            if ((await _stateFile.ReadAccountBlockAsync(cancellationToken))?.Email == email)
            {
                return Result<LoginSession, string>.Failure(
                    "that account is live on this machine; switch away from it before logging it in again");
            }

            byte[]? pairAtStart;
            try
            {
                pairAtStart = await ReadCredentialFileAsync(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Result<LoginSession, string>.Failure(UnreadablePairAtStartReason);
            }

            OAuthAccountBlock? accountAtStart = pairAtStart is null ? null : await ParkedFolderAdmission.ReadAccountAsync(_profiles, folder, CancellationToken.None);
            Result<ILoginChild, string> child = _start(Arguments(email), folder);
            if (child.IsFailure)
            {
                return Result<LoginSession, string>.Failure(child.Error);
            }

            session = new ClaudeCliLoginSession(email, new LoginFolder(LoginSessionId.New(), folder, pairAtStart, accountAtStart), child.Value, _clock);
            Launch(session);
        }

        return await SignInSnapshotAsync(session, cancellationToken);
    }

    public Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        CancellationToken cancellationToken) =>
        StartSessionFamilyAsync(email, familyId, replace: false, cancellationToken);

    public Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        bool replace,
        CancellationToken cancellationToken) =>
        _sessionFamilyStarter.StartSessionFamilyAsync(email, familyId, replace, cancellationToken);

    public bool IsSessionFamilyLoginRunning(AccountEmail email) =>
        _sessionFamilyStarter.IsSessionFamilyLoginRunning(email);

    public async Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken)
    {
        EvictFinishedSessions();
        if (!_sessions.TryGetValue(id.Value, out ClaudeCliLoginSession? session))
        {
            return Result<LoginSession, string>.Failure("no login session with that id is running");
        }

        EnforceExpiry(session);
        if (session.State != LoginSessionState.Pending)
        {
            return Result<LoginSession, string>.Failure("that login session is no longer running; start a new one");
        }

        Result<string, string> typed = LoginChildExtensions.ParseCode(code, "login code");
        if (typed.IsFailure)
        {
            return Result<LoginSession, string>.Failure(typed.Error);
        }

        TaskCompletionSource echo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (session.Sync)
        {
            if (session.Echo is not null)
            {
                return Result<LoginSession, string>.Failure("that login is still checking the last code; wait for its answer before pasting again");
            }

            session.Message = null;
            session.Output.Clear();
            session.Echo = echo;
        }

        try
        {
            await session.Child.WriteCodeAsync(typed.Value, cancellationToken);
            await echo.Task.WaitForReplyAsync(_replyBudget, _clock, cancellationToken);
        }
        finally
        {
            lock (session.Sync)
            {
                if (ReferenceEquals(session.Echo, echo))
                {
                    session.Echo = null;
                }
            }
        }

        return Result<LoginSession, string>.Success(Snapshot(session));
    }

    public bool IsRunningAgainst(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        return RunningAgainst(Path.GetFullPath(folderPath)) is not null;
    }

    public LoginSession? Cancel(LoginSessionId id)
    {
        EvictFinishedSessions();
        if (!_sessions.TryGetValue(id.Value, out ClaudeCliLoginSession? session))
        {
            return null;
        }

        EnforceExpiry(session);
        if (session.State == LoginSessionState.Pending)
        {
            CancelPending(session);
        }

        return Snapshot(session);
    }

    public LoginSession? Status(LoginSessionId id)
    {
        EvictFinishedSessions();
        if (!_sessions.TryGetValue(id.Value, out ClaudeCliLoginSession? session))
        {
            return null;
        }

        EnforceExpiry(session);
        return Snapshot(session);
    }

    internal Task FinishedAsync(LoginSessionId id) =>
        _sessions.TryGetValue(id.Value, out ClaudeCliLoginSession? session)
            ? session.Pump
            : throw new ArgumentException("no login session " + id.Value, nameof(id));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        ClaudeCliLoginSession[] sessions = [.. _sessions.Values];
        foreach (ClaudeCliLoginSession session in sessions)
        {
            Cancel(session);
        }

        WaitForPumps(sessions);

        foreach (ClaudeCliLoginSession session in sessions)
        {
            session.Dispose();
        }

        _sessions.Clear();
    }

    internal static Uri? ExtractAuthorizeUrl(string text)
    {
        foreach (Match match in UrlPattern().Matches(text))
        {
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out Uri? url)
                && url.AbsolutePath.EndsWith("/oauth/authorize", StringComparison.Ordinal))
            {
                return url;
            }
        }

        return null;
    }

    [GeneratedRegex(@"https://[^\s\p{Cc}""'<>]+", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex UrlPattern();

    private async Task<string?> ClearConflictAsync(Func<ClaudeCliLoginSession?> findRunning, CancellationToken cancellationToken)
    {
        ClaudeCliLoginSession? replaced;
        using (IDisposable? permit = await _gate.TryAcquireAsync(GateWait, cancellationToken))
        {
            if (permit is null)
            {
                return BusyMessage;
            }

            if (findRunning() is not ClaudeCliLoginSession running)
            {
                return null;
            }

            CancelPending(running);
            replaced = running;
        }

        await LoginChildExtensions.WaitForSignalAsync(replaced.PumpExited, DisposeWait, _clock, cancellationToken);
        return null;
    }

    private static string FolderAlreadyRunningMessage(AccountEmail email) =>
        "a login for " + email.Value + " is already running against that folder; finish it, cancel it, or let it expire first";

    private ClaudeCliLoginSession StartAndLaunch(
        AccountEmail email,
        LoginFolder folder,
        ILoginChild child,
        FamilySlotDestination? destination)
    {
        ClaudeCliLoginSession session = new(email, folder, child, _clock, destination);
        Launch(session);
        return session;
    }

    private void Launch(ClaudeCliLoginSession session)
    {
        session.Pump = Task.Run(() => PumpAsync(session), CancellationToken.None);
        _sessions[session.Id.Value] = session;
        LogLoginStarted(session.Email.Value);
    }

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Awaits the session's Started TaskCompletionSource signaled by the background pump; this host has no SynchronizationContext.")]
    private async Task<Result<LoginSession, string>> SignInSnapshotAsync(ClaudeCliLoginSession session, CancellationToken cancellationToken)
    {
        await session.Started.Task.WaitForReplyAsync(_replyBudget, _clock, cancellationToken);
        if (session.SignInUrl is null)
        {
            Cancel(session);
            return Result<LoginSession, string>.Failure(NoUrlMessage);
        }

        return Result<LoginSession, string>.Success(Snapshot(session));
    }

    private async Task PumpAsync(ClaudeCliLoginSession session)
    {
        try
        {
            Exception? read = await RunStepAsync(() => ReadLoopAsync(session));
            Exception? kill = await RunStepAsync(() =>
            {
                session.Child.Kill();
                return Task.CompletedTask;
            });
            Exception? finish = await RunStepAsync(() => FinishAsync(session));
            Exception? fault = read ?? kill ?? finish;
            if (fault is not null)
            {
                RecordPumpFault(session, fault);
            }
        }
        finally
        {
            session.Started.TrySetResult();
            session.MarkPumpExited();
        }
    }

    private async Task ReadLoopAsync(ClaudeCliLoginSession session)
    {
        while (true)
        {
            string? chunk = await session.Child.ReadAsync(session.Lifetime.Token);
            if (chunk is null)
            {
                return;
            }

            string seen;
            bool waitingForCodeReply;
            lock (session.Sync)
            {
                session.Output.Append(chunk);
                seen = session.Output.ToString();
                waitingForCodeReply = session.Echo is not null;
            }

            if (session.SignInUrl is null && ExtractAuthorizeUrl(seen) is Uri url)
            {
                session.SignInUrl = SignInUrl.WithLoginHint(url, session.Email);
                session.Started.TrySetResult();
            }

            if (seen.Contains("invalid code", StringComparison.OrdinalIgnoreCase)
                || (waitingForCodeReply && (seen.Contains("invalid format", StringComparison.OrdinalIgnoreCase)
                    || seen.Contains("oauth error", StringComparison.OrdinalIgnoreCase))))
            {
                Settle(session, LoginSessionState.Pending, RejectedMessage);
            }

            if (_clock.GetUtcNow() >= session.ExpiresAt)
            {
                EnforceExpiry(session);
            }
        }
    }

    private static async Task<Exception?> RunStepAsync(Func<Task> step)
    {
        try
        {
            await step();
            return null;
        }
#pragma warning disable CA1031 // The pump steps after a failed one must still run; the caller logs the returned fault.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return IsOrdinaryEnd(exception) ? null : exception;
        }
    }

    private static bool IsOrdinaryEnd(Exception exception) =>
        exception is OperationCanceledException or IOException;

    private void RecordPumpFault(ClaudeCliLoginSession session, Exception exception)
    {
        LogPumpFaulted(session.Email.Value, exception.GetType().Name, exception);
        Settle(session, LoginSessionState.Failed, PumpFaultedMessage, onlyWhilePending: true);
    }

    private async Task FinishAsync(ClaudeCliLoginSession session)
    {
        (LoginSessionState State, string Message, bool OnlyWhilePending, bool RefineExpired) outcome;
        try
        {
            using IDisposable permit = await _gate.AcquireAsync(GateWait, CancellationToken.None);
            outcome = await JudgeFinishedAsync(session);
        }
        catch (TimeoutException)
        {
            outcome = (LoginSessionState.Failed, UnjudgedMessage, false, false);
        }
#pragma warning disable CA1031 // The login session must reach an end state whatever breaks here; the failure is logged below.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogFinishFaulted(session.Email.Value, exception.GetType().Name, exception);
            outcome = (LoginSessionState.Failed, FaultedMessage, false, false);
        }

        Settle(session, outcome.State, outcome.Message, outcome.OnlyWhilePending, outcome.RefineExpired);
    }

    private async Task<(LoginSessionState State, string Message, bool OnlyWhilePending, bool RefineExpired)> JudgeFinishedAsync(ClaudeCliLoginSession session)
    {
        string? digest;
        try
        {
            digest = ClaudeCliLoginSession.Digest(await ReadCredentialFileAsync(session.Folder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (LoginSessionState.Failed, UnreadablePairMessage, false, false);
        }

        if (digest is null)
        {
            if (session.SessionFamily is not null)
            {
                SessionFamilyLoginAdmission.CleanupStagingFolder(session.Folder);
            }

            return Unwritten(session, ExpiredMessage, EndedMessage, refineExpired: false);
        }

        if (digest == session.CredentialFileDigestAtStart)
        {
            return Unwritten(session, ExpiredKeptMessage, EndedKeptMessage, refineExpired: true);
        }

        (LoginSessionState state, string message) = await _sessionFamilyStarter.TryFinishSessionFamilyAsync(session) ?? await AdmitAsync(session);
        return (state, message, false, false);
    }

    private (LoginSessionState State, string Message, bool OnlyWhilePending, bool RefineExpired) Unwritten(
        ClaudeCliLoginSession session,
        string expiredMessage,
        string endedMessage,
        bool refineExpired)
    {
        bool expired = _clock.GetUtcNow() >= session.ExpiresAt;
        return (
            expired ? LoginSessionState.Expired : LoginSessionState.Failed,
            expired ? expiredMessage : endedMessage,
            true,
            expired && refineExpired);
    }

    private static async Task<byte[]?> ReadCredentialFileAsync(string folder)
    {
        string path = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return await SharedFileReader.ReadAllBytesAsync(path, CancellationToken.None);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private async Task<(LoginSessionState State, string Message)> AdmitAsync(ClaudeCliLoginSession session)
    {
        (SubscriptionTierVerdict verdict, string? reason, AccountEmail? signedInAs) =
            await ParkedFolderAdmission.JudgeFreshLoginAsync(session.Folder, _authStatus, _tierPolicy, CancellationToken.None);
        if (signedInAs is AccountEmail other && other != session.Email)
        {
            LogLoginWrongAccount(session.Email.Value, other.Value);
            string refusal = RefusedPrefix + "the browser signed in as " + other.Value + ", not " + session.Email.Value;
            string retry = " Log in again and pick " + session.Email.Value + " at the sign-in step.";
            if (session.CredentialFileAtStart is byte[] held)
            {
                return (LoginSessionState.Failed, refusal + await RestoreAsync(session, held, retry));
            }

            // What `claude auth logout` ends beyond one login is not documented, and this login can be the live account's:
            // https://code.claude.com/docs/en/cli-reference
            return (LoginSessionState.Failed, refusal + await DiscardAsync(session, retry, runLogout: false));
        }

        if (signedInAs is null && verdict == SubscriptionTierVerdict.Admitted)
        {
            (verdict, reason) = (SubscriptionTierVerdict.Unknown, UnnamedAddressReason);
        }

        if (verdict == SubscriptionTierVerdict.Unknown && session.CredentialFileAtStart is not null)
        {
            return (LoginSessionState.Failed, UnjudgedKeptMessage);
        }

        if (verdict == SubscriptionTierVerdict.Admitted)
        {
            bool adopted = await TryAdoptAsync(session);
            return (LoginSessionState.Completed, adopted ? "Logged in as " + session.Email.Value + "." : ResidueKeptMessage);
        }

        return (LoginSessionState.Failed, RefusedPrefix + (reason ?? UnreadableTierReason) + await DiscardAsync(session, PickMaxRetry));
    }

    private async Task<bool> TryAdoptAsync(ClaudeCliLoginSession session)
    {
        try
        {
            return await _profiles.AdoptFreshLoginAsync(session.Folder, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<string> RestoreAsync(ClaudeCliLoginSession session, byte[] held, string retry)
    {
        try
        {
            await AtomicBytesFile.WriteAsync(
                Path.Combine(session.Folder, FileSystemCredentialPairStore.FileName), held, CancellationToken.None);
            if (session.AccountAtStart is OAuthAccountBlock account
                && !File.Exists(Path.Combine(session.Folder, ProfileFolderStore.ProfileFileName)))
            {
                await _profiles.WriteProfileAsync(session.Folder, account, CancellationToken.None);
            }

            _profiles.DiscardLoginResidue(session.Folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return NotRestoredSuffix;
        }

        return RestoredSuffix + retry;
    }

    private async Task<string> DiscardAsync(ClaudeCliLoginSession session, string retry, bool runLogout = true)
    {
        if (SessionFamilyStore.ListFamilyIds(session.Folder).Count <= 1)
        {
            await TryAdoptAsync(session);
        }

        bool loggedOut = runLogout && (await _logout.LogoutAsync(session.Folder, CancellationToken.None)).IsSuccess;
        if (loggedOut)
        {
            LogLogoutCompleted(session.Email.Value);
        }
        else if (runLogout)
        {
            LogLogoutFailed(session.Email.Value);
        }

        try
        {
            await _profiles.DiscardPrimaryLoginAsync(session.Folder, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return NotDeletedSuffix;
        }

        string suffix = (loggedOut, runLogout) switch
        {
            (true, _) => LoggedOutSuffix,
            (false, true) => LogoutFailedSuffix,
            (false, false) => OtherAccountDeletedSuffix,
        };
        return suffix + retry;
    }

    private ClaudeCliLoginSession? RunningAgainst(string folder) =>
        FindPending(running => ClaudeCliUsageReader.SamePath(running.Folder, folder)
            || (running.DestinationSlotFolder is string destination && ClaudeCliUsageReader.SamePath(destination, folder)));

    private ClaudeCliLoginSession? FindPending(Func<ClaudeCliLoginSession, bool> matches)
    {
        EvictFinishedSessions();
        foreach (ClaudeCliLoginSession running in _sessions.Values)
        {
            EnforceExpiry(running);
            if (running.State == LoginSessionState.Pending && matches(running))
            {
                return running;
            }
        }

        return null;
    }

    private void EnforceExpiry(ClaudeCliLoginSession session)
    {
        if (session.State != LoginSessionState.Pending || _clock.GetUtcNow() < session.ExpiresAt)
        {
            return;
        }

        Settle(session, LoginSessionState.Expired, ExpiredMessage);
        Cancel(session);
    }

    private void CancelPending(ClaudeCliLoginSession session)
    {
        Settle(session, LoginSessionState.Cancelled, CancelledMessage, onlyWhilePending: true);
        Cancel(session);
    }

    private static void Cancel(ClaudeCliLoginSession session)
    {
        session.Child.Kill();
        session.Lifetime.Cancel();
    }

    private void Settle(
        ClaudeCliLoginSession session,
        LoginSessionState state,
        string? message,
        bool onlyWhilePending = false,
        bool refineExpired = false)
    {
        TaskCompletionSource? echo;
        bool changed;
        bool finished;
        lock (session.Sync)
        {
            LoginSessionState previous = session.State;
            bool refiningExpired = refineExpired
                && previous == LoginSessionState.Expired
                && state == LoginSessionState.Expired;
            if (onlyWhilePending && previous != LoginSessionState.Pending && !refiningExpired)
            {
                return;
            }

            changed = previous != state;
            finished = changed && previous == LoginSessionState.Pending;
            if (finished)
            {
                session.FinishedAt = _clock.GetUtcNow();
            }

            session.State = state;
            session.Message = message;
            echo = session.Echo;
        }

        if (changed && state == LoginSessionState.Completed)
        {
            LogLoginCompleted(session.Email.Value);
        }
        else if (changed && state == LoginSessionState.Expired)
        {
            LogLoginExpired(session.Email.Value);
        }
        else if (changed && state == LoginSessionState.Failed)
        {
            LogLoginFailed(session.Email.Value);
        }
        else if (changed && state == LoginSessionState.Cancelled)
        {
            LogLoginCancelled(session.Email.Value);
        }

        if (finished)
        {
            session.Eviction = _clock.CreateTimer(
                _ => EvictWhenDue(session),
                null,
                CompletedSessionRetention,
                Timeout.InfiniteTimeSpan);
        }

        echo?.TrySetResult();
    }

    internal int SessionCount => _sessions.Count;

    internal void EvictFinishedSessions()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        foreach (ClaudeCliLoginSession session in _sessions.Values)
        {
            if (!IsReadyToEvict(session, now))
            {
                continue;
            }

            if (_sessions.TryRemove(session.Id.Value, out ClaudeCliLoginSession? removed))
            {
                removed.Dispose();
            }
        }
    }

    private static bool IsReadyToEvict(ClaudeCliLoginSession session, DateTimeOffset now)
    {
        lock (session.Sync)
        {
            if (session.State == LoginSessionState.Pending || session.FinishedAt is not DateTimeOffset finished)
            {
                return false;
            }

            return now - finished >= CompletedSessionRetention && session.Pump.IsCompleted;
        }
    }

    private void EvictWhenDue(ClaudeCliLoginSession session)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (IsReadyToEvict(session, _clock.GetUtcNow()))
        {
            if (_sessions.TryRemove(session.Id.Value, out ClaudeCliLoginSession? removed))
            {
                removed.Dispose();
            }
        }
        else if (!session.Pump.IsCompleted && Interlocked.Exchange(ref session.EvictWhenPumpCompletes, 1) == 0)
        {
            _ = session.Pump.ContinueWith(
                completed =>
                {
                    _ = completed.Exception;
                    EvictWhenDue(session);
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }
    }

    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Synchronous IDisposable.Dispose performs a bounded teardown wait on thread-pool pump tasks after killing child processes; this host has no SynchronizationContext.")]
    private static void WaitForPumps(ClaudeCliLoginSession[] sessions)
    {
        if (sessions.Length == 0)
        {
            return;
        }

        Task[] pumps = [.. sessions.Select(static session => session.Pump)];
        var all = Task.WhenAll(pumps);
        all.WaitAsync(DisposeWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();

        ChildProcess.ObserveLaterFault(all);
        foreach (Task pump in pumps)
        {
            ChildProcess.ObserveLaterFault(pump);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "login for {Account} stopped unexpectedly ({Failure})")]
    private partial void LogPumpFaulted(string account, string failure, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "login for {Account} could not be finished ({Failure})")]
    private partial void LogFinishFaulted(string account, string failure, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "login for {Account} started")]
    private partial void LogLoginStarted(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "login for {Account} completed")]
    private partial void LogLoginCompleted(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "login for {Account} failed")]
    private partial void LogLoginFailed(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "login for {Account} signed in as {SignedInAs}")]
    private partial void LogLoginWrongAccount(string account, string signedInAs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "login for {Account} expired")]
    private partial void LogLoginExpired(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "login for {Account} cancelled")]
    private partial void LogLoginCancelled(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "logout for {Account} completed")]
    private partial void LogLogoutCompleted(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "logout for {Account} failed")]
    private partial void LogLogoutFailed(string account);

    private static LoginSession Snapshot(ClaudeCliLoginSession session)
    {
        lock (session.Sync)
        {
            return new LoginSession(session.Id, session.Email, session.SignInUrl, session.State, session.Message, session.ExpiresAt, session.SessionFamily);
        }
    }
}
