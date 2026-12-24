using System.Diagnostics;
using System.Threading.Channels;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal interface ILoginChild : IDisposable
{
    Task<string?> ReadAsync(CancellationToken cancellationToken);

    Task WriteCodeAsync(string code, CancellationToken cancellationToken);

    void Kill();
}

internal delegate Result<ILoginChild, string> LoginChildFactory(IReadOnlyList<string> arguments, string configDirectory);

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

internal static class LoginChildExtensions
{
    private const int MaximumCodeLength = 256;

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
