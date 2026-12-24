using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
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

    Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken);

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

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Awaits the session's Started TaskCompletionSource signaled by the background pump started in this method; this host has no SynchronizationContext.")]
    public async Task<Result<LoginSession, string>> StartAsync(CiTokenRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        Result<Unit, string> writable = await _secrets.CheckAsync(cancellationToken);
        if (writable.IsFailure)
        {
            return Result<LoginSession, string>.Failure(writable.Error);
        }

        Session session;
        lock (_admission)
        {
            EvictFinishedSessions();
            if (_sessions.Values.FirstOrDefault(static running => running.State == LoginSessionState.Pending) is Session running)
            {
                EnforceExpiry(running);
                if (running.State == LoginSessionState.Pending)
                {
                    return Result<LoginSession, string>.Failure(
                        "a CI token for " + running.Request.Email.Value + " is already being generated; finish it or let it expire first");
                }
            }

            string configDirectory = Directory.CreateTempSubdirectory("claude-code-account-rotation-setup-token-").FullName;
            Result<ILoginChild, string> child = _start(Arguments, configDirectory);
            if (child.IsFailure)
            {
                SessionFamilyLoginAdmission.CleanupStagingFolder(configDirectory);
                return Result<LoginSession, string>.Failure(child.Error);
            }

            session = new Session(LoginSessionId.New(), request, configDirectory, child.Value, _clock.GetUtcNow() + SessionLifetime, _clock);
            _sessions[session.Id.Value] = session;
            session.Pump = Task.Run(() => PumpAsync(session), CancellationToken.None);
        }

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

    private async Task DeliverAsync(Session session, string token)
    {
        CiTokenRequest request = session.Request;
        string? previous = await _keys.ReadAsync(SecretKind.CiToken, request.Email, CancellationToken.None) is { IsSuccess: true, Value: string stored } ? stored : null;
        Result<Unit, string> kept = await _keys.WriteAsync(SecretKind.CiToken, request.Email, token, CancellationToken.None);
        if (kept.IsFailure)
        {
            LogTokenNotKept(request.Email.Value);
        }

        HalfWrites writes = await WriteHalvesAsync(request, token);
        _marks?.Start(writes.Set.Where(static half => half.IsKey).Select(static half => half.Role.Key!.Secret), writes.RateLimited);

        using IDisposable? permit = kept.IsSuccess ? await TryHoldGateAsync() : null;
        KeptToken keptToken = await JudgeKeptAsync(request.Email, token, kept, previous);
        var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
        if (writes.Set.Count == 0)
        {
            await SettleNothingSetAsync(session, writes, keptToken, today);
            return;
        }

        await RecordDeliveryAsync(session, writes, keptToken, today);
    }

    private async Task<HalfWrites> WriteHalvesAsync(CiTokenRequest request, string token)
    {
        (string? key, string? keyError) = request.Roles.Any(static role => role.Key is not null)
            ? await ReadKeyAsync(request.Email)
            : (null, null);

        List<(RoleTarget Role, bool IsKey, DateTimeOffset SetAt)> set = [];
        List<(RoleTarget Role, bool IsKey, string Error)> failed = [];
        string? stop = null;
        foreach ((RoleTarget role, bool isKey, SecretTarget target) in request.Roles.SelectMany(static role => role.Key is SecretTarget keyTarget
            ? new[] { (role, false, role.Token), (role, true, keyTarget) }
            : [(role, false, role.Token)]))
        {
            string? error = stop ?? (isKey ? keyError : null) ?? await WriteSecretAsync(target, isKey ? key! : token);
            if (error is null)
            {
                LogSecretSet(request.Email.Value, target.Secret.Name);
                set.Add((role, isKey, _clock.GetUtcNow()));
                continue;
            }

            LogSecretFailed(request.Email.Value, target.Secret.Name);
            failed.Add((role, isKey, error));
            if (error == GhSecretWriter.RateLimitMessage)
            {
                stop = SecretWrites.RateLimitStop;
            }
        }

        return new HalfWrites(set, failed, RateLimited: stop is not null);
    }

    private async Task<string?> WriteSecretAsync(SecretTarget target, string value)
    {
        Result<Unit, string> written = await _secrets.SetAsync(target.Secret, target.Visibility, target.Repositories, value, CancellationToken.None);
        return written.IsSuccess ? null : written.Error;
    }

    private async Task<KeptToken> JudgeKeptAsync(AccountEmail email, string token, Result<Unit, string> kept, string? previous)
    {
        if (kept.IsFailure)
        {
            return new KeptToken(StillStored: false, previous, " The token could not be kept in the OS store (" + kept.Error.TrimEnd('.') + "), so Assign to role cannot send it again.");
        }

        bool stillStored = await _keys.ReadAsync(SecretKind.CiToken, email, CancellationToken.None) is { IsSuccess: true, Value: string held }
            && string.Equals(held, token, StringComparison.Ordinal);
        return new KeptToken(stillStored, previous, stillStored ? string.Empty : " The stored CI token was replaced or deleted while this ran, so this one is not kept.");
    }

    private async Task SettleNothingSetAsync(Session session, HalfWrites writes, KeptToken kept, DateOnly today)
    {
        bool recorded = kept.StillStored && await RecordKeptAsync(session.Request.Email, today, kept.Previous);
        string reason = writes.Failed.Count == 1 ? writes.Failed[0].Error : NotSet(writes.Failed, holders: null);
        Settle(
            session,
            LoginSessionState.Failed,
            "The token was made but could not be stored: " + reason.TrimEnd('.')
            + (recorded
                ? ". It is kept in this machine's OS store; send it with Assign to role once that is fixed."
                : ". The token was not kept anywhere, so it can never be used; start again once that is fixed."));
    }

    private async Task RecordDeliveryAsync(Session session, HalfWrites writes, KeptToken kept, DateOnly today)
    {
        AccountEmail email = session.Request.Email;
        Dictionary<(RoleTarget, bool), string> holders = [];
        bool removed = false;
        try
        {
            await _roster.UpdateAsync(
                roster =>
                {
                    RosterEntry? found = roster.Find(email);
                    removed = found is null;
                    AddOtherHolders(holders, roster, email, writes.Failed);
                    RosterEntry entry = WithHalves(found ?? new RosterEntry(email), writes.Set, today);
                    if (kept.StillStored)
                    {
                        entry = entry with { CiTokenStoredOn = today };
                    }

                    return removed ? roster.With(entry).Without(email) : roster.With(entry);
                },
                CancellationToken.None,
                via: LaneVia.Assign);
        }
#pragma warning disable CA1031 // The secrets are already set, so any roster failure must still end in a message that says so; it is logged here.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogRosterNotUpdated(email.Value, exception.GetType().Name, exception);
            await SettleRosterNotUpdatedAsync(session, writes, kept, today);
            return;
        }

        string keptNote = kept.Note;
        if (removed && kept.StillStored)
        {
            _ = await _keys.DeleteAsync(SecretKind.CiToken, email, CancellationToken.None);
            keptNote = string.Empty;
        }

        string expires = " The token expires around " + today.AddDays((int)TokenLifetime.TotalDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".";
        string outcome = removed
            ? "Set " + writes.SetNames + " from " + email.Value + ", but the roster was not updated because that account was removed while this ran; no account on the roster backs those halves now."
            : "Set " + writes.SetNames + " from " + email.Value + ".";
        string notSet = writes.Failed.Count == 0 ? string.Empty : " " + NotSet(writes.Failed, holders, email.Value);
        Settle(session, writes.Outcome, outcome + notSet + expires + keptNote);
    }

    private async Task SettleRosterNotUpdatedAsync(Session session, HalfWrites writes, KeptToken kept, DateOnly today)
    {
        string keptNote = kept.Note;
        if (kept.StillStored)
        {
            await RestoreAsync(session.Request.Email, kept.Previous);
            keptNote = kept.Previous is null ? " The token was not kept in the OS store." : " The token was not kept in the OS store; the one stored before it still is.";
        }

        string tokenNames = string.Join("; ", writes.Set.Where(static half => !half.IsKey).Select(static half => half.Role.Token.Secret.ToString()));
        string byHand = tokenNames.Length == 0
            ? string.Empty
            : " On this card open Edit, set \"CI token generated on\" to " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                + " and the CI secret name and where to each of these in turn, saving each: " + tokenNames + ".";
        string notSet = writes.Failed.Count == 0 ? string.Empty : " " + NotSet(writes.Failed, holders: null);
        Settle(
            session,
            writes.Outcome,
            "Set " + writes.SetNames + ", but the roster could not be updated, so the card does not show it yet." + byHand + notSet + keptNote);
    }

    private static void AddOtherHolders(
        Dictionary<(RoleTarget, bool), string> holders,
        Roster roster,
        AccountEmail email,
        IEnumerable<(RoleTarget Role, bool IsKey, string Error)> halves)
    {
        foreach ((RoleTarget role, bool isKey, _) in halves)
        {
            if (roster.Entries.FirstOrDefault(other => other.Email != email && other.CiRoles.Any(held => held.Role.Equals(role.Role) && (isKey ? held.HasKey : held.HasToken))) is RosterEntry holder)
            {
                holders[(role, isKey)] = holder.Email.Value;
            }
        }
    }

    private static RosterEntry WithHalves(RosterEntry entry, IEnumerable<(RoleTarget Role, bool IsKey, DateTimeOffset SetAt)> halves, DateOnly today)
    {
        RosterEntry claiming = entry;
        foreach ((RoleTarget role, bool isKey, DateTimeOffset setAt) in halves)
        {
            claiming = isKey ? claiming.ClaimingKey(role.Role, today, setAt) : claiming.ClaimingToken(role.Role, today, setAt);
        }

        return claiming;
    }

    private async Task<IDisposable?> TryHoldGateAsync() =>
        _gate is null ? null : await _gate.TryAcquireAsync(_gateTimeout, CancellationToken.None);

    private async Task<bool> RecordKeptAsync(AccountEmail email, DateOnly today, string? previous)
    {
        bool recorded = false;
        bool gone = false;
        try
        {
            await _roster.UpdateAsync(
                roster =>
                {
                    if (roster.Find(email) is not RosterEntry entry)
                    {
                        gone = true;
                        return roster;
                    }

                    recorded = true;
                    return roster.With(entry with { CiTokenStoredOn = today });
                },
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            recorded = false;
        }

        if (!recorded)
        {
            await RestoreAsync(email, gone ? null : previous);
        }

        return recorded;
    }

    private async Task RestoreAsync(AccountEmail email, string? previous) =>
        _ = previous is null
            ? await _keys.DeleteAsync(SecretKind.CiToken, email, CancellationToken.None)
            : await _keys.WriteAsync(SecretKind.CiToken, email, previous, CancellationToken.None);

    private async Task<(string? Key, string? Error)> ReadKeyAsync(AccountEmail email)
    {
        Result<string?, string> read = await _keys.ReadAsync(SecretKind.ConsoleApiKey, email, CancellationToken.None);
        if (read.IsFailure)
        {
            return (null, "the OS store could not read this account's Console key: " + read.Error);
        }

        return read.Value is null
            ? (null, "this account has no Console key in the OS store; paste it with Set API key")
            : (read.Value, null);
    }

    private static CiTokenSecret Secret(RoleTarget role, bool isKey) => isKey ? role.Key!.Secret : role.Token.Secret;

    private static string NotSet(List<(RoleTarget Role, bool IsKey, string Error)> failed, Dictionary<(RoleTarget, bool), string>? holders, string? email = null) =>
        "Not set: " + string.Join("; ", failed.Select(half =>
        {
            string line = half.Role.Role.Name + " " + (half.IsKey ? "key" : "token") + " (" + Secret(half.Role, half.IsKey) + "): " + half.Error.TrimEnd('.');
            bool split = half.Role.Key is not null && !failed.Any(other => other.Role == half.Role && other.IsKey != half.IsKey);
            if (!split || email is null)
            {
                return line;
            }

            string other = holders is not null && holders.TryGetValue((half.Role, half.IsKey), out string? holder) ? "from " + holder : "not from any account on the roster";
            return line + ". The role is split: " + (half.IsKey ? "token from " + email + ", key " + other : "token " + other + ", key from " + email)
                + "; " + (half.IsKey ? "re-send the key with Push API key" : "re-send the token with Generate CI token");
        })) + ".";

    private void EnforceExpiry(Session session)
    {
        lock (session.Sync)
        {
            if (session.State != LoginSessionState.Pending || session.Delivering || _clock.GetUtcNow() < session.ExpiresAt)
            {
                return;
            }
        }

        Settle(session, LoginSessionState.Expired, ExpiredMessage);
        Cancel(session);
    }

    private static void Cancel(Session session)
    {
        session.Child.Kill();
        session.Lifetime.Cancel();
    }

    private void Settle(Session session, LoginSessionState state, string message)
    {
        lock (session.Sync)
        {
            if (session.State != LoginSessionState.Pending)
            {
                return;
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

        session.Finished.TrySetResult();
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

    [LoggerMessage(Level = LogLevel.Error, Message = "CI token for {Account} stopped unexpectedly ({Failure})")]
    private partial void LogPumpFaulted(string account, string failure, Exception exception);

    private sealed record KeptToken(bool StillStored, string? Previous, string Note);

    private sealed record HalfWrites(
        List<(RoleTarget Role, bool IsKey, DateTimeOffset SetAt)> Set,
        List<(RoleTarget Role, bool IsKey, string Error)> Failed,
        bool RateLimited)
    {
        public string SetNames => string.Join(", ", Set.Select(static half => Secret(half.Role, half.IsKey).ToString()));

        public LoginSessionState Outcome => Failed.Count == 0 ? LoginSessionState.Completed : LoginSessionState.Failed;
    }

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

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Child.Dispose();
            Lifetime.Dispose();
        }
    }
}
