using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading.Channels;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Win32.SafeHandles;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal static class PseudoTerminalChild
{
    // On a pipe or a narrow terminal, setup-token wraps the sign-in URL and the token across rows:
    // https://github.com/melodic-software/claude-code-account-rotation/pull/226
    public const short Columns = 1000;

    public const short Rows = 50;

    // setup-token takes a bare burst of 64 or more characters as a paste, Enter included, so the code goes in as a bracketed paste:
    // https://github.com/melodic-software/claude-code-account-rotation/pull/388
    public static byte[] CodeKeys(string code) => Encoding.UTF8.GetBytes("\u001b[200~" + code + "\u001b[201~\r");

    public static LoginChildFactory Factory(ClaudeExecutable executable)
    {
        ArgumentNullException.ThrowIfNull(executable);
        return (arguments, configDirectory) =>
        {
            ProcessStartInfo startInfo = executable.StartInfo(arguments, configDirectory);
            if (OperatingSystem.IsWindows())
            {
                return WindowsPseudoConsoleChild.Start(startInfo);
            }

            return OperatingSystem.IsLinux()
                ? UnixPseudoTerminalChild.Start(startInfo)
                : Result<ILoginChild, string>.Failure("generating a CI token from the dashboard is supported on Windows and Linux; run `claude setup-token` by hand here");
        };
    }
}

[SupportedOSPlatform("linux")]
internal sealed partial class UnixPseudoTerminalChild : ILoginChild
{
    private const int BufferSize = 4096;

    internal const string Trampoline = "tty=$1; shift; exec \"$@\" <\"$tty\" >\"$tty\" 2>&1";

    private readonly System.Diagnostics.Process _process;
    private readonly FileStream _controller;
    // Held until the child exits: Linux fails a read of the controller with EIO while nothing has this side open (TTY_OTHER_CLOSED):
    // https://github.com/torvalds/linux/blob/v6.12/drivers/tty/n_tty.c#L2253-L2256
    private readonly SafeFileHandle _subsidiary;
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

