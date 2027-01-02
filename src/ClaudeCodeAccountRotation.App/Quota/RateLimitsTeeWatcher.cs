using System.Text.Json;
using System.Threading.Channels;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal delegate bool StatuslineCarryover(StatuslineSnapshot snapshot);

internal delegate Task StatuslineSnapshotSink(StatuslineSnapshot snapshot, CancellationToken cancellationToken);

internal sealed partial class RateLimitsTeeWatcher : BackgroundService
{
    private static readonly TimeSpan _debounce = TimeSpan.FromMilliseconds(750);
    private readonly RateLimitsTeeFileReader _tee;
    private readonly StatuslineSnapshotSink _onSnapshot;
    private readonly ILogger<RateLimitsTeeWatcher> _logger;
    private readonly Channel<bool> _wakeups = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public RateLimitsTeeWatcher(
        RateLimitsTeeFileReader tee,
        QuotaState quota,
        StatuslineCarryover carriesOutgoingWindows,
        ILogger<RateLimitsTeeWatcher> logger)
        : this(
            tee,
            (snapshot, _) =>
            {
                if (snapshot.Account is AccountEmail account && !carriesOutgoingWindows(snapshot))
                {
                    quota.RecordObservation(UsageSnapshot.FromStatusline(snapshot, account));
                }

                return Task.CompletedTask;
            },
            logger)
    {
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(carriesOutgoingWindows);
    }

    public RateLimitsTeeWatcher(
        RateLimitsTeeFileReader tee,
        StatuslineSnapshotSink onSnapshot,
        ILogger<RateLimitsTeeWatcher> logger)
    {
        ArgumentNullException.ThrowIfNull(tee);
        ArgumentNullException.ThrowIfNull(onSnapshot);
        ArgumentNullException.ThrowIfNull(logger);
        _tee = tee;
        _onSnapshot = onSnapshot;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        List<FileSystemWatcher> watchers = [];
        HashSet<string> watchedLegacyDirs = [with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];
        try
        {
            TryWatchUsageStateDirectory(watchers);
            AttachExistingLegacyWatchers(watchers, watchedLegacyDirs);
            TryWatchLiveDirectoryForLegacyCreation(watchers);

            if (watchers.Count == 0)
            {
                return;
            }

            _wakeups.Writer.TryWrite(true);
            while (!stoppingToken.IsCancellationRequested)
            {
                await _wakeups.Reader.ReadAsync(stoppingToken);
                await Task.Delay(_debounce, stoppingToken);
                AttachExistingLegacyWatchers(watchers, watchedLegacyDirs);
                try
                {
                    await ObserveAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or HttpRequestException or TaskCanceledException)
                {
                    if (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }

                    LogObservationFailed(_logger, exception.GetType().Name);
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
        if (await _tee.ReadAsync(cancellationToken) is StatuslineSnapshot snapshot)
        {
            await _onSnapshot(snapshot, cancellationToken);
        }
    }

    private void TryWatchUsageStateDirectory(List<FileSystemWatcher> watchers)
    {
        if (_tee.InstancesDirectory is not string instancesDir)
        {
            return;
        }

        if (_tee.LiveConfigDirectory is string liveDir
            && (PathComparison.Same(liveDir, instancesDir) || PathComparison.Contains(liveDir, instancesDir)))
        {
            if (Directory.Exists(instancesDir))
            {
                TryWatchDirectory(instancesDir, UsageStateDirectoryResolver.UsageFileName, includeSubdirectories: true, watchers);
            }

            return;
        }

        try
        {
            Directory.CreateDirectory(instancesDir);
            TryWatchDirectory(instancesDir, UsageStateDirectoryResolver.UsageFileName, includeSubdirectories: true, watchers);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            LogWatcherError(_logger, exception.GetType().Name);
        }
    }

    private void AttachExistingLegacyWatchers(List<FileSystemWatcher> watchers, HashSet<string> watchedLegacyDirs)
    {
        foreach (string path in _tee.Paths)
        {
            string? directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory)
                || !Directory.Exists(directory)
                || !watchedLegacyDirs.Add(directory))
            {
                continue;
            }

            TryWatchDirectory(directory, Path.GetFileName(path), includeSubdirectories: false, watchers);
        }
    }

    private void TryWatchLiveDirectoryForLegacyCreation(List<FileSystemWatcher> watchers)
    {
        if (_tee.LiveConfigDirectory is not string liveDir || !Directory.Exists(liveDir))
        {
            return;
        }

        TryAttachWatcher(
            () =>
            {
                FileSystemWatcher created = new(liveDir)
                {
                    NotifyFilter = NotifyFilters.DirectoryName,
                    IncludeSubdirectories = false,
                };
                created.Created += Wake;
                created.Renamed += Wake;
                created.Error += (_, error) => LogWatcherError(_logger, error.GetException().GetType().Name);
                created.EnableRaisingEvents = true;
                return created;
            },
            watchers);
    }

    private void TryWatchDirectory(string directory, string filter, bool includeSubdirectories, List<FileSystemWatcher> watchers)
    {
        TryAttachWatcher(
            () =>
            {
                FileSystemWatcher created = new(directory, filter)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    IncludeSubdirectories = includeSubdirectories,
                };
                created.Created += Wake;
                created.Renamed += Wake;
                created.Changed += Wake;
                created.Error += (_, error) => LogWatcherError(_logger, error.GetException().GetType().Name);
                created.EnableRaisingEvents = true;
                return created;
            },
            watchers);
    }

    private void TryAttachWatcher(Func<FileSystemWatcher> create, List<FileSystemWatcher> watchers)
    {
        try
        {
            watchers.Add(create());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            LogWatcherError(_logger, exception.GetType().Name);
        }
    }

    private void Wake(object sender, FileSystemEventArgs args) => _wakeups.Writer.TryWrite(true);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Statusline file watcher unavailable ({Failure})")]
    private static partial void LogWatcherError(ILogger logger, string failure);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cannot attribute statusline usage ({Failure})")]
    private static partial void LogObservationFailed(ILogger logger, string failure);
}
