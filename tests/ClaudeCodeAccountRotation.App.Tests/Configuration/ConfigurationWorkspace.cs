using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

internal sealed class ConfigurationWorkspace : IDisposable
{
    public ConfigurationWorkspace()
    {
        Home = Path.Combine(Root, "home");
        ConfigPath = Path.Combine(Root, "appdata", "config.json");
        Directory.CreateDirectory(Home);
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    public string Home { get; }

    public string ConfigPath { get; }

    public ClaudeCodeAccountRotationConfiguration Defaults(string? claudeConfigDirectory = null) =>
        ConfigurationDefaults.ForUser(Home, Path.Combine(Home, "AppData", "Local"), claudeConfigDirectory);

    public async Task<Result<ClaudeCodeAccountRotationConfiguration, string>> LoadAsync(string json, Action<string>? onNotice = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        await File.WriteAllTextAsync(ConfigPath, json, TestContext.Current.CancellationToken);
        return await ConfigurationFile.LoadOrCreateAsync(ConfigPath, Defaults(), TestContext.Current.CancellationToken, onNotice);
    }

    public Result<Unit, string> Validate(ClaudeCodeAccountRotationConfiguration configuration) =>
        ConfigurationValidator.Validate(configuration, Home, static _ => "one-volume", static _ => null);

    public void Dispose() => WindowsJunction.DeleteTree(Root);
}
