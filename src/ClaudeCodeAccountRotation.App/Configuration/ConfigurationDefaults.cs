using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Configuration;

internal static class ConfigurationDefaults
{
    public const int DefaultListenPort = 48211;
    public const string ProductToken = "claude-code-account-rotation";
    public const string RemoteControlTask = "claude-remote-control";

    private const string TeeDirectoryName = "rate-limits";
    private const string TeeFileName = "rate-limits.json";

    public static string TeePathFor(string liveConfigDirectory) =>
        Path.Combine(liveConfigDirectory, TeeDirectoryName, TeeFileName);

    public static string ResolveUsageStateDirectory(
        ClaudeCodeAccountRotationConfiguration configuration,
        Func<string, string?>? environment = null,
        string? homeDirectory = null,
        string? localAppDataDirectory = null,
        bool? isWindows = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return UsageStateDirectoryResolver.Resolve(
            configuration.UsageStateDirectory,
            environment ?? Environment.GetEnvironmentVariable,
            homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            localAppDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            isWindows ?? OperatingSystem.IsWindows());
    }

    public static RateLimitsTeeFileReader CreateTeeReader(
        ClaudeCodeAccountRotationConfiguration configuration,
        ILogger? logger = null,
        Func<string, string?>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string path = configuration.StatuslineTeePath;
        string live = configuration.LiveConfigDirectory;
        IReadOnlyList<string> legacyPaths = path == TeePathFor(live)
            ? [path, Path.Combine(live, "statusline", TeeFileName)]
            : [path];
        string usageStateDirectory = ResolveUsageStateDirectory(configuration, environment);
        return new RateLimitsTeeFileReader(usageStateDirectory, live, legacyPaths, logger);
    }

    public static readonly TimeSpan DefaultRefreshLockWaitBound = TimeSpan.FromSeconds(10);

    public static readonly IReadOnlyList<string> DefaultExtraTokenSecrets = ["CLAUDE_CODE_OAUTH_TOKEN", "FALLBACK_CLAUDE_CODE_OAUTH_TOKEN"];

    public static ClaudeCodeAccountRotationConfiguration ForCurrentUser()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string? claudeConfigDirectory = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return ForUser(home, localAppData, claudeConfigDirectory);
    }

    public static ClaudeCodeAccountRotationConfiguration ForUser(string homeDirectory, string localAppDataDirectory, string? claudeConfigDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(localAppDataDirectory);
        bool configured = !string.IsNullOrWhiteSpace(claudeConfigDirectory);
        string liveConfigDirectory = configured ? Path.GetFullPath(claudeConfigDirectory!) : Path.Combine(homeDirectory, ".claude");
        string stateFilePath = configured ? Path.Combine(liveConfigDirectory, ".claude.json") : Path.Combine(homeDirectory, ".claude.json");
        return new ClaudeCodeAccountRotationConfiguration(
            liveConfigDirectory,
            stateFilePath,
            Path.Combine(homeDirectory, ".claude-profiles"),
            Path.Combine(localAppDataDirectory, ProductToken),
            TeePathFor(liveConfigDirectory),
            DefaultListenPort,
            DefaultRefreshLockWaitBound,
            ClaudeExecutable: null,
            ProductToken,
            System.Collections.ObjectModel.ReadOnlyDictionary<string, string>.Empty,
            RemoteControlTask: RemoteControlTask,
            ExtraTokenSecrets: DefaultExtraTokenSecrets);
    }
}
