using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.SecretStore;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed record RoleTarget(CiRole Role, SecretTarget Token, SecretTarget? Key);

internal sealed record CiTokenRequest(AccountEmail Email, IReadOnlyList<RoleTarget> Roles)
{
    public CiTokenRequest(AccountEmail email, CiTokenSecret secret, OrgSecretVisibility? visibility, IReadOnlyList<string> repositories)
        : this(email, [new RoleTarget(CiRole.FromTokenSecret(secret), new SecretTarget(secret, visibility, repositories), Key: null)])
    {
    }
}

internal interface ICiTokenSessionRunner
{
    Task<Result<LoginSession, string>> StartAsync(CiTokenRequest request, CancellationToken cancellationToken);

    Task<Result<LoginSession, string>> StartAsync(CiTokenRequest request, bool replace, CancellationToken cancellationToken) =>
        StartAsync(request, cancellationToken);

    Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken);

    LoginSession? Cancel(LoginSessionId id);

    LoginSession? Status(LoginSessionId id);
}

internal sealed record StoredKeyAccess(
    ISecretStore Keys,
    CredentialMutationGate Gate,
    KeyCreditMarks Marks,
    TimeSpan? GateTimeout = null);

internal sealed partial class ClaudeCliSetupTokenRunner : ICiTokenSessionRunner, IDisposable
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(10);

    internal static readonly TimeSpan CompletedSessionRetention = SessionLifetime;

    public static readonly TimeSpan TokenLifetime = TimeSpan.FromDays(365);

    internal static readonly string[] Arguments = ["setup-token"];


    internal const string ManualFallback =
        " To do it by hand: run `claude setup-token`, sign in as the account, then `gh secret set <name> --org <org>` with the secret's current visibility (`--visibility all`, `--visibility private`, or `--repos a,b` for selected repositories, since gh otherwise makes it private) and paste the token.";

    private const string NoAnswerMessage = "claude setup-token did not answer the code, so the session was stopped rather than left waiting.";
    private const int ScreenTailLines = 6;
    private const int ScreenTailLength = 600;

    private const int EchoedCodeRun = 6;
    private const string ExpiredMessage = "This CI token session expired after ten minutes. Start it again.";
    private const string EndedSentence = "claude setup-token ended without printing a token.";
    private const string EndedMessage = EndedSentence + ManualFallback;
    private const string AmbiguousMessage = "claude setup-token printed its token in a way that could not be read with certainty (more than one token, or one broken across rows), so none was used." + ManualFallback;
    private const string CancelledMessage = "The request that started this CI token session was cancelled. Start it again.";
    private const string UserCancelledMessage = "This CI token session was cancelled. Start it again.";
    private const string AlreadyRunningPhrase = " is already being generated";
    private const string DeliveringMessage = "a CI token is already being written to GitHub; wait for it to finish";
    private const string NoUrlMessage = "claude setup-token printed no sign-in URL; run it by hand once to see what it says.";

    private readonly LoginChildFactory _start;
    private readonly ICiSecretWriter _secrets;
    private readonly ISecretStore _keys;
    private readonly CredentialMutationGate? _gate;
    private readonly KeyCreditMarks? _marks;
    private readonly TimeSpan _gateTimeout;
    private readonly RosterFile _roster;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _replyBudget;
    private readonly ILogger<ClaudeCliSetupTokenRunner> _logger;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _admission = new();
    private int _disposed;

    public ClaudeCliSetupTokenRunner(
        LoginChildFactory start,
        ICiSecretWriter secrets,
        RosterFile roster,
        TimeProvider clock,
        ILogger<ClaudeCliSetupTokenRunner> logger,
        TimeSpan? replyBudget = null,
        StoredKeyAccess? storedKeys = null)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _start = start;
        _secrets = secrets;
        _roster = roster;
        _clock = clock;
        _logger = logger;
        _replyBudget = replyBudget ?? TimeSpan.FromSeconds(30);
        _keys = storedKeys?.Keys ?? new UnavailableSecretStore("no OS store was given to read the key from");
        _gate = storedKeys?.Gate;
        _gateTimeout = storedKeys?.GateTimeout ?? TimeSpan.FromSeconds(10);
        _marks = storedKeys?.Marks;
    }

    public static bool IsAlreadyRunningError(string error) =>
        error.Contains(AlreadyRunningPhrase, StringComparison.Ordinal);

    public Task<Result<LoginSession, string>> StartAsync(CiTokenRequest request, CancellationToken cancellationToken) =>
        StartAsync(request, replace: false, cancellationToken);

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Awaits the session's Started TaskCompletionSource signaled by the background pump started in this method; this host has no SynchronizationContext.")]
    public async Task<Result<LoginSession, string>> StartAsync(CiTokenRequest request, bool replace, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        Result<Unit, string> writable = await _secrets.CheckAsync(cancellationToken);
        if (writable.IsFailure)
        {
            return Result<LoginSession, string>.Failure(writable.Error);
        }

        Result<Session?, string> cleared = TryClearRunningForStart(replace);
        if (cleared.IsFailure)
        {
            return Result<LoginSession, string>.Failure(cleared.Error);
        }

        if (cleared.Value is Session replaced)
        {
            await LoginChildExtensions.WaitForSignalAsync(replaced.PumpExited, ClaudeCliLoginSessionRunner.DisposeWait, _clock, cancellationToken);
        }

        Result<Session, string> created = TryStartUnderAdmission(request);
        if (created.IsFailure)
        {
            return Result<LoginSession, string>.Failure(created.Error);
        }

        Session session = created.Value;
        string secrets = string.Join(", ", request.Roles.Select(static role => role.Token.Secret.Name));
        LogStarted(request.Email.Value, secrets);
        try
        {
            await session.Started.Task.WaitForReplyAsync(_replyBudget, _clock, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Settle(session, LoginSessionState.Failed, CancelledMessage);
            Cancel(session);
            throw;
        }

        if (session.SignInUrl is null)
        {
            Settle(session, LoginSessionState.Failed, NoUrlMessage);
            Cancel(session);
            return Result<LoginSession, string>.Failure(NoUrlMessage);
        }

        return Result<LoginSession, string>.Success(Snapshot(session));
    }

    private Result<Session?, string> TryClearRunningForStart(bool replace)
    {
        lock (_admission)
        {
            if (FindActivePendingLocked() is not Session running)
            {
                return Result<Session?, string>.Success(null);
            }

            if (!replace)
            {
                return Result<Session?, string>.Failure(AlreadyRunningMessage(running.Request.Email));
            }

            return TryCancelPending(running)
                ? Result<Session?, string>.Success(running)
                : Result<Session?, string>.Failure(DeliveringMessage);
        }
    }

    private Result<Session, string> TryStartUnderAdmission(CiTokenRequest request)
    {
        lock (_admission)
        {
            if (FindActivePendingLocked() is Session running)
            {
                return Result<Session, string>.Failure(AlreadyRunningMessage(running.Request.Email));
            }

            string configDirectory = Directory.CreateTempSubdirectory("claude-code-account-rotation-setup-token-").FullName;
            Result<ILoginChild, string> child = _start(Arguments, configDirectory);
            if (child.IsFailure)
            {
                SessionFamilyLoginAdmission.CleanupStagingFolder(configDirectory);
                return Result<Session, string>.Failure(child.Error);
            }

            Session session = new(LoginSessionId.New(), request, configDirectory, child.Value, _clock.GetUtcNow() + SessionLifetime, _clock);
            _sessions[session.Id.Value] = session;
            session.Pump = Task.Run(() => PumpAsync(session), CancellationToken.None);
            return Result<Session, string>.Success(session);
        }
    }

    private Session? FindActivePendingLocked()
    {
        EvictFinishedSessions();
        if (_sessions.Values.FirstOrDefault(static running => running.State == LoginSessionState.Pending) is not Session running)
        {
            return null;
        }

        EnforceExpiry(running);
        return running.State == LoginSessionState.Pending ? running : null;
    }

    private static string AlreadyRunningMessage(AccountEmail email) =>
        "a CI token for " + email.Value + " is already being generated; finish it, cancel it, or let it expire first";

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Awaits the session's Finished TaskCompletionSource signaled by the background pump; this host has no SynchronizationContext.")]
    public async Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken)
    {
        EvictFinishedSessions();
        if (!_sessions.TryGetValue(id.Value, out Session? session))
        {
            return Result<LoginSession, string>.Failure("no CI token session with that id is running");
        }

        EnforceExpiry(session);
        if (session.State != LoginSessionState.Pending)
        {
            return Result<LoginSession, string>.Failure("that CI token session is no longer running; start a new one");
        }

        Result<string, string> typed = LoginChildExtensions.ParseCode(code, "sign-in code");
        if (typed.IsFailure)
        {
            return Result<LoginSession, string>.Failure(typed.Error);
        }

        lock (session.Sync)
        {
            if (session.CodeSubmitted)
            {
                return Result<LoginSession, string>.Failure("a code was already submitted to this session; wait for its answer or start again");
            }

            session.CodeSubmitted = true;
            session.Code = typed.Value;
            session.Output.Clear();
        }

        try
        {
            await session.Child.WriteCodeAsync(typed.Value, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            Settle(session, LoginSessionState.Failed, EndedMessage);
            Cancel(session);
            return Result<LoginSession, string>.Failure(EndedMessage);
        }

        await session.Finished.Task.WaitForReplyAsync(_replyBudget, _clock, cancellationToken);
        bool unanswered;
        lock (session.Sync)
        {
            unanswered = session.State == LoginSessionState.Pending && !session.Delivering;
            if (unanswered)
            {
                Settle(session, LoginSessionState.Failed, NoAnswerMessage + Said(ScreenTail(Visible(session.Output.ToString()), session.Code)) + ManualFallback);
            }
        }

        if (unanswered)
        {
            Cancel(session);
        }

        return Result<LoginSession, string>.Success(Snapshot(session));
    }

    public LoginSession? Cancel(LoginSessionId id)
    {
        EvictFinishedSessions();
        if (!_sessions.TryGetValue(id.Value, out Session? session))
        {
            return null;
        }

        EnforceExpiry(session);
        _ = TryCancelPending(session);
        return Snapshot(session);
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

    internal Task FinishedAsync(LoginSessionId id) =>
        _sessions.TryGetValue(id.Value, out Session? session)
            ? session.Pump
            : throw new ArgumentException("no CI token session " + id.Value, nameof(id));

    internal int SessionCount => _sessions.Count;

    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Synchronous IDisposable.Dispose performs a bounded teardown wait on thread-pool pump tasks after canceling sessions; this host has no SynchronizationContext.")]
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (Session session in _sessions.Values)
        {
            Cancel(session);
            session.Pump.Wait(TimeSpan.FromSeconds(2));
            session.Dispose();
        }

        _sessions.Clear();
    }

    internal static string Visible(string text) => ControlSequencePattern().Replace(text, static match =>
    {
        string sequence = match.Value;
        if (!sequence.StartsWith("\u001b[", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        return sequence[^1] switch
        {
            'H' or 'f' or 'd' or 'A' or 'B' or 'E' or 'F' or 'J' or 'K' => "\n",
            'C' or 'G' or 'X' => " ",
            _ => string.Empty,
        };
    });

    internal static IReadOnlyList<string> ExtractTokens(string visible) =>
        [.. TokenPattern().Matches(visible).Select(static match => match.Value).Distinct(StringComparer.Ordinal)];

    internal static bool AnyTokenLooksWrapped(string visible) =>
        TokenPattern().Matches(visible).Any(match => WrappedTailPattern().IsMatch(visible, match.Index + match.Length));

    internal static Uri? ExtractAuthorizeUrl(string visible)
    {
        foreach (Match match in CompleteUrlPattern().Matches(visible))
        {
            if (Uri.TryCreate(match.Value, UriKind.Absolute, out Uri? url)
                && url.AbsolutePath.EndsWith("/oauth/authorize", StringComparison.Ordinal)
                && HasParameter(url, "code_challenge")
                && HasParameter(url, "state"))
            {
                return url;
            }
        }

        return null;
    }

    internal static string ScreenTail(string visible, string? code)
    {
        IEnumerable<string> rows = visible.Split('\n')
            .Select(static row => row.Trim())
            .Where(static row => row.Length > 0)
            .TakeLast(ScreenTailLines)
            .Select(row => string.Join(' ', row.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => Redact(word, code))));
        string tail = string.Join(" / ", rows);
        return tail.Length <= ScreenTailLength ? tail : "..." + tail[^ScreenTailLength..];
    }

    private static string Redact(string word, string? code)
    {
        string bare = word.TrimStart('*');
        bool secret = bare.Contains("sk-ant", StringComparison.OrdinalIgnoreCase)
            || LongTokenRunPattern().IsMatch(bare)
            || (code is not null && SharesRun(bare, code));
        return secret ? word[..(word.Length - bare.Length)] + "[redacted]" : word;
    }

    private static bool SharesRun(string word, string code)
    {
        for (int start = 0; start + EchoedCodeRun <= word.Length; start++)
        {
            if (code.Contains(word.AsSpan(start, EchoedCodeRun), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string Said(string tail) => tail.Length == 0 ? " It showed nothing after the code." : " Its screen ended with: \"" + tail + "\".";

    private static bool HasParameter(Uri url, string name) =>
        url.Query.TrimStart('?').Split('&').Any(pair => pair.StartsWith(name + "=", StringComparison.Ordinal) && pair.Length > name.Length + 1);

    private async Task PumpAsync(Session session)
    {
        try
        {
            await ReadLoopAsync(session);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            _ = exception;
        }
#pragma warning disable CA1031 // A failed pump must not fault the disposal that waits for it; the failure is logged here.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogPumpFaulted(session.Request.Email.Value, exception.GetType().Name, exception);
        }
        finally
        {
            session.Child.Kill();
            bool expired = _clock.GetUtcNow() >= session.ExpiresAt;
            Settle(session, expired ? LoginSessionState.Expired : LoginSessionState.Failed, expired ? ExpiredMessage : EndedMessage);
            session.Started.TrySetResult();
            SessionFamilyLoginAdmission.CleanupStagingFolder(session.ConfigDirectory);
            session.MarkPumpExited();
        }
    }

    private async Task ReadLoopAsync(Session session)
    {
        while (true)
        {
            string? chunk = await session.Child.ReadAsync(session.Lifetime.Token);
            if (chunk is null)
            {
                SettleEnded(session);
                return;
            }

            if (AppendOutput(session, chunk) is not (string visible, bool codeSubmitted))
            {
                continue;
            }

            PublishSignInUrl(session, visible);
            if (codeSubmitted && await TryFinishAsync(session, visible))
            {
                return;
            }
        }
    }

    private void SettleEnded(Session session)
    {
        string last;
        lock (session.Sync)
        {
            if (!session.CodeSubmitted)
            {
                return;
            }

            last = ScreenTail(Visible(session.Output.ToString()), session.Code);
        }

        session.Child.Kill();
        Settle(session, LoginSessionState.Failed, EndedSentence + Said(last) + ManualFallback);
    }

    private static (string Visible, bool CodeSubmitted)? AppendOutput(Session session, string chunk)
    {
        lock (session.Sync)
        {
            session.Output.Append(chunk);
            bool waitsForCode = !session.CodeSubmitted && session.SignInUrl is not null;
            return waitsForCode ? null : (Visible(session.Output.ToString()), session.CodeSubmitted);
        }
    }

    private static void PublishSignInUrl(Session session, string visible)
    {
        if (session.SignInUrl is null && ExtractAuthorizeUrl(visible) is Uri url)
        {
            session.SignInUrl = SignInUrl.WithLoginHint(url, session.Request.Email);
            session.Started.TrySetResult();
        }
    }

    private async Task<bool> TryFinishAsync(Session session, string visible)
    {
        IReadOnlyList<string> tokens = ExtractTokens(visible);
        if (tokens.Count > 0)
        {
            await AcceptTokensAsync(session, tokens, visible);
            return true;
        }

        if (FailureWordPattern().IsMatch(visible))
        {
            RejectCode(session, visible);
            return true;
        }

        if (_clock.GetUtcNow() >= session.ExpiresAt)
        {
            EnforceExpiry(session);
            return true;
        }

        return false;
    }

    private async Task AcceptTokensAsync(Session session, IReadOnlyList<string> tokens, string visible)
    {
        lock (session.Sync)
        {
            session.Output.Clear();
        }

        session.Child.Kill();
        if (tokens.Count > 1 || AnyTokenLooksWrapped(visible))
        {
            Settle(session, LoginSessionState.Failed, AmbiguousMessage);
            return;
        }

        lock (session.Sync)
        {
            if (session.State != LoginSessionState.Pending)
            {
                return;
            }

            session.Delivering = true;
        }

        await DeliverAsync(session, tokens[0]);
    }

    private void RejectCode(Session session, string visible)
    {
        string said;
        lock (session.Sync)
        {
            said = ScreenTail(visible, session.Code);
        }

        session.Child.Kill();
        Settle(session, LoginSessionState.Failed, "That code was rejected; claude setup-token said: \"" + said + "\". Start again and paste the whole code from the browser." + ManualFallback);
    }

    private void EnforceExpiry(Session session)
    {
        if (_clock.GetUtcNow() < session.ExpiresAt)
        {
            return;
        }

        if (TrySettle(session, LoginSessionState.Expired, ExpiredMessage, rejectIfDelivering: true))
        {
            Cancel(session);
        }
    }

    private bool TryCancelPending(Session session)
    {
        if (!TrySettle(session, LoginSessionState.Cancelled, UserCancelledMessage, rejectIfDelivering: true))
        {
            return false;
        }

        Cancel(session);
        return true;
    }

    private static void Cancel(Session session)
    {
        session.Child.Kill();
        session.Lifetime.Cancel();
    }

    private void Settle(Session session, LoginSessionState state, string message) =>
        _ = TrySettle(session, state, message, rejectIfDelivering: false);

    private bool TrySettle(Session session, LoginSessionState state, string message, bool rejectIfDelivering)
    {
        lock (session.Sync)
        {
            if (session.State != LoginSessionState.Pending || (rejectIfDelivering && session.Delivering))
            {
                return false;
            }

            session.State = state;
            session.Message = message;
            session.FinishedAt = _clock.GetUtcNow();
        }

        if (state == LoginSessionState.Failed)
        {
            LogFailed(session.Request.Email.Value);
        }
        else if (state == LoginSessionState.Expired)
        {
            LogExpired(session.Request.Email.Value);
        }
        else if (state == LoginSessionState.Cancelled)
        {
            LogCancelled(session.Request.Email.Value);
        }

        session.Finished.TrySetResult();
        return true;
    }

    private void EvictFinishedSessions()
    {
        DateTimeOffset now = _clock.GetUtcNow();
        foreach (Session session in _sessions.Values)
        {
            bool due;
            lock (session.Sync)
            {
                due = session.FinishedAt is DateTimeOffset finished && now - finished >= CompletedSessionRetention && session.Pump.IsCompleted;
            }

            if (due && _sessions.TryRemove(session.Id.Value, out Session? removed))
            {
                removed.Dispose();
            }
        }
    }

    private static LoginSession Snapshot(Session session)
    {
        lock (session.Sync)
        {
            return new LoginSession(session.Id, session.Request.Email, session.SignInUrl, session.State, session.Message, session.ExpiresAt);
        }
    }

    [GeneratedRegex(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)?|\x1B[@-Z\\-_]|[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex ControlSequencePattern();

    [GeneratedRegex(@"(?<![^\s])sk-ant-oat01-[A-Za-z0-9_-]{32,}(?=\s)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"\G[ \t]*\r?\n[ \t]*[A-Za-z0-9_-]+[ \t]*(?:\r?\n|$)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex WrappedTailPattern();

    [GeneratedRegex(@"https://[^\s\p{Cc}""'<>]+(?=\s)", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex CompleteUrlPattern();

    [GeneratedRegex(@"[A-Za-z0-9_-]{24,}", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LongTokenRunPattern();

    [GeneratedRegex(@"\b(?:error|failed|failure|invalid|expired|denied|unauthorized|retry)\b", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex FailureWordPattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "CI token for {Account} started (secret {Secret})")]
    private partial void LogStarted(string account, string secret);

    [LoggerMessage(Level = LogLevel.Information, Message = "CI token for {Account} set as secret {Secret}")]
    private partial void LogSecretSet(string account, string secret);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CI token for {Account} could not be stored as secret {Secret}")]
    private partial void LogSecretFailed(string account, string secret);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CI token for {Account} could not be kept in the OS store")]
    private partial void LogTokenNotKept(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CI token for {Account} was set but the roster could not be updated ({Failure})")]
    private partial void LogRosterNotUpdated(string account, string failure, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CI token for {Account} failed")]
    private partial void LogFailed(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CI token for {Account} expired")]
    private partial void LogExpired(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "CI token for {Account} cancelled")]
    private partial void LogCancelled(string account);

    [LoggerMessage(Level = LogLevel.Error, Message = "CI token for {Account} stopped unexpectedly ({Failure})")]
    private partial void LogPumpFaulted(string account, string failure, Exception exception);

    private sealed class Session : IDisposable
    {
        public Session(LoginSessionId id, CiTokenRequest request, string configDirectory, ILoginChild child, DateTimeOffset expiresAt, TimeProvider clock)
        {
            Id = id;
            Request = request;
            ConfigDirectory = configDirectory;
            Child = child;
            ExpiresAt = expiresAt;
            Lifetime = new CancellationTokenSource(SessionLifetime, clock);
        }

        public LoginSessionId Id { get; }

        public CiTokenRequest Request { get; }

        public string ConfigDirectory { get; }

        public ILoginChild Child { get; }

        public DateTimeOffset ExpiresAt { get; }

        public CancellationTokenSource Lifetime { get; }

        public CancellationTokenSource PumpExited { get; } = new();

        public object Sync { get; } = new();

        public StringBuilder Output { get; } = new();

        public Uri? SignInUrl { get; set; }

        public bool CodeSubmitted { get; set; }

        public string? Code { get; set; }

        public bool Delivering { get; set; }

        public LoginSessionState State { get; set; } = LoginSessionState.Pending;

        public string? Message { get; set; }

        public DateTimeOffset? FinishedAt { get; set; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Pump { get; set; } = Task.CompletedTask;

        private int _disposed;

        public void MarkPumpExited()
        {
            try
            {
                PumpExited.Cancel();
            }
            catch (ObjectDisposedException exception)
            {
                _ = exception;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Child.Dispose();
            Lifetime.Dispose();
            PumpExited.Dispose();
        }
    }
}
