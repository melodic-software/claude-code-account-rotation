using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>
/// Claude Code's own token-refresh mutex, joined rather than sampled. The CLI
/// takes <c>&lt;live dir&gt;/.oauth_refresh.lock</c> through an exclusive
/// directory create (proper-lockfile: stale after 60 s, mtime refreshed every
/// 5 s), and a contending process gets a retryable error. The tool acquires
/// the same directory the same way, so a session's own refresh can never run
/// between the tool's park and unpark. The hold covers the journal, the
/// profile and owner writes, and the state-file patch retries, which can run
/// past <see cref="StaleAfter"/>. The directory's mtime is refreshed every
/// <see cref="HeartbeatInterval"/> while the lock is held, the same cadence
/// proper-lockfile uses. A deadline that abandoned the hold would leave the
/// journal open.
/// </summary>
internal sealed partial class OAuthRefreshLock
{
    public const string DirectoryName = ".oauth_refresh.lock";
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(60);

    /// <summary>How often a holder refreshes the directory mtime. proper-lockfile uses <c>update: 5000</c>.</summary>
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

    /// <summary>
    /// <paramref name="betweenStaleChecks"/> runs after the first staleness read
    /// and before the second, the window in which a stale directory can be
    /// replaced by a fresh one. Tests use it to force that window. Production
    /// passes null, and a null hook changes nothing.
    /// </summary>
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

    /// <summary>
    /// Puts the directory's mtime on this lock's own clock, right after the
    /// create. Staleness is decided by comparing that mtime against
    /// <see cref="TimeProvider.GetUtcNow"/>, and the create leaves it on the
    /// file system's clock instead — so without this the one field is written
    /// by one clock and read against another. On a real machine the two agree
    /// and nothing changes; anywhere the clock is injected they need not, and
    /// a holder that stamps itself into the past reads as stale the moment it
    /// is taken.
    /// </summary>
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

    /// <summary>
    /// Removes the directory only if it is still stale at the moment of the delete:
    /// the mtime is re-read right before the call, so a directory another process
    /// re-created between the two reads is left alone. Returns whether it removed.
    /// </summary>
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
