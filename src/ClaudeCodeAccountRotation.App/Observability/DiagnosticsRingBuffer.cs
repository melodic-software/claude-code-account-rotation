using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed record DiagnosticEntry(
    DateTimeOffset Timestamp,
    string Level,
    string Category,
    string Message,
    string? Refusal = null,
    int? StatusCode = null,
    string? Detail = null)
{
    public string? TraceId { get; init; }

    public string? SpanId { get; init; }
}

internal sealed class DiagnosticsRingBuffer
{
    private readonly Lock _mutex = new();
    private readonly DiagnosticEntry[] _buffer;
    private readonly TimeProvider _clock;
    private int _head;
    private int _count;
    private long _totalRecorded;

    public DiagnosticsRingBuffer(ObservabilityOptions? options = null, TimeProvider? clock = null)
    {
        ObservabilityOptions effective = options ?? ObservabilityOptions.Default;
        int capacity = Math.Clamp(
            effective.DiagnosticsRingCapacity,
            ObservabilityOptions.MinDiagnosticsRingCapacity,
            ObservabilityOptions.MaxDiagnosticsRingCapacity);
        _buffer = new DiagnosticEntry[capacity];
        _clock = clock ?? TimeProvider.System;
    }

    public int Capacity => _buffer.Length;

    public long TotalRecorded
    {
        get
        {
            lock (_mutex)
            {
                return _totalRecorded;
            }
        }
    }

    public void Record(DiagnosticEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Activity? current = Activity.Current;
        string? traceId = entry.TraceId ?? (current is not null && current.TraceId != default ? current.TraceId.ToString() : null);
        string? spanId = entry.SpanId ?? (current is not null && current.SpanId != default ? current.SpanId.ToString() : null);
        DiagnosticEntry scrubbed = entry with
        {
            Message = RollingJsonLogProvider.RedactSecrets(entry.Message),
            Detail = entry.Detail is null ? null : RollingJsonLogProvider.RedactSecrets(entry.Detail),
            TraceId = traceId,
            SpanId = spanId,
        };
        lock (_mutex)
        {
            _buffer[_head] = scrubbed;
            _head = (_head + 1) % _buffer.Length;
            if (_count < _buffer.Length)
            {
                _count++;
            }

            _totalRecorded++;
        }
    }

    public void RecordLog(LogLevel level, string category, string message, Exception? exception = null)
    {
        if (level < LogLevel.Warning || level == LogLevel.None)
        {
            return;
        }

        string shortCategory = ShortCategory(category);
        if (string.Equals(shortCategory, "ClaudeCliProcessAuthStatus", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string levelText = level >= LogLevel.Error ? "error" : "warning";
        string? detail = exception is null ? null : exception.GetType().Name + ": " + exception.Message;
        Record(new DiagnosticEntry(_clock.GetUtcNow(), levelText, shortCategory, message, Detail: detail));
    }

    public void RecordRefusal(string category, string refusalCode, string message, int statusCode = StatusCodes.Status409Conflict) =>
        Record(new DiagnosticEntry(
            _clock.GetUtcNow(),
            "warning",
            ShortCategory(category),
            message,
            Refusal: refusalCode,
            StatusCode: statusCode));

    public IReadOnlyList<DiagnosticEntry> Snapshot(int? limit = null)
    {
        lock (_mutex)
        {
            int take = limit is int requested && requested > 0 ? Math.Min(requested, _count) : _count;
            var result = new DiagnosticEntry[take];
            for (int index = 0; index < take; index++)
            {
                int slot = (_head - 1 - index + _buffer.Length) % _buffer.Length;
                result[index] = _buffer[slot];
            }

            return result;
        }
    }

    public int CountRecentErrors(TimeSpan window)
    {
        DateTimeOffset cutoff = _clock.GetUtcNow() - window;
        lock (_mutex)
        {
            int errors = 0;
            for (int index = 0; index < _count; index++)
            {
                int slot = (_head - 1 - index + _buffer.Length) % _buffer.Length;
                DiagnosticEntry entry = _buffer[slot];
                if (entry.Timestamp < cutoff)
                {
                    break;
                }

                if (string.Equals(entry.Level, "error", StringComparison.OrdinalIgnoreCase))
                {
                    errors++;
                }
            }

            return errors;
        }
    }

    private static string ShortCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return "app";
        }

        int dot = category.LastIndexOf('.');
        return dot >= 0 && dot + 1 < category.Length ? category[(dot + 1)..] : category;
    }
}

internal sealed class DiagnosticsRingLoggerProvider(DiagnosticsRingBuffer buffer) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new RingLogger(buffer, categoryName);

    public void Dispose()
    {
    }

    private sealed class RingLogger(DiagnosticsRingBuffer buffer, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Warning and < LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            buffer.RecordLog(logLevel, category, formatter(state, exception), exception);
        }
    }
}

internal sealed class DiagnosticsHealthCheck(
    DiagnosticsRingBuffer ringBuffer,
    RollingJsonLogProvider? logProvider = null) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        int recentErrors = ringBuffer.CountRecentErrors(TimeSpan.FromMinutes(15));
        Dictionary<string, object> data = new(StringComparer.Ordinal)
        {
            ["ringBufferCount"] = ringBuffer.Snapshot().Count,
            ["ringBufferCapacity"] = ringBuffer.Capacity,
            ["recentErrors15m"] = recentErrors,
        };
        if (logProvider is not null)
        {
            LogRetentionStats stats = logProvider.GetRetentionStats();
            data["logFiles"] = stats.FileCount;
            data["logTotalBytes"] = stats.TotalBytes;
            data["logMaxTotalBytes"] = stats.MaxTotalBytes;
        }

        return Task.FromResult(HealthCheckResult.Healthy("Diagnostics active", data));
    }

    public static Task WriteHealthResponseAsync(HttpContext context, HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(report);

        bool wantsJson = string.Equals(context.Request.Query["format"], "json", StringComparison.OrdinalIgnoreCase)
            || context.Request.Headers.Accept.Any(static header =>
                header is not null && header.Contains("application/json", StringComparison.OrdinalIgnoreCase));

        if (!wantsJson)
        {
            context.Response.ContentType = "text/plain";
            return context.Response.WriteAsync(report.Status.ToString(), context.RequestAborted);
        }

        JsonObject checks = [];
        foreach ((string name, HealthReportEntry entry) in report.Entries)
        {
            JsonObject dataObj = [];
            foreach ((string key, object value) in entry.Data)
            {
                dataObj[key] = JsonSerializer.SerializeToNode(value);
            }

            checks[name] = new JsonObject
            {
                ["status"] = entry.Status.ToString(),
                ["description"] = entry.Description,
                ["data"] = dataObj,
            };
        }

        JsonObject body = new()
        {
            ["status"] = report.Status.ToString(),
            ["totalDurationMs"] = Math.Round(report.TotalDuration.TotalMilliseconds, 2),
            ["checks"] = checks,
        };
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(body.ToJsonString(), context.RequestAborted);
    }
}
