using System.Collections.Concurrent;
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
/// <see cref="KeptAfterDone"/> after it is done. Shutdown asks
/// <see cref="Running"/> and refuses while it is true.
/// </summary>
internal sealed partial class AssignJobs(TimeProvider clock, ILogger<AssignJobs> logger)
{
    public static readonly TimeSpan KeptAfterDone = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, AssignJob> _jobs = new(StringComparer.Ordinal);

    /// <summary>Whether any job has a row still pending or sending.</summary>
    public bool Running => _jobs.Values.Any(static job => !job.IsDone);

    /// <summary>
    /// Registers a job over <paramref name="rows"/> (account, role as the page
    /// names it) and runs <paramref name="send"/> on the thread pool, with no
    /// request's cancellation. Whatever <paramref name="send"/> leaves
    /// unfinished when it returns or throws is closed by <see cref="AssignJob.Finish"/>.
    /// Returns the job as it stood before <paramref name="send"/> could run,
    /// every row pending, however fast the job then moves.
    /// </summary>
    public AssignJobView Start(IReadOnlyList<(string Account, string Role)> rows, Func<AssignJob, Task> send)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(send);
        DropExpired();
        AssignJob job = new(Guid.NewGuid().ToString("N"), rows);
        AssignJobView accepted = job.View();
        _jobs[job.Id] = job;
        LogStarted(logger, job.Id, rows.Count);
        _ = Task.Run(() => RunAsync(job, send)).ContinueWith(
            static (run, state) => LogJobFailed((ILogger)state!, run.Exception!.GetBaseException()),
            logger,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return accepted;
    }

    /// <summary>The job under <paramref name="id"/>, or null when there is none or it was dropped.</summary>
    public AssignJob? Find(string id)
    {
        DropExpired();
        return _jobs.GetValueOrDefault(id);
    }

    private async Task RunAsync(AssignJob job, Func<AssignJob, Task> send)
    {
        try
        {
            await send(job);
        }
        finally
        {
            AssignJobView done = job.Finish(clock.GetUtcNow());
            LogFinished(logger, job.Id, done.Rows.Count, done.FailedRows);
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
    private DateTimeOffset? _doneAt;

    internal AssignJob(string id, IEnumerable<(string Account, string Role)> rows)
    {
        Id = id;
        _rows = [.. rows.Select(static row => new RowStatus(row.Account, row.Role, AssignRowState.Pending, string.Empty))];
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

    public void Sent(int row, string message) => Move(row, AssignRowState.Sending, AssignRowState.Sent, message);

    public void Failed(int row, string message) => Move(row, AssignRowState.Sending, AssignRowState.Failed, message);

    public void NotSent(int row, string message) => Move(row, AssignRowState.Pending, AssignRowState.NotSent, message);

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
