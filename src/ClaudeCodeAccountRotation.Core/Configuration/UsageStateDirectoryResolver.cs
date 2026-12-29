namespace ClaudeCodeAccountRotation.Core.Configuration;

public static class UsageStateDirectoryResolver
{
    public const string ProductDirectoryName = "claude-statusline";
    public const string InstancesDirectoryName = "instances";
    public const string UsageFileName = "rate-limits.json";
    public const int CurrentSchemaVersion = 1;

    public static string Resolve(
        string? configuredDirectory,
        Func<string, string?> environment,
        string homeDirectory,
        string localAppDataDirectory,
        bool isWindows)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppDataDirectory);

        if (!string.IsNullOrWhiteSpace(configuredDirectory))
        {
            return configuredDirectory.Trim();
        }

        string? xdgStateHome = environment("XDG_STATE_HOME")?.Trim();
        if (!string.IsNullOrWhiteSpace(xdgStateHome) && IsAbsolutePath(xdgStateHome, isWindows))
        {
            return Join(xdgStateHome, isWindows, ProductDirectoryName);
        }

        if (isWindows)
        {
            return Join(localAppDataDirectory.Trim(), isWindows: true, ProductDirectoryName, "state");
        }

        return Join(homeDirectory.Trim(), isWindows: false, ".local", "state", ProductDirectoryName);
    }

    public static bool IsAbsolutePath(string path, bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (!isWindows)
        {
            return path[0] == '/';
        }

        if (path.Length >= 3
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && path[2] is '\\' or '/')
        {
            return true;
        }

        return path.Length >= 2 && path[0] == '\\' && path[1] == '\\';
    }

    private static string Join(string root, bool isWindows, params string[] segments)
    {
        char separator = isWindows ? '\\' : '/';
        string trimmed = root;
        while (trimmed.Length > 1
            && (trimmed[^1] == '/' || (isWindows && trimmed[^1] == '\\'))
            && !(isWindows && trimmed.Length == 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':'))
        {
            trimmed = trimmed[..^1];
        }

        string prefix;
        if (trimmed.Length == 1 && trimmed[0] == '/')
        {
            prefix = "/";
        }
        else if (isWindows && trimmed.Length == 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            prefix = trimmed[..2] + separator;
        }
        else
        {
            prefix = trimmed + separator;
        }

        return prefix + string.Join(separator, segments);
    }
}
