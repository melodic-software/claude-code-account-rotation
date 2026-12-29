using System.Text.Json;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed partial class RateLimitsTeeFileReader
{
    private readonly ILogger _logger;

    public RateLimitsTeeFileReader(string teeFilePath, string? alternative = null, ILogger? logger = null)
        : this(
            usageStateDirectory: null,
            liveConfigDirectory: null,
            alternative is null ? [teeFilePath] : [teeFilePath, alternative],
            logger)
    {
    }

    public RateLimitsTeeFileReader(
        string? usageStateDirectory,
        string? liveConfigDirectory,
        IReadOnlyList<string> legacyPaths,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(legacyPaths);
        UsageStateDirectory = string.IsNullOrWhiteSpace(usageStateDirectory)
            ? null
            : Path.GetFullPath(usageStateDirectory);
        LiveConfigDirectory = string.IsNullOrWhiteSpace(liveConfigDirectory)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(liveConfigDirectory));
        Paths = [.. legacyPaths.Where(static path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath)];
        _logger = logger ?? NullLogger.Instance;
    }

    public string? UsageStateDirectory { get; }

    public string? LiveConfigDirectory { get; }

    public IReadOnlyList<string> Paths { get; }

    public string? InstancesDirectory => UsageStateDirectory is null
        ? null
        : Path.Combine(UsageStateDirectory, UsageStateDirectoryResolver.InstancesDirectoryName);

    public async Task<StatuslineSnapshot?> ReadAsync(CancellationToken cancellationToken)
    {
        StatuslineSnapshot? latest = null;
        foreach (string path in CandidateVersionedPaths())
        {
            if (await ReadFileAsync(path, requireVersionedSchema: true, cancellationToken) is StatuslineSnapshot snapshot
                && (latest is null || snapshot.CapturedAt > latest.CapturedAt))
            {
                latest = snapshot;
            }
        }

        foreach (string path in Paths)
        {
            if (File.Exists(path)
                && await ReadFileAsync(path, requireVersionedSchema: false, cancellationToken) is StatuslineSnapshot snapshot
                && (latest is null || snapshot.CapturedAt > latest.CapturedAt))
            {
                latest = snapshot;
            }
        }

        return latest;
    }

    private List<string> CandidateVersionedPaths()
    {
        if (InstancesDirectory is not string instancesDir || !Directory.Exists(instancesDir))
        {
            return [];
        }

        try
        {
            List<string> candidates = [];
            foreach (string instanceDirectory in Directory.EnumerateDirectories(instancesDir))
            {
                string filePath = Path.Combine(instanceDirectory, UsageStateDirectoryResolver.UsageFileName);
                if (File.Exists(filePath))
                {
                    candidates.Add(filePath);
                }
            }

            return candidates;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task<StatuslineSnapshot?> ReadFileAsync(string path, bool requireVersionedSchema, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            return Snapshot(document.RootElement, path, requireVersionedSchema);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private StatuslineSnapshot? Snapshot(JsonElement root, string path, bool requireVersionedSchema)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!ValidateSchemaAndConfigDirectory(root, path, requireVersionedSchema))
        {
            return null;
        }

        if (JsonInstant.Read(root, "captured_at") is not DateTimeOffset capturedAt
            || !root.TryGetProperty("rate_limits", out JsonElement windows)
            || windows.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        (double? fiveHourPercent, DateTimeOffset? fiveHourResetsAt) = Window(windows, "five_hour");
        (double? sevenDayPercent, DateTimeOffset? sevenDayResetsAt) = Window(windows, "seven_day");
        return new StatuslineSnapshot(
            capturedAt,
            Text(root, "session_id"),
            AccountEmailOf(root),
            fiveHourPercent,
            fiveHourResetsAt,
            sevenDayPercent,
            sevenDayResetsAt);
    }

    private bool ValidateSchemaAndConfigDirectory(JsonElement root, string path, bool requireVersionedSchema)
    {
        bool hasSchemaVersion = root.TryGetProperty("schema_version", out JsonElement versionElement);
        if (hasSchemaVersion)
        {
            if (versionElement.ValueKind != JsonValueKind.Number
                || !versionElement.TryGetInt32(out int version)
                || version != UsageStateDirectoryResolver.CurrentSchemaVersion)
            {
                LogUnknownSchemaVersion(_logger, versionElement.ToString(), path);
                return false;
            }
        }
        else if (requireVersionedSchema)
        {
            LogUnknownSchemaVersion(_logger, "missing", path);
            return false;
        }

        string? configDirectory = Text(root, "config_directory");
        if (requireVersionedSchema)
        {
            if (string.IsNullOrWhiteSpace(configDirectory) || LiveConfigDirectory is null)
            {
                return false;
            }

            return MatchesConfigDirectory(configDirectory, LiveConfigDirectory);
        }

        if (!string.IsNullOrWhiteSpace(configDirectory)
            && LiveConfigDirectory is not null
            && !MatchesConfigDirectory(configDirectory, LiveConfigDirectory))
        {
            return false;
        }

        return true;
    }

    internal static bool MatchesConfigDirectory(string candidateConfigDirectory, string liveConfigDirectory, bool? isWindows = null)
    {
        bool windows = isWindows ?? OperatingSystem.IsWindows();
        string normalizedCandidate = NormalizeDirectory(candidateConfigDirectory, windows);
        string normalizedLive = NormalizeDirectory(liveConfigDirectory, windows);
        StringComparison comparison = windows
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(normalizedCandidate, normalizedLive, comparison);
    }

    private static string NormalizeDirectory(string directory, bool isWindows)
    {
        string trimmed = directory.Trim();
        if (isWindows == OperatingSystem.IsWindows())
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Fall back to lexical normalization below.
            }
        }

        if (isWindows)
        {
            trimmed = trimmed.Replace('/', '\\');
            while (trimmed.Length > 3 && trimmed[^1] == '\\')
            {
                trimmed = trimmed[..^1];
            }

            return trimmed;
        }

        while (trimmed.Length > 1 && trimmed[^1] == '/')
        {
            trimmed = trimmed[..^1];
        }

        return trimmed;
    }

    private static AccountEmail? AccountEmailOf(JsonElement root)
    {
        if (!root.TryGetProperty("account", out JsonElement account) || account.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? email = Text(account, "email");
        return email is null ? null : AccountEmail.Parse(email).Match(static parsed => (AccountEmail?)parsed, static _ => null);
    }

    private static (double? Percent, DateTimeOffset? ResetsAt) Window(JsonElement windows, string name)
    {
        if (!windows.TryGetProperty(name, out JsonElement window) || window.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        double? percent = window.TryGetProperty("used_percentage", out JsonElement used)
            && used.ValueKind == JsonValueKind.Number
            && used.TryGetDouble(out double value)
            && value is >= 0 and <= 100
                ? value
                : null;
        return (percent, JsonInstant.Read(window, "resets_at"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Ignoring statusline usage file with unsupported schema_version '{Version}' at {Path}")]
    private static partial void LogUnknownSchemaVersion(ILogger logger, string version, string path);
}
