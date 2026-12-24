using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal interface ILeaderChild : IDisposable
{
    int? ExitCode { get; }

    int Id { get; }

    bool Stop(TimeSpan wait);
}

internal delegate Result<ILeaderChild, string> LeaderChildFactory(IReadOnlyList<string> arguments);

internal sealed partial class ProcessLeaderChild(System.Diagnostics.Process process) : ILeaderChild
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership transfers to the caller through the result.")]
    public static Result<ILeaderChild, string> Start(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        string? executable = Environment.ProcessPath;
        if (executable is null)
        {
            return Result<ILeaderChild, string>.Failure("could not start the leader: this executable's path is unknown");
        }

        // No stream is redirected: if one is, .NET on Windows gives the child this process's own handles for the others:
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.Windows.cs#L463-L496
        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        }

        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        if (OperatingSystem.IsWindows())
        {
            // A leader that inherited these would hold the caller's pipe open, so `$(exe --open)` would never see its end:
            // https://learn.microsoft.com/en-us/windows/win32/procthread/inheritance
            StopStandardHandleInheritance();
        }

        try
        {
            var started = System.Diagnostics.Process.Start(start);
            return started is null
                ? Result<ILeaderChild, string>.Failure("could not start the leader: " + executable + " did not start")
                : Result<ILeaderChild, string>.Success(new ProcessLeaderChild(started));
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Result<ILeaderChild, string>.Failure("could not start the leader: " + exception.Message);
        }
    }

    public int? ExitCode => process.HasExited ? process.ExitCode : null;

    public int Id => process.Id;

    public bool Stop(TimeSpan wait)
    {
        ChildProcess.TryKill(process);
        return process.WaitForExit(wait);
    }

    public void Dispose() => process.Dispose();

    [SupportedOSPlatform("windows")]
    internal static void StopStandardHandleInheritance()
    {
        foreach (int standard in (int[])[StandardInput, StandardOutput, StandardError])
        {
            StopInheriting(GetStdHandle(standard));
        }
    }

    [SupportedOSPlatform("windows")]
    internal static bool StopInheriting(nint handle) => SetHandleInformation(handle, HandleFlagInherit, 0);

    [SupportedOSPlatform("windows")]
    internal static bool IsInheritable(nint handle) => GetHandleInformation(handle, out uint flags) && (flags & HandleFlagInherit) != 0;

    private const int StandardInput = -10;
    private const int StandardOutput = -11;
    private const int StandardError = -12;
    private const uint HandleFlagInherit = 1;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows")]
    private static partial nint GetStdHandle(int standardHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [SupportedOSPlatform("windows")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetHandleInformation(nint handle, out uint flags);
}
