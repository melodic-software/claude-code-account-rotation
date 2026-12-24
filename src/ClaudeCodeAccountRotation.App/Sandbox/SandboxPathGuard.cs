using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Sandbox;

internal static class SandboxPathGuard
{
    private static readonly string[] _protectedConfigKeys =
    [
        "liveConfigDirectory",
        "profilesRoot",
        "stateFilePath",
        "appDataDirectory",
    ];

    public static Result<string, string> Validate(string? sandboxDir, string? realConfigPath = null) =>
        Validate(
            sandboxDir,
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
            realConfigPath);

    internal static Result<string, string> Validate(
        string? sandboxDir,
        string homeDirectory,
        string localAppDataDirectory,
        string? roamingAppDataDirectory,
        string? claudeConfigDirectory,
        string? realConfigPath = null)
    {
        if (string.IsNullOrWhiteSpace(sandboxDir))
        {
            return Result<string, string>.Failure("sandbox directory must be a non-empty path");
        }

        if (string.IsNullOrWhiteSpace(homeDirectory))
        {
            return Result<string, string>.Failure("sandbox path guard cannot resolve the user home directory");
        }

        Result<string, string> resolvedCandidate = ResolveCandidate(sandboxDir);
        if (resolvedCandidate.IsFailure)
        {
            return resolvedCandidate;
        }

        string candidate = resolvedCandidate.Value;
        Result<string, string> resolvedHome = ResolveForGuard(homeDirectory);
        if (resolvedHome.IsFailure)
        {
            return Result<string, string>.Failure("sandbox path guard could not resolve home directory: " + resolvedHome.Error);
        }

        string home = resolvedHome.Value;
        if (Same(candidate, home) || Contains(candidate, home))
        {
            return Result<string, string>.Failure("sandbox directory must not equal or contain the user home root: " + home);
        }

        List<(string Label, string Path)> protectedTargets =
        [
            ("real ~/.claude directory", Path.Combine(home, ".claude")),
            ("real ~/.claude.json state file", Path.Combine(home, ".claude.json")),
            ("real ~/.claude-profiles directory", Path.Combine(home, ".claude-profiles")),
        ];

        if (!string.IsNullOrWhiteSpace(localAppDataDirectory))
        {
            protectedTargets.Add((
                "real default AppData/" + ConfigurationDefaults.ProductToken + " directory",
                Path.Combine(localAppDataDirectory, ConfigurationDefaults.ProductToken)));
        }

        if (!string.IsNullOrWhiteSpace(roamingAppDataDirectory))
        {
            protectedTargets.Add((
                "real roaming AppData/" + ConfigurationDefaults.ProductToken + " directory",
                Path.Combine(roamingAppDataDirectory, ConfigurationDefaults.ProductToken)));
        }

        if (!string.IsNullOrWhiteSpace(claudeConfigDirectory))
        {
            protectedTargets.Add(("configured CLAUDE_CONFIG_DIR", claudeConfigDirectory));
            protectedTargets.Add(("configured CLAUDE_CONFIG_DIR/.claude.json", Path.Combine(claudeConfigDirectory, ".claude.json")));
        }

        Result<Unit, string> configuredTargets = AddConfiguredProtectedTargets(
            protectedTargets,
            localAppDataDirectory,
            roamingAppDataDirectory,
            realConfigPath);
        if (configuredTargets.IsFailure)
        {
            return Result<string, string>.Failure(configuredTargets.Error);
        }

        foreach ((string label, string rawProtected) in protectedTargets)
        {
            string lexical = Normalize(rawProtected);
            if (Overlaps(candidate, lexical))
            {
                return Result<string, string>.Failure("sandbox directory " + candidate + " overlaps the " + label + " (" + lexical + ")");
            }

            Result<string, string> canonicalProtected = ResolveForGuard(rawProtected);
            if (canonicalProtected.IsSuccess && Overlaps(candidate, canonicalProtected.Value))
            {
                return Result<string, string>.Failure("sandbox directory " + candidate + " overlaps the " + label + " (" + canonicalProtected.Value + ")");
            }
        }

        return Result<string, string>.Success(candidate);
    }

