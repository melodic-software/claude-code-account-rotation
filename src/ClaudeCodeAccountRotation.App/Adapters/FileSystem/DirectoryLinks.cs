using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class DirectoryLinks
{
    // Linux stops at 40 links (Windows at 63), so 40 bounds every platform:
    // https://man7.org/linux/man-pages/man7/path_resolution.7.html
    private const int MaxHops = 40;

    private const string Unresolvable = "could not be resolved";

    internal readonly record struct CanonicalPath(string Path, bool TargetMissing);

    private readonly record struct LinkHop(string Path, bool CrossedLink, bool TargetMissing);

    public static bool ItselfALink(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            return Classify(Path.GetFullPath(path)) == ComponentKind.Link;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    public static Result<CanonicalPath, string> Canonicalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string? pending = NormalizeOrNull(path);
        if (pending is null)
        {
            return Result<CanonicalPath, string>.Failure(Unresolvable);
        }

        bool targetMissing = false;
        for (int hop = 0; hop < MaxHops; hop++)
        {
            Result<LinkHop, string> followed = FollowFirstLink(pending);
            if (followed.IsFailure)
            {
                return Result<CanonicalPath, string>.Failure(followed.Error);
            }

            LinkHop step = followed.Value;
            targetMissing |= step.TargetMissing;
            if (!step.CrossedLink)
            {
                return Result<CanonicalPath, string>.Success(new CanonicalPath(step.Path, targetMissing));
            }

            pending = step.Path;
        }

        return Result<CanonicalPath, string>.Failure("has too many junctions or symbolic links");
    }

    private static Result<LinkHop, string> FollowFirstLink(string path)
    {
        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return Result<LinkHop, string>.Failure(Unresolvable);
        }

        string[] parts = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        string current = root;
        for (int index = 0; index < parts.Length; index++)
        {
            current = Path.Combine(current, parts[index]);
            ComponentKind kind = Classify(current);
            if (kind == ComponentKind.Unreadable)
            {
                return Result<LinkHop, string>.Failure(Unresolvable);
            }

            if (kind == ComponentKind.Link)
            {
                return CrossLink(path, current, string.Join(Path.DirectorySeparatorChar, parts[(index + 1)..]));
            }
        }

        return Result<LinkHop, string>.Success(new LinkHop(Normalize(current), CrossedLink: false, TargetMissing: false));
    }

    private static Result<LinkHop, string> CrossLink(string path, string link, string remainder)
    {
        Result<string, string> target = ReadFinalTarget(link);
        if (target.IsFailure)
        {
            return Result<LinkHop, string>.Failure(target.Error);
        }

        bool targetMissing = !ContainsLink(target.Value) && !Directory.Exists(target.Value);
        if (targetMissing && File.Exists(target.Value))
        {
            return Result<LinkHop, string>.Failure("has a junction or symbolic link that does not name a directory");
        }

        string? next = NormalizeOrNull(string.IsNullOrEmpty(remainder) ? target.Value : Path.Combine(target.Value, remainder));
        if (next is null)
        {
            return Result<LinkHop, string>.Failure(Unresolvable);
        }

        return string.Equals(next, path, Comparison)
            ? Result<LinkHop, string>.Failure("has a junction or symbolic link that could not be resolved")
            : Result<LinkHop, string>.Success(new LinkHop(next, CrossedLink: true, targetMissing));
    }

    private static string? NormalizeOrNull(string path)
    {
        try
        {
            return Normalize(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    public static Result<string, string> DirectChild(string profilesRoot, string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        Result<string, string> checkedPath = RelativeToRoot(profilesRoot, folderPath);
        if (checkedPath.IsFailure)
        {
            return checkedPath;
        }

        string relative = checkedPath.Value;
        if (relative.StartsWith("..", StringComparison.Ordinal)
            || Path.IsPathRooted(relative)
            || relative == "."
            || relative.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return Result<string, string>.Failure("A profile folder must sit directly under the profiles root.");
        }

        return Result<string, string>.Success(Path.GetFullPath(folderPath));
    }

    public static Result<string, string> ProfileOrSessionSlot(string profilesRoot, string slotPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(slotPath);
        Result<string, string> checkedPath = RelativeToRoot(profilesRoot, slotPath);
        if (checkedPath.IsFailure)
        {
            return checkedPath;
        }

        string relative = checkedPath.Value;
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) || relative == ".")
        {
            return Result<string, string>.Failure("A profile folder must sit under the profiles root.");
        }

        string fullRoot = Normalize(profilesRoot);
        string fullSlot = Normalize(slotPath);

        string[] segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 1)
        {
            string? rawParent = Path.GetDirectoryName(fullSlot);
            if (rawParent is null || !string.Equals(rawParent, fullRoot, Comparison))
            {
                return Result<string, string>.Failure("A profile folder is a junction or symbolic link; credentials are not stored through one.");
            }

            return Result<string, string>.Success(fullSlot);
        }

        bool validSecondary = segments.Length == 3
            && string.Equals(segments[1], SessionFamilyStore.SessionsDirectoryName, StringComparison.Ordinal)
            && SessionFamilyId.Parse(segments[2]) is { IsSuccess: true } family
            && !family.Value.IsDefault;
        if (!validSecondary)
        {
            return Result<string, string>.Failure("A profile folder must sit directly under the profiles root or under its sessions directory.");
        }

        string? rawSessionsRoot = Path.GetDirectoryName(fullSlot);
        string? rawAccountFolder = rawSessionsRoot is null ? null : Path.GetDirectoryName(rawSessionsRoot);
        if (rawSessionsRoot is null
            || rawAccountFolder is null
            || ItselfALink(rawSessionsRoot)
            || ItselfALink(rawAccountFolder))
        {
            return Result<string, string>.Failure("A profile folder is a junction or symbolic link; credentials are not stored through one.");
        }

        string? rawRoot = Path.GetDirectoryName(rawAccountFolder);
        if (rawRoot is null || !string.Equals(rawRoot, fullRoot, Comparison))
        {
            return Result<string, string>.Failure("A profile folder is a junction or symbolic link; credentials are not stored through one.");
        }

        return Result<string, string>.Success(fullSlot);
    }

    private static Result<string, string> RelativeToRoot(string profilesRoot, string folderPath)
    {
        if (ItselfALink(profilesRoot))
        {
            return Result<string, string>.Failure("The profiles root is a junction or symbolic link; credentials are not stored through one.");
        }

        if (ItselfALink(folderPath))
        {
            return Result<string, string>.Failure("A profile folder is a junction or symbolic link; credentials are not stored through one.");
        }

        Result<CanonicalPath, string> root = Canonicalize(profilesRoot);
        if (root.IsFailure)
        {
            return Result<string, string>.Failure("The profiles root " + root.Error + ".");
        }

        if (root.Value.TargetMissing)
        {
            return Result<string, string>.Failure("The profiles root has a junction or symbolic link whose target is missing.");
        }

        Result<CanonicalPath, string> folder = Canonicalize(folderPath);
        if (folder.IsFailure)
        {
            return Result<string, string>.Failure("A profile folder " + folder.Error + ".");
        }

        if (folder.Value.TargetMissing)
        {
            return Result<string, string>.Failure("A profile folder has a junction or symbolic link whose target is missing.");
        }

        return Result<string, string>.Success(Path.GetRelativePath(root.Value.Path, folder.Value.Path));
    }

    private static bool ContainsLink(string path)
    {
        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        string[] parts = path.Length > root.Length
            ? path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            : [];
        string current = root;
        foreach (string part in parts)
        {
            current = Path.Combine(current, part);
            if (Classify(current) == ComponentKind.Link)
            {
                return true;
            }

            if (!Directory.Exists(current) && !File.Exists(current))
            {
                return false;
            }
        }

        return false;
    }

    private static Result<string, string> ReadFinalTarget(string linkPath)
    {
        try
        {
            FileSystemInfo? target = new DirectoryInfo(linkPath).ResolveLinkTarget(returnFinalTarget: true);
            return target is null
                ? Result<string, string>.Failure("has a reparse point that could not be resolved")
                : Result<string, string>.Success(Normalize(target.FullName));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Result<string, string>.Failure("has a junction or symbolic link that could not be resolved");
        }
    }

    private static ComponentKind Classify(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0
                ? ComponentKind.Plain
                : ComponentKind.Link;
        }
        catch (UnauthorizedAccessException)
        {
            return ComponentKind.Unreadable;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        {
            return ComponentKind.Plain;
        }
    }

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private enum ComponentKind
    {
        Plain,
        Link,
        Unreadable,
    }
}
