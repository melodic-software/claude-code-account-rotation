using System.Security.Cryptography;
using System.Text;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed record LoginFolder(
    LoginSessionId SessionId,
    string Path,
    byte[]? CredentialFileAtStart = null,
    OAuthAccountBlock? AccountAtStart = null);

internal sealed record FamilySlotDestination(SessionFamilyId Family, string SlotFolder);

internal sealed record LoginSessionCallbacks(
    Func<Func<ClaudeCliLoginSession?>, CancellationToken, Task<string?>> ClearConflict,
    Func<string, ClaudeCliLoginSession?> RunningAgainst,
    Func<Func<ClaudeCliLoginSession, bool>, ClaudeCliLoginSession?> FindPending,
    Func<AccountEmail, LoginFolder, ILoginChild, FamilySlotDestination?, ClaudeCliLoginSession> StartSession,
    Func<ClaudeCliLoginSession, CancellationToken, Task<Result<LoginSession, string>>> SignInSnapshot);

internal sealed class ClaudeCliLoginSession : IDisposable
{
    public ClaudeCliLoginSession(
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
        ExpiresAt = clock.GetUtcNow() + ClaudeCliLoginSessionRunner.SessionLifetime;
        Lifetime = new CancellationTokenSource(ClaudeCliLoginSessionRunner.SessionLifetime, clock);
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

    public CancellationTokenSource Started { get; } = new();

    public TaskCompletionSource? Echo { get; set; }

    public Task Pump { get; set; } = Task.CompletedTask;

    public ITimer? Eviction { get; set; }

    public int EvictWhenPumpCompletes;

    private int _disposed;

    public static string? Digest(byte[]? credentialFile) =>
        credentialFile is null ? null : Convert.ToHexString(SHA256.HashData(credentialFile));

    public void MarkStarted()
    {
        try
        {
            Started.Cancel();
        }
        catch (ObjectDisposedException exception)
        {
            _ = exception;
        }
    }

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
        Started.Dispose();
        PumpExited.Dispose();
    }
}

internal sealed class ClaudeCliSessionFamilyStarter
{
    private readonly LoginChildFactory _start;
    private readonly ProfileFolderStore _profiles;
    private readonly SessionFamilyStore? _sessionFamilies;
    private readonly SessionFamilyLoginAdmission? _sessionFamilyAdmission;
    private readonly CredentialMutationGate _gate;
    private readonly LoginSessionCallbacks _callbacks;

    public ClaudeCliSessionFamilyStarter(
        LoginCommands commands,
        LoginFolders folders,
        CredentialMutationGate gate,
        LoginSessionCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(callbacks);
        _start = commands.Start;
        _profiles = folders.Profiles;
        _sessionFamilies = folders.SessionFamilies;
        _gate = gate;
        _callbacks = callbacks;
        SubscriptionTierPolicy tierPolicy = commands.TierPolicy ?? SubscriptionTierPolicy.Default;
        _sessionFamilyAdmission = _sessionFamilies is null
            ? null
            : new SessionFamilyLoginAdmission(folders, _sessionFamilies, commands, tierPolicy);
    }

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

        if (replace && await _callbacks.ClearConflict(() => FindConflictingSessionFamily(email, familyId), cancellationToken) is string clearError)
        {
            return CouldNotStart(clearError);
        }

        ClaudeCliLoginSession session;
        using (IDisposable? permit = await _gate.TryAcquireAsync(ClaudeCliLoginSessionRunner.GateWait, cancellationToken))
        {
            if (permit is null)
            {
                return CouldNotStart(ClaudeCliLoginSessionRunner.BusyMessage);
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
            if (_callbacks.RunningAgainst(destinationSlot) is not null)
            {
                return AlreadyRunning(email);
            }

            if (IsDestinationSlotOccupied(destinationSlot))
            {
                return CouldNotStart("session " + targetFamily.Value + " for " + email.Value + " already exists or is in transit");
            }

            var id = LoginSessionId.New();
            string stagingFolder = _sessionFamilies.CreateLoginStagingFolder(email, targetFamily, id);
            Result<ILoginChild, string> child = _start(ClaudeCliLoginSessionRunner.Arguments(email), stagingFolder);
            if (child.IsFailure)
            {
                SessionFamilyLoginAdmission.CleanupStagingFolder(stagingFolder);
                return CouldNotStart(child.Error);
            }

            session = _callbacks.StartSession(
                email,
                new LoginFolder(id, stagingFolder),
                child.Value,
                new FamilySlotDestination(targetFamily, destinationSlot));
        }

        Result<LoginSession, string> started = await _callbacks.SignInSnapshot(session, cancellationToken);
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

    public async Task<(LoginSessionState State, string Message)?> TryFinishSessionFamilyAsync(ClaudeCliLoginSession session)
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

    private ClaudeCliLoginSession? FindPendingSessionFamily(AccountEmail email) =>
        _callbacks.FindPending(running => running.SessionFamily is not null && running.Email == email);

    private ClaudeCliLoginSession? FindConflictingSessionFamily(AccountEmail email, SessionFamilyId? requested)
    {
        if (FindPendingSessionFamily(email) is ClaudeCliLoginSession runningFamily)
        {
            return runningFamily;
        }

        Result<SessionFamilyId, SessionFamilyLoginError> resolved = ResolveTargetFamilyUnderGate(email, requested);
        return resolved.IsSuccess
            ? _callbacks.RunningAgainst(_sessionFamilies!.SlotPathFor(email, resolved.Value))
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
}
