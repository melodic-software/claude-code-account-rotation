using System.Text.Json;
using System.Threading.Channels;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal delegate bool StatuslineCarryover(StatuslineSnapshot snapshot);

internal sealed partial class RateLimitsTeeWatcher(
    RateLimitsTeeFileReader tee,
    ClaudeStateFile stateFile,
    QuotaState quota,
    StatuslineCarryover carriesOutgoingWindows,
    ILogger<RateLimitsTeeWatcher> logger) : BackgroundService
{
    private static readonly TimeSpan _debounce = TimeSpan.FromMilliseconds(750);
    private readonly Channel<bool> _wakeups = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        List<FileSystemWatcher> watchers = [];
        try
        {
            foreach (string path in tee.Paths)
            {
                TryWatch(path, watchers);
            }

            if (watchers.Count == 0)
            {
                return;
            }

            _wakeups.Writer.TryWrite(true);
            while (!stoppingToken.IsCancellationRequested)
            {
                await _wakeups.Reader.ReadAsync(stoppingToken);
                await Task.Delay(_debounce, stoppingToken);
                try
                {
                    await ObserveAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    LogObservationFailed(logger, exception.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            foreach (FileSystemWatcher watcher in watchers)
            {
                watcher.Dispose();
            }
        }
    }

    internal async Task ObserveAsync(CancellationToken cancellationToken)
    {
        StatuslineSnapshot? snapshot = await tee.ReadAsync(cancellationToken);
        if (snapshot is null || carriesOutgoingWindows(snapshot))
        {
            return;
        }

        AccountEmail? email = snapshot.Account ?? (await stateFile.ReadAccountBlockAsync(cancellationToken))?.Email;
        if (email is AccountEmail account)
        {
            quota.RecordObservation(UsageSnapshot.FromStatusline(snapshot, account));
        }
    }

    private void TryWatch(string path, List<FileSystemWatcher> watchers)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            string directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            watcher = new FileSystemWatcher(directory, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            };
            watcher.Created += Wake;
            watcher.Renamed += Wake;
            watcher.Changed += Wake;
            watcher.Error += (_, error) => LogWatcherError(logger, error.GetException().GetType().Name);
            watcher.EnableRaisingEvents = true;
            watchers.Add(watcher);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            watcher?.Dispose();
            LogWatcherError(logger, exception.GetType().Name);
        }
    }

    private void Wake(object sender, FileSystemEventArgs args) => _wakeups.Writer.TryWrite(true);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Statusline file watcher unavailable ({Failure})")]
    private static partial void LogWatcherError(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cannot attribute statusline usage ({Failure})")]
    private static partial void LogObservationFailed(ILogger logger, string failure);
}
