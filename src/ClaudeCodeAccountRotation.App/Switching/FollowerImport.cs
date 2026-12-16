using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>
/// The follower's staged import, held across two calls, and the release that
/// is the same transaction with its incoming half empty.
/// <para>
/// A <b>release</b> is not a second protocol and deliberately not a second
/// route. The leader asks for one by sending an <see cref="ImportRequest"/>
/// with no <c>claimedPath</c>: nothing is staged, F4 exports this side's live
/// pair exactly as it always does, the leader reads that export natively and
/// gates the commit exactly as it always does, and F5 removes the live pair
/// rather than renaming a staged one over it. One journal, one crash table,
/// one commit budget, one heartbeat, one idle self-abort. The only thing that
/// changes is which half of the entry is null.
/// </para>
/// <para>
/// <c>POST /api/import</c> runs F1 to F4 and <b>stops</b>: the incoming pair is
/// staged and the outgoing pair is exported, but the live file is untouched and
/// the answer is <c>Exported {fa}</c> (or <c>Exported {none}</c>). Only
/// <c>POST /api/import/commit</c> runs F5 to F8, and this class refuses it
/// unless its own journal reads <see cref="ImportStep.Exported"/>. That refusal
/// lives here, in the follower, rather than in the caller, so a leader that
/// forgets to gate cannot skip the one check that stands between a host power
/// loss and a lost credential lineage.
/// </para>
/// <para>
/// The follower's mutation gate and the WSL live directory's
/// <c>.oauth_refresh.lock</c> are both held from F2 until the import ends. That
/// hold outlives the lock's own 60 s stale threshold, so three rules keep it
/// honest: a commit later than <see cref="CommitBudget"/> is refused and the
/// import self-aborts; the live file is re-read immediately before F5 and a
/// rotation aborts instead of swapping; and the lock directory's mtime is
/// re-stamped every <see cref="HeartbeatInterval"/> while it is held.
/// </para>
/// </summary>
internal sealed partial class FollowerImport : IDisposable, IStaleIdentityRepair
{
    private readonly SwitchOptions _options;
    private readonly StagedImportCredentialPairStore _pairs;
    private readonly ImportJournal _journal;
    private readonly ImportReconciler _reconciler;
    private readonly ClaudeStateFile _stateFile;
    private readonly CredentialMutationGate _gate;
    private readonly OAuthRefreshLock _refreshLock;
    private readonly string _refreshLockDirectory;
    private readonly string _liveOwnerPath;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FollowerImport> _logger;
    private readonly StaleIdentityRepair _repair;

    /// <summary>Guards the hold: two requests never see it half built or half unwound.</summary>
    private readonly SemaphoreSlim _sync = new(1, 1);

    private Hold? _hold;
    private bool _reconciled;
    private ImportReconciliation? _atStart;

    public FollowerImport(
        SwitchOptions options,
        StagedImportCredentialPairStore pairs,
        ImportJournal journal,
        ImportReconciler reconciler,
        ClaudeStateFile stateFile,
        CredentialMutationGate gate,
        TimeProvider timeProvider,
        ILogger<FollowerImport> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(reconciler);
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _pairs = pairs;
        _journal = journal;
        _reconciler = reconciler;
        _stateFile = stateFile;
        _gate = gate;
        _refreshLock = new OAuthRefreshLock(options.LiveConfigDirectory, timeProvider);
        _refreshLockDirectory = Path.Combine(Path.GetFullPath(options.LiveConfigDirectory), OAuthRefreshLock.DirectoryName);
        _liveOwnerPath = LiveOwnerRecord.PathUnder(options.AppDataDirectory);
        _timeProvider = timeProvider;
        _logger = logger;
        _repair = new StaleIdentityRepair(
            gate,
            stateFile,
            new LiveOwnerRecord(options.AppDataDirectory, timeProvider, logger),
            async cancellationToken => (await pairs.ReadLiveAsync(cancellationToken))?.Fingerprint,
            StoredBlockAsync,
            async cancellationToken => await journal.ReadOpenAsync(cancellationToken) is not null,
            logger);
    }

    /// <summary>
    /// Restores this side's state file when a session writes an older identity
    /// back over the one the import put there. The same repair the leader runs,
    /// with a zero wait so it never delays an import, which patches the file
    /// itself and wakes the watcher again.
    /// <para>
    /// Taken behind the same semaphore every request takes before the gate. This
    /// side's gate timeout is zero, so a repair holding the gate on its own would
    /// fail a request that arrived during it; holding the semaphore as well makes
    /// that request wait its turn instead.
    /// </para>
    /// </summary>
    public Task<IdentityRepair> RepairStaleIdentityAsync(CancellationToken cancellationToken) =>
        RepairStaleIdentityAsync(TimeSpan.Zero, cancellationToken);