    private static Result<string, string> ResolveCandidate(string sandboxDir)
    {
        if (DirectoryLinks.ItselfALink(sandboxDir))
        {
            return Result<string, string>.Failure("sandbox directory must not be a symbolic link or junction: " + sandboxDir);
        }

        Result<string, string> resolved = ResolveCanonical(sandboxDir);
        if (resolved.IsFailure)
        {
            return Result<string, string>.Failure("sandbox directory " + resolved.Error + ": " + sandboxDir);
        }

        string candidate = resolved.Value;
        if (File.Exists(candidate))
        {
            return Result<string, string>.Failure("sandbox directory names an existing file, not a directory: " + candidate);
        }

        return IsFilesystemRoot(candidate)
            ? Result<string, string>.Failure("sandbox directory must not be a filesystem root: " + candidate)
            : Result<string, string>.Success(candidate);
    }

    private static Result<Unit, string> AddConfiguredProtectedTargets(
        List<(string Label, string Path)> protectedTargets,
        string localAppDataDirectory,
        string? roamingAppDataDirectory,
        string? explicitConfigPath)
    {
        HashSet<string> configPaths = new(Comparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
        {
            string fullExplicit = Path.GetFullPath(explicitConfigPath);
            _ = configPaths.Add(fullExplicit);
            protectedTargets.Add(("real config.json", fullExplicit));
        }

        if (!string.IsNullOrWhiteSpace(localAppDataDirectory))
        {
            _ = configPaths.Add(Path.GetFullPath(Path.Combine(localAppDataDirectory, ConfigurationDefaults.ProductToken, "config.json")));
        }

        if (!string.IsNullOrWhiteSpace(roamingAppDataDirectory))
        {
            _ = configPaths.Add(Path.GetFullPath(Path.Combine(roamingAppDataDirectory, ConfigurationDefaults.ProductToken, "config.json")));
        }

        foreach (string configPath in configPaths.Where(File.Exists))
        {
            Result<Unit, string> added = AddTargetsFrom(configPath, protectedTargets);
            if (added.IsFailure)
            {
                return added;
            }
        }

        return Result<Unit, string>.Success(Unit.Value);
    }

    private static Result<Unit, string> AddTargetsFrom(string configPath, List<(string Label, string Path)> protectedTargets)
    {
        try
        {
            var parsed = JsonNode.Parse(
                File.ReadAllBytes(configPath),
                documentOptions: new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });
            if (parsed is not JsonObject config)
            {
                return Result<Unit, string>.Failure(
                    $"cannot inspect existing config.json at '{configPath}' for sandbox path safety: root JSON value must be an object");
            }

            foreach (string key in _protectedConfigKeys)
            {
                if (JsonText.NonBlank(config, key) is string configuredPath)
                {
                    protectedTargets.Add(("real config.json " + key, configuredPath.Trim()));
                }
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Result<Unit, string>.Failure(
                $"cannot inspect existing config.json at '{configPath}' for sandbox path safety ({exception.GetType().Name}): {exception.Message}");
        }
    }

    private static Result<string, string> ResolveCanonical(string path)
    {
        Result<DirectoryLinks.CanonicalPath, string> canonical = DirectoryLinks.Canonicalize(path);
        if (canonical.IsFailure)
        {
            return Result<string, string>.Failure(canonical.Error);
        }

        return canonical.Value.TargetMissing
            ? Result<string, string>.Failure("contains a symbolic link whose target is missing")
            : Result<string, string>.Success(Normalize(canonical.Value.Path));
    }

    private static Result<string, string> ResolveForGuard(string path)
    {
        Result<DirectoryLinks.CanonicalPath, string> canonical = DirectoryLinks.Canonicalize(path);
        return canonical.IsSuccess
            ? Result<string, string>.Success(Normalize(canonical.Value.Path))
            : Result<string, string>.Success(Normalize(path));
    }

    private static bool IsFilesystemRoot(string normalizedPath)
    {
        string? root = Path.GetPathRoot(normalizedPath);
        if (string.IsNullOrEmpty(root))
        {
            return true;
        }

        string normalizedRoot = Path.TrimEndingDirectorySeparator(root);
        if (normalizedRoot.Length == 0)
        {
            return string.Equals(normalizedPath, root, Comparison);
        }

        return string.Equals(normalizedPath, normalizedRoot, Comparison) || Path.GetDirectoryName(normalizedPath) is null;
    }

    private static string Normalize(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        if (string.Equals(full, root, Comparison))
        {
            return full;
        }

        return Path.TrimEndingDirectorySeparator(full);
    }

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool Same(string first, string second) => string.Equals(first, second, Comparison);

    private static bool Contains(string parent, string child) =>
        child.StartsWith(parent + Path.DirectorySeparatorChar, Comparison);

    private static bool Overlaps(string candidate, string protectedPath) =>
        Same(candidate, protectedPath) || Contains(protectedPath, candidate) || Contains(candidate, protectedPath);
}
