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
    public async Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        CancellationToken cancellationToken)
    {
        if (familyId is { IsDefault: true })
        {
            return CouldNotStart("A login for another token family needs an id other than the default one.");
        }

        if (_sessionFamilies is null || _sessionFamilyAdmission is null)
        {
            return CouldNotStart("Session family storage is not configured.");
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
                return CouldNotStart(BusyMessage);
            }

            if (IsSessionFamilyLoginRunning(email))
            {
                return AlreadyRunning(email);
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
                return AlreadyRunning(email);
            }

            if (IsDestinationSlotOccupied(destinationSlot))
            {
                return CouldNotStart("session " + targetFamily.Value + " for " + email.Value + " already exists or is in transit");
            }

            var id = LoginSessionId.New();
            string stagingFolder = _sessionFamilies.CreateLoginStagingFolder(email, targetFamily, id);
            Result<ILoginChild, string> child = _start(Arguments(email), stagingFolder);
            if (child.IsFailure)
            {
                SessionFamilyLoginAdmission.CleanupStagingFolder(stagingFolder);
                return CouldNotStart(child.Error);
            }

            session = new Session(
                id,
                email,
                stagingFolder,
                child.Value,
                credentialFileAtStart: null,
                accountAtStart: null,
                _clock.GetUtcNow() + SessionLifetime,
                _clock,
                sessionFamily: targetFamily,
                destinationSlotFolder: destinationSlot);
            Launch(session);
        }
        finally
        {
            permit?.Dispose();
        }

        Result<LoginSession, string> started = await SignInSnapshotAsync(session, cancellationToken);
        return started.IsSuccess
            ? Result<LoginSession, SessionFamilyLoginError>.Success(started.Value)
            : CouldNotStart(started.Error);

        static Result<LoginSession, SessionFamilyLoginError> CouldNotStart(string message) =>
            Result<LoginSession, SessionFamilyLoginError>.Failure(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, message));

        static Result<LoginSession, SessionFamilyLoginError> AlreadyRunning(AccountEmail email) =>
            Result<LoginSession, SessionFamilyLoginError>.Failure(
                new SessionFamilyLoginError(
                    SessionFamilyLoginErrorKind.LoginInProgress,
                    "a token family login for " + email.Value + " is already running; finish it or let it expire first"));
    }

    public bool IsSessionFamilyLoginRunning(AccountEmail email) =>
        FindPending(running => running.SessionFamily is not null && running.Email == email) is not null;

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

    private async Task<(LoginSessionState State, string Message)?> TryFinishSessionFamilyAsync(Session session)
    {
        if (session.SessionFamily is not SessionFamilyId familyId || _sessionFamilyAdmission is null)
        {
            return null;
        }

        return await _sessionFamilyAdmission.AdmitAsync(
            session.Email,
            familyId,
            session.Folder,
            CancellationToken.None);
    }

    private void Launch(Session session)
    {
        session.Pump = Task.Run(() => PumpAsync(session), CancellationToken.None);
        _sessions[session.Id.Value] = session;
        LogLoginStarted(session.Email.Value);
    }

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Awaits the session's Started TaskCompletionSource signaled by the background pump; this host has no SynchronizationContext.")]
    private async Task<Result<LoginSession, string>> SignInSnapshotAsync(Session session, CancellationToken cancellationToken)
    {
        await session.Started.Task.WaitForReplyAsync(_replyBudget, _clock, cancellationToken);
        if (session.SignInUrl is null)
        {
            Cancel(session);
            return Result<LoginSession, string>.Failure(NoUrlMessage);
        }

        return Result<LoginSession, string>.Success(Snapshot(session));
    }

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
            Lifetime = new CancellationTokenSource(SessionLifetime, clock);
            SessionFamily = sessionFamily;
            DestinationSlotFolder = destinationSlotFolder;
        }

        public LoginSessionId Id { get; }

        public AccountEmail Email { get; }

        public string Folder { get; }

        public SessionFamilyId? SessionFamily { get; }

        public string? DestinationSlotFolder { get; }

        public ILoginChild Child { get; }

        public string? CredentialFileDigestAtStart { get; }

        public byte[]? CredentialFileAtStart { get; }

        public OAuthAccountBlock? AccountAtStart { get; }

        public DateTimeOffset ExpiresAt { get; }

        public DateTimeOffset? FinishedAt { get; set; }

        public CancellationTokenSource Lifetime { get; }

        public object Sync { get; } = new();

        public StringBuilder Output { get; } = new();

        public Uri? SignInUrl { get; set; }

        public LoginSessionState State { get; set; } = LoginSessionState.Pending;

        public string? Message { get; set; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? Echo { get; set; }

        public Task Pump { get; set; } = Task.CompletedTask;

        public ITimer? Eviction { get; set; }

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
