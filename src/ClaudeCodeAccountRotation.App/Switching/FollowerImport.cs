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

internal sealed record FollowerFiles(
    StagedImportCredentialPairStore Pairs,
    ImportJournal Journal,
    ClaudeStateFile StateFile);

internal sealed partial class FollowerImport : IDisposable, IStaleIdentityRepair
{
    private readonly SwitchOptions _options;
    private readonly StagedImportCredentialPairStore _pairs;
    private readonly ImportJournal _journal;
    private readonly ImportReconciler _reconciler;
    private readonly ClaudeStateFile _stateFile;
    private readonly CredentialMutationGate _gate;
    private readonly FollowerFiles _files;
    private readonly OAuthRefreshLock _refreshLock;
    private readonly string _refreshLockDirectory;
    private readonly string _liveOwnerPath;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FollowerImport> _logger;
    private readonly StaleIdentityRepair _repair;

    private readonly SemaphoreSlim _sync = new(1, 1);

    private Hold? _hold;
    private int _expiredCliReadsInProgress;
    private bool _reconciled;
    private ImportReconciliation? _atStart;

    public FollowerImport(
        SwitchOptions options,
        FollowerFiles files,
        ImportReconciler reconciler,
        CredentialMutationGate gate,
        TimeProvider timeProvider,
        ILogger<FollowerImport> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(reconciler);
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _files = files;
        _pairs = files.Pairs;
        _journal = files.Journal;
        _reconciler = reconciler;
        _stateFile = files.StateFile;
        _gate = gate;
        _refreshLock = new OAuthRefreshLock(options.LiveConfigDirectory, timeProvider);
        _refreshLockDirectory = Path.Combine(Path.GetFullPath(options.LiveConfigDirectory), OAuthRefreshLock.DirectoryName);
        _liveOwnerPath = LiveOwnerRecord.PathUnder(options.AppDataDirectory);
        _timeProvider = timeProvider;
        _logger = logger;
        _repair = new StaleIdentityRepair(
            gate,
            files.StateFile,
            new LiveOwnerRecord(options.AppDataDirectory, timeProvider, logger),
            async cancellationToken => (await files.Pairs.ReadLiveAsync(cancellationToken))?.Fingerprint,
            StoredBlockAsync,
            async cancellationToken => await files.Journal.ReadOpenAsync(cancellationToken) is not null,
            logger);
    }

    public Task<IdentityRepair> RepairStaleIdentityAsync(CancellationToken cancellationToken) =>
        RepairStaleIdentityAsync(TimeSpan.Zero, cancellationToken);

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

    // Claude Code takes over a refresh lock that is 60 s old, so the commit budget and the heartbeat stay below that:
    // https://github.com/melodic-software/claude-code-account-rotation/blob/a04e934036cf31df26fbe8e38bd8a7412f4e11b4/docs/topics/cross-os-rotation/design/design-resolution.md#92-follower-steps-two-calls-under-the-followers-gate-and-the-wsl-live-dirs-oauth_refreshlock-from-f2-on
    internal static readonly TimeSpan DefaultCommitBudget = TimeSpan.FromSeconds(20);

    public TimeSpan CommitBudget { get; init; } = DefaultCommitBudget;

    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(120);

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(20);

    public void Dispose()
    {
        _hold?.Dispose();
        _hold = null;
        _sync.Dispose();
    }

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

