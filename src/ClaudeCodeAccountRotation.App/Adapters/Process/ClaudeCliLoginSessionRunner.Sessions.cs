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
    public Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        CancellationToken cancellationToken) =>
        StartSessionFamilyAsync(email, familyId, replace: false, cancellationToken);

    public async Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        bool replace,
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

        if (replace && await ClearConflictAsync(() => FindConflictingSessionFamily(email, familyId), cancellationToken) is string clearError)
        {
            return CouldNotStart(clearError);
        }

        Session session;
        using (IDisposable? permit = await _gate.TryAcquireAsync(_gateWait, cancellationToken))
        {
            if (permit is null)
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
                email,
                new LoginFolder(id, stagingFolder),
                child.Value,
                _clock,
                new FamilySlotDestination(targetFamily, destinationSlot));
            Launch(session);
        }

        Result<LoginSession, string> started = await SignInSnapshotAsync(session, cancellationToken);
        return started.IsSuccess
            ? Result<LoginSession, SessionFamilyLoginError>.Success(started.Value)
            : CouldNotStart(started.Error);

        static Result<LoginSession, SessionFamilyLoginError> CouldNotStart(string message) =>
            Result<LoginSession, SessionFamilyLoginError>.Failure(new SessionFamilyLoginError(SessionFamilyLoginErrorKind.CouldNotStart, message));

        static string AlreadyRunningText(AccountEmail email) =>
            "a token family login for " + email.Value + " is already running; finish it, cancel it, or let it expire first";

        static Result<LoginSession, SessionFamilyLoginError> AlreadyRunning(AccountEmail email) =>
            Result<LoginSession, SessionFamilyLoginError>.Failure(
                new SessionFamilyLoginError(SessionFamilyLoginErrorKind.LoginInProgress, AlreadyRunningText(email)));
    }

    public bool IsSessionFamilyLoginRunning(AccountEmail email) =>
        FindPendingSessionFamily(email) is not null;

    private Session? FindPendingSessionFamily(AccountEmail email) =>
        FindPending(running => running.SessionFamily is not null && running.Email == email);

    private Session? FindConflictingSessionFamily(AccountEmail email, SessionFamilyId? requested)
    {
        if (FindPendingSessionFamily(email) is Session runningFamily)
        {
            return runningFamily;
        }

        Result<SessionFamilyId, SessionFamilyLoginError> resolved = ResolveTargetFamilyUnderGate(email, requested);
        return resolved.IsSuccess
            ? RunningAgainst(_sessionFamilies!.SlotPathFor(email, resolved.Value))
            : null;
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

    private sealed record LoginFolder(LoginSessionId SessionId, string Path, byte[]? CredentialFileAtStart = null, OAuthAccountBlock? AccountAtStart = null);

    private sealed record FamilySlotDestination(SessionFamilyId Family, string SlotFolder);

    private sealed class Session : IDisposable
    {
        public Session(
            AccountEmail email,
            LoginFolder folder,
            ILoginChild child,
            TimeProvider clock,
            FamilySlotDestination? destination = null)
        {
            Id = folder.SessionId;
            Email = email;
            Folder = folder.Path;
            Child = child;
            CredentialFileAtStart = folder.CredentialFileAtStart;
            AccountAtStart = folder.AccountAtStart;
            CredentialFileDigestAtStart = Digest(folder.CredentialFileAtStart);
            ExpiresAt = clock.GetUtcNow() + SessionLifetime;
            Lifetime = new CancellationTokenSource(SessionLifetime, clock);
            SessionFamily = destination?.Family;
            DestinationSlotFolder = destination?.SlotFolder;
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

        public CancellationTokenSource PumpExited { get; } = new();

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

            Eviction?.Dispose();
            Child.Dispose();
            Lifetime.Dispose();
            PumpExited.Dispose();
        }
    }
}