    private UnixPseudoTerminalChild(System.Diagnostics.Process process, FileStream controller, SafeFileHandle subsidiary)
    {
        _process = process;
        _controller = controller;
        _subsidiary = subsidiary;
        _ = Task.Factory.StartNew(ReadOutput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = WatchAsync();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Both terminal handles are disposed on every failure path and transfer to the child returned in the result on success.")]
    public static Result<ILoginChild, string> Start(ProcessStartInfo cli)
    {
        ArgumentNullException.ThrowIfNull(cli);
        Result<(SafeFileHandle Controller, SafeFileHandle Subsidiary, string Path), string> opened = Native.OpenTerminal(PseudoTerminalChild.Columns, PseudoTerminalChild.Rows);
        if (opened.IsFailure)
        {
            return Result<ILoginChild, string>.Failure(opened.Error);
        }

        ProcessStartInfo startInfo = new("/bin/sh", ["-c", Trampoline, "sh", opened.Value.Path, cli.FileName, .. cli.ArgumentList])
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        // A new start info copies this process's environment: https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.processstartinfo.environment
        startInfo.Environment.Clear();
        foreach (KeyValuePair<string, string?> variable in cli.Environment)
        {
            startInfo.Environment[variable.Key] = variable.Value;
        }

        FileStream controller = new(opened.Value.Controller, FileAccess.ReadWrite, bufferSize: 0);
        System.Diagnostics.Process process = new() { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            process.Dispose();
            controller.Dispose();
            opened.Value.Subsidiary.Dispose();
            return Result<ILoginChild, string>.Failure("could not start " + cli.FileName + ": " + exception.Message);
        }

        return Result<ILoginChild, string>.Success(new UnixPseudoTerminalChild(process, controller, opened.Value.Subsidiary));
    }

    public Task<string?> ReadAsync(CancellationToken cancellationToken) => _output.Reader.ReadOrEndAsync(cancellationToken);

    public async Task WriteCodeAsync(string code, CancellationToken cancellationToken)
    {
        byte[] keys = PseudoTerminalChild.CodeKeys(code);
        await _controller.WriteAsync(keys, cancellationToken);
        await _controller.FlushAsync(cancellationToken);
    }

    public void Kill() => ChildProcess.TryKill(_process);

    public void Dispose()
    {
        ChildProcess.TryKill(_process);
        _process.Dispose();
        _subsidiary.Dispose();
        _controller.Dispose();
    }

    private void ReadOutput()
    {
        byte[] buffer = new byte[BufferSize];
        char[] characters = new char[BufferSize + 4];
        Decoder decoder = Encoding.UTF8.GetDecoder();
        try
        {
            int read;
            while ((read = _controller.Read(buffer)) > 0)
            {
                int count = decoder.GetChars(buffer, 0, read, characters, 0);
                if (count > 0)
                {
                    _output.Writer.TryWrite(new string(characters, 0, count));
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            _ = exception;
        }
        finally
        {
            _output.Writer.TryComplete();
        }
    }

    private async Task WatchAsync()
    {
        try
        {
            Task drainOut = _process.StandardOutput.ReadToEndAsync();
            Task drainError = _process.StandardError.ReadToEndAsync();
            await _process.WaitForExitAsync();
            await Task.WhenAll(drainOut, drainError);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ObjectDisposedException)
        {
            _ = exception;
        }
        finally
        {
            _subsidiary.Dispose();
        }
    }

    private static partial class Native
    {
        private const int OpenReadWrite = 2;
        private const int NoControllingTerminal = 0x100;
        private const int CloseOnExec = 0x80000;
        private const nuint SetWindowSize = 0x5414;

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowSize
        {
            public ushort Rows;
            public ushort Columns;
            public ushort XPixels;
            public ushort YPixels;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Each handle is disposed on every failure path and transfers to the caller through the result on success.")]
        public static Result<(SafeFileHandle Controller, SafeFileHandle Subsidiary, string Path), string> OpenTerminal(short columns, short rows)
        {
            int controller = posix_openpt(OpenReadWrite | NoControllingTerminal | CloseOnExec);
            if (controller < 0)
            {
                return Failure("posix_openpt");
            }

            SafeFileHandle controllerHandle = new(controller, ownsHandle: true);
            if (grantpt(controller) != 0 || unlockpt(controller) != 0)
            {
                controllerHandle.Dispose();
                return Failure("grantpt/unlockpt");
            }

            WindowSize size = new() { Rows = (ushort)rows, Columns = (ushort)columns };
            if (ioctl(controller, SetWindowSize, ref size) != 0)
            {
                controllerHandle.Dispose();
                return Failure("TIOCSWINSZ");
            }

            nint name = ptsname(controller);
            string? path = name == 0 ? null : Marshal.PtrToStringUTF8(name);
            if (string.IsNullOrEmpty(path))
            {
                controllerHandle.Dispose();
                return Failure("ptsname");
            }

            int subsidiary = open(path, OpenReadWrite | NoControllingTerminal | CloseOnExec);
            if (subsidiary < 0)
            {
                controllerHandle.Dispose();
                return Failure("open");
            }

            return Result<(SafeFileHandle, SafeFileHandle, string), string>.Success((controllerHandle, new SafeFileHandle(subsidiary, ownsHandle: true), path));
        }

        private static Result<(SafeFileHandle, SafeFileHandle, string), string> Failure(string call) =>
            Result<(SafeFileHandle, SafeFileHandle, string), string>.Failure(
                "could not open a pseudo-terminal (" + call + " failed with errno " + Marshal.GetLastPInvokeError() + ")");

        [LibraryImport("libc", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static partial int posix_openpt(int flags);

        [LibraryImport("libc", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static partial int grantpt(int descriptor);

        [LibraryImport("libc", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static partial int unlockpt(int descriptor);

        // ptsname is not thread-safe (MT-Unsafe): https://man7.org/linux/man-pages/man3/ptsname.3.html
        [LibraryImport("libc", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static partial nint ptsname(int descriptor);

        // ioctl is variadic in C, and this fixed signature holds only where variadic arguments pass like fixed ones
        // (Linux x64 and arm64, not Apple arm64): https://developer.apple.com/documentation/xcode/writing-arm64-code-for-apple-platforms
        [LibraryImport("libc", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static partial int ioctl(int descriptor, nuint request, ref WindowSize size);

        [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
        private static partial int open(string path, int flags);
    }
}