    /// <inheritdoc cref="RepairStaleIdentityAsync(CancellationToken)"/>
    public async Task<IdentityRepair> RepairStaleIdentityAsync(TimeSpan gateWait, CancellationToken cancellationToken)
    {
        if (!await _sync.WaitAsync(gateWait, cancellationToken))
        {
            return IdentityRepair.Busy;
        }

        try
        {
            return await _repair.RepairAsync(gateWait, cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>
    /// The owner's block for a record written before the record carried one: the
    /// store slot the account was claimed from keeps its <c>profile.json</c>, and
    /// the mailbox sits two levels under the store's root.
    /// </summary>
    private async Task<OAuthAccountBlock?> StoredBlockAsync(AccountEmail owner, CancellationToken cancellationToken)
    {
        string? transit = string.IsNullOrWhiteSpace(_options.Mailbox) ? null : Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.Mailbox)));
        string? store = transit is null ? null : Path.GetDirectoryName(transit);
        if (store is null)
        {
            return null;
        }

        ProfileFolderStore slots = new(store, NullLogger<ProfileFolderStore>.Instance);
        string folder = slots.FolderPathFor(owner);
        return Directory.Exists(folder) ? await slots.ReadAccountAsync(folder, cancellationToken) : null;
    }

    /// <summary>The window between the <c>Exported</c> answer and the commit. A later commit is refused.</summary>
    public TimeSpan CommitBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>How long the hold may sit idle before the follower unwinds it and releases the lock.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>How often the lock directory's mtime is re-stamped while the hold lasts.</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Shutdown while a hold is open: the lock directory and the gate permit go
    /// back, so a follower that is stopped between the two calls does not leave
    /// a lock behind for the CLI to wait out. The journal stays, which is what
    /// the next process's reconciliation reads.
    /// </summary>
    public void Dispose()
    {
        _hold?.Dispose();
        _hold = null;
        _sync.Dispose();
    }

    /// <summary>F1 to F4: idempotency, the lock, the stage, the export, and stop.</summary>
    public async Task<Result<ImportAnswer, string>> ImportAsync(ImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await ReconcileOnceAsync(cancellationToken);
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_hold is Hold open)
            {
                if (open.Request.Email == request.Email
                    && open.Request.Fingerprint == request.Fingerprint
                    && open.Request.IsRelease == request.IsRelease)
                {
                    return Result<ImportAnswer, string>.Success(new ImportAnswer(open.OutgoingFingerprint, open.Outgoing, false, null));
                }

                string kind = open.Request.IsRelease ? "a release" : "an import";
                return Result<ImportAnswer, string>.Failure(kind + " of " + open.Request.Email.Value + " is already in flight");
            }

            if (await AlreadyImportedAsync(request, cancellationToken) is ImportResult done)
            {
                return Result<ImportAnswer, string>.Success(new ImportAnswer(done.OutgoingFingerprint, done.Outgoing, true, done));
            }

            Result<Unit, string> reachable = InTheMailbox(request);
            if (reachable.IsFailure)
            {
                return Result<ImportAnswer, string>.Failure(reachable.Error);
            }

