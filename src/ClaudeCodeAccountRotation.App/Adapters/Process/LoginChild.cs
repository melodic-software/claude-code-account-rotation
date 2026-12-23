using System.Diagnostics;
using System.Threading.Channels;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

/// <summary>
/// The running <c>claude auth login</c> process, seen only as "text comes out,
/// a code goes in, it can be killed". The login runner talks to this and never
/// to <see cref="System.Diagnostics.Process"/>, so its own behavior is tested
/// against a scripted child rather than a real CLI.
/// </summary>
internal interface ILoginChild : IDisposable
{
    /// <summary>The next piece of the child's output, or null once it has ended and exited.</summary>
    Task<string?> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Types the one-time code into the child, then Enter, in whatever form its input reads as one submitted line.</summary>
    Task WriteCodeAsync(string code, CancellationToken cancellationToken);

    void Kill();
}

/// <summary>Starts a login child with the given argument list under the given config directory.</summary>
internal delegate Result<ILoginChild, string> LoginChildFactory(IReadOnlyList<string> arguments, string configDirectory);

/// <summary>
/// A real <c>claude auth login</c> process with all three streams piped, so the
/// sign-in URL can be read and the one-time code written without a terminal.
/// <para>
/// Standard output and standard error are merged into one channel and drained
/// continuously. A redirected pipe nobody reads fills and blocks the child,
/// which the operator would see as a hang right after pasting the code.
/// </para>
/// </summary>
internal sealed class ProcessLoginChild : ILoginChild
{
    private const int BufferSize = 1024;

    private readonly System.Diagnostics.Process _process;
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

    private ProcessLoginChild(System.Diagnostics.Process process)
    {
        _process = process;
        _ = DrainAsync();
    }

    /// <summary>The factory the app runs with: a real child, or the reason none could be started.</summary>
    public static LoginChildFactory Factory(ClaudeExecutable executable)
    {
        ArgumentNullException.ThrowIfNull(executable);
        return (arguments, configDirectory) =>
        {
            ProcessStartInfo startInfo = executable.StartInfo(arguments, configDirectory);
            startInfo.RedirectStandardInput = true;
            System.Diagnostics.Process process = new() { StartInfo = startInfo };
            try
            {
                process.Start();
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                process.Dispose();
                return Result<ILoginChild, string>.Failure("could not start " + executable.FileName + ": " + exception.Message);
            }

            return Result<ILoginChild, string>.Success(new ProcessLoginChild(process));
        };
    }

    public Task<string?> ReadAsync(CancellationToken cancellationToken) => _output.Reader.ReadOrEndAsync(cancellationToken);

    public async Task WriteCodeAsync(string code, CancellationToken cancellationToken)
    {
        await _process.StandardInput.WriteAsync((code + "\n").AsMemory(), cancellationToken);
        await _process.StandardInput.FlushAsync(cancellationToken);
    }

    public void Kill() => ChildProcess.TryKill(_process);

    public void Dispose()
    {
        ChildProcess.TryKill(_process);
        _process.Dispose();
    }

    private async Task DrainAsync()
    {
        try
        {
            await Task.WhenAll(PipeAsync(_process.StandardOutput), PipeAsync(_process.StandardError));
            await _process.WaitForExitAsync();
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            _ = exception;
        }
        finally
        {
            _output.Writer.TryComplete();
        }
    }

    private async Task PipeAsync(StreamReader stream)
    {
        char[] buffer = new char[BufferSize];
        while (true)
        {
            int read = await stream.ReadAsync(buffer);
            if (read <= 0)
            {
                return;
            }

            _output.Writer.TryWrite(new string(buffer, 0, read));
        }
    }
}

/// <summary>What every login child and every runner of one shares.</summary>
internal static class LoginChildExtensions
{
    private const int MaximumCodeLength = 256;

    /// <summary>The next piece of output, or null once the channel is closed and drained.</summary>
    public static async Task<string?> ReadOrEndAsync(this ChannelReader<string> output, CancellationToken cancellationToken)
    {
        try
        {
            return await output.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The pasted code, trimmed, or why it is not typed into the child.
    /// <paramref name="noun"/> is what the refusal calls it.
    /// </summary>
    public static Result<string, string> ParseCode(string? code, string noun)
    {
        string trimmed = (code ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return Result<string, string>.Failure("paste the code from the browser first");
        }

        if (trimmed.Length > MaximumCodeLength)
        {
            return Result<string, string>.Failure("that is longer than any " + noun + "; paste just the code");
        }

        return trimmed.Any(char.IsControl)
            ? Result<string, string>.Failure("a " + noun + " holds no line breaks or control characters")
            : Result<string, string>.Success(trimmed);
    }

    /// <summary>
    /// Waits on the CLI's answer, bounded by <paramref name="budget"/> on the
    /// injected clock and by the caller's own cancellation. A budget that runs
    /// out is not a failure: the caller reads the session's state afterwards.
    /// </summary>
    public static async Task WaitForReplyAsync(this Task signal, TimeSpan budget, TimeProvider clock, CancellationToken cancellationToken)
    {
        using CancellationTokenSource bound = new(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, bound.Token);
        try
        {
            await signal.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }
    }
}

/// <summary>Killing a child process the tool started, whatever state it is in.</summary>
internal static class ChildProcess
{
    public static void TryKill(System.Diagnostics.Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _ = exception;
        }
    }

    /// <summary>
    /// Observes the fault of a task nothing awaits any more, such as a pipe read
    /// that faults once its process is killed or disposed.
    /// </summary>
    public static void ObserveLaterFault(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
