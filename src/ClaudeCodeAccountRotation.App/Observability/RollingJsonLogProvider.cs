using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed record LogRetentionStats(
    string LogDirectory,
    int FileCount,
    long TotalBytes,
    long MaxFileBytes,
    int MaxFiles,
    long MaxTotalBytes,
    string? OtlpEndpoint,
    string? OtlpEndpointSource = null);

internal sealed partial class RollingJsonLogProvider : ILoggerProvider
{
    private const UnixFileMode OwnerDirMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode OwnerFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const int DefaultRecentLimit = 100;
    private const int MaxRecentLimit = 500;
    private const long MaxReadScanBytes = 2 * 1024 * 1024;

    private readonly Lock _writeLock = new();
    private readonly string _logDirectory;
    private readonly string _filePrefix;
    private readonly long _maxFileBytes;
    private readonly int _maxFiles;
    private readonly string? _otlpEndpoint;
    private readonly string? _otlpEndpointSource;
    private readonly TimeProvider _clock;
    private OtlpJsonExporter? _otlpExporter;
    private bool _dirModeTightened;
    private bool _disposed;

    public RollingJsonLogProvider(
        string appDataDirectory,
        ObservabilityOptions? options = null,
        TimeProvider? clock = null,
        string filePrefix = "leader",
        Func<string, string?>? environment = null,
        OtlpJsonExporter? otlpExporter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        ObservabilityOptions effective = options ?? ObservabilityOptions.Default;
        _logDirectory = Path.Combine(Path.GetFullPath(appDataDirectory), "logs");
        _filePrefix = string.IsNullOrWhiteSpace(filePrefix) ? "leader" : filePrefix.Trim().ToLowerInvariant();
        _maxFileBytes = Math.Clamp(effective.LogMaxFileBytes, 1024, ObservabilityOptions.MaxLogMaxFileBytes);
        _maxFiles = Math.Clamp(effective.LogMaxFiles, ObservabilityOptions.MinLogMaxFiles, ObservabilityOptions.MaxLogMaxFiles);
        (Uri? resolvedEndpoint, string? resolvedSource) = OtlpJsonExporter.ResolveEndpointWithSource(
            effective,
            environment ?? Environment.GetEnvironmentVariable);
        _otlpEndpoint = resolvedEndpoint?.ToString();
        _otlpEndpointSource = resolvedSource;
        _clock = clock ?? TimeProvider.System;
        _otlpExporter = otlpExporter;
    }

    public string LogDirectory => _logDirectory;

    public void AttachOtlpExporter(OtlpJsonExporter exporter)
    {
        ArgumentNullException.ThrowIfNull(exporter);
        Volatile.Write(ref _otlpExporter, exporter);
    }

    public IReadOnlyList<JsonObject> ReadRecentEntries(
        int limit = DefaultRecentLimit,
        string? level = null,
        string? traceId = null,
        string? category = null,
        string? minLevel = null)
    {
        int boundedLimit = Math.Clamp(limit, 1, MaxRecentLimit);
        string? normalizedLevel = NormalizeFilterLevel(level);
        int? minLevelRank = TryParseLevelRank(minLevel);
        LogReadFilter filter = new(
            normalizedLevel,
            minLevelRank,
            string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim(),
            string.IsNullOrWhiteSpace(category) ? null : category.Trim());

        string[] filePaths;
        lock (_writeLock)
        {
            FileInfo[] files = EnumerateLogFiles();
            if (files.Length == 0)
            {
                return [];
            }

            Array.Sort(files, CompareNewestFirst);
            filePaths = [.. files.Select(static file => file.FullName)];
        }

        List<JsonObject> matches = new(boundedLimit);
        long remainingBudget = MaxReadScanBytes;
        foreach (string filePath in filePaths)
        {
            if (matches.Count >= boundedLimit || remainingBudget <= 0)
            {
                break;
            }

            remainingBudget -= CollectMatchingLines(
                filePath,
                boundedLimit,
                remainingBudget,
                filter,
                matches);
        }

        return matches;
    }