            return !request.IsRelease && AccountBlockRefusal(request) is string refusal
                ? Result<ImportAnswer, string>.Failure(refusal)
                : await StageAndExportAsync(request, cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>F5 to F8, and only from <see cref="ImportStep.Exported"/>.</summary>
    public async Task<Result<ImportResult, string>> CommitAsync(AccountEmail email, CancellationToken cancellationToken)
    {
        await ReconcileOnceAsync(cancellationToken);
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_hold is not Hold hold)
            {
                LastImportEntry? last = await _journal.ReadLastImportAsync(cancellationToken);
                return last is not null && last.Subject == email
                    ? Result<ImportResult, string>.Success(new ImportResult(last.Outgoing, last.OutgoingFingerprint, last.OutgoingAccount, AlreadyImported: true))
                    : Result<ImportResult, string>.Failure("not imported: no export of " + email.Value + " is waiting for a commit");
            }

            if (hold.Request.Email != email)
            {
                return Result<ImportResult, string>.Failure("not imported: the open import is for " + hold.Request.Email.Value + ", not " + email.Value);
            }

            ImportJournalEntry? journal = await _journal.ReadOpenAsync(cancellationToken);

            if (journal?.StepReached > ImportStep.Exported && await UnwindAsync(hold) is ImportResult finished)
            {
                return Result<ImportResult, string>.Success(finished);
            }

            if (journal?.StepReached != ImportStep.Exported)
            {
                return Result<ImportResult, string>.Failure(
                    "not imported: the journal reads " + (journal?.StepReached.ToString() ?? "nothing") + ", and only an export may be committed");
            }

            TimeSpan waited = _timeProvider.GetUtcNow() - hold.ExportedAt;
            if (waited > CommitBudget)
            {
                if (await UnwindAsync(hold) is ImportResult late)
                {
                    return Result<ImportResult, string>.Success(late);
                }

                return Result<ImportResult, string>.Failure(
                    "not imported: the commit arrived " + waited.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)
                    + " s after the export, past the " + CommitBudget.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s budget; the import was unwound");
            }

            return await SwapAndFinishAsync(hold, journal, cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>Unwind from <see cref="ImportStep.Exported"/>: delete the export and the staging file, leave the live pair.</summary>
    public async Task<Result<Unit, string>> AbortAsync(AccountEmail email, CancellationToken cancellationToken)
    {
        await ReconcileOnceAsync(cancellationToken);
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_hold is not Hold hold)
            {
                return Result<Unit, string>.Failure("nothing to abort: no import of " + email.Value + " is in flight");
            }

            if (hold.Request.Email != email)
            {
                return Result<Unit, string>.Failure("the open import is for " + hold.Request.Email.Value + ", not " + email.Value);
            }

            return await UnwindAsync(hold) is null
                ? Result<Unit, string>.Success(Unit.Value)
                : Result<Unit, string>.Failure("not aborted: the swap had already run, so the import was finished instead; the outgoing pair is in the export and GET /api/import-status says so");
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>
    /// The release of a login the CLI here has already given up. Nothing
    /// crosses: the dead login leaves the live file, and the state file stops
    /// naming <paramref name="email"/>. A live pair, or a file that is neither a
    /// pair nor a logout, refuses it with a definite answer, so no refresh token
    /// of a login is ever removed here.
    /// <para>
    /// Every partial state succeeds, because the leader asks again after a
    /// crash or a lost answer: a file already gone, a state file already
    /// cleared, or both. A failure is never a "no", so the leader keeps its
    /// journal open and asks again on its next poll.
    /// </para>
    /// </summary>
    public async Task<Result<LogOutAnswer, string>> LogOutAsync(AccountEmail email, CancellationToken cancellationToken)
    {
        await ReconcileOnceAsync(cancellationToken);
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_hold is not null || await _journal.ReadOpenAsync(cancellationToken) is not null)
            {
                return Result<LogOutAnswer, string>.Failure("an import is in flight here, so nothing was logged out; ask again when it ends");
            }

            using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
            Result<IAsyncDisposable, string> locked = await _refreshLock.AcquireAsync(_options.RefreshLockWaitBound, cancellationToken);
            if (locked.IsFailure)
            {
                return Result<LogOutAnswer, string>.Failure(locked.Error);
            }

            await using IAsyncDisposable refreshLock = locked.Value;
            if (await _pairs.ReadLiveAsync(cancellationToken) is not null)
            {
                return Result<LogOutAnswer, string>.Success(new LogOutAnswer(false, "not logged out: a live pair is here again"));
            }

            if (File.Exists(_pairs.LivePath) && !await _pairs.LiveIsLoggedOutAsync(cancellationToken))
            {
                return Result<LogOutAnswer, string>.Success(new LogOutAnswer(false, "the live file is neither a pair nor a logout; nothing was removed"));
            }

            await _pairs.RemoveLoggedOutLoginAsync(CancellationToken.None);
            if ((await _stateFile.ReadAccountBlockAsync(cancellationToken))?.Email == email)
            {
                await _stateFile.PatchAccountBlockAsync(OAuthAccountBlock.FromJson([]), CancellationToken.None);
            }

            StagedImportCredentialPairStore.DeleteIfPresent(_liveOwnerPath);
            LogLoggedOut(email.Value);
            return Result<LogOutAnswer, string>.Success(new LogOutAnswer(true, email.Value + " is logged out of this side"));
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>
    /// One usage read the leader asked for, of the account this side holds,
    /// with this side's own live access token. The pair is read under the same
    /// lock as a commit, so an import cannot swap it between the ownership check
    /// and the read, and the lock is released before the request goes out.
    /// Nothing here refreshes a token: an expired or rejected access token is
    /// the session's to renew, and the answer says so. The read goes through
    /// this side's CLI first (<paramref name="cli"/>), and through the usage
    /// endpoint when the CLI gives no fresh answer.
    /// </summary>
    public async Task<PeerUsageRead> ReadUsageAsync(
        AccountEmail email,
        RefreshTokenFingerprint? expected,
        IUsageEndpointClient usage,
        ILiveUsageReader? cli,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(usage);
        await ReconcileOnceAsync(cancellationToken);
        CredentialPair? live;
        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_hold is not null || await _journal.ReadOpenAsync(cancellationToken) is not null)
            {
                return new PeerUsageRead(PeerUsageOutcome.NotHeld, null, null, "a hand-off is in flight on this side");
            }

            live = await _pairs.ReadLiveAsync(cancellationToken);
            if (live is null)
            {
                return new PeerUsageRead(PeerUsageOutcome.NotHeld, null, null, "this side holds no live pair");
            }

            OAuthAccountBlock? named = await _stateFile.ReadAccountBlockAsync(cancellationToken);
            var owner = LiveOwnerRecord.At(_liveOwnerPath, _timeProvider, _logger);
            bool owned = File.Exists(owner.Path)
                ? await owner.NamesOwnerAsync(email, live.Fingerprint, named, cancellationToken)
                : live.Fingerprint == expected && named?.Email == email;
            if (!owned)
            {
                return new PeerUsageRead(
                    PeerUsageOutcome.NotHeld,
                    null,
                    null,
                    await owner.ReleasedAsync(email, cancellationToken)
                        ? PeerUsageRead.NotOwnedDetail(email)
                        : "this side's owner record still names " + email.Value);
            }
        }
        finally
        {
            _sync.Release();
        }

        if (live.AccessTokenExpiresAt <= _timeProvider.GetUtcNow())
        {
            return new PeerUsageRead(PeerUsageOutcome.SessionWillRefresh, null, null, "the live access token has expired");
        }

        Result<JsonDocument, UsageReadFailure> read = (await Quota.LiveUsageRead.ReadAsync(
            cli,
            usage,
            live.AccessToken,
            email,
            async token => (await _stateFile.ReadAccountBlockAsync(token))?.Email,
            _logger,
            cancellationToken)).Read;
        if (read.IsSuccess)
        {
            using JsonDocument body = read.Value;
            return JsonNode.Parse(body.RootElement.GetRawText()) is JsonObject answer
                ? new PeerUsageRead(PeerUsageOutcome.Read, answer, null, "read")
                : new PeerUsageRead(PeerUsageOutcome.Failed, null, null, "the usage endpoint answered something other than an object");
        }

        LogUsageReadFailed(email.Value, read.Error.Kind.ToString());
        return read.Error.Kind switch
        {
            UsageReadFailureKind.Unauthorized => new PeerUsageRead(PeerUsageOutcome.SessionWillRefresh, null, null, "the live access token was rejected"),
            UsageReadFailureKind.RateLimited => new PeerUsageRead(PeerUsageOutcome.RateLimited, null, read.Error.RetryAfter, "rate limited"),
            _ => new PeerUsageRead(PeerUsageOutcome.Failed, null, null, read.Error.Kind.ToString()),
        };
    }

