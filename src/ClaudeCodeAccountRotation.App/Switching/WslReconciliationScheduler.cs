using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class WslReconciliationScheduler : IDisposable
{
    public static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromSeconds(2);

    private readonly WslSwitch _coordinator;
    private readonly Action<string?> _publishHandOffBanner;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WslReconciliationScheduler> _logger;
    private readonly TimeSpan _debounceInterval;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _shutdown = new();

    private bool _inFlight;
    private bool _disposed;
    private DateTimeOffset? _lastCompletedAt;
    private long _lastCompletedTimestamp;
    private TaskCompletionSource? _run;

    public WslReconciliationScheduler(
        WslSwitch coordinator,
        Action<string?> publishHandOffBanner,
        TimeProvider timeProvider,
        ILogger<WslReconciliationScheduler> logger,
        TimeSpan? debounceInterval = null)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(publishHandOffBanner);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _coordinator = coordinator;
        _publishHandOffBanner = publishHandOffBanner;
        _timeProvider = timeProvider;
        _logger = logger;
        _debounceInterval = debounceInterval ?? DefaultDebounceInterval;
    }

    internal Task CurrentRun
    {
        get
        {
            lock (_lock)
            {
                return _run?.Task ?? Task.CompletedTask;
            }
        }
    }

    public bool Trigger()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        TaskCompletionSource run;
        CancellationToken shutdown;
        lock (_lock)
        {
            if (_disposed || _inFlight)
            {
                return false;
            }

            if (_lastCompletedAt is DateTimeOffset last
                && now - last < _debounceInterval
                && Stopwatch.GetElapsedTime(_lastCompletedTimestamp) < _debounceInterval)
            {
                return false;
            }

            _inFlight = true;
            run = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _run = run;
            shutdown = _shutdown.Token;
        }

        _ = Task.Run(() => RunOnceAsync(run, shutdown), CancellationToken.None);
        return true;
    }

    private async Task RunOnceAsync(TaskCompletionSource run, CancellationToken cancellationToken)
    {
        try
        {
            if (await _coordinator.ReconcileAsync(cancellationToken) is { Decided: true } pass)
            {
                _publishHandOffBanner(pass.Banner);
            }
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogReconcileFailed(exception.GetType().Name, exception.Message);
        }
        finally
        {
            lock (_lock)
            {
                _lastCompletedAt = _timeProvider.GetUtcNow();
                _lastCompletedTimestamp = Stopwatch.GetTimestamp();
                _inFlight = false;
            }

            run.TrySetResult();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        try
        {
            await CurrentRun.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
        {
            _ = exception;
            LogStoppedDuringRun();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "background WSL reconciliation failed ({ExceptionType}): {Detail}")]
    private partial void LogReconcileFailed(string exceptionType, string detail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the host stopped while a background WSL reconciliation was still running")]
    private partial void LogStoppedDuringRun();
}
