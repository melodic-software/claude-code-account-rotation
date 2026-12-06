using System.Collections.Concurrent;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Where one row of an Assign roles job stands. A row moves
/// <see cref="Pending"/> to <see cref="Sending"/> to <see cref="Sent"/> or
/// <see cref="Failed"/>, or <see cref="Pending"/> straight to
/// <see cref="NotSent"/> when an earlier row stopped the job.
/// </summary>
internal enum AssignRowState
{
    Pending,
    Sending,
    Sent,
    Failed,
    NotSent,
}

/// <summary>
/// The Assign roles jobs of this process, in memory only, each under an
/// opaque id. A job's writes run in the background, so the request that
/// started it answers with every row pending; a job is dropped
/// <see cref="KeptAfterDone"/> after it is done.
/// <para>
/// One lock admits every job and every Assign to role. A role is held from
/// admission until its row is final, so two writes never race on one role's
/// secrets. Shutdown closes admission with <see cref="TryCloseAdmission"/>,
/// which fails while a job is running, so no job starts that host shutdown
/// would cut off between its write and the roster's record of it.
/// </para>
/// </summary>
internal sealed partial class AssignJobs(TimeProvider clock, ILogger<AssignJobs> logger)
{
    public static readonly TimeSpan KeptAfterDone = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, AssignJob> _jobs = new(StringComparer.Ordinal);
    private readonly Lock _admission = new();
    private readonly Dictionary<CiRole, string> _holders = [];
    private int _activeHolds;
    private bool _closed;

    /// <summary>
    /// Closes admission and answers true, or answers false and leaves it open
    /// while any job or role hold is still active.
    /// </summary>
    public bool TryCloseAdmission()
    {
        lock (_admission)
        {
            if (_activeHolds > 0 || _jobs.Values.Any(static job => !job.IsDone))
            {
                return false;
            }

            _closed = true;
        }

        LogAdmissionClosed(logger);
        return true;
    }

    /// <summary>Opens admission again, for a stop that was refused after closing it.</summary>
    public void ReopenAdmission()
    {
        lock (_admission)
        {
            _closed = false;
        }

        LogAdmissionReopened(logger);
    }

    /// <summary>
    /// Registers a job over <paramref name="rows"/> and runs
    /// <paramref name="send"/> on the thread pool, with no request's
    /// cancellation. Whatever <paramref name="send"/> leaves unfinished when it
    /// returns or throws is closed by <see cref="AssignJob.Finish"/>. Returns
    /// the job as it stood before <paramref name="send"/> could run, every row
    /// pending, however fast the job then moves; or the refusal, with nothing
    /// run, when admission is closed or a row's role is held.
    /// </summary>
    public Result<AssignJobView, AssignRefusal> Start(IReadOnlyList<(string Account, CiRole Role)> rows, Func<AssignJob, Task> send)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(send);
        DropExpired();
        string id = Guid.NewGuid().ToString("N");
        AssignJob job = new(id, [.. rows.Select(static row => (row.Account, row.Role.ToString()))], row => Release(id, rows[row].Role));
        AssignJobView accepted = job.View();
        AssignRefusal? refusal;
        lock (_admission)
        {
            refusal = _closed ? AssignRefusal.Stopping : Busy(rows.Select(static row => row.Role));
            if (refusal is null)
            {
                foreach ((_, CiRole role) in rows)
                {
                    _holders[role] = id;
                }

                _jobs[id] = job;
            }
        }

        if (refusal is not null)
        {
            LogRefused(logger, refusal.Code);
            return Result<AssignJobView, AssignRefusal>.Failure(refusal);
        }

        LogStarted(logger, id, rows.Count);
        _ = Task.Run(() => RunAsync(job, rows, send)).ContinueWith(
            static (run, state) => LogJobFailed((ILogger)state!, run.Exception!.GetBaseException()),
            logger,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return Result<AssignJobView, AssignRefusal>.Success(accepted);
    }

    /// <summary>
    /// Runs <paramref name="assign"/>, one Assign to role, holding
    /// <paramref name="role"/> until it ends; or answers the refusal, with
    /// nothing run, when another assign holds the role.
    /// </summary>
    public async Task<Result<T, AssignRefusal>> HoldingAsync<T>(CiRole role, Func<Task<T>> assign)
    {
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(assign);
        string holder = Guid.NewGuid().ToString("N");
        AssignRefusal? refusal;
        lock (_admission)
        {
            refusal = Busy([role]);
            if (refusal is null)
            {
                _holders[role] = holder;
            }
        }

        if (refusal is not null)
        {
            LogRefused(logger, refusal.Code);
            return Result<T, AssignRefusal>.Failure(refusal);
        }

        try
        {
            return Result<T, AssignRefusal>.Success(await assign());
        }
        finally
        {
            Release(holder, role);
        }
    }

