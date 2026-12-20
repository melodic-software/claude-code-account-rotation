using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

/// <summary>
/// Drives <c>claude auth login --email &lt;address&gt;</c> under one account's
/// config directory with stdin and stdout piped, per the spike that settled the
/// mechanism on this machine.
/// <para>
/// What the spike settled and this file relies on: the sign-in URL is printed
/// wrapped in OSC 8 hyperlink escapes, so the URL is matched as a substring on
/// its authorize path rather than read as a line; the code prompt reads a piped
/// line; a rejected code leaves the prompt open for another attempt rather than
/// ending the process; and a non-zero exit says nothing on its own, so the
/// completion signal is the credential file appearing in the folder.
/// </para>
/// <para>
/// A finished session stays readable for ten minutes, the same window a login
/// is given to complete, and is then dropped. The child is killed on expiry, on
/// cancel, and at shutdown. Nothing here writes the code anywhere but the
/// child's standard input, and no message returned to the page is built from
/// the child's own output. An audit line names the account and the outcome of
/// a start, a completion, a failure, or a revocation, and never the code, the
/// pair, or anything the child printed.
/// </para>
/// </summary>
internal sealed partial class ClaudeCliLoginSessionRunner : ILoginSessionRunner, IDisposable
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a session stays readable after it leaves
    /// <see cref="LoginSessionState.Pending"/>. The same ten minutes as
    /// <see cref="SessionLifetime"/>: a reload during the login's own window
    /// still finds the session, and a finished one is never dropped sooner than
    /// that. A session that is still pending, or whose reader has not finished,
    /// is kept.
    /// </summary>
    internal static readonly TimeSpan CompletedSessionRetention = SessionLifetime;

    /// <summary>
    /// How long shutdown waits for a login's reader to leave the child before
    /// the child is disposed. The reader is cancelled first; this bound is only
    /// the finish that follows. Every session in flight shares that one wait.
    /// </summary>
    internal static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(2);

    /// <summary>How long a start waits for the URL, and a code for the CLI's answer.</summary>
    private static readonly TimeSpan _replyBudget = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan _gateWait = TimeSpan.FromSeconds(30);
    private const int MaximumCodeLength = 256;

    private const string RejectedMessage = "That code was rejected. Copy the whole code from the browser and paste it again.";
    private const string ExpiredMessage = "This login expired after ten minutes. Start it again.";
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

    private const string RefusedPrefix = "That login was refused: ";
    private const string UnreadableTierReason =
        "the CLI did not report what kind of account signed in, and a tier that cannot be read is refused rather than admitted";
    private const string UnnamedAddressReason =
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
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private int _disposed;

    public ClaudeCliLoginSessionRunner(
        LoginChildFactory start,
        ProfileFolderStore profiles,
        ClaudeStateFile stateFile,
        CredentialMutationGate gate,
        IClaudeCliAuthStatus authStatus,
        IClaudeCliLogout logout,
        TimeProvider clock,
        ILogger<ClaudeCliLoginSessionRunner> logger,
        SubscriptionTierPolicy? tierPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(authStatus);
        ArgumentNullException.ThrowIfNull(logout);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _start = start;
        _profiles = profiles;
        _stateFile = stateFile;
        _gate = gate;
        _authStatus = authStatus;
        _logout = logout;
        _clock = clock;
        _logger = logger;
        _tierPolicy = tierPolicy ?? SubscriptionTierPolicy.Default;
    }

    /// <summary>
    /// The argument list, never a command line. <c>--email</c> is what puts
    /// <c>login_hint</c> on the authorize URL, which is what pre-fills the
    /// address in the mapped browser profile.
    /// </summary>
    public static string[] Arguments(AccountEmail email) => ["auth", "login", "--email", email.Value];

    /// <summary>
    /// Admits a login and starts its child, all of it under the one mutation
    /// gate, which is what makes starting a login safe beside a switch.
    /// <para>
    /// Three things happen inside the gate and none of them is safe outside it.
    /// The scan for a login already running against the folder, and the
    /// registration that makes this one visible to that scan, are one step, so
    /// a double-submit cannot put two children on one <c>CLAUDE_CONFIG_DIR</c>.
    /// The live account is read again here, not just at the endpoint, because a
    /// switch can complete between the endpoint's read and this call, and a
    /// login into the live account's own parked folder is the second holder the
    /// tool exists to prevent. And because the switch reads the registration
    /// under the same gate, a switch either sees this login and refuses or
    /// completes before this one is admitted; the two can never interleave.
    /// </para>
    /// </summary>
    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Awaits the session's Started TaskCompletionSource signaled by the background pump started in this method; this host has no SynchronizationContext.")]
    public async Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        string folder = Path.GetFullPath(folderPath);
        Session session;
        IDisposable? permit = null;
        try
        {
            try
            {
                permit = await _gate.AcquireAsync(_gateWait, cancellationToken);
            }
            catch (TimeoutException)
            {
                return Result<LoginSession, string>.Failure("another credential change is in progress; try the login again in a moment");
            }

            if (RunningAgainst(folder) is Session running)
            {
                return Result<LoginSession, string>.Failure(
                    "a login for " + running.Email.Value + " is already running against that folder; finish it or let it expire first");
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
            catch (IOException)
            {
                return Result<LoginSession, string>.Failure(UnreadablePairAtStartReason);
            }
            catch (UnauthorizedAccessException)
            {
                return Result<LoginSession, string>.Failure(UnreadablePairAtStartReason);
            }

            OAuthAccountBlock? accountAtStart = pairAtStart is null ? null : await ReadAccountAtStartAsync(folder);
            Result<ILoginChild, string> child = _start(Arguments(email), folder);
            if (child.IsFailure)
            {
                return Result<LoginSession, string>.Failure(child.Error);
            }

            session = new Session(LoginSessionId.New(), email, folder, child.Value, pairAtStart, accountAtStart, _clock.GetUtcNow() + SessionLifetime, SessionLifetime, _clock);
            session.Pump = Task.Run(() => PumpAsync(session), CancellationToken.None);
            _sessions[session.Id.Value] = session;
            LogLoginStarted(session.Email.Value);
        }
        finally
        {
            permit?.Dispose();
        }

        await WaitAsync(session.Started.Task, cancellationToken);
        if (session.SignInUrl is null)
        {
            Cancel(session);
            return Result<LoginSession, string>.Failure(
                "the CLI printed no sign-in URL; run `claude auth login` by hand once to see what it says");
        }

        return Result<LoginSession, string>.Success(Snapshot(session));
    }

    public async Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken)
    {
        EvictFinishedSessions();
        if (!_sessions.TryGetValue(id.Value, out Session? session))
        {
            return Result<LoginSession, string>.Failure("no login session with that id is running");
        }

        EnforceExpiry(session);
        if (session.State != LoginSessionState.Pending)
        {
            return Result<LoginSession, string>.Failure("that login session is no longer running; start a new one");
        }

        string trimmed = (code ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return Result<LoginSession, string>.Failure("paste the code from the browser first");
        }

        if (trimmed.Length > MaximumCodeLength)
        {
            return Result<LoginSession, string>.Failure("that is longer than any login code; paste just the code");
        }

        if (trimmed.Any(char.IsControl))
        {
            return Result<LoginSession, string>.Failure("a login code holds no line breaks or control characters");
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
            await session.Child.WriteCodeAsync(trimmed, cancellationToken);
            await WaitAsync(echo.Task, cancellationToken);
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

    public LoginSession? Status(LoginSessionId id)
    {
        EvictFinishedSessions();
        if (!_sessions.TryGetValue(id.Value, out Session? session))
        {
            return null;
        }

        EnforceExpiry(session);
        return Snapshot(session);
    }

    /// <summary>
    /// Completes once the session's pump has finished the folder. Expiry settles a
    /// session inside the request that notices it, and the folder is finished on
    /// the pump afterwards; a test asserting on what that finish left behind has
    /// nothing else to await, and an id no session answers to is that test waiting
    /// for nothing, so it throws rather than completing.
    /// </summary>
    internal Task FinishedAsync(LoginSessionId id) =>
        _sessions.TryGetValue(id.Value, out Session? session)
            ? session.Pump
            : throw new ArgumentException("no login session " + id.Value, nameof(id));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Session[] sessions = [.. _sessions.Values];
        foreach (Session session in sessions)
        {
            Cancel(session);
        }

        WaitForPumps(sessions);

        foreach (Session session in sessions)
        {
            session.Dispose();
        }

        _sessions.Clear();
    }

    /// <summary>
    /// The first URL in the text whose path is the OAuth authorize path. The
    /// pattern stops at every control character, so the OSC 8 escape bytes the
    /// URL is wrapped in are never part of the match, and it anchors on the
    /// path rather than on the prompt's wording, which is likelier to change.
    /// </summary>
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

    /// <summary>
    /// Reads the child, then finishes the folder. Anything other than the child
    /// ending is logged and, if the session is still pending, recorded as a
    /// failure before the ten-minute expiry. The pump task itself does not
    /// fault: an exception that escaped this method would be unobserved, because
    /// nothing in production awaits <see cref="Session.Pump"/>, and the session
    /// would stay pending until expiry with no line in the log.
    /// </summary>
    private async Task PumpAsync(Session session)
    {
        try
        {
            Exception? read = await RunStepAsync(() => ReadLoopAsync(session));
            Exception? kill = RunStep(session.Child.Kill);
            Exception? finish = await RunStepAsync(() => FinishAsync(session));
            Exception? fault = read ?? kill ?? finish;
            if (fault is not null)
            {
                RecordPumpFault(session, fault);
            }
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception)
#pragma warning restore CA1031
        {
            RecordPumpFault(session, exception);
        }
        finally
        {
            session.Started.TrySetResult();
        }
    }

    private async Task ReadLoopAsync(Session session)
    {
        while (true)
        {
            string? chunk = await session.Child.ReadAsync(session.Lifetime.Token);
            if (chunk is null)
            {
                return;
            }

            string seen;
            lock (session.Sync)
            {
                session.Output.Append(chunk);
                seen = session.Output.ToString();
            }

            if (session.SignInUrl is null && ExtractAuthorizeUrl(seen) is Uri url)
            {
                session.SignInUrl = SignInUrl.WithLoginHint(url, session.Email);
                session.Started.TrySetResult();
            }

            if (seen.Contains("invalid code", StringComparison.OrdinalIgnoreCase))
            {
                Settle(session, LoginSessionState.Pending, RejectedMessage);
            }

            if (_clock.GetUtcNow() >= session.ExpiresAt)
            {
                EnforceExpiry(session);
            }
        }
    }

    /// <summary>
    /// Runs one step of the pump. Cancellation and a closed pipe are how a
    /// login ends, and neither is a fault. Anything else is returned so the
    /// caller can log it and still run the steps after it: a throw from
    /// killing the child must not skip the folder finish or the signal that
    /// the session has ended.
    /// </summary>
    private static async Task<Exception?> RunStepAsync(Func<Task> step)
    {
        try
        {
            await step();
            return null;
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return IsOrdinaryEnd(exception) ? null : exception;
        }
    }

    private static Exception? RunStep(Action step)
    {
        try
        {
            step();
            return null;
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return IsOrdinaryEnd(exception) ? null : exception;
        }
    }

    private static bool IsOrdinaryEnd(Exception exception) =>
        exception is OperationCanceledException or IOException;

    private void RecordPumpFault(Session session, Exception exception)
    {
        LogPumpFaulted(session.Email.Value, exception.GetType().Name, exception);
        Settle(session, LoginSessionState.Failed, PumpFaultedMessage, onlyWhilePending: true);
    }

    /// <summary>
    /// The single point where a finished login is taken at its word, and only
    /// once the child has ended. Reading the folder mid-run could see a
    /// credential file written before the state file names its account, and
    /// pruning on that reading would delete the fresh identity and leave the
    /// stale one.
    /// <para>
    /// A pair in the folder is not proof that this login wrote it. The folder
    /// may have held a working login before the child started ("Log in again"),
    /// and a login that ended without completing leaves that pair exactly as it
    /// found it. So the file is compared with the reading taken at the start:
    /// the same bytes are the earlier login, untouched, and the session ends the
    /// way a login that wrote nothing does; different bytes, or a file where
    /// there was none, are this login's and are judged.
    /// </para>
    /// <para>
    /// The outcome is settled only after the gate is released. A caller that
    /// sees it may switch at once, and a switch waits no time for the gate.
    /// </para>
    /// </summary>
    private async Task FinishAsync(Session session)
    {
        (LoginSessionState State, string Message, bool OnlyWhilePending, bool RefineExpired) outcome;
        try
        {
            using IDisposable permit = await _gate.AcquireAsync(_gateWait, CancellationToken.None);
            outcome = await JudgeFinishedAsync(session);
        }
        catch (TimeoutException)
        {
            outcome = (LoginSessionState.Failed, UnjudgedMessage, false, false);
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogFinishFaulted(session.Email.Value, exception.GetType().Name, exception);
            outcome = (LoginSessionState.Failed, FaultedMessage, false, false);
        }

        Settle(session, outcome.State, outcome.Message, outcome.OnlyWhilePending, outcome.RefineExpired);
    }

    private async Task<(LoginSessionState State, string Message, bool OnlyWhilePending, bool RefineExpired)> JudgeFinishedAsync(Session session)
    {
        string? digest;
        try
        {
            digest = Digest(await ReadCredentialFileAsync(session.Folder));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (LoginSessionState.Failed, UnreadablePairMessage, false, false);
        }

        if (digest is null)
        {
            return Unwritten(session, ExpiredMessage, EndedMessage, refineExpired: false);
        }

        if (digest == session.CredentialFileDigestAtStart)
        {
            return Unwritten(session, ExpiredKeptMessage, EndedKeptMessage, refineExpired: true);
        }

        (LoginSessionState state, string message) = await AdmitAsync(session);
        return (state, message, false, false);
    }

    /// <summary>
    /// The end of a login that wrote no pair of its own: expired if its time ran
    /// out, failed otherwise, and only if nothing settled it first, since expiry
    /// is usually noticed and recorded by whichever request found it. When an
    /// earlier pair was left untouched, <paramref name="refineExpired"/> lets the
    /// post-exit check replace the provisional expiry message with the kept-pair
    /// message once the folder has actually been inspected.
    /// </summary>
    private (LoginSessionState State, string Message, bool OnlyWhilePending, bool RefineExpired) Unwritten(
        Session session,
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

    /// <summary>
    /// The identity a folder records before the child can rewrite it. Best
    /// effort: an identity that cannot be read is not a reason to refuse a login.
    /// </summary>
    private async Task<OAuthAccountBlock?> ReadAccountAtStartAsync(string folder)
    {
        try
        {
            return await _profiles.ReadAccountAsync(folder, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The SHA-256 of a credential file's bytes. Bytes, not the token inside
    /// them: an unparsable file still compares, and a completed login always
    /// writes new tokens.
    /// </summary>
    private static string? Digest(byte[]? credentialFile) =>
        credentialFile is null ? null : Convert.ToHexString(SHA256.HashData(credentialFile));

    /// <summary>
    /// The credential file's bytes, or null when the folder holds none, read
    /// through the shared reader so the CLI's own write to the file is never
    /// blocked by it.
    /// </summary>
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
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Judges the tier of the account that actually signed in, under that
    /// account's own folder and against the same <see cref="SubscriptionTierPolicy"/>
    /// the roster admits by, from the CLI's answer alone, and adopts the fresh
    /// login only once that judgment is in.
    /// <para>
    /// No recorded identity takes part. A folder logged in before carries the
    /// earlier login's <c>profile.json</c>, and a login whose tidy-up could not
    /// run leaves a state file behind too, so nothing on disk proves which login
    /// wrote the block that names a Max tier; handing any of it to the judgment
    /// would let a stale Max identity vouch for the seat that just signed in.
    /// Anything but Max is refused, including a tier that could not be read,
    /// since the operator's one address can carry both an Enterprise seat and a
    /// personal Max account and a login that cannot say which is no evidence
    /// that it was the second. The one exception is a folder that held a pair
    /// before this login: an unreadable tier there is no proof either way, and
    /// deleting what may be the earlier, admitted login is the greater harm, so
    /// that pair is kept and the operator told to remove the account instead.
    /// Nothing is adopted on that branch, which is why the judgment comes first:
    /// a folder whose credentials are kept keeps the profile and the residue that
    /// belong with them, rather than rewritten in the name of a login nothing could
    /// vouch for. The refused branch does adopt, deliberately, before the pair is
    /// discarded: if the delete fails, the rewritten profile names the refused
    /// seat instead of leaving a stale Max one beside a new pair.
    /// </para>
    /// <para>
    /// The address is judged before the tier. The browser step signs in whichever
    /// account its profile holds, so a row whose profile is signed in to another
    /// account completes as that one, and a Max tier says nothing about whose it
    /// is. A login the CLI names another address for is refused whatever its
    /// tier: here the pair is proven not to be the row's, so a folder that held
    /// one before gets those earlier bytes back rather than keeping the new pair.
    /// That pair is removed without running <c>claude auth logout</c>. It
    /// belongs to another account, often the live one, and what
    /// <c>claude auth logout</c> ends beyond the one login is not documented, so
    /// the tool does not run it against a login of an account the row never
    /// asked for. A Max login the CLI names no address for is treated as one
    /// whose tier could not be read.
    /// </para>
    /// </summary>
    private async Task<(LoginSessionState State, string Message)> AdmitAsync(Session session)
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

            await TryAdoptAsync(session);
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

        bool adopted = await TryAdoptAsync(session);
        if (verdict == SubscriptionTierVerdict.Admitted)
        {
            return (LoginSessionState.Completed, adopted ? "Logged in as " + session.Email.Value + "." : ResidueKeptMessage);
        }

        return (LoginSessionState.Failed, RefusedPrefix + (reason ?? UnreadableTierReason) + await DiscardAsync(session, PickMaxRetry));
    }

    private async Task<bool> TryAdoptAsync(Session session)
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

    /// <summary>
    /// Overwrites a pair written by a login that signed in as another account
    /// with the bytes the folder held before it, with the residue the login left
    /// removed and the folder's own profile untouched.
    /// </summary>
    private async Task<string> RestoreAsync(Session session, byte[] held, string retry)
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

    /// <summary>
    /// Logs out and empties the folder of a login that turned out not to be a
    /// Max account, and says which of those two happened. A login that signed in
    /// as another account is emptied the same way with <paramref name="runLogout"/>
    /// false, for the reason on <see cref="AdmitAsync"/>.
    /// <para>
    /// Running <c>claude auth logout</c> clears the CLI's own local credential
    /// state for a seat that must never be rotated, though whether it revokes a
    /// claude.ai refresh token server-side is not documented. It is not,
    /// however, what keeps the account out of the rotation. A switch admits any
    /// folder holding a credential file whatever its token is worth, so the file
    /// goes too, and it goes even when the logout failed: a skipped logout the
    /// operator has been told about is the smaller harm beside a switchable
    /// Enterprise seat. This is the deliberate opposite of the removal endpoint,
    /// which keeps the folder when a logout fails, because there nothing has yet
    /// been admitted.
    /// </para>
    /// </summary>
    private async Task<string> DiscardAsync(Session session, string retry, bool runLogout = true)
    {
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
            await _profiles.DeleteFolderAsync(session.Folder, CancellationToken.None);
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

    /// <summary>
    /// The pending session that owns <paramref name="folder"/>, or null. Expiry
    /// is enforced first, so a session whose ten minutes ran out while nothing
    /// asked releases its folder here rather than holding it until something
    /// polls the session itself.
    /// </summary>
    private Session? RunningAgainst(string folder)
    {
        EvictFinishedSessions();
        foreach (Session running in _sessions.Values)
        {
            EnforceExpiry(running);
            if (running.State == LoginSessionState.Pending
                && string.Equals(running.Folder, folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return running;
            }
        }

        return null;
    }

    private void EnforceExpiry(Session session)
    {
        if (session.State != LoginSessionState.Pending || _clock.GetUtcNow() < session.ExpiresAt)
        {
            return;
        }

        Settle(session, LoginSessionState.Expired, ExpiredMessage);
        Cancel(session);
    }

    private static void Cancel(Session session)
    {
        session.Child.Kill();
        session.Lifetime.Cancel();
    }

    private void Settle(
        Session session,
        LoginSessionState state,
        string? message,
        bool onlyWhilePending = false,
        bool refineExpired = false)
    {
        TaskCompletionSource? echo;
        bool scheduleEviction = false;
        LoginSessionState? recorded = null;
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

            if (previous == LoginSessionState.Pending && state != LoginSessionState.Pending)
            {
                session.FinishedAt = _clock.GetUtcNow();
                scheduleEviction = true;
                recorded = state;
            }
            else if (previous != LoginSessionState.Pending && state != LoginSessionState.Pending && previous != state)
            {
                recorded = state;
            }

            session.State = state;
            session.Message = message;
            echo = session.Echo;
        }

        if (recorded == LoginSessionState.Completed)
        {
            LogLoginCompleted(session.Email.Value);
        }
        else if (recorded == LoginSessionState.Expired)
        {
            LogLoginExpired(session.Email.Value);
        }
        else if (recorded == LoginSessionState.Failed)
        {
            LogLoginFailed(session.Email.Value);
        }

        if (scheduleEviction)
        {
            session.Eviction = _clock.CreateTimer(
                _ => EvictWhenDue(session),
                null,
                CompletedSessionRetention,
                Timeout.InfiniteTimeSpan);
        }

        echo?.TrySetResult();
    }

    /// <summary>How many sessions are still held. Tests use it to see an eviction that no request triggered.</summary>
    internal int SessionCount => _sessions.Count;

    /// <summary>
    /// Drops sessions whose readable window has elapsed. Pending sessions are
    /// still logins, and a session whose reader has not returned is still
    /// finishing the folder, so neither is removed. A finished session also
    /// arms its own timer, so this sweep is not the only way the window ends.
    /// </summary>
    internal void EvictFinishedSessions()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        foreach (Session session in _sessions.Values)
        {
            if (!IsReadyToEvict(session, now))
            {
                continue;
            }

            if (_sessions.TryRemove(session.Id.Value, out Session? removed))
            {
                removed.Dispose();
            }
        }
    }

    private static bool IsReadyToEvict(Session session, DateTimeOffset now)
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

    /// <summary>
    /// The readable window elapsed with nobody asking. If the reader is still
    /// finishing the folder, try once more when it returns; the window has
    /// already elapsed by then, and a pending session never gets here.
    /// </summary>
    private void EvictWhenDue(Session session)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsReadyToEvict(session, _clock.GetUtcNow()))
        {
            if (Volatile.Read(ref _disposed) == 0
                && !session.Pump.IsCompleted
                && Interlocked.Exchange(ref session.EvictWhenPumpCompletes, 1) == 0)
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

            return;
        }

        if (_sessions.TryRemove(session.Id.Value, out Session? removed))
        {
            removed.Dispose();
        }
    }

    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Synchronous IDisposable.Dispose performs a bounded teardown wait on thread-pool pump tasks after killing child processes; this host has no SynchronizationContext.")]
    private static void WaitForPumps(IReadOnlyList<Session> sessions)
    {
        if (sessions.Count == 0)
        {
            return;
        }

        Task[] pumps = [.. sessions.Select(static session => session.Pump)];
        var all = Task.WhenAll(pumps);
        all.WaitAsync(DisposeWait).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();

        ObserveFault(all);
        foreach (Task pump in pumps)
        {
            ObserveFault(pump);
        }
    }

    private static void ObserveFault(Task task)
    {
        if (task.IsFaulted)
        {
            _ = task.Exception;
            return;
        }

        if (!task.IsCompleted)
        {
            _ = task.ContinueWith(
                static completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "logout for {Account} completed")]
    private partial void LogLogoutCompleted(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "logout for {Account} failed")]
    private partial void LogLogoutFailed(string account);

    private static LoginSession Snapshot(Session session)
    {
        lock (session.Sync)
        {
            return new LoginSession(session.Id, session.Email, session.SignInUrl, session.State, session.Message, session.ExpiresAt);
        }
    }

    /// <summary>
    /// Waits on the CLI's answer, bounded by the reply budget on the injected
    /// clock and by the caller's own cancellation. A budget that runs out is
    /// not a failure: the session is still pending and the page reports it as
    /// such.
    /// </summary>
    private async Task WaitAsync(Task signal, CancellationToken cancellationToken)
    {
        using CancellationTokenSource budget = new(_replyBudget, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            await signal.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }
    }

    /// <summary>One login in flight, with the child it drives and the buffer it reads.</summary>
    private sealed class Session : IDisposable
    {
        public Session(
            LoginSessionId id,
            AccountEmail email,
            string folder,
            ILoginChild child,
            byte[]? credentialFileAtStart,
            OAuthAccountBlock? accountAtStart,
            DateTimeOffset expiresAt,
            TimeSpan lifetime,
            TimeProvider clock)
        {
            Id = id;
            Email = email;
            Folder = folder;
            Child = child;
            CredentialFileAtStart = credentialFileAtStart;
            AccountAtStart = accountAtStart;
            CredentialFileDigestAtStart = Digest(credentialFileAtStart);
            ExpiresAt = expiresAt;
            Lifetime = new CancellationTokenSource(lifetime, clock);
        }

        public LoginSessionId Id { get; }

        public AccountEmail Email { get; }

        public string Folder { get; }

        public ILoginChild Child { get; }

        /// <summary>
        /// The digest of the folder's credential file when the child was started,
        /// or null when there was none. The finish takes a file with the same
        /// digest for the earlier login, untouched, and any other for this
        /// login's own. That reading holds only while nothing else writes a
        /// parked pair between start and finish: the switch and the removal
        /// already refuse a folder a login is running against, and a parked-pair
        /// refresh write-back, when one exists, must check the same thing under
        /// the gate, or its rewrite would be judged as a login that never happened.
        /// </summary>
        public string? CredentialFileDigestAtStart { get; }

        /// <summary>
        /// The bytes that digest was taken from, kept so a login that signs in as
        /// another account can be undone: its pair overwrote these, and they are
        /// what goes back.
        /// </summary>
        public byte[]? CredentialFileAtStart { get; }

        /// <summary>The identity the folder recorded beside that pair, for a folder that has no profile to keep it.</summary>
        public OAuthAccountBlock? AccountAtStart { get; }

        public DateTimeOffset ExpiresAt { get; }

        /// <summary>
        /// When the session first left <see cref="LoginSessionState.Pending"/>, which is
        /// where the readable window is measured from. Null while the login is still running.
        /// </summary>
        public DateTimeOffset? FinishedAt { get; set; }

        /// <summary>Cancelled at expiry, at cancel, and at shutdown; unblocks the pump's read.</summary>
        public CancellationTokenSource Lifetime { get; }

        public object Sync { get; } = new();

        /// <summary>The child's output since the last code was submitted, scanned for the URL and the rejection.</summary>
        public StringBuilder Output { get; } = new();

        public Uri? SignInUrl { get; set; }

        public LoginSessionState State { get; set; } = LoginSessionState.Pending;

        public string? Message { get; set; }

        /// <summary>Completed once the URL is captured or the session ends.</summary>
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completed by the pump when the CLI answers the code being waited on.</summary>
        public TaskCompletionSource? Echo { get; set; }

        /// <summary>The reader task; awaited by the tests that assert on a finished login.</summary>
        public Task Pump { get; set; } = Task.CompletedTask;

        /// <summary>Fires once when the readable window ends, whether or not anyone asks again.</summary>
        public ITimer? Eviction { get; set; }

        /// <summary>Set once a due eviction has attached itself to a pump that is still finishing.</summary>
        public int EvictWhenPumpCompletes;

        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Eviction?.Dispose();
            Child.Dispose();
            Lifetime.Dispose();
        }
    }
}
