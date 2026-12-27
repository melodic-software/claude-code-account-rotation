using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed partial class OldCredentialFiles(
    SwitchOptions options,
    CredentialMutationGate gate,
    SwitchJournal switchJournal,
    WslSwitchJournal wslJournal,
    TimeProvider timeProvider,
    ILogger<OldCredentialFiles> logger)
{
    public const string QuarantineArea = "quarantine";
    public const string SupersededArea = "superseded";
    public const string RecoveryStaleArea = "recovery-stale";

    private static readonly StringComparer _pathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly EnumerationOptions _walk = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = true,
    };

    private readonly string _appData = Path.GetFullPath(options.AppDataDirectory);

    public IReadOnlyList<OldCredentialView> List()
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        return [.. Listed().Select(entry => View(entry, now)).OfType<OldCredentialView>().OrderBy(static view => view.Path, StringComparer.Ordinal)];
    }

    public const string MutationInProgress = "MutationInProgress";
    public const string SwitchInFlight = "SwitchInFlight";

    public async Task<Result<OldCredentialDeletion, string>> DeleteAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        using IDisposable? permit = await gate.TryAcquireAsync(options.MutationGateTimeout, cancellationToken);
        if (permit is null)
        {
            return Result<OldCredentialDeletion, string>.Failure(MutationInProgress);
        }

        if (await switchJournal.ReadOpenAsync(cancellationToken) is not null
            || await wslJournal.ReadOpenAsync(cancellationToken) is not null)
        {
            return Result<OldCredentialDeletion, string>.Failure(SwitchInFlight);
        }

        ILookup<string, ListedFile> listed = Listed().ToLookup(static entry => entry.FullPath, _pathComparer);

        List<string> deleted = [];
        HashSet<string> deletedPaths = new(_pathComparer);
        List<OldCredentialRefusal> refused = [];
        foreach (string name in names.Distinct(StringComparer.Ordinal))
        {
            string resolved = Resolve(name);
            if (deletedPaths.Contains(resolved))
            {
                continue;
            }

            ListedFile[] matches = [.. listed[resolved]];
            if (matches.Length > 1)
            {
                refused.Add(new OldCredentialRefusal(name, "Ambiguous"));
                continue;
            }

            if (matches.Length == 0)
            {
                refused.Add(new OldCredentialRefusal(name, "NotListed"));
                continue;
            }

            ListedFile entry = matches[0];
            if (!TryDelete(entry))
            {
                refused.Add(new OldCredentialRefusal(name, "DeleteFailed"));
                continue;
            }

            deleted.Add(entry.RelativePath);
            deletedPaths.Add(entry.FullPath);
        }

        return Result<OldCredentialDeletion, string>.Success(new OldCredentialDeletion(deleted, refused));
    }

    private bool TryDelete(ListedFile entry)
    {
        try
        {
            long size = new FileInfo(entry.FullPath).Length;
            File.Delete(entry.FullPath);
            LogDeleted(entry.RelativePath, size);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogNotDeleted(entry.RelativePath, exception.GetType().Name);
            return false;
        }

        try
        {
            RemoveEmptyParents(entry);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogEntryFolderKept(entry.RelativePath, exception.GetType().Name);
        }

        return true;
    }

    private IEnumerable<(string Area, string Root)> Areas() =>
    [
        (SupersededArea, options.SupersededQuarantineDirectory),
        (QuarantineArea, options.QuarantineDirectory),
        (RecoveryStaleArea, Path.Combine(_appData, RecoveryFiles.DirectoryName, RecoveryFiles.StaleDirectoryName)),
    ];

    private IEnumerable<ListedFile> Listed()
    {
        string superseded = options.SupersededQuarantineDirectory + Path.DirectorySeparatorChar;
        foreach ((string area, string root) in Areas())
        {
            if (!Directory.Exists(root) || LinkedOnTheWay(root))
            {
                continue;
            }

            foreach (string path in FilesUnder(root))
            {
                if (area == QuarantineArea && path.StartsWith(superseded, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yield return new ListedFile(area, root, path, Relative(path));
            }
        }
    }

    private static IEnumerable<string> FilesUnder(string root)
    {
        try
        {
            return [.. Directory.EnumerateFiles(root, "*", _walk)];
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    private string Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Path.IsPathRooted(name))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(Path.Combine(_appData, name));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    private static void RemoveEmptyParents(ListedFile entry)
    {
        string? directory = Path.GetDirectoryName(entry.FullPath);
        while (directory is not null
            && !_pathComparer.Equals(Path.TrimEndingDirectorySeparator(directory), Path.TrimEndingDirectorySeparator(entry.Root))
            && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory, recursive: false);
            directory = Path.GetDirectoryName(directory);
        }
    }

    private bool LinkedOnTheWay(string root)
    {
        for (string? directory = Path.TrimEndingDirectorySeparator(root);
            directory is not null && !_pathComparer.Equals(directory, Path.TrimEndingDirectorySeparator(_appData));
            directory = Path.GetDirectoryName(directory))
        {
            if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return true;
            }
        }

        return false;
    }

    private string Relative(string path) =>
        Path.GetRelativePath(_appData, path).Replace(Path.DirectorySeparatorChar, '/');

    private static OldCredentialView? View(ListedFile entry, DateTimeOffset now)
    {
        try
        {
            FileInfo file = new(entry.FullPath);
            long size = file.Length;
            DateTimeOffset modified = new(file.LastWriteTimeUtc, TimeSpan.Zero);
            long ageSeconds = Math.Max(0, (long)(now - modified).TotalSeconds);
            return new OldCredentialView(entry.RelativePath, entry.Area, size, modified, ageSeconds);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "deleted old credential file {Path} ({Bytes} bytes) on operator confirmation")]
    private partial void LogDeleted(string path, long bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "could not delete old credential file {Path}: {Reason}")]
    private partial void LogNotDeleted(string path, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "deleted old credential file {Path} but kept its folder: {Reason}")]
    private partial void LogEntryFolderKept(string path, string reason);

    private sealed record ListedFile(string Area, string Root, string FullPath, string RelativePath);
}

internal sealed record OldCredentialView(string Path, string Area, long SizeBytes, DateTimeOffset ModifiedAt, long AgeSeconds);

internal sealed record OldCredentialRefusal(string Path, string Reason);

internal sealed record OldCredentialDeletion(IReadOnlyList<string> Deleted, IReadOnlyList<OldCredentialRefusal> Refused);
