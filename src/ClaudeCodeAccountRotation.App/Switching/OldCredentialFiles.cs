using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>
/// The credential files this tool sets aside and never deletes on its own:
/// <c>quarantine/</c> (duplicate lineages and stranded temporaries),
/// <c>quarantine/superseded/</c> (older families and dead parked logins) and
/// <c>recovery/stale/</c> (recovery files a folder no longer matched).
/// <para>
/// It lists them by name, size and age, and deletes only the ones the operator
/// names and confirms. It never opens a file, so no credential content can reach
/// a response or a log line. A name is deleted only when it is in the listing
/// taken under the gate, which is what keeps a request from reaching anything
/// outside the three folders: the listing never leaves them and never follows a
/// link, whether inside an area or on the way from app data to it.
/// </para>
/// </summary>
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

    /// <summary>
    /// Deletes each named file that is in the current listing and refuses every
    /// other name. Fails, deleting nothing, while another credential change holds
    /// the gate or a switch or hand-off journal is open: a resumed hand-off reads
    /// a superseded file's presence as proof its quarantine step already ran.
    /// </summary>
    public async Task<Result<OldCredentialDeletion, string>> DeleteAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        using IDisposable? permit = await TryAcquireAsync(cancellationToken);
        if (permit is null)
        {
            return Result<OldCredentialDeletion, string>.Failure(MutationInProgress);
        }

        if (await switchJournal.ReadOpenAsync(cancellationToken) is not null
            || await wslJournal.ReadOpenAsync(cancellationToken) is not null)
        {
            return Result<OldCredentialDeletion, string>.Failure(SwitchInFlight);
        }

        IGrouping<string, ListedFile>[] byPath = [.. Listed().GroupBy(static entry => entry.FullPath, _pathComparer)];
        var listed = byPath.Where(static group => group.Count() == 1).ToDictionary(static group => group.Key, static group => group.First(), _pathComparer);
        HashSet<string> ambiguous = new(byPath.Where(static group => group.Count() > 1).Select(static group => group.Key), _pathComparer);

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

            if (ambiguous.Contains(resolved))
            {
                refused.Add(new OldCredentialRefusal(name, "Ambiguous"));
                continue;
            }

            if (!listed.TryGetValue(resolved, out ListedFile? entry))
            {
                refused.Add(new OldCredentialRefusal(name, "NotListed"));
                continue;
            }

            try
            {
                long size = new FileInfo(entry.FullPath).Length;
                File.Delete(entry.FullPath);
                LogDeleted(entry.RelativePath, size);
                deleted.Add(entry.RelativePath);
                deletedPaths.Add(entry.FullPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogNotDeleted(entry.RelativePath, exception.GetType().Name);
                refused.Add(new OldCredentialRefusal(name, "DeleteFailed"));
                continue;
            }

            try
            {
                RemoveEmptyParents(entry);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogEntryFolderKept(entry.RelativePath, exception.GetType().Name);
            }
        }

        return Result<OldCredentialDeletion, string>.Success(new OldCredentialDeletion(deleted, refused));
    }

    private async Task<IDisposable?> TryAcquireAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await gate.AcquireAsync(options.MutationGateTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            return null;
        }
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

    /// <summary>An area folder removed after the existence check lists as empty, not as a failure.</summary>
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

    /// <summary>
    /// Removes the per-entry folders a quarantine move created once their last
    /// file is gone, stopping at the area's own folder, which is never removed.
    /// </summary>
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

    /// <summary>
    /// Whether the area's folder, or any folder between it and the app data
    /// directory, is a link, which would take the listing outside app data.
    /// </summary>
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

    /// <summary>Null for a file a switch moved away after the walk found it.</summary>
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

/// <summary>One old credential file as the page lists it: where it is, never what it holds.</summary>
internal sealed record OldCredentialView(string Path, string Area, long SizeBytes, DateTimeOffset ModifiedAt, long AgeSeconds);

internal sealed record OldCredentialRefusal(string Path, string Reason);

internal sealed record OldCredentialDeletion(IReadOnlyList<string> Deleted, IReadOnlyList<OldCredentialRefusal> Refused);