    /// <summary>
    /// What the leader's reconciliation asks after a crash on either side. When
    /// it names an account, the answer is about that account: the leader's
    /// <c>ExportVerified</c> row turns on a definite "not imported", and a
    /// completed import of some other account must not read as one.
    /// </summary>
    public async Task<ImportStatus> StatusAsync(CancellationToken cancellationToken, AccountEmail? about = null)
    {
        await ReconcileOnceAsync(cancellationToken);

        await _sync.WaitAsync(cancellationToken);
        try
        {
            ImportJournalEntry? journal = await _journal.ReadOpenAsync(cancellationToken);
            CredentialPair? live = await _pairs.ReadLiveAsync(cancellationToken);
            OAuthAccountBlock? liveAccount = await _stateFile.ReadAccountBlockAsync(cancellationToken);
            ImportStatus status = await StatusOfAsync(journal, live, liveAccount, about, cancellationToken);
            return live is null && await _pairs.LiveIsLoggedOutAsync(cancellationToken)
                ? status with { LiveLoginDead = true }
                : status;
        }
        finally
        {
            _sync.Release();
        }
    }

    private async Task<ImportStatus> StatusOfAsync(
        ImportJournalEntry? journal,
        CredentialPair? live,
        OAuthAccountBlock? liveAccount,
        AccountEmail? about,
        CancellationToken cancellationToken)
    {
        if (journal is not null)
        {
            if (about is AccountEmail named && journal.Subject != named)
            {
                return new ImportStatus(false, journal.StepReached, live?.Fingerprint, liveAccount, "not imported: the " + (journal.IsRelease ? "release" : "import") + " in flight here is of " + journal.Subject.Value, live?.LoginExpiresAt);
            }

            bool swapped = await ImportReconciler.SwapHasHappenedAsync(journal, _pairs, cancellationToken);
            return new ImportStatus(
                swapped,
                journal.StepReached,
                live?.Fingerprint,
                liveAccount,
                swapped
                    ? "the swap has run and the import is finishing from " + journal.StepReached
                    : "an import is in flight at " + journal.StepReached + ", before the swap",
                live?.LoginExpiresAt);
        }

        LastImportEntry? last = await _journal.ReadLastImportAsync(cancellationToken);
        if (last is null)
        {
            return new ImportStatus(false, null, live?.Fingerprint, liveAccount, _atStart?.Outcome ?? "no import in flight and none recorded", live?.LoginExpiresAt);
        }

        if (about is AccountEmail asked && last.Subject != asked)
        {
            return new ImportStatus(false, null, live?.Fingerprint, liveAccount, "not imported: the last hand-off here was of " + last.Subject.Value, live?.LoginExpiresAt);
        }

        string action = last.IsRelease ? "release" : "import";
        return new ImportStatus(true, null, live?.Fingerprint, liveAccount, "the last " + action + " of " + last.Subject.Value + " completed", live?.LoginExpiresAt);
    }

