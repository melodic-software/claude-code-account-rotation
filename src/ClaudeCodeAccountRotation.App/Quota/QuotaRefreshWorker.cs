using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

/// <summary>
/// Runs refresh passes off the request thread. The route that starts a pass
/// answers 202 at once and the page's existing poll watches the pass land, which
/// is the only shape that works here: a pass outlives its request (a browser
/// navigating away would abort it mid-rotation and strand a pair), it outruns
/// the request pipeline's own timeouts, and the dashboard's poll takes the
/// mutation gate with a zero wait every ten seconds, so a pass holding a request
/// open would fight it. The CI-role route's <c>?wait=true</c> holds a request
/// open on <see cref="QuotaState.CurrentRun"/> only: the pass still runs here
/// and the request holds no gate, so the poll is unaffected.
/// <para>
/// One request at a time: the channel is bounded at one and
/// <see cref="TryStart"/> claims <see cref="QuotaState.InProgress"/> before
/// writing to it, so a second Refresh all arriving mid-pass is refused by the
/// route rather than queued behind ten accounts.
/// </para>
/// </summary>
internal sealed partial class QuotaRefreshWorker : BackgroundService
{
    private readonly Channel<RefreshRequest> _requests =
        Channel.CreateBounded<RefreshRequest>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    private readonly QuotaRefresh _refresh;
    private readonly QuotaState _state;
    private readonly ILogger<QuotaRefreshWorker> _logger;
    private readonly Lock _yieldMutex = new();
    private Func<Task>? _cancelRun;
    private bool _yieldRequested;

    public QuotaRefreshWorker(QuotaRefresh refresh, QuotaState state, ILogger<QuotaRefreshWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(state);
        _refresh = refresh;
        _state = state;
        _logger = logger;
    }

    /// <summary>
    /// Starts one pass, or reports that one is already running. The run's
    /// completion source is created here, under the state's own lock, before the
    /// request reaches the channel: a caller that awaits
    /// <see cref="QuotaState.CurrentRun"/> the instant this returns true is then
    /// guaranteed to wait for this pass rather than to see the previous one's
    /// finished task.
    /// </summary>
    public bool TryStart(RefreshRequest request)
    {
        lock (_yieldMutex)
        {
            if (!_state.TryBeginRun())
            {
                return false;
            }

            _yieldRequested = false;
        }

        if (_requests.Writer.TryWrite(request))
        {
            return true;
        }

        _state.EndRun();
        return false;
    }

    /// <summary>
    /// Ends the pass in flight at its next stopping point and waits for it, so a
    /// switch the operator clicked is never refused because a read was running.
    /// The accounts already read keep their numbers; a gated token unit that has
    /// started still finishes, because it runs under no token at all.
    /// </summary>
    public async Task YieldAsync(CancellationToken cancellationToken)
    {
        if (!_state.InProgress)
        {
            return;
        }

        Func<Task>? cancelRun;
        lock (_yieldMutex)
        {
            _yieldRequested = true;
            cancelRun = _cancelRun;
        }

        if (cancelRun is not null)
        {
            try
            {
                await cancelRun();
            }
            catch (ObjectDisposedException exception)
            {
                _ = exception;
            }
        }

        await _state.CurrentRun.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Closes the channel to new work before the base class cancels the loop.
    /// Without it, a Refresh all that arrives during shutdown claims the run,
    /// writes into a channel nothing will read again, and is answered 202 for a
    /// pass that never runs; with it the write fails, the claim is given back,
    /// and the route says a refresh could not be started.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _requests.Writer.TryComplete();
        await base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            RefreshRequest request;
            try
            {
                request = await _requests.Reader.ReadAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (ChannelClosedException)
            {
                return;
            }

            using var run = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            bool yielded;
            lock (_yieldMutex)
            {
                _cancelRun = run.CancelAsync;
                yielded = _yieldRequested;
            }

            if (yielded)
            {
                await run.CancelAsync();
            }

            try
            {
                await _refresh.RunAsync(request, run.Token);
            }
#pragma warning disable CA1031 // The worker loop must survive a failed pass and take the next request; the failure is logged.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogPassFailed(exception.GetType().Name);
                LogPassFailedDetail(exception);
            }
            finally
            {
                lock (_yieldMutex)
                {
                    _cancelRun = null;
                    _yieldRequested = false;
                }

                _state.EndRun();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "refresh pass ended in an unhandled failure ({Failure})")]
    private partial void LogPassFailed(string failure);

    [LoggerMessage(Level = LogLevel.Debug, Message = "refresh pass ended in an unhandled failure")]
    private partial void LogPassFailedDetail(Exception exception);
}