    /// <summary>
    /// Runs <paramref name="assign"/> while holding every role in <paramref name="roles"/>
    /// and blocking shutdown admission until it ends; refuses when admission is closed
    /// or any role is already held.
    /// </summary>
    public async Task<Result<T, AssignRefusal>> HoldingAllAsync<T>(IReadOnlyList<CiRole> roles, Func<Task<T>> assign)
    {
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(assign);
        string holder = Guid.NewGuid().ToString("N");
        AssignRefusal? refusal;
        lock (_admission)
        {
            refusal = _closed ? AssignRefusal.Stopping : Busy(roles);
            if (refusal is null)
            {
                foreach (CiRole role in roles)
                {
                    _holders[role] = holder;
                }

                _activeHolds++;
            }
        }

        if (refusal is not null)
        {
            LogRefused(logger, refusal.Code);
            return Result<T, AssignRefusal>.Failure(refusal);
        }

        try
        {
            return Result<T, AssignRefusal>.Success(await assign());
        }
        finally
        {
            lock (_admission)
            {
                foreach (CiRole role in roles)
                {
                    if (_holders.TryGetValue(role, out string? current) && current == holder)
                    {
                        _holders.Remove(role);
                    }
                }

                _activeHolds--;
            }
        }
    }

    /// <summary>The job under <paramref name="id"/>, or null when there is none or it was dropped.</summary>
    public AssignJob? Find(string id)
    {
        DropExpired();
        return _jobs.GetValueOrDefault(id);
    }

    private async Task RunAsync(AssignJob job, IReadOnlyList<(string Account, CiRole Role)> rows, Func<AssignJob, Task> send)
    {
        try
        {
            await send(job);
        }
        finally
        {
            AssignJobView done = job.Finish(clock.GetUtcNow());
            foreach ((_, CiRole role) in rows)
            {
                Release(job.Id, role);
            }

            LogFinished(logger, job.Id, done.Rows.Count, done.FailedRows);
        }
    }

    /// <summary>Must be called under <see cref="_admission"/>.</summary>
    private AssignRefusal? Busy(IEnumerable<CiRole> roles) =>
        roles.FirstOrDefault(_holders.ContainsKey) is CiRole held ? AssignRefusal.RoleBusy(held) : null;

    private void Release(string holder, CiRole role)
    {
        lock (_admission)
        {
            if (_holders.TryGetValue(role, out string? current) && current == holder)
            {
                _holders.Remove(role);
            }
        }
    }

    private void DropExpired()
    {
        DateTimeOffset now = clock.GetUtcNow();
        foreach ((string id, AssignJob job) in _jobs)
        {
            if (job.DoneAt is DateTimeOffset doneAt && now - doneAt > KeptAfterDone)
            {
                _jobs.TryRemove(id, out _);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "assign job {Job} started with {Rows} row(s)")]
    private static partial void LogStarted(ILogger logger, string job, int rows);

    [LoggerMessage(Level = LogLevel.Information, Message = "assign job {Job} done: {Rows} row(s), {FailedRows} failed or not sent")]
    private static partial void LogFinished(ILogger logger, string job, int rows, int failedRows);

    [LoggerMessage(Level = LogLevel.Error, Message = "an assign job stopped on an unexpected error; its unfinished rows show it")]
    private static partial void LogJobFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "assign refused before anything was sent: {Refusal}")]
    private static partial void LogRefused(ILogger logger, string refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "assign job admission closed for a stop")]
    private static partial void LogAdmissionClosed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "assign job admission reopened: the stop was refused")]
    private static partial void LogAdmissionReopened(ILogger logger);
}

/// <summary>Why an assign was refused before anything was sent, as the page shows it.</summary>
internal sealed record AssignRefusal(string Code, string Message)
{
    public static readonly AssignRefusal Stopping = new("Stopping", "The tool is stopping; nothing was sent.");

    public static AssignRefusal RoleBusy(CiRole role) =>
        new("RoleBusy", role + " is being assigned by a job that is still sending; nothing was sent. Assign it again once that job is done.");
}

/// <summary>
/// One Assign roles job: its rows in request order, each with its state and
/// message. Every state change goes through one method here, which refuses a
/// move <see cref="AssignRowState"/> does not allow.
/// </summary>
internal sealed class AssignJob
{
    private const string StoppedSending = "Stopped by an unexpected error while sending; check the role's secrets on GitHub and assign again.";
    private const string StoppedBefore = "Nothing was set: not sent, because the job stopped on an unexpected error.";

