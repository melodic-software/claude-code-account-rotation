using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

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

    [Fact]
    public void AcceptsDedicatedIsolatedSandboxDirectory()
    {
        string candidate = Path.Combine(_root, "isolated-sandbox");

        Result<string, string> verdict = SandboxPathGuard.Validate(candidate, _home, _localAppData, _roamingAppData, claudeConfigDirectory: null);

        verdict.IsSuccess.ShouldBeTrue(verdict.IsFailure ? verdict.Error : string.Empty);
        verdict.Value.ShouldBe(Path.GetFullPath(candidate));
    }

    [Fact]
    public void RefusesBlankPathAndHomeRootAndParentOfHome()
    {
        SandboxPathGuard.Validate("   ", _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(_home, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(_root, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(Path.GetPathRoot(_root)!, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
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

        SandboxPathGuard.Validate(realClaude, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realClaudeSub, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realClaudeJson, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realProfiles, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realAppData, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(realAppDataSub, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(customClaudeDir, _home, _localAppData, _roamingAppData, customClaudeDir).IsFailure.ShouldBeTrue();
        SandboxPathGuard.Validate(Path.Combine(customClaudeDir, "child"), _home, _localAppData, _roamingAppData, customClaudeDir).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void RefusesExistingFileAndSymlinkToProtectedPath()
    {
        string existingFile = Path.Combine(_root, "not-a-dir.txt");
        File.WriteAllText(existingFile, "x");
        SandboxPathGuard.Validate(existingFile, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();

        if (!OperatingSystem.IsWindows())
        {
            string realClaude = Path.Combine(_home, ".claude");
            Directory.CreateDirectory(realClaude);
            string symlink = Path.Combine(_root, "sneaky-link");
            Directory.CreateSymbolicLink(symlink, realClaude);
            SandboxPathGuard.Validate(symlink, _home, _localAppData, _roamingAppData, null).IsFailure.ShouldBeTrue();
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
