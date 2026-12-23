using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class AtomicBytesFile
{
    private static readonly TimeSpan _retryBudget = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _initialBackoff = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan _maximumBackoff = TimeSpan.FromMilliseconds(400);

    public static async Task WriteAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        string fullPath = Path.GetFullPath(path);
        string temporaryPath = await WriteTemporaryAsync(fullPath, content, cancellationToken);
        try
        {
            await MoveIntoPlaceWithRetryAsync(temporaryPath, fullPath, cancellationToken);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal static void WriteOwnerOnly(string path, ReadOnlyMemory<byte> content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        string temporaryPath = TemporaryPathBeside(fullPath);
        try
        {
            using (FileStream stream = CreateOwnerOnly(temporaryPath))
            {
                stream.Write(content.Span);
                stream.Flush(flushToDisk: true);
            }

            MoveIntoPlace(temporaryPath, fullPath, File.Move);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal static async Task<string> WriteTemporaryAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        string temporaryPath = TemporaryPathBeside(Path.GetFullPath(path));
        try
        {
            await WriteTemporaryFileAsync(temporaryPath, content, cancellationToken);
            return temporaryPath;
        }
        catch
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1849:Call async methods when in an async method", Justification = "FlushAsync does not reach the device; Flush(flushToDisk: true) is the fsync this durability step exists for and has no asynchronous form.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD103:Call async methods when in an async method", Justification = "FlushAsync does not reach the device; Flush(flushToDisk: true) is the fsync this durability step exists for and has no asynchronous form.")]
    private static async Task WriteTemporaryFileAsync(string temporaryPath, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        FileStream stream = CreateOwnerOnly(temporaryPath);
        await using (stream)
        {
            await stream.WriteAsync(content, cancellationToken);
            await stream.FlushAsync(cancellationToken);
            stream.Flush(flushToDisk: true);
        }
    }

    internal static FileStream CreateOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateOwnerOnlyOnWindows(path);
        }

        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static FileStream CreateOwnerOnlyOnWindows(string path)
    {
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("The current Windows identity has no user SID, so an owner-only file cannot be created.");
        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(
            FileMode.CreateNew,
            FileSystemRights.Write | FileSystemRights.Synchronize,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.None,
            security);
    }

    internal static Task DeleteWithRetryAsync(string path, CancellationToken cancellationToken) =>
        RetrySharingFailureAsync(() => File.Delete(path), cancellationToken);

    private static async Task RetrySharingFailureAsync(Action action, CancellationToken cancellationToken)
    {
        TimeSpan waited = TimeSpan.Zero;
        TimeSpan backoff = _initialBackoff;
        while (true)
        {
            try
            {
                action();
                return;
            }
            catch (Exception exception) when (IsTransientSharingFailure(exception) && waited < _retryBudget)
            {
                TimeSpan delay = backoff + TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(25));
                await Task.Delay(delay, cancellationToken);
                waited += delay;
                backoff = backoff * 2 > _maximumBackoff ? _maximumBackoff : backoff * 2;
            }
        }
    }

    internal static Task MoveIntoPlaceWithRetryAsync(string temporaryPath, string path, CancellationToken cancellationToken) =>
        // Not File.Replace: without a backup file, a failed rename leaves no file at the target (ERROR_UNABLE_TO_MOVE_REPLACEMENT):
        // https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-replacefilew
        MoveIntoPlaceWithRetryAsync(temporaryPath, path, File.Move, cancellationToken);

    internal static async Task MoveIntoPlaceWithRetryAsync(string temporaryPath, string path, Action<string, string, bool> move, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(move);
        await RetrySharingFailureAsync(() => MoveIntoPlace(temporaryPath, path, move), cancellationToken);
    }

    internal static void MoveIntoPlace(string temporaryPath, string path, Action<string, string, bool> move)
    {
        ArgumentNullException.ThrowIfNull(move);
        move(temporaryPath, path, true);
    }

    private static string TemporaryPathBeside(string path)
    {
        string directory = Path.GetDirectoryName(path)
            ?? throw new ArgumentException("The path has no parent directory.", nameof(path));
        return Path.Combine(directory, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
    }

    private static bool IsTransientSharingFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException
        && (exception.HResult & 0xFFFF) is 5 or 32 or 33 or 1175 or 1176;
}