    private readonly Lock _lock = new();
    private readonly RowStatus[] _rows;
    private readonly Action<int>? _rowFinal;
    private DateTimeOffset? _doneAt;

    /// <summary>
    /// <paramref name="rowFinal"/> runs, outside this job's lock, when
    /// <see cref="Sent"/>, <see cref="Failed"/> or <see cref="NotSent"/> makes
    /// a row final; <see cref="Finish"/> does not run it.
    /// </summary>
    internal AssignJob(string id, IEnumerable<(string Account, string Role)> rows, Action<int>? rowFinal = null)
    {
        Id = id;
        _rows = [.. rows.Select(static row => new RowStatus(row.Account, row.Role, AssignRowState.Pending, string.Empty))];
        _rowFinal = rowFinal;
    }

    public string Id { get; }

    /// <summary>When every row had finished, or null while one is pending or sending.</summary>
    public DateTimeOffset? DoneAt
    {
        get
        {
            lock (_lock)
            {
                return _doneAt;
            }
        }
    }

    public bool IsDone => DoneAt is not null;

    public void Sending(int row) => Move(row, AssignRowState.Pending, AssignRowState.Sending, string.Empty);

    public void Sent(int row, string message) => Final(row, AssignRowState.Sending, AssignRowState.Sent, message);

    public void Failed(int row, string message) => Final(row, AssignRowState.Sending, AssignRowState.Failed, message);

    public void NotSent(int row, string message) => Final(row, AssignRowState.Pending, AssignRowState.NotSent, message);

    /// <summary>
    /// Marks the job done at <paramref name="now"/>. A row still sending is
    /// failed and a row still pending is not sent, so a job that stopped on an
    /// error never shows a row in flight.
    /// </summary>
    public AssignJobView Finish(DateTimeOffset now)
    {
        lock (_lock)
        {
            for (int index = 0; index < _rows.Length; index++)
            {
                if (_rows[index].State == AssignRowState.Sending)
                {
                    Move(index, AssignRowState.Sending, AssignRowState.Failed, StoppedSending);
                }
                else if (_rows[index].State == AssignRowState.Pending)
                {
                    Move(index, AssignRowState.Pending, AssignRowState.NotSent, StoppedBefore);
                }
            }

            _doneAt = now;
            return View();
        }
    }

    public AssignJobView View()
    {
        lock (_lock)
        {
            AssignJobRowView[] rows = [.. _rows.Select(static row => new AssignJobRowView(row.Account, row.Role, Name(row.State), row.Message))];
            return new AssignJobView(
                Id,
                _doneAt is not null,
                rows,
                _rows.Count(static row => row.State is AssignRowState.Failed or AssignRowState.NotSent));
        }
    }

    private void Final(int index, AssignRowState from, AssignRowState to, string message)
    {
        Move(index, from, to, message);
        _rowFinal?.Invoke(index);
    }

    private void Move(int index, AssignRowState from, AssignRowState to, string message)
    {
        lock (_lock)
        {
            if (_rows[index].State != from)
            {
                throw new InvalidOperationException("assign job row " + index + " is " + _rows[index].State + ", so it cannot move to " + to);
            }

            _rows[index] = _rows[index] with { State = to, Message = message };
        }
    }

    private static string Name(AssignRowState state) => state switch
    {
        AssignRowState.Pending => "pending",
        AssignRowState.Sending => "sending",
        AssignRowState.Sent => "sent",
        AssignRowState.Failed => "failed",
        _ => "notSent",
    };

    private readonly record struct RowStatus(string Account, string Role, AssignRowState State, string Message);
}

/// <summary>
/// An Assign roles job as the page polls it: its id; <c>done</c>, true once
/// no row is pending or sending; each row in request order; and
/// <c>failedRows</c>, the number of rows whose state is failed or notSent.
/// </summary>
internal sealed record AssignJobView(string Id, bool Done, IReadOnlyList<AssignJobRowView> Rows, int FailedRows);

/// <summary>
/// One row of an Assign roles job: its account, its role as the page names
/// it, its state (pending, sending, sent, failed or notSent), and its message:
/// empty until the row finishes, then what was set and what was not.
/// </summary>
internal sealed record AssignJobRowView(string Account, string Role, string State, string Message);

/// <summary>The answer to a batch that passed every check: the job's id and its rows, all pending.</summary>
internal sealed record AssignAcceptedView(string Id, IReadOnlyList<AssignJobRowView> Rows);
