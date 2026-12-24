using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed partial class OAuthRefreshLock
{
    public const string DirectoryName = ".oauth_refresh.lock";
    // Claude Code passes proper-lockfile stale 60 s and update 5 s; different values on one lock can let two holders in:
    // https://github.com/moxystudio/node-proper-lockfile#readme
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(5);

    private const int WindowsErrorAlreadyExists = 183;
    private const int WindowsErrorAccessDenied = 5;
    private const int UnixErrorExists = 17;
    private const int MaxStaleRemovals = 3;
    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(250);

    private readonly string _lockDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _heartbeatInterval;
    private readonly Action? _betweenStaleChecks;

    public OAuthRefreshLock(string liveConfigDirectory, TimeProvider timeProvider)
        : this(liveConfigDirectory, timeProvider, HeartbeatInterval)
    {
    }

    internal OAuthRefreshLock(string liveConfigDirectory, TimeProvider timeProvider, TimeSpan heartbeatInterval)
        : this(liveConfigDirectory, timeProvider, heartbeatInterval, betweenStaleChecks: null)
    {
    }

    internal OAuthRefreshLock(
        string liveConfigDirectory,
        TimeProvider timeProvider,
        TimeSpan heartbeatInterval,
        Action? betweenStaleChecks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveConfigDirectory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(heartbeatInterval, TimeSpan.Zero);
        _lockDirectory = Path.Combine(Path.GetFullPath(liveConfigDirectory), DirectoryName);
        _timeProvider = timeProvider;
        _heartbeatInterval = heartbeatInterval;
        _betweenStaleChecks = betweenStaleChecks;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership of the held lock transfers to the caller through the result; disposing it releases the lock.")]
    public async Task<Result<IAsyncDisposable, string>> AcquireAsync(TimeSpan waitBound, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = _timeProvider.GetUtcNow() + waitBound;
        int staleRemovals = 0;
        while (true)
        {
            if (TryCreateExclusively(_lockDirectory))
            {
                Stamp();
                return Result<IAsyncDisposable, string>.Success(new Held(_lockDirectory, _timeProvider, _heartbeatInterval));
            }

            if (staleRemovals < MaxStaleRemovals && TryRemoveIfStale())
            {
                staleRemovals++;
                continue;
            }

            if (_timeProvider.GetUtcNow() >= deadline)
            {
                return Result<IAsyncDisposable, string>.Failure(
                    "another process holds " + DirectoryName + " (a session is refreshing its token); waited " + waitBound.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s");
            }

            await Task.Delay(_pollInterval, _timeProvider, cancellationToken);
        }
    }

    private void Stamp()
    {
        try
        {
            Directory.SetLastWriteTimeUtc(_lockDirectory, _timeProvider.GetUtcNow().UtcDateTime);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }
    }

    private bool TryRemoveIfStale()
    {
        if (!IsStale())
        {
            return false;
        }

        _betweenStaleChecks?.Invoke();

        try
        {
            if (!IsStale())
            {
                return false;
            }

            Directory.Delete(_lockDirectory);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsStale()
    {
        if (!Directory.Exists(_lockDirectory))
        {
            return false;
        }

        DateTime lastWrite = Directory.GetLastWriteTimeUtc(_lockDirectory);
        return _timeProvider.GetUtcNow() - lastWrite > StaleAfter;
    }

    private static void TryRemove(string lockDirectory)
    {
        try
        {
            Directory.Delete(lockDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }
    }

    private static bool TryCreateExclusively(string lockDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            if (CreateDirectoryWindows(lockDirectory, nint.Zero))
            {
                return true;
            }

            int error = Marshal.GetLastPInvokeError();
            return error switch
            {
                WindowsErrorAlreadyExists => false,
                // A name marked delete-on-close answers ACCESS_DENIED until its last handle closes (shown for files; RemoveDirectory marks a directory the same way), so poll:
                // https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-deletefilew
                WindowsErrorAccessDenied => false,
                _ => throw new IOException("CreateDirectoryW failed for " + lockDirectory + " (Win32 error " + error.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")"),
            };
        }

        if (MakeDirectoryUnix(lockDirectory, 0x1C0) == 0)
        {
            return true;
        }

        int errno = Marshal.GetLastPInvokeError();
        return errno == UnixErrorExists
            ? false
            : throw new IOException("mkdir failed for " + lockDirectory + " (errno " + errno.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateDirectoryWindows(string path, nint securityAttributes);

    [LibraryImport("libc", EntryPoint = "mkdir", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int MakeDirectoryUnix(string path, uint mode);

    private sealed class Held : IAsyncDisposable
    {
        private readonly string _lockDirectory;
        private readonly TimeProvider _timeProvider;
        private readonly ITimer _heartbeat;
        private int _released;

        public Held(string lockDirectory, TimeProvider timeProvider, TimeSpan heartbeatInterval)
        {
            _lockDirectory = lockDirectory;
            _timeProvider = timeProvider;
            _heartbeat = timeProvider.CreateTimer(Beat, state: null, heartbeatInterval, heartbeatInterval);
        }

        private void Beat(object? state)
        {
            _ = state;
            if (Volatile.Read(ref _released) != 0 || !Directory.Exists(_lockDirectory))
            {
                return;
            }

            try
            {
                if (Volatile.Read(ref _released) != 0)
                {
                    return;
                }

                Directory.SetLastWriteTimeUtc(_lockDirectory, _timeProvider.GetUtcNow().UtcDateTime);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _ = exception;
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _heartbeat.Dispose();
                TryRemove(_lockDirectory);
            }

            return ValueTask.CompletedTask;
        }
    }
}
