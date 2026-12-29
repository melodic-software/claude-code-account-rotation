using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Builder;

namespace ClaudeCodeAccountRotation.App.Tests.Sandbox;

public sealed class SandboxPathGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ccar-sandbox-guard-tests", Guid.NewGuid().ToString("N"));
    private readonly string _home;
    private readonly string _localAppData;
    private readonly string _roamingAppData;

    public SandboxPathGuardTests()
    {
        _home = Path.Combine(_root, "home");
        _localAppData = Path.Combine(_root, "local-appdata");
        _roamingAppData = Path.Combine(_root, "roaming-appdata");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_localAppData);
        Directory.CreateDirectory(_roamingAppData);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private SandboxPathGuard.UserDirectories User(string? claudeConfigDirectory) =>
        new(_home, _localAppData, _roamingAppData, claudeConfigDirectory);

    [Fact]
    public void AcceptsDedicatedIsolatedSandboxDirectory()
    {
        string candidate = Path.Combine(_root, "isolated-sandbox");

        Result<string, string> verdict = SandboxPathGuard.Validate(candidate, User(null));

        verdict.IsSuccess.ShouldBeTrue(verdict.IsFailure ? verdict.Error : string.Empty);
        verdict.Value.ShouldBe(Path.GetFullPath(candidate));
    }

    [Fact]
    public void RefusesBlankPathAndHomeRootAndParentOfHome()
    {
        SandboxPathGuard.Validate("   ", User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(_home, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(_root, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(Path.GetPathRoot(_root)!, User(null)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void RefusesRealClaudeDirectoriesAndAppDataAndClaudeConfigDir()
    {
        string realClaude = Path.Combine(_home, ".claude");
        string realClaudeSub = Path.Combine(realClaude, "nested");
        string realClaudeJson = Path.Combine(_home, ".claude.json");
        string realProfiles = Path.Combine(_home, ".claude-profiles");
        string realAppData = Path.Combine(_localAppData, ConfigurationDefaults.ProductToken);
        string realAppDataSub = Path.Combine(realAppData, "sub");
        string customClaudeDir = Path.Combine(_root, "custom-claude");

        SandboxPathGuard.Validate(realClaude, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realClaudeSub, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realClaudeJson, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realProfiles, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realAppData, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realAppDataSub, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(customClaudeDir, User(customClaudeDir)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(Path.Combine(customClaudeDir, "child"), User(customClaudeDir)).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void RefusesCustomPathsDeclaredInRealConfigJson()
    {
        string customLive = Path.Combine(_root, "custom-live");
        string customProfiles = Path.Combine(_root, "custom-profiles");
        string customState = Path.Combine(_root, "custom-state", ".claude.json");
        string customAppData = Path.Combine(_root, "custom-appdata");
        string defaultAppData = Path.Combine(_localAppData, ConfigurationDefaults.ProductToken);
        Directory.CreateDirectory(defaultAppData);

        string configJson = $$"""
            {
              "liveConfigDirectory": "{{customLive.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
              "profilesRoot": "{{customProfiles.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
              "stateFilePath": "{{customState.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
              "appDataDirectory": "{{customAppData.Replace("\\", "\\\\", StringComparison.Ordinal)}}"
            }
            """;
        File.WriteAllText(Path.Combine(defaultAppData, "config.json"), configJson);

        SandboxPathGuard.Validate(customLive, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(Path.Combine(customLive, "nested"), User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(customProfiles, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(customState, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(Path.GetDirectoryName(customState)!, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(customAppData, User(null)).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(Path.Combine(_root, "unrelated-sandbox"), User(null)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void FailsClosedWhenRealConfigJsonIsMalformedOrNonObject()
    {
        string defaultAppData = Path.Combine(_localAppData, ConfigurationDefaults.ProductToken);
        Directory.CreateDirectory(defaultAppData);
        string configFile = Path.Combine(defaultAppData, "config.json");
        string candidate = Path.Combine(_root, "isolated-sandbox");

        File.WriteAllText(configFile, "{ not valid json");
        Result<string, string> malformed = SandboxPathGuard.Validate(candidate, User(null));
        malformed.IsFailure.ShouldBeTrue();
        malformed.Error.ShouldContain("config.json");

        File.WriteAllText(configFile, "[]");
        Result<string, string> nonObject = SandboxPathGuard.Validate(candidate, User(null));
        nonObject.IsFailure.ShouldBeTrue();
        nonObject.Error.ShouldContain("config.json");
    }

    [Fact]
    public async Task AppCompositionPassesExplicitConfigFlagAndConfigSettingIntoSandboxPathGuard()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string customProfiles = Path.Combine(_root, "real-custom-profiles");
        string customConfigPath = Path.Combine(_root, "custom-config", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(customConfigPath)!);
        await File.WriteAllTextAsync(
            customConfigPath,
            $$"""{"profilesRoot":"{{customProfiles.Replace("\\", "\\\\", StringComparison.Ordinal)}}"}""",
            ct);

        WebApplicationBuilder cliBuilder = WebApplication.CreateBuilder();
        Result<bool, string> cliComposed = await SandboxHost.ComposeAsync(
            cliBuilder,
            ["--sandbox", customProfiles, "--config", customConfigPath, "--port", "0"],
            ct);
        cliComposed.IsFailure.ShouldBeTrue();
        cliComposed.Error.ShouldContain("profilesRoot");

        WebApplicationBuilder settingBuilder = WebApplication.CreateBuilder();
        settingBuilder.Configuration["ClaudeCodeAccountRotation:ConfigPath"] = customConfigPath;
        Result<bool, string> settingComposed = await SandboxHost.ComposeAsync(
            settingBuilder,
            ["--sandbox", customProfiles, "--port", "0"],
            ct);
        settingComposed.IsFailure.ShouldBeTrue();
        settingComposed.Error.ShouldContain("profilesRoot");
    }

    [Fact]
    public void RefusesExistingFileAndSymlinkToProtectedPath()
    {
        string existingFile = Path.Combine(_root, "not-a-dir.txt");
        File.WriteAllText(existingFile, "x");
        SandboxPathGuard.Validate(existingFile, User(null)).IsFailure.ShouldBeTrue();

        if (!OperatingSystem.IsWindows())
        {
            string realClaude = Path.Combine(_home, ".claude");
            Directory.CreateDirectory(realClaude);
            string symlink = Path.Combine(_root, "sneaky-link");
            Directory.CreateSymbolicLink(symlink, realClaude);
            SandboxPathGuard.Validate(symlink, User(null)).IsFailure.ShouldBeTrue();
        }
    }

    [Fact]
    public void BuildConfigurationScopesAllPathsStrictlyInsideSandboxWithZeroExternalSideEffects()
    {
        string sandboxDir = Path.Combine(_root, "run-01");
        Directory.CreateDirectory(sandboxDir);

        ClaudeCodeAccountRotationConfiguration config = SandboxOptions.BuildConfiguration(sandboxDir, port: 0);

        config.LiveConfigDirectory.ShouldStartWith(Path.GetFullPath(sandboxDir));
        config.StateFilePath.ShouldStartWith(Path.GetFullPath(sandboxDir));
        config.ProfilesRoot.ShouldStartWith(Path.GetFullPath(sandboxDir));
        config.AppDataDirectory.ShouldStartWith(Path.GetFullPath(sandboxDir));
        config.Peers.ShouldBeNull();
        config.RemotePeers.ShouldBeNull();
        config.RemoteControlTask.ShouldBeNull();
        config.ClaudeExecutable.ShouldBeNull();
        config.EffectiveObservability.OtlpEndpoint.ShouldBeNull();
        config.EffectiveCiAutomation.WebhookEndpoint.ShouldBeNull();

        Result<Unit, string> valid = ConfigurationValidator.Validate(
            config,
            _home,
            ConfigurationValidator.VolumeOf,
            static _ => null);
        valid.IsSuccess.ShouldBeTrue(valid.IsFailure ? valid.Error : string.Empty);
    }
}