            if (_expiredCliReadsInProgress > 0)
            {
                return Result<ImportAnswer, string>.Failure(
                    "not imported: a live CLI usage read is actively renewing the live token pair; retry once it finishes");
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

            if (_expiredCliReadsInProgress > 0)
            {
                return Result<ImportResult, string>.Failure(
                    "not imported: a live CLI usage read is actively renewing the live token pair; retry once it finishes");
            }

            return await SwapAndFinishAsync(hold, journal, cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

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

            if (_expiredCliReadsInProgress > 0)
            {
                return Result<LogOutAnswer, string>.Failure("a live CLI usage read is actively renewing the live token pair; ask again when it ends");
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
        ImportStatus Status(bool imported, ImportStep? step, string detail) =>
            new(imported, step, live?.Fingerprint, liveAccount, detail, live?.LoginExpiresAt);

        if (journal is not null)
        {
            if (about is AccountEmail named && journal.Subject != named)
            {
                return Status(false, journal.StepReached, "not imported: the " + (journal.IsRelease ? "release" : "import") + " in flight here is of " + journal.Subject.Value);
            }

            bool swapped = await ImportReconciler.SwapHasHappenedAsync(journal, _pairs, cancellationToken);
            return Status(
                swapped,
                journal.StepReached,
                swapped
                    ? "the swap has run and the import is finishing from " + journal.StepReached
                    : "an import is in flight at " + journal.StepReached + ", before the swap");
        }

        LastImportEntry? last = await _journal.ReadLastImportAsync(cancellationToken);
        if (last is null)
        {
            return Status(false, null, _atStart?.Outcome ?? "no import in flight and none recorded");
        }

        if (about is AccountEmail asked && last.Subject != asked)
        {
            return Status(false, null, "not imported: the last hand-off here was of " + last.Subject.Value);
        }

        string action = last.IsRelease ? "release" : "import";
        return Status(true, null, "the last " + action + " of " + last.Subject.Value + " completed");
    }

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

    private static string? Releasable(ImportRequest request, CredentialPair? live, OAuthAccountBlock? account) => live switch
    {
        null => "not released: this side holds no live pair, so there is nothing to hand back",
        _ when account?.Email is null =>
            "not released: the live pair is here but the state file names no account for it, so nothing can say what would be leaving",
        _ when account.Email != request.Email =>
            "not released: this side is live on " + account.Email.Value + ", not " + request.Email.Value,
        _ => null,
    };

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
            if (OutgoingRefusal(request, live, outgoingAccount) is string refusal)
            {
                return Result<ImportAnswer, string>.Failure(refusal);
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

            await JournalAsync(_journal, entry, _options.FailAfterStep, cancellationToken);

            Result<Unit, string> moved = await MoveFamiliesAsync(request, entry, cancellationToken);
            if (moved.IsFailure)
            {
                return Result<ImportAnswer, string>.Failure(moved.Error);
            }

            hold.ExportedAt = _timeProvider.GetUtcNow();
            hold.StartHeartbeat(_timeProvider, HeartbeatInterval, Beat);
            _hold = hold;
            LogExported(request.Email.Value, hold.OutgoingFingerprint?.Sha256Hex[..12] ?? "none");
            return Result<ImportAnswer, string>.Success(new ImportAnswer(hold.OutgoingFingerprint, hold.Outgoing, false, null));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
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

    private static string? OutgoingRefusal(ImportRequest request, CredentialPair? live, OAuthAccountBlock? outgoingAccount)
    {
        if (live is not null && outgoingAccount?.Email is null)
        {
            return "not imported: the live pair is here but the state file names no account for it, so nothing can say what would be leaving";
        }

        return request.IsRelease ? Releasable(request, live, outgoingAccount) : null;
    }

    private async Task<Result<Unit, string>> MoveFamiliesAsync(ImportRequest request, ImportJournalEntry entry, CancellationToken cancellationToken)
    {
        if (request.ClaimedPath is string claimedPath)
        {
            Result<Unit, string> staged = await _pairs.StageAsync(claimedPath, request.Fingerprint, cancellationToken);
            if (staged.IsFailure)
            {
                return staged;
            }
        }

        await JournalAsync(_journal, entry with { StepReached = ImportStep.Staged }, _options.FailAfterStep, cancellationToken);

        if (entry.OutgoingFingerprint is RefreshTokenFingerprint outgoing)
        {
            Result<Unit, string> exported = await _pairs.ExportAsync(request.ExportPath, outgoing, cancellationToken);
            if (exported.IsFailure)
            {
                return exported;
            }
        }

        await JournalAsync(_journal, entry with { StepReached = ImportStep.Exported }, _options.FailAfterStep, cancellationToken);
        return Result<Unit, string>.Success(Unit.Value);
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

        await JournalAsync(_journal, entry with { StepReached = ImportStep.Swapped }, _options.FailAfterStep, CancellationToken.None);

        ImportResult result = await FinishAsync(entry, _files, _liveOwnerPath, _options.FailAfterStep, _timeProvider, ImportStep.Swapped, CancellationToken.None);
        Release(hold);
        LogImported(entry.Subject.Value, entry.Outgoing?.Value ?? "none");
        return Result<ImportResult, string>.Success(result);
    }

    private static async Task JournalAsync(ImportJournal journal, ImportJournalEntry entry, string? failAfterStep, CancellationToken cancellationToken)
    {
        CrashInjection.KillIfConfigured(failAfterStep, entry.StepReached, beforeJournal: true);
        await journal.WriteAsync(entry, cancellationToken);
        CrashInjection.KillIfConfigured(failAfterStep, entry.StepReached, beforeJournal: false);
    }

    internal static async Task<ImportResult> FinishAsync(
        ImportJournalEntry entry,
        FollowerFiles files,
        string liveOwnerPath,
        string? failAfterStep,
        TimeProvider timeProvider,
        ImportStep from,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (from <= ImportStep.Swapped)
        {
            if (entry.ClaimedPath is string claimedPath)
            {
                StagedImportCredentialPairStore.Release(claimedPath);
            }

            await JournalAsync(files.Journal, entry with { StepReached = ImportStep.Released }, failAfterStep, cancellationToken);
        }

        if (from <= ImportStep.Released)
        {
            var account = OAuthAccountBlock.FromJson(entry.IncomingAccount ?? []);
            if (entry.IsRelease)
            {
                await files.StateFile.PatchAccountBlockAsync(account, cancellationToken);
            }
            else
            {
                await files.StateFile.PatchAccountBlockAndOnboardingAsync(account, cancellationToken);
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

            await JournalAsync(files.Journal, entry with { StepReached = ImportStep.Patched }, failAfterStep, cancellationToken);
        }

        await files.Journal.WriteLastImportAsync(
            new LastImportEntry(
                entry.Incoming,
                entry.IncomingFingerprint,
                entry.Outgoing,
                entry.OutgoingFingerprint,
                entry.OutgoingAccount,
                timeProvider.GetUtcNow(),
                entry.RequestedFingerprint),
            cancellationToken);
        await files.Journal.ClearAsync(cancellationToken);
        files.Pairs.DeleteStaging();
        return new ImportResult(entry.Outgoing, entry.OutgoingFingerprint, entry.OutgoingAccount, AlreadyImported: false);
    }

    private async Task<ImportResult?> UnwindAsync(Hold hold)
    {
        ImportJournalEntry? entry = await _journal.ReadOpenAsync(CancellationToken.None);
        if (entry is not null && await ImportReconciler.SwapHasHappenedAsync(entry, _pairs, CancellationToken.None))
        {
            ImportResult finished = await FinishAsync(entry, _files, _liveOwnerPath, failAfterStep: null, _timeProvider, ImportStep.Swapped, CancellationToken.None);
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

    private sealed class Hold(ImportRequest request, IDisposable permit, IAsyncDisposable refreshLock, DateTimeOffset startedAt) : IDisposable
    {
        private ITimer? _heartbeat;

        public ImportRequest Request { get; } = request;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public DateTimeOffset ExportedAt { get; set; } = startedAt;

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
