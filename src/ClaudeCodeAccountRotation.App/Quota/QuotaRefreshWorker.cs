using System.Threading.Channels;
using ClaudeCodeAccountRotation.App.Quota.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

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

    public Task PrepareForSwitchAsync(bool automatic, CancellationToken cancellationToken) =>
        automatic ? _state.CurrentRun.WaitAsync(cancellationToken) : YieldAsync(cancellationToken);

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