    /// <summary>
    /// The crash table, run once before this process answers anything. It is a
    /// once-guard rather than a hosted service because a hosted service's order
    /// against the web host is not this class's to guarantee, and every entry
    /// point here passes through it.
    /// </summary>
    private async Task ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        if (_reconciled)
        {
            return;
        }

        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_reconciled)
            {
                return;
            }

            using IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
            _atStart = await _reconciler.ReconcileAsync(cancellationToken);
            _reconciled = true;
            LogReconciled(_atStart.Outcome);
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>
    /// The two paths a request names are the caller's, and this is a loopback
    /// route a local process can reach. The mailbox is the one directory the
    /// design allows a follower to touch on the other volume, so both paths must
    /// sit directly under it: without this, a request could have the follower
    /// copy any file it can read to any path it can write.
    /// </summary>
    private Result<Unit, string> InTheMailbox(ImportRequest request)
    {
        if (string.IsNullOrWhiteSpace(_options.Mailbox))
        {
            return Result<Unit, string>.Failure("this process has no mailbox configured and cannot import");
        }

        if (request.ClaimedPath is string claimed && string.Equals(
            Path.GetFullPath(claimed),
            Path.GetFullPath(request.ExportPath),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return Result<Unit, string>.Failure("the claimedPath and the exportPath are the same file; the incoming and outgoing pairs never share a name");
        }

        string mailbox = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_options.Mailbox));
        (string, string)[] paths = request.ClaimedPath is string claimedPath
            ? [("claimedPath", claimedPath), ("exportPath", request.ExportPath)]
            : [("exportPath", request.ExportPath)];
        foreach ((string label, string path) in paths)
        {
            string full = Path.GetFullPath(path);
            if (Path.GetDirectoryName(full) is not string parent
                || !string.Equals(Path.TrimEndingDirectorySeparator(parent), mailbox, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                return Result<Unit, string>.Failure("the " + label + " " + full + " is not directly under the mailbox " + mailbox + "; a follower copies nothing else");
            }
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    /// <summary>
    /// The incoming account block is what F7 installs, after the swap, and what
    /// the next import reads to name the pair that leaves. So it is parsed here
    /// by the same function F7 uses, before anything is staged: an absent block
    /// would install an empty <c>oauthAccount</c> and refuse every later import,
    /// and one that makes the parser throw would throw after the swap, on every
    /// reconciliation pass.
    /// </summary>
    private static string? AccountBlockRefusal(ImportRequest request)
    {
        AccountEmail? named;
        try
        {
            named = OAuthAccountBlock.FromJson(request.Account ?? []).Email;
        }
        catch (InvalidOperationException)
        {
            named = null;
        }

        return named == request.Email
            ? null
            : "the account block does not name " + request.Email.Value + " as its emailAddress; the state file would name no one, or someone else, for the pair";
    }

    /// <summary>
    /// Whether this side may give up the pair a release names, or why not.
    /// Three refusals, all cheaper than a hand-off that moves the wrong account:
    /// this side holds nothing, it holds a pair the state file cannot name, or
    /// it is live on an account other than the one the release named. A live
    /// pair that rotated since the plan is exported as this side holds it. The
    /// leader parks the fingerprint the gate verified.
    /// </summary>
    private static string? Releasable(ImportRequest request, CredentialPair? live, OAuthAccountBlock? account) => live switch
    {
        null => "not released: this side holds no live pair, so there is nothing to hand back",
        _ when account?.Email is null =>
            "not released: the live pair is here but the state file names no account for it, so nothing can say what would be leaving",
        _ when account.Email != request.Email =>
            "not released: this side is live on " + account.Email.Value + ", not " + request.Email.Value,
        _ => null,
    };

    /// <summary>
    /// F1's second half: the transaction is already done when the record says
    /// so. That record is what answers a leader whose own journal was lost.
    /// <para>
    /// The direction is matched as strictly as the account and the fingerprint.
    /// A release of X leaves a record keyed on X; a later switch of X back to
    /// this side names X too, and answering it from that record would hand the
    /// leader an <c>AlreadyImported</c> whose outgoing account its own journal
    /// never planned to park — which its L3b then refuses, leaving the claim in
    /// the mailbox and the journal open. The same aliasing runs the other way.
    /// </para>
    /// </summary>
    private async Task<ImportResult?> AlreadyImportedAsync(ImportRequest request, CancellationToken cancellationToken)
    {
        LastImportEntry? last = await _journal.ReadLastImportAsync(cancellationToken);
        if (last is null || last.Subject != request.Email || last.IsRelease != request.IsRelease)
        {
            return null;
        }

        RefreshTokenFingerprint? recorded = last.IsRelease
            ? last.RequestedFingerprint ?? last.OutgoingFingerprint
            : last.IncomingFingerprint;
        return recorded == request.Fingerprint
            ? new ImportResult(last.Outgoing, last.OutgoingFingerprint, last.OutgoingAccount, AlreadyImported: true)
            : null;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The gate permit and the refresh lock are the hold: ownership transfers to the Hold, which releases both however the import ends, and to Dispose for a shutdown between the two calls.")]
    private async Task<Result<ImportAnswer, string>> StageAndExportAsync(ImportRequest request, CancellationToken cancellationToken)
    {
        IDisposable permit = await _gate.AcquireAsync(_options.MutationGateTimeout, cancellationToken);
        Result<IAsyncDisposable, string> locked;
        try
        {
            locked = await _refreshLock.AcquireAsync(_options.RefreshLockWaitBound, cancellationToken);
        }
        catch
        {
            permit.Dispose();
            throw;
        }

        if (locked.IsFailure)
        {
            permit.Dispose();
            return Result<ImportAnswer, string>.Failure(locked.Error);
        }

        Hold hold = new(request, permit, locked.Value, _timeProvider.GetUtcNow());
        try
        {
            await _repair.RepairUnderGateAsync(cancellationToken);
            CredentialPair? live = await _pairs.ReadLiveAsync(cancellationToken);
            OAuthAccountBlock? outgoingAccount = live is null ? null : await _stateFile.ReadAccountBlockAsync(cancellationToken);
            if (live is not null && outgoingAccount?.Email is null)
            {
                return Result<ImportAnswer, string>.Failure(
                    "not imported: the live pair is here but the state file names no account for it, so nothing can say what would be leaving");
            }

            if (request.IsRelease && Releasable(request, live, outgoingAccount) is string unreleasable)
            {
                return Result<ImportAnswer, string>.Failure(unreleasable);
            }

            hold.Outgoing = outgoingAccount?.Email;
            hold.OutgoingFingerprint = live?.Fingerprint;
            hold.OutgoingAccount = outgoingAccount?.Raw;

            ImportJournalEntry entry = new(
                request.IsRelease ? null : request.Email,
                request.IsRelease ? null : request.Fingerprint,
                request.ClaimedPath,
                request.ExportPath,
                hold.Outgoing,
                hold.OutgoingFingerprint,
                request.Account,
                hold.OutgoingAccount,
                ImportStep.Planned,
                hold.StartedAt,
                request.Fingerprint);
            if (await _journal.ReadLastImportAsync(cancellationToken) is LastImportEntry stale && stale.Subject == request.Email)
            {
                await _journal.ClearLastImportAsync(cancellationToken);
            }

            CrashInjection.KillIfConfigured(_options.FailAfterStep, ImportStep.Planned, beforeJournal: true);
            await _journal.WriteAsync(entry, cancellationToken);
            CrashInjection.KillIfConfigured(_options.FailAfterStep, ImportStep.Planned, beforeJournal: false);

            if (request.ClaimedPath is string claimedPath)
            {
                Result<Unit, string> staged = await _pairs.StageAsync(claimedPath, request.Fingerprint, cancellationToken);
                if (staged.IsFailure)
                {
                    return Result<ImportAnswer, string>.Failure(staged.Error);
                }
            }

            CrashInjection.KillIfConfigured(_options.FailAfterStep, ImportStep.Staged, beforeJournal: true);
            await _journal.WriteAsync(entry with { StepReached = ImportStep.Staged }, cancellationToken);
            CrashInjection.KillIfConfigured(_options.FailAfterStep, ImportStep.Staged, beforeJournal: false);

            if (hold.OutgoingFingerprint is RefreshTokenFingerprint outgoing)
            {
                Result<Unit, string> exported = await _pairs.ExportAsync(request.ExportPath, outgoing, cancellationToken);
                if (exported.IsFailure)
                {
                    return Result<ImportAnswer, string>.Failure(exported.Error);
                }
            }

            CrashInjection.KillIfConfigured(_options.FailAfterStep, ImportStep.Exported, beforeJournal: true);
            await _journal.WriteAsync(entry with { StepReached = ImportStep.Exported }, cancellationToken);
            CrashInjection.KillIfConfigured(_options.FailAfterStep, ImportStep.Exported, beforeJournal: false);

            hold.ExportedAt = _timeProvider.GetUtcNow();
            hold.StartHeartbeat(_timeProvider, HeartbeatInterval, Beat);
            _hold = hold;
            LogExported(request.Email.Value, hold.OutgoingFingerprint?.Sha256Hex[..12] ?? "none");
            return Result<ImportAnswer, string>.Success(new ImportAnswer(hold.OutgoingFingerprint, hold.Outgoing, false, null));
        }
        catch (IOException exception)
        {
            return Result<ImportAnswer, string>.Failure("the import could not be staged: " + exception.Message);
        }
        catch (UnauthorizedAccessException exception)
        {
            return Result<ImportAnswer, string>.Failure("the import could not be staged: " + exception.Message);
        }
        finally
        {
            if (!hold.Released && !ReferenceEquals(_hold, hold))
            {
                await UnwindAsync(hold);
            }
        }
    }

    private async Task<Result<ImportResult, string>> SwapAndFinishAsync(Hold hold, ImportJournalEntry entry, CancellationToken cancellationToken)
    {
        CredentialPair? live = await _pairs.ReadLiveAsync(cancellationToken);
        if (live?.Fingerprint != hold.OutgoingFingerprint)
        {
            if (await UnwindAsync(hold) is ImportResult alreadySwapped)
            {
                return Result<ImportResult, string>.Success(alreadySwapped);
            }

            return Result<ImportResult, string>.Failure(
                "not imported: the live pair is no longer the one that was exported ("
                + (live?.Fingerprint.Sha256Hex[..12] ?? "none") + " against " + (hold.OutgoingFingerprint?.Sha256Hex[..12] ?? "none")
                + "); a session rotated it, so nothing was swapped");
        }

        if (live is null && File.Exists(_pairs.LivePath) && !await _pairs.LiveIsLoggedOutAsync(cancellationToken))
        {
            await UnwindAsync(hold);
            return Result<ImportResult, string>.Failure(
                "not imported: the live file is neither a pair nor a logout, so nothing replaced it");
        }

        Result<Unit, string> swapped = entry.IsRelease ? _pairs.RemoveLive() : _pairs.Swap();
        if (swapped.IsFailure)
        {
            await UnwindAsync(hold);
            return Result<ImportResult, string>.Failure(swapped.Error);
        }

        CrashInjection.KillIfConfigured(_options.FailAfterStep, ImportStep.Swapped, beforeJournal: true);
        await _journal.WriteAsync(entry with { StepReached = ImportStep.Swapped }, CancellationToken.None);
        CrashInjection.KillIfConfigured(_options.FailAfterStep, ImportStep.Swapped, beforeJournal: false);

        ImportResult result = await FinishAsync(entry, _journal, _stateFile, _pairs, _liveOwnerPath, _options.FailAfterStep, _timeProvider, ImportStep.Swapped, CancellationToken.None);
        Release(hold);
        LogImported(entry.Subject.Value, entry.Outgoing?.Value ?? "none");
        return Result<ImportResult, string>.Success(result);
    }

    /// <summary>
    /// F6 to F8, shared with the reconciler: whoever gets here has established
    /// that the swap has happened, and the rest is bookkeeping that is safe to
    /// repeat. Every step is idempotent, which is what lets a crash between any
    /// two of them be answered by running from the one the journal names.
    /// </summary>
    internal static async Task<ImportResult> FinishAsync(
        ImportJournalEntry entry,
        ImportJournal journal,
        ClaudeStateFile stateFile,
        StagedImportCredentialPairStore pairs,
        string liveOwnerPath,
        string? failAfterStep,
        TimeProvider timeProvider,
        ImportStep from,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(stateFile);
        ArgumentNullException.ThrowIfNull(pairs);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (from <= ImportStep.Swapped)
        {
            if (entry.ClaimedPath is string claimedPath)
            {
                StagedImportCredentialPairStore.Release(claimedPath);
            }

            CrashInjection.KillIfConfigured(failAfterStep, ImportStep.Released, beforeJournal: true);
            await journal.WriteAsync(entry with { StepReached = ImportStep.Released }, cancellationToken);
            CrashInjection.KillIfConfigured(failAfterStep, ImportStep.Released, beforeJournal: false);
        }

        if (from <= ImportStep.Released)
        {
            var account = OAuthAccountBlock.FromJson(entry.IncomingAccount ?? []);
            if (entry.IsRelease)
            {
                await stateFile.PatchAccountBlockAsync(account, cancellationToken);
            }
            else
            {
                await stateFile.PatchAccountBlockAndOnboardingAsync(account, cancellationToken);
            }
            if (entry.Incoming is AccountEmail incoming && entry.IncomingFingerprint is RefreshTokenFingerprint arriving)
            {
                await LiveOwnerRecord.At(liveOwnerPath, timeProvider, NullLogger.Instance)
                    .WriteAsync(arriving, incoming, account.Email == incoming ? account : null, cancellationToken);
            }
            else
            {
                StagedImportCredentialPairStore.DeleteIfPresent(liveOwnerPath);
            }

            CrashInjection.KillIfConfigured(failAfterStep, ImportStep.Patched, beforeJournal: true);
            await journal.WriteAsync(entry with { StepReached = ImportStep.Patched }, cancellationToken);
            CrashInjection.KillIfConfigured(failAfterStep, ImportStep.Patched, beforeJournal: false);
        }

        await journal.WriteLastImportAsync(
            new LastImportEntry(
                entry.Incoming,
                entry.IncomingFingerprint,
                entry.Outgoing,
                entry.OutgoingFingerprint,
                entry.OutgoingAccount,
                timeProvider.GetUtcNow(),
                entry.RequestedFingerprint),
            cancellationToken);
        await journal.ClearAsync(cancellationToken);
        pairs.DeleteStaging();
        return new ImportResult(entry.Outgoing, entry.OutgoingFingerprint, entry.OutgoingAccount, AlreadyImported: false);
    }

    /// <summary>
    /// Everything an abort, a refusal and a self-abort share: the two files this
    /// import created go, the journal goes, and the hold is released. The live
    /// pair is never touched here, which is what makes "the outgoing pair is
    /// recoverable" true of every path through this method.
    /// <para>
    /// Returns null when it unwound, and the result of the import when it found
    /// the swap had already run and finished it instead. A caller that ignored
    /// that difference would answer "not imported" for an import that did
    /// happen, and the leader would unclaim a slot whose claimed file F6 has
    /// just deleted and never park the outgoing pair's export.
    /// </para>
    /// </summary>
    private async Task<ImportResult?> UnwindAsync(Hold hold)
    {
        ImportJournalEntry? entry = await _journal.ReadOpenAsync(CancellationToken.None);
        if (entry is not null && await ImportReconciler.SwapHasHappenedAsync(entry, _pairs, CancellationToken.None))
        {
            ImportResult finished = await FinishAsync(entry, _journal, _stateFile, _pairs, _liveOwnerPath, failAfterStep: null, _timeProvider, ImportStep.Swapped, CancellationToken.None);
            Release(hold);
            LogFinishedInsteadOfUnwound(hold.Request.Email.Value);
            return finished;
        }

        StagedImportCredentialPairStore.DeleteIfPresent(hold.Request.ExportPath);
        await _journal.ClearAsync(CancellationToken.None);
        _pairs.DeleteStaging();
        Release(hold);
        LogUnwound(hold.Request.Email.Value);
        return null;
    }

    private void Release(Hold hold)
    {
        _hold = null;
        hold.Released = true;
        hold.Dispose();
    }

    /// <summary>
    /// One tick: re-stamp the lock so the 60 s stale threshold never catches a
    /// hold that is still alive, and unwind a hold nobody has come back for.
    /// </summary>
    [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "ITimer callback runs on a thread-pool thread with no SynchronizationContext and must complete idle unwind before releasing _sync.")]
    private void Beat()
    {
        try
        {
            if (Directory.Exists(_refreshLockDirectory))
            {
                Directory.SetLastWriteTimeUtc(_refreshLockDirectory, _timeProvider.GetUtcNow().UtcDateTime);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }

        try
        {
            if (!_sync.Wait(0))
            {
                return;
            }
        }
        catch (ObjectDisposedException)
        {
            // A timer callback can still run after Dispose, when the gate is already disposed:
            // https://learn.microsoft.com/en-us/dotnet/api/system.threading.timer.dispose
            return;
        }

        try
        {
            if (_hold is Hold hold && _timeProvider.GetUtcNow() - hold.ExportedAt > IdleTimeout)
            {
                UnwindAsync(hold).GetAwaiter().GetResult();
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            // This runs on a timer thread, where an unhandled exception terminates the process:
            // https://learn.microsoft.com/en-us/dotnet/standard/threading/exceptions-in-managed-threads
            LogSelfAbortFailed(exception.Message);
        }
        finally
        {
            try
            {
                _sync.Release();
            }
            catch (ObjectDisposedException exception)
            {
                _ = exception;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "import reconciliation at start: {Outcome}")]
    private partial void LogReconciled(string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "exported {Fingerprint} for the import of {Incoming}; waiting for the leader's commit")]
    private partial void LogExported(string incoming, string fingerprint);

    [LoggerMessage(Level = LogLevel.Information, Message = "imported {Incoming}; {Outgoing} left this side")]
    private partial void LogImported(string incoming, string outgoing);

    [LoggerMessage(Level = LogLevel.Information, Message = "the dead login of {Account} was removed; this side holds nothing")]
    private partial void LogLoggedOut(string account);

    [LoggerMessage(Level = LogLevel.Information, Message = "the import of {Incoming} was unwound; the live pair was not touched")]
    private partial void LogUnwound(string incoming);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the idle self-abort could not finish ({Reason}); the hold stays open for the next request")]
    private partial void LogSelfAbortFailed(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the import of {Incoming} was asked to unwind after the swap had already run; it was finished instead, because the outgoing pair exists only as the export")]
    private partial void LogFinishedInsteadOfUnwound(string incoming);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage read the leader asked for of {Account} failed ({Kind})")]
    private partial void LogUsageReadFailed(string account, string kind);

    /// <summary>
    /// The state that spans the two calls: what was asked, what was exported,
    /// and the two things that must be given back however the import ends.
    /// </summary>
    private sealed class Hold(ImportRequest request, IDisposable permit, IAsyncDisposable refreshLock, DateTimeOffset startedAt) : IDisposable
    {
        private ITimer? _heartbeat;

        public ImportRequest Request { get; } = request;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public DateTimeOffset ExportedAt { get; set; } = startedAt;

        /// <summary>Whether the gate permit and the refresh lock have already gone back.</summary>
        public bool Released { get; set; }

        public AccountEmail? Outgoing { get; set; }

        public RefreshTokenFingerprint? OutgoingFingerprint { get; set; }

        public JsonObject? OutgoingAccount { get; set; }

        public void StartHeartbeat(TimeProvider timeProvider, TimeSpan interval, Action beat) =>
            _heartbeat = timeProvider.CreateTimer(_ => beat(), null, interval, interval);

        [SuppressMessage("Usage", "VSTHRD002:Avoid problematic synchronous waits", Justification = "Synchronous IDisposable.Dispose bridges OAuthRefreshLock.DisposeAsync, which completes synchronously on this host with no SynchronizationContext.")]
        public void Dispose()
        {
            _heartbeat?.Dispose();
            _heartbeat = null;
            refreshLock.DisposeAsync().AsTask().GetAwaiter().GetResult();
            permit.Dispose();
        }
    }
}
