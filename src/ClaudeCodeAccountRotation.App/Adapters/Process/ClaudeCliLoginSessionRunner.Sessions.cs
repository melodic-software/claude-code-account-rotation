using System.Diagnostics.CodeAnalysis;
using System.Text;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed partial class ClaudeCliLoginSessionRunner
{
    /// <inheritdoc />
    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Awaits the session's Started TaskCompletionSource signaled by the background pump started in this method; this host has no SynchronizationContext.")]
    public async Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        CancellationToken cancellationToken)
    {
        if (familyId is { IsDefault: true })
        {
            return Result<LoginSession, SessionFamilyLoginError>.Failure(
                new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "Secondary session login requires a non-default session family id."));
        }

        if (_sessionFamilies is null || _sessionFamilyAdmission is null)
        {
            return Result<LoginSession, SessionFamilyLoginError>.Failure(
                new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "Session family storage is not configured."));
        }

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
                return Result<LoginSession, SessionFamilyLoginError>.Failure(
                    new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, "another credential change is in progress; try the login again in a moment"));
            }

            if (IsSessionFamilyLoginRunning(email))
            {
                return Result<LoginSession, SessionFamilyLoginError>.Failure(
                    new SessionFamilyLoginError(
                        SessionFamilyLoginErrorKind.LoginInProgress,
                        "a session login for " + email.Value + " is already running; finish it or let it expire first"));
            }

            Result<SessionFamilyId, SessionFamilyLoginError> resolvedFamily = ResolveTargetFamilyUnderGate(email, familyId);
            if (resolvedFamily.IsFailure)
            {
                return Result<LoginSession, SessionFamilyLoginError>.Failure(resolvedFamily.Error);
            }

            SessionFamilyId targetFamily = resolvedFamily.Value;
            string destinationSlot = _sessionFamilies.SlotPathFor(email, targetFamily);
            if (RunningAgainst(destinationSlot) is not null)
            {
                return Result<LoginSession, SessionFamilyLoginError>.Failure(
                    new SessionFamilyLoginError(
                        SessionFamilyLoginErrorKind.LoginInProgress,
                        "a session login for " + email.Value + " is already running; finish it or let it expire first"));
            }

            if (IsDestinationSlotOccupied(destinationSlot))
            {
                return Result<LoginSession, SessionFamilyLoginError>.Failure(
                    new SessionFamilyLoginError(
                        SessionFamilyLoginErrorKind.CouldNotStart,
                        "session " + targetFamily.Value + " for " + email.Value + " already exists or is in transit"));
            }

            var id = LoginSessionId.New();
            string stagingFolder = _sessionFamilies.CreateLoginStagingFolder(email, targetFamily, id);
            Result<ILoginChild, string> child = _start(Arguments(email), stagingFolder);
            if (child.IsFailure)
            {
                SessionFamilyLoginAdmission.CleanupStagingFolder(stagingFolder);
                return Result<LoginSession, SessionFamilyLoginError>.Failure(
                    new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, child.Error));
            }

            session = new Session(
                id,
                email,
                stagingFolder,
                child.Value,
                credentialFileAtStart: null,
                accountAtStart: null,
                _clock.GetUtcNow() + SessionLifetime,
                SessionLifetime,
                _clock,
                sessionFamily: targetFamily,
                destinationSlotFolder: destinationSlot);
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
            return Result<LoginSession, SessionFamilyLoginError>.Failure(
                new SessionFamilyLoginError(
                    SessionFamilyLoginErrorKind.CouldNotStart,
                    "the CLI printed no sign-in URL; run `claude auth login` by hand once to see what it says"));
        }

        return Result<LoginSession, SessionFamilyLoginError>.Success(Snapshot(session));
    }

    /// <inheritdoc />
    public bool IsSessionFamilyLoginRunning(AccountEmail email)
    {
        EvictFinishedSessions();
        foreach (Session running in _sessions.Values)
        {
            EnforceExpiry(running);
            if (running.State == LoginSessionState.Pending
                && running.SessionFamily is not null
                && running.Email == email)
            {
                return true;
            }
        }

        return false;
    }

    private Result<SessionFamilyId, SessionFamilyLoginError> ResolveTargetFamilyUnderGate(AccountEmail email, SessionFamilyId? requested)
    {
        if (requested is SessionFamilyId explicitFamily)
        {
            return Result<SessionFamilyId, SessionFamilyLoginError>.Success(explicitFamily);
        }

        string accountFolder = _profiles.FolderPathFor(email);
        IReadOnlyList<SessionFamilyId> existing = Directory.Exists(accountFolder)
            ? SessionFamilyStore.ListFamilyIds(accountFolder)
            : [SessionFamilyId.Default];
        Result<SessionFamilyId, string> next = MultiSessionPolicy.AllocateNextFamilyId(existing);
        return next.IsSuccess
            ? Result<SessionFamilyId, SessionFamilyLoginError>.Success(next.Value)
            : Result<SessionFamilyId, SessionFamilyLoginError>.Failure(
                new SessionFamilyLoginError(SessionFamilyLoginErrorKind.LimitReached, next.Error));
    }

    private bool IsDestinationSlotOccupied(string destinationSlot) =>
        File.Exists(Path.Combine(destinationSlot, FileSystemCredentialPairStore.FileName))
        || File.Exists(HolderRecordFile.PathIn(destinationSlot))
        || _sessionFamilies!.HasTransitFile(destinationSlot);

    private async Task<(LoginSessionState State, string Message, bool KeepOldOnRetry, bool RunLogout)?> TryFinishSessionFamilyAsync(Session session)
    {
        if (session.SessionFamily is not SessionFamilyId familyId || _sessionFamilyAdmission is null)
        {
            return null;
        }

        (LoginSessionState familyState, string familyMessage) = await _sessionFamilyAdmission.AdmitAsync(
            session.Email,
            familyId,
            session.Folder,
            CancellationToken.None);
        return (familyState, familyMessage, false, false);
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
            TimeProvider clock,
            SessionFamilyId? sessionFamily = null,
            string? destinationSlotFolder = null)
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
            SessionFamily = sessionFamily;
            DestinationSlotFolder = destinationSlotFolder;
        }

        public LoginSessionId Id { get; }

        public AccountEmail Email { get; }

        public string Folder { get; }

        public SessionFamilyId? SessionFamily { get; }

        public string? DestinationSlotFolder { get; }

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
