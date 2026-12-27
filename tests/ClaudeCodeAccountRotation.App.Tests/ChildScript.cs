using System.Threading.Channels;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests;

internal abstract class ChildScript<TChild>
    where TChild : ScriptedChild
{
    private readonly Lock _childrenGate = new();
    private readonly List<TChild> _children = [];

    public IReadOnlyList<TChild> Children
    {
        get
        {
            lock (_childrenGate)
            {
                return [.. _children];
            }
        }
    }

    public TChild Last => Children[^1];

    public string? StartError { get; set; }

    public bool PrintsUrl { get; set; } = true;

    public Result<ILoginChild, string> Start(IReadOnlyList<string> arguments, string configDirectory)
    {
        if (StartError is string error)
        {
            return Result<ILoginChild, string>.Failure(error);
        }

        TChild child = CreateChild(arguments, configDirectory);
        lock (_childrenGate)
        {
            _children.Add(child);
        }

        return Result<ILoginChild, string>.Success(child);
    }

    protected abstract TChild CreateChild(IReadOnlyList<string> arguments, string configDirectory);
}

internal abstract class ScriptedChild(IReadOnlyList<string> arguments, string configDirectory) : ILoginChild
{
    protected const char Escape = (char)0x1b;

    private readonly Channel<string> _chunks = Channel.CreateUnbounded<string>();

    public IReadOnlyList<string> Arguments { get; } = [.. arguments];

    public string ConfigDirectory { get; } = configDirectory;

    public List<string> CodesWritten { get; } = [];

    public bool Killed { get; private set; }

    public void Emit(string chunk) => _chunks.Writer.TryWrite(chunk);

    public void Exit() => _chunks.Writer.TryComplete();

    public Task<string?> ReadAsync(CancellationToken cancellationToken) => _chunks.Reader.ReadOrEndAsync(cancellationToken);

    public Task WriteCodeAsync(string code, CancellationToken cancellationToken)
    {
        CodesWritten.Add(code);
        return AnswerAsync(code);
    }

    public void Kill()
    {
        Killed = true;
        Exit();
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected abstract Task AnswerAsync(string code);

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            Kill();
        }
    }
}