    public static bool TryNormalizeFilterLevel(string? level, out string? canonical)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            canonical = null;
            return true;
        }

        canonical = level.Trim().ToLowerInvariant() switch
        {
            "trace" => "trace",
            "debug" => "debug",
            "info" or "information" => "info",
            "warn" or "warning" => "warning",
            "error" => "error",
            "critical" or "fatal" => "critical",
            _ => null,
        };
        return canonical is not null;
    }

    public ILogger CreateLogger(string categoryName) =>
        new RollingJsonLogger(this, categoryName);

    public LogRetentionStats GetRetentionStats()
    {
        lock (_writeLock)
        {
            long maxTotal = _maxFileBytes * _maxFiles;
            if (!Directory.Exists(_logDirectory))
            {
                return new LogRetentionStats(_logDirectory, 0, 0, _maxFileBytes, _maxFiles, maxTotal, _otlpEndpoint, _otlpEndpointSource);
            }

            FileInfo[] files = EnumerateLogFiles();
            long totalBytes = files.Sum(static file => file.Length);
            return new LogRetentionStats(_logDirectory, files.Length, totalBytes, _maxFileBytes, _maxFiles, maxTotal, _otlpEndpoint, _otlpEndpointSource);
        }
    }

    internal void WriteEntry(LogLevel level, string category, EventId eventId, string message, Exception? exception)
    {
        if (level == LogLevel.None)
        {
            return;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        Activity? current = Activity.Current;
        string? traceId = current is not null && current.TraceId != default ? current.TraceId.ToString() : null;
        string? spanId = current is not null && current.SpanId != default ? current.SpanId.ToString() : null;
        string redactedMessage = RedactSecrets(message);

        JsonObject record = new()
        {
            ["ts"] = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["level"] = LevelName(level),
            ["category"] = category,
            ["message"] = redactedMessage,
        };
        if (traceId is not null)
        {
            record["traceId"] = traceId;
        }

        if (spanId is not null)
        {
            record["spanId"] = spanId;
        }

        if (eventId.Id != 0)
        {
            record["eventId"] = eventId.Id;
        }

        if (exception is not null)
        {
            record["exception"] = exception.GetType().FullName;
            record["exceptionMessage"] = RedactSecrets(exception.Message);
        }

        byte[] lineBytes = Encoding.UTF8.GetBytes(record.ToJsonString() + "\n");

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureLogDirectoryLocked();
                string targetPath = ResolveTargetPath(now, lineBytes.Length);
                using FileStream stream = OpenAppendStream(targetPath);
                stream.Write(lineBytes, 0, lineBytes.Length);
                stream.Flush();
                PruneExcessFiles();
            }
            catch (Exception writeException) when (writeException is IOException or UnauthorizedAccessException)
            {
                _ = writeException;
            }
        }

        ForwardToOtlp(new OtlpLogForwarding(level, category, eventId, redactedMessage, exception, now), traceId, spanId);
    }

    private void ForwardToOtlp(OtlpLogForwarding entry, string? traceId, string? spanId)
    {
        OtlpJsonExporter? exporter = Volatile.Read(ref _otlpExporter);
        if (exporter is null || !exporter.IsEnabled || IsOtlpExporterCategory(entry.Category))
        {
            return;
        }

        List<KeyValuePair<string, object?>>? attributes = null;
        if (entry.EventId.Id != 0 || entry.Exception is not null)
        {
            attributes = [];
            if (entry.EventId.Id != 0)
            {
                attributes.Add(new("log.event_id", entry.EventId.Id));
            }

            if (entry.Exception is not null)
            {
                attributes.Add(new("exception.type", entry.Exception.GetType().FullName));
                attributes.Add(new("exception.message", RedactSecrets(entry.Exception.Message)));
            }
        }

        exporter.EnqueueLog(entry.Level, entry.Category, entry.Message, entry.Timestamp, traceId, spanId, attributes);
    }

    private static bool IsOtlpExporterCategory(string category) =>
        string.Equals(category, nameof(OtlpJsonExporter), StringComparison.OrdinalIgnoreCase)
        || category.EndsWith("." + nameof(OtlpJsonExporter), StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeFilterLevel(string? level)
    {
        if (string.IsNullOrWhiteSpace(level))
        {
            return null;
        }

        return TryNormalizeFilterLevel(level, out string? canonical)
            ? canonical
            : level.Trim().ToLowerInvariant();
    }

    private static int? TryParseLevelRank(string? level) =>
        TryNormalizeFilterLevel(level, out string? canonical)
            ? canonical switch
            {
                "trace" => (int)LogLevel.Trace,
                "debug" => (int)LogLevel.Debug,
                "info" => (int)LogLevel.Information,
                "warning" => (int)LogLevel.Warning,
                "error" => (int)LogLevel.Error,
                "critical" => (int)LogLevel.Critical,
                _ => null,
            }
            : null;

    private static int CompareNewestFirst(FileInfo left, FileInfo right)
    {
        int byTime = right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc);
        return byTime != 0 ? byTime : StringComparer.Ordinal.Compare(left.Name, right.Name);
    }

    private static long CollectMatchingLines(
        string path,
        int limit,
        long maxBytesToScan,
        LogReadFilter filter,
        List<JsonObject> matches)
    {
        List<string> lines;
        long bytesScanned;
        try
        {
            lines = ReadTailLinesShared(path, maxBytesToScan, out bytesScanned);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        for (int index = lines.Count - 1; index >= 0 && matches.Count < limit; index--)
        {
            JsonObject? parsed = TryParseEntry(lines[index]);
            if (parsed is not null && MatchesFilters(parsed, filter))
            {
                matches.Add(parsed);
            }
        }

        return bytesScanned;
    }

    private static List<string> ReadTailLinesShared(string path, long maxBytesToScan, out long bytesScanned)
    {
        List<string> lines = [];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        if (length <= 0 || maxBytesToScan <= 0)
        {
            bytesScanned = 0;
            return lines;
        }

        bool truncated = length > maxBytesToScan;
        if (truncated)
        {
            _ = stream.Seek(length - maxBytesToScan, SeekOrigin.Begin);
            bytesScanned = maxBytesToScan;
        }
        else
        {
            bytesScanned = length;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        if (truncated)
        {
            _ = reader.ReadLine();
        }

        while (reader.ReadLine() is string line)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    private static JsonObject? TryParseEntry(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool MatchesFilters(JsonObject entry, LogReadFilter filter)
    {
        if (filter.ExactLevel is not null
            && !string.Equals(ReadStringProperty(entry, "level"), filter.ExactLevel, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (filter.MinLevelRank is int minRank)
        {
            int? entryRank = TryParseLevelRank(ReadStringProperty(entry, "level"));
            if (entryRank is null || entryRank.Value < minRank)
            {
                return false;
            }
        }

        if (filter.TraceId is not null
            && !string.Equals(ReadStringProperty(entry, "traceId"), filter.TraceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (filter.Category is not null)
        {
            string? entryCategory = ReadStringProperty(entry, "category");
            if (entryCategory is null || !entryCategory.Contains(filter.Category, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct LogReadFilter(
        string? ExactLevel,
        int? MinLevelRank,
        string? TraceId,
        string? Category);

    private static string? ReadStringProperty(JsonObject entry, string key) =>
        entry[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private readonly record struct OtlpLogForwarding(
        LogLevel Level,
        string Category,
        EventId EventId,
        string Message,
        Exception? Exception,
        DateTimeOffset Timestamp);

    internal static string RedactSecrets(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string scrubbed = BearerTokenPattern().Replace(text, "Bearer [REDACTED]");
        scrubbed = AnthropicKeyPattern().Replace(scrubbed, "[REDACTED_KEY]");
        scrubbed = GitHubTokenPattern().Replace(scrubbed, "[REDACTED_GH_TOKEN]");
        scrubbed = JsonTokenFieldPattern().Replace(scrubbed, "\"$1\":\"[REDACTED]\"");
        return scrubbed;
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            _disposed = true;
        }
    }

    private string ResolveTargetPath(DateTimeOffset now, int incomingBytes)
    {
        string dateStamp = now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string basePath = Path.Combine(_logDirectory, $"{_filePrefix}-{dateStamp}.jsonl");

        if (!File.Exists(basePath))
        {
            return basePath;
        }

        long currentLength = new FileInfo(basePath).Length;
        if (currentLength + incomingBytes <= _maxFileBytes)
        {
            return basePath;
        }

        if (_maxFiles <= 1)
        {
            _ = TryDelete(basePath);
            return basePath;
        }

        for (int index = _maxFiles - 1; index >= 1; index--)
        {
            string source = index == 1
                ? basePath
                : Path.Combine(_logDirectory, $"{_filePrefix}-{dateStamp}.{index - 1}.jsonl");
            string destination = Path.Combine(_logDirectory, $"{_filePrefix}-{dateStamp}.{index}.jsonl");
            if (!File.Exists(source))
            {
                continue;
            }

            TryMove(source, destination);
        }

        return basePath;
    }

    private void EnsureLogDirectoryLocked()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(_logDirectory);
            return;
        }

        if (!Directory.Exists(_logDirectory))
        {
            Directory.CreateDirectory(_logDirectory, OwnerDirMode);
            _dirModeTightened = true;
            return;
        }

        if (!_dirModeTightened)
        {
            File.SetUnixFileMode(_logDirectory, OwnerDirMode);
            _dirModeTightened = true;
        }
    }

    private static FileStream OpenAppendStream(string path) =>
        OperatingSystem.IsWindows()
            ? new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)
            : new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Append,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite | FileShare.Delete,
                UnixCreateMode = OwnerFileMode,
            });

    private void PruneExcessFiles()
    {
        FileInfo[] files = EnumerateLogFiles();
        if (files.Length <= _maxFiles)
        {
            long total = files.Sum(static file => file.Length);
            long cap = _maxFileBytes * _maxFiles;
            if (total <= cap)
            {
                return;
            }
        }

        Array.Sort(files, static (left, right) =>
        {
            int byTime = left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc);
            return byTime != 0 ? byTime : StringComparer.Ordinal.Compare(left.Name, right.Name);
        });

        int remaining = files.Length;
        long remainingBytes = files.Sum(static file => file.Length);
        long maxTotalBytes = _maxFileBytes * _maxFiles;

        for (int index = 0; index < files.Length - 1; index++)
        {
            if (remaining <= _maxFiles && remainingBytes <= maxTotalBytes)
            {
                break;
            }

            long length = files[index].Length;
            if (TryDelete(files[index].FullName))
            {
                remaining--;
                remainingBytes -= length;
            }
        }
    }

    private FileInfo[] EnumerateLogFiles()
    {
        if (!Directory.Exists(_logDirectory))
        {
            return [];
        }

        return
        [
            .. Directory.EnumerateFiles(_logDirectory, $"{_filePrefix}-*.jsonl", SearchOption.TopDirectoryOnly)
                .Select(static path => new FileInfo(path))
                .Where(static info => info.Exists),
        ];
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryMove(string source, string destination)
    {
        try
        {
            File.Move(source, destination, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "trace",
        LogLevel.Debug => "debug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warning",
        LogLevel.Error => "error",
        LogLevel.Critical => "critical",
        _ => "info",
    };

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenPattern();

    [GeneratedRegex(@"\bsk-ant-[A-Za-z0-9_-]{8,}\b", RegexOptions.IgnoreCase)]
    private static partial Regex AnthropicKeyPattern();

    [GeneratedRegex(@"\b(?:(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{8,}|github_pat_[A-Za-z0-9_]{8,})\b")]
    private static partial Regex GitHubTokenPattern();

    [GeneratedRegex("\"(access_token|refresh_token|accessToken|refreshToken)\"\\s*:\\s*\"[^\"]*\"", RegexOptions.IgnoreCase)]
    private static partial Regex JsonTokenFieldPattern();

    private sealed class RollingJsonLogger(RollingJsonLogProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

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

            owner.WriteEntry(logLevel, category, eventId, formatter(state, exception), exception);
        }
    }
}
