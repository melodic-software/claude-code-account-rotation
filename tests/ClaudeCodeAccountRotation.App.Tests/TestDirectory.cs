using System.Diagnostics.CodeAnalysis;

namespace ClaudeCodeAccountRotation.App.Tests;

internal static class TestDirectory
{
    private const int WindowsRetries = 10;
    private const int RetryDelayMilliseconds = 100;

    [SuppressMessage("BannedApi", "RS0030:Do not use banned APIs", Justification = "outside-limit: IDisposable.Dispose cannot await a retry while Windows releases a child process's working directory.")]
    public static void DeleteAfterChildExit(string path)
    {
        int retriesLeft = OperatingSystem.IsWindows() ? WindowsRetries : 0;
        while (Directory.Exists(path))
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception exception) when (retriesLeft > 0 && exception is IOException or UnauthorizedAccessException)
            {
                retriesLeft--;
                Thread.Sleep(RetryDelayMilliseconds);
            }
        }
    }
}
