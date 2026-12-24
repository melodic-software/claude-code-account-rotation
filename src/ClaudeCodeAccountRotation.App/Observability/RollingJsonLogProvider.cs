using System.Globalization;
using System.Text;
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

    private readonly Lock _writeLock = new();
    private readonly string _logDirectory;
    private readonly string _filePrefix;
    private readonly long _maxFileBytes;
    private readonly int _maxFiles;
    private readonly string? _otlpEndpoint;
    private readonly string? _otlpEndpointSource;
    private readonly TimeProvider _clock;
    private bool _dirModeTightened;
    private bool _disposed;

    public RollingJsonLogProvider(
        string appDataDirectory,
        ObservabilityOptions? options = null,
        TimeProvider? clock = null,
        string filePrefix = "leader",
        Func<string, string?>? environment = null)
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
    }

    public string LogDirectory => _logDirectory;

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
        JsonObject record = new()
        {
            ["ts"] = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["level"] = LevelName(level),
            ["category"] = category,
            ["message"] = RedactSecrets(message),
        };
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
    }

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
