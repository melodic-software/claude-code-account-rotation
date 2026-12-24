using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Tests;

internal sealed class RecordingLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

    public IReadOnlyCollection<string> Lines => [.. _entries.Select(static entry => entry.Message)];

    public IReadOnlyCollection<string> Warnings => [.. _entries.Where(static entry => entry.Level == LogLevel.Warning).Select(static entry => entry.Message)];

    public IReadOnlyCollection<string> Errors => [.. _entries.Where(static entry => entry.Level >= LogLevel.Error).Select(static entry => entry.Message)];

    public IReadOnlyCollection<(LogLevel Level, string Message)> Entries => _entries;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        _entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
