using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Tests;

internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly ConcurrentQueue<string> _warnings = new();
    private readonly ConcurrentQueue<string> _errors = new();
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

    public IReadOnlyCollection<string> Lines => _lines;

    public IReadOnlyCollection<string> Warnings => _warnings;

    public IReadOnlyCollection<string> Errors => _errors;

    public IReadOnlyCollection<(LogLevel Level, string Message)> Entries => _entries;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        string line = formatter(state, exception);
        _lines.Enqueue(line);
        _entries.Enqueue((logLevel, line));
        if (logLevel == LogLevel.Warning)
        {
            _warnings.Enqueue(line);
        }
        else if (logLevel >= LogLevel.Error)
        {
            _errors.Enqueue(line);
        }
    }
}
