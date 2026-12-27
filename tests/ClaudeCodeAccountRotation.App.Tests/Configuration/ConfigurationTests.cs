using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class ConfigurationTests : IDisposable
{
    private readonly ConfigurationWorkspace _workspace = new();
    private readonly string _root;
    private readonly string _home;

    public static bool OnUnix => !OperatingSystem.IsWindows();

    public static bool OnWindows => OperatingSystem.IsWindows();

    public static bool HasTwoVolumes =>
        !OperatingSystem.IsWindows()
        && Directory.Exists("/dev/shm")
        && Directory.Exists("/tmp")
        && ConfigurationValidator.VolumeOf("/dev/shm") != ConfigurationValidator.VolumeOf("/tmp");

    public ConfigurationTests()
    {
        _root = _workspace.Root;
        _home = _workspace.Home;
    }

    private ClaudeCodeAccountRotationConfiguration Defaults(string? claudeConfigDirectory = null) =>
        _workspace.Defaults(claudeConfigDirectory);

    [Fact]
    public void DefaultsDeriveEveryPathFromTheUserProfile()
    {
        ClaudeCodeAccountRotationConfiguration defaults = Defaults();

        defaults.LiveConfigDirectory.ShouldBe(Path.Combine(_home, ".claude"));
        defaults.StateFilePath.ShouldBe(Path.Combine(_home, ".claude.json"));
        defaults.ProfilesRoot.ShouldBe(Path.Combine(_home, ".claude-profiles"));
        defaults.AppDataDirectory.ShouldBe(Path.Combine(_home, "AppData", "Local", "claude-code-account-rotation"));
        defaults.ListenPort.ShouldBe(48211);
        defaults.RefreshLockWaitBound.ShouldBe(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("{}", "claude-remote-control")]
    [InlineData("""{"remoteControlTask": "my-remote-control"}""", "my-remote-control")]
    [InlineData("""{"remoteControlTask": null}""", null)]
    [InlineData("""{"remoteControlTask": ""}""", null)]
    public async Task TheRemoteControlTaskDefaultsWhenAbsentAndIsOffWhenNullOrEmpty(string json, string? expected)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        loaded.Value.RemoteControlTask.ShouldBe(expected);
    }

    [Fact]
    public async Task AFirstRunWritesTheRemoteControlTaskAndReadsItBack()
    {
        string path = _workspace.ConfigPath;

        Result<ClaudeCodeAccountRotationConfiguration, string> created = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);
        Result<ClaudeCodeAccountRotationConfiguration, string> reread = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);

        created.Value.RemoteControlTask.ShouldBe("claude-remote-control");
        JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!["remoteControlTask"]!.GetValue<string>().ShouldBe("claude-remote-control");
        reread.Value.RemoteControlTask.ShouldBe("claude-remote-control");
    }

    [Fact]
    public void AClaudeConfigDirectoryMovesTheLiveDirectoryAndTheStateFile()
    {
        string configured = Path.Combine(_root, "elsewhere");

        ClaudeCodeAccountRotationConfiguration defaults = Defaults(configured);

        defaults.LiveConfigDirectory.ShouldBe(configured);
        defaults.StateFilePath.ShouldBe(Path.Combine(configured, ".claude.json"));
    }

    [Fact]
    public async Task ALiveDirectoryInTheFileMovesTheStateFileUnderIt()
    {
        string live = Path.Combine(_root, "elsewhere");

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(new JsonObject { ["liveConfigDirectory"] = live }.ToJsonString());

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        loaded.Value.StateFilePath.ShouldBe(Path.Combine(live, ".claude.json"));
        loaded.Value.StateFilePath.ShouldNotBe(Defaults().StateFilePath);
    }

    [Fact]
    public async Task AnExplicitStateFilePathIsKeptWhenTheLiveDirectoryIsAlsoSet()
    {
        string live = Path.Combine(_root, "elsewhere");
        string state = Path.Combine(_root, "custom", ".claude.json");

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(new JsonObject { ["liveConfigDirectory"] = live, ["stateFilePath"] = state }.ToJsonString());

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        loaded.Value.LiveConfigDirectory.ShouldBe(live);
        loaded.Value.StateFilePath.ShouldBe(state);
    }

    [Fact]
    public async Task FirstRunWritesTheConfigurationWithResolvedDefaults()
    {
        string path = _workspace.ConfigPath;

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        loaded.Value.ShouldBe(Defaults());
        JsonObject written = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!.AsObject();
        written["profilesRoot"]!.GetValue<string>().ShouldBe(Defaults().ProfilesRoot);
        written["listenPort"]!.GetValue<int>().ShouldBe(48211);
        written["store"]!["shared"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task MissingConfigurationIsCreatedFromTheTemplateWithRuntimeDefaults()
    {
        string template = EmbeddedConfigTemplate.Json;
        template.Split("\"profilesRoot\"").Length.ShouldBe(2);
        template.ShouldNotContain(@":\");
        template.ShouldNotContain("/home/");
        template.ShouldNotContain("/Users/");
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        home.ShouldNotBeNullOrWhiteSpace();
        template.ShouldNotContain(home);
        JsonObject templateJson = JsonNode.Parse(template)!.AsObject();
        templateJson["profilesRoot"].ShouldBeNull();
        templateJson["liveConfigDirectory"].ShouldBeNull();
        templateJson["stateFilePath"].ShouldBeNull();
        templateJson["appDataDirectory"].ShouldBeNull();

        string path = Path.Combine(_root, "from-template", "config.json");
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        File.Exists(path).ShouldBeTrue();
        JsonObject written = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!.AsObject();
        written["profilesRoot"]!.GetValue<string>().ShouldBe(Defaults().ProfilesRoot);
        written["liveConfigDirectory"]!.GetValue<string>().ShouldBe(Defaults().LiveConfigDirectory);
        written["stateFilePath"]!.GetValue<string>().ShouldBe(Defaults().StateFilePath);
        written["appDataDirectory"]!.GetValue<string>().ShouldBe(Defaults().AppDataDirectory);
        template.ShouldNotContain(written["profilesRoot"]!.GetValue<string>());
    }

    [Fact]
    public void TheStoreIsNotSharedUntilItIsSaidToBe()
    {
        Defaults().SharedStore.ShouldBeFalse();
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("c:evil")]
    [InlineData(" wsl")]
    [InlineData("  ")]
    public async Task APeerWhoseSideIsNotASinglePathSegmentIsDropped(string side)
    {
        ArgumentNullException.ThrowIfNull(side);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(
            """{"peers": [{"side": "@SIDE@", "baseAddress": "http://127.0.0.1:48212", "storePathFromPeer": "/mnt/c/store"}]}"""
                .Replace("@SIDE@", side.Replace("\\", "\\\\", StringComparison.Ordinal), StringComparison.Ordinal));

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        loaded.Value.Peers.ShouldBeEmpty();
    }

    [Fact]
    public async Task APeerWhoseSideIsASinglePathSegmentIsKept()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("""{"peers": [{"side": "wsl", "baseAddress": "http://127.0.0.1:48212", "storePathFromPeer": "/mnt/c/store"}]}""");

        loaded.Value.Peers.ShouldHaveSingleItem().Side.Value.ShouldBe("wsl");
    }

    [Fact]
    public async Task APeerWithoutLaunchLoadsDistributionUserAndConfigPathAndLaunchWins()
    {
        JsonArray peers =
        [
            new JsonObject
            {
                ["side"] = "manual",
                ["baseAddress"] = "http://127.0.0.1:48212",
                ["storePathFromPeer"] = "/mnt/c/store",
                ["distribution"] = "Manual-Distro",
                ["user"] = "manual-user",
                ["configPath"] = "/var/lib/manual/config.json",
            },
            new JsonObject
            {
                ["side"] = "both",
                ["baseAddress"] = "http://127.0.0.1:48213",
                ["storePathFromPeer"] = "/mnt/c/store",
                ["distribution"] = "Peer-Distro",
                ["user"] = "peer-user",
                ["configPath"] = "/var/lib/peer/config.json",
                ["launch"] = new JsonObject
                {
                    ["distribution"] = "Launch-Distro",
                    ["user"] = "launch-user",
                    ["executablePath"] = "/opt/rotation/claude-code-account-rotation",
                    ["port"] = 48213,
                    ["configPath"] = "/var/lib/launch/config.json",
                },
            },
            new JsonObject
            {
                ["side"] = "launch-path",
                ["baseAddress"] = "http://127.0.0.1:48216",
                ["storePathFromPeer"] = "/mnt/c/store",
                ["distribution"] = "Peer-Distro",
                ["user"] = "peer-user",
                ["configPath"] = "/var/lib/peer/config.json",
                ["launch"] = new JsonObject
                {
                    ["distribution"] = "Launch-Distro",
                    ["user"] = "launch-user",
                    ["executablePath"] = "/opt/rotation/claude-code-account-rotation",
                    ["port"] = 48216,
                },
            },
            new JsonObject
            {
                ["side"] = "distro-only",
                ["baseAddress"] = "http://127.0.0.1:48214",
                ["storePathFromPeer"] = "/mnt/c/store",
                ["distribution"] = "Only-Distro",
                ["configPath"] = "/var/lib/half/config.json",
            },
            new JsonObject
            {
                ["side"] = "user-only",
                ["baseAddress"] = "http://127.0.0.1:48215",
                ["storePathFromPeer"] = "/mnt/c/store",
                ["user"] = "only-user",
            },
        ];

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(new JsonObject { ["peers"] = peers }.ToJsonString());

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        IReadOnlyList<PeerConfiguration> loadedPeers = loaded.Value.Peers.ShouldNotBeNull();
        loadedPeers.Count.ShouldBe(5);

        PeerConfiguration manual = loadedPeers[0];
        manual.Launch.ShouldBeNull();
        manual.Distribution.ShouldBe("Manual-Distro");
        manual.User.ShouldBe("manual-user");
        manual.ConfigPath.ShouldBe("/var/lib/manual/config.json");
        manual.FollowerIdentity.ShouldBe(new PeerFollowerIdentity("Manual-Distro", "manual-user", "/var/lib/manual/config.json"));

        PeerConfiguration both = loadedPeers[1];
        both.Distribution.ShouldBe("Peer-Distro");
        both.User.ShouldBe("peer-user");
        both.ConfigPath.ShouldBe("/var/lib/peer/config.json");
        both.Launch.ShouldNotBeNull();
        both.FollowerIdentity.ShouldBe(new PeerFollowerIdentity("Launch-Distro", "launch-user", "/var/lib/launch/config.json"));

        loadedPeers[2].FollowerIdentity.ShouldBe(new PeerFollowerIdentity("Launch-Distro", "launch-user", null));

        PeerConfiguration distributionOnly = loadedPeers[3];
        distributionOnly.Side.Value.ShouldBe("distro-only");
        distributionOnly.Distribution.ShouldBeNull();
        distributionOnly.User.ShouldBeNull();
        distributionOnly.ConfigPath.ShouldBe("/var/lib/half/config.json");
        distributionOnly.FollowerIdentity.ShouldBeNull();

        PeerConfiguration userOnly = loadedPeers[4];
        userOnly.Side.Value.ShouldBe("user-only");
        userOnly.Distribution.ShouldBeNull();
        userOnly.User.ShouldBeNull();
        userOnly.FollowerIdentity.ShouldBeNull();
    }

    [Fact]
    public async Task PeerLevelIdentityIsWrittenBesideLaunch()
    {
        string path = Path.Combine(_root, "written-peers", "config.json");
        PeerConfiguration manual = new(
            new SideName("manual"),
            new Uri("http://127.0.0.1:48212"),
            "/mnt/c/store",
            Distribution: "Manual-Distro",
            User: "manual-user",
            ConfigPath: "/var/lib/manual/config.json");
        PeerConfiguration launched = new(
            new SideName("launched"),
            new Uri("http://127.0.0.1:48213"),
            "/mnt/c/store",
            new PeerLaunch("Launch-Distro", "launch-user", "/opt/rotation/claude-code-account-rotation", 48213, "/var/lib/launch/config.json"),
            "Peer-Distro",
            "peer-user",
            "/var/lib/peer/config.json");

        Result<ClaudeCodeAccountRotationConfiguration, string> created = await ConfigurationFile.LoadOrCreateAsync(
            path,
            Defaults() with { Peers = [manual, launched] },
            TestContext.Current.CancellationToken);
        created.IsSuccess.ShouldBeTrue(created.IsFailure ? created.Error : "");

        JsonArray written = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!["peers"]!.AsArray();
        written[0]!["distribution"]!.GetValue<string>().ShouldBe("Manual-Distro");
        written[0]!["user"]!.GetValue<string>().ShouldBe("manual-user");
        written[0]!["configPath"]!.GetValue<string>().ShouldBe("/var/lib/manual/config.json");
        written[0]!["launch"].ShouldBeNull();
        written[1]!["distribution"]!.GetValue<string>().ShouldBe("Peer-Distro");
        written[1]!["user"]!.GetValue<string>().ShouldBe("peer-user");
        written[1]!["configPath"]!.GetValue<string>().ShouldBe("/var/lib/peer/config.json");
        written[1]!["launch"]!["distribution"]!.GetValue<string>().ShouldBe("Launch-Distro");
        written[1]!["launch"]!["user"]!.GetValue<string>().ShouldBe("launch-user");
        written[1]!["launch"]!["configPath"]!.GetValue<string>().ShouldBe("/var/lib/launch/config.json");

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), TestContext.Current.CancellationToken);
        IReadOnlyList<PeerConfiguration> loadedPeers = loaded.Value.Peers.ShouldNotBeNull();
        loadedPeers[0].FollowerIdentity.ShouldBe(new PeerFollowerIdentity("Manual-Distro", "manual-user", "/var/lib/manual/config.json"));
        loadedPeers[1].FollowerIdentity.ShouldBe(new PeerFollowerIdentity("Launch-Distro", "launch-user", "/var/lib/launch/config.json"));
    }

    [Fact]
    public async Task StoreSharedTurnsTheSharedStoreOnAndNothingElseDoes()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("""{"store": {"shared": true}}""");

        loaded.Value.SharedStore.ShouldBeTrue();
    }

    [Fact]
    public async Task AFileWithNoStoreSectionKeepsTheStoreUnshared()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("""{"listenPort": 5000}""");

        loaded.Value.SharedStore.ShouldBeFalse();
    }

    [Fact]
    public async Task AStoreSectionThatIsNotABooleanKeepsTheDefault()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("""{"store": {"shared": "yes please"}}""");

        loaded.Value.SharedStore.ShouldBeFalse();
    }

    [Fact]
    public async Task AnExistingFileOverridesDefaultsKeyByKey()
    {
        ClaudeCodeAccountRotationConfiguration loaded = (await _workspace.LoadAsync("""{"listenPort": 5000, "refreshLockWaitSeconds": 3, "claudeExecutable": "tools/claude.exe"}""")).Value;

        loaded.ListenPort.ShouldBe(5000);
        loaded.RefreshLockWaitBound.ShouldBe(TimeSpan.FromSeconds(3));
        loaded.ClaudeExecutable.ShouldBe("tools/claude.exe");
        loaded.ProfilesRoot.ShouldBe(Defaults().ProfilesRoot);
    }

    [Fact]
    public async Task AMalformedFileIsRefusedNamingThePath()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("{ not json");

        loaded.IsFailure.ShouldBeTrue();
        loaded.Error.ShouldContain(_workspace.ConfigPath);
    }

    [Theory]
    [InlineData("\\Folder\\claude-remote-control")]
    [InlineData("Folder/claude-remote-control")]
    [InlineData("claude-*")]
    [InlineData("claude-remote-c?ntrol")]
    [InlineData("claude-[r]emote-control")]
    [InlineData("claude-remote-control]")]
    public void ARemoteControlTaskWithAPathOrWildcardIsRefused(string task)
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults() with { RemoteControlTask = task };

        Result<Unit, string> verdict = _workspace.Validate(configuration);

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldContain("remoteControlTask must be the name of a task in the Task Scheduler root folder");
    }

    [Theory]
    [InlineData("claude-remote-control")]
    [InlineData("my remote control")]
    [InlineData(null)]
    public void ARootFolderTaskNameOrNoTaskIsAccepted(string? task)
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults() with { RemoteControlTask = task };

        Result<Unit, string> verdict = _workspace.Validate(configuration);

        (verdict.IsFailure ? verdict.Error : string.Empty).ShouldNotContain("remoteControlTask");
    }

    [Fact]
    public void AProfilesRootOnAnotherVolumeIsRefusedNamingBothPaths()
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults();
        string VolumeOf(string path) => path.StartsWith(configuration.ProfilesRoot, StringComparison.Ordinal) ? "E:" : "C:";

        Result<Unit, string> verdict = ConfigurationValidator.Validate(configuration, _home, VolumeOf, static _ => null);

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldContain(configuration.ProfilesRoot);
        verdict.Error.ShouldContain(configuration.LiveConfigDirectory);
    }

    [Fact]
    public void TheVolumeResolverPutsADirectoryAndItsChildOnOneVolume()
    {
        string parent = Path.GetTempPath();
        string child = Path.Combine(parent, "claude-code-account-rotation-volume-probe", "live");

        string? volume = ConfigurationValidator.VolumeOf(parent);

        volume.ShouldNotBeNull();
        ConfigurationValidator.VolumeOf(child).ShouldBe(volume);
    }

    [Fact]
    public void AProfilesRootInsideTheLiveDirectoryIsRefused()
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults() with { ProfilesRoot = Path.Combine(_home, ".claude", "profiles") };

        _workspace.Validate(configuration).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void AProfilesRootThatIsTheHomeRootIsRefused()
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults() with { ProfilesRoot = _home };

        _workspace.Validate(configuration).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void AProfilesRootUnderASyncFolderIsRefused()
    {
        string oneDrive = Path.Combine(_home, "OneDrive");
        ClaudeCodeAccountRotationConfiguration configuration = Defaults() with { ProfilesRoot = Path.Combine(oneDrive, "profiles") };
        string? Environment(string name) => name == "OneDrive" ? oneDrive : null;

        Result<Unit, string> verdict = ConfigurationValidator.Validate(configuration, _home, static _ => "C:", Environment);

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldContain("OneDrive");
    }

    [Fact]
    public void ADropboxFolderUnderTheProfileIsRefusedWithoutAnyVariable()
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults() with { ProfilesRoot = Path.Combine(_home, "Dropbox", "claude-profiles") };

        _workspace.Validate(configuration).Error.ShouldContain("Dropbox");
    }

    [Fact]
    public void AnAppDataDirectoryOnAnotherVolumeIsRefused()
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults();
        string VolumeOf(string path) => path.StartsWith(configuration.AppDataDirectory, StringComparison.Ordinal) ? "E:" : "C:";

        Result<Unit, string> verdict = ConfigurationValidator.Validate(configuration, _home, VolumeOf, static _ => null);

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldContain(configuration.AppDataDirectory);
    }

    [Fact]
    public void AnAppDataDirectoryUnderASyncFolderIsRefused()
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults() with { AppDataDirectory = Path.Combine(_home, "OneDrive", "claude-code-account-rotation") };

        Result<Unit, string> verdict = _workspace.Validate(configuration);

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldContain("OneDrive");
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Symbolic links are the Unix form of this refusal")]
    public void ASymlinkedProfilesRootIsRefusedWithoutNamingThePath()
    {
        string real = Path.Combine(_root, "real-profiles");
        string link = Path.Combine(_root, "linked-profiles");
        Directory.CreateDirectory(real);
        Directory.CreateSymbolicLink(link, real);

        string refusal = RefusalWithoutPaths(Defaults() with { ProfilesRoot = link }, link, real);

        refusal.ShouldContain("symbolic link");
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "Junctions are a Windows reparse point")]
    public void AJunctionProfilesRootIsRefusedWithoutNamingThePath()
    {
        string real = Path.Combine(_root, "real-profiles");
        string junction = Path.Combine(_root, "junction-profiles");
        Directory.CreateDirectory(real);
        CreateJunctionOrSkip(junction, real);

        string refusal = RefusalWithoutPaths(Defaults() with { ProfilesRoot = junction }, junction, real);

        refusal.ShouldContain("junction");
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Symbolic links are the Unix form of this refusal")]
    public void ASymlinkedAppDataDirectoryIsRefusedWithoutNamingThePath()
    {
        string real = Path.Combine(_root, "real-app");
        string link = Path.Combine(_root, "linked-app");
        Directory.CreateDirectory(real);
        Directory.CreateSymbolicLink(link, real);

        string refusal = RefusalWithoutPaths(Defaults() with { AppDataDirectory = link }, link, real);

        refusal.ShouldContain("app data directory");
        refusal.ShouldContain("symbolic link");
    }

    [Fact(SkipUnless = nameof(OnWindows), Skip = "Junctions are a Windows reparse point")]
    public void AJunctionAppDataDirectoryIsRefusedWithoutNamingThePath()
    {
        string real = Path.Combine(_root, "real-app");
        string junction = Path.Combine(_root, "junction-app");
        Directory.CreateDirectory(real);
        CreateJunctionOrSkip(junction, real);

        string refusal = RefusalWithoutPaths(Defaults() with { AppDataDirectory = junction }, junction, real);

        refusal.ShouldContain("app data directory");
        refusal.ShouldContain("junction");
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Symbolic links are the Unix form of this refusal")]
    public void AProfilesRootReachedThroughALinkIntoASyncFolderIsRefused()
    {
        string dropbox = Path.Combine(_home, "Dropbox", "claude-profiles");
        Directory.CreateDirectory(dropbox);
        string via = Path.Combine(_root, "via-home");
        Directory.CreateSymbolicLink(via, _home);

        Result<Unit, string> verdict = _workspace.Validate(Defaults() with { ProfilesRoot = Path.Combine(via, "Dropbox", "claude-profiles") });

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldContain("Dropbox");
    }

    [Fact(SkipUnless = nameof(HasTwoVolumes), Skip = "Needs two mount points, which only the Unix legs have")]
    public void AProfilesRootReachedThroughALinkOntoAnotherVolumeIsRefused()
    {
        string remote = Path.Combine("/dev/shm", "ccar-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(remote);
        try
        {
            Directory.CreateDirectory(Path.Combine(remote, "profiles"));
            string link = Path.Combine(_root, "other-volume");
            Directory.CreateSymbolicLink(link, remote);

            Result<Unit, string> verdict = ConfigurationValidator.Validate(
                Defaults() with { ProfilesRoot = Path.Combine(link, "profiles") },
                _home,
                ConfigurationValidator.VolumeOf,
                static _ => null);

            verdict.IsFailure.ShouldBeTrue();
            verdict.Error.ShouldContain("same volume");
        }
        finally
        {
            Directory.Delete(remote, recursive: true);
        }
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Symbolic links are the Unix form of this refusal")]
    public void ADanglingProfilesRootIsRefusedWithoutNamingThePath()
    {
        string link = Path.Combine(_root, "dangling-profiles");
        Directory.CreateSymbolicLink(link, Path.Combine(_root, "missing-profiles"));

        Result<Unit, string> verdict = _workspace.Validate(Defaults() with { ProfilesRoot = link });

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldContain("missing");
        verdict.Error.ShouldNotContain(link);
    }

    [Theory]
    [InlineData("Dropbox (Personal)")]
    [InlineData("OneDrive - Contoso")]
    [InlineData("My Drive")]
    [InlineData("iCloudDrive")]
    [InlineData("Box")]
    public void ASyncFolderIsRecognizedByItsPrefixWhateverTheSuffix(string folderName)
    {
        ClaudeCodeAccountRotationConfiguration configuration = Defaults() with { ProfilesRoot = Path.Combine(_home, folderName, "claude-profiles") };

        Result<Unit, string> verdict = _workspace.Validate(configuration);

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldContain(folderName);
    }

    [Fact]
    public void TheDefaultsThemselvesValidate()
    {
        _workspace.Validate(Defaults()).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task AnEphemeralPortPrintsTheDashboardUrlAndServesIt()
    {
        string live = Path.Combine(_root, "live");
        string profiles = Path.Combine(_root, "profiles");
        string appData = Path.Combine(_root, "appdata-serve");
        Directory.CreateDirectory(live);
        Directory.CreateDirectory(profiles);
        Directory.CreateDirectory(appData);
        string configPath = Path.Combine(appData, "config.json");
        await File.WriteAllTextAsync(
            configPath,
            new JsonObject
            {
                ["liveConfigDirectory"] = live,
                ["stateFilePath"] = Path.Combine(_root, ".claude.json"),
                ["profilesRoot"] = profiles,
                ["appDataDirectory"] = appData,
                ["listenPort"] = 48211,
                ["store"] = new JsonObject { ["shared"] = false },
            }.ToJsonString(),
            TestContext.Current.CancellationToken);

        using Process process = new();
        process.StartInfo = new ProcessStartInfo(FollowerProcess.ExecutablePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        process.StartInfo.ArgumentList.Add("--config");
        process.StartInfo.ArgumentList.Add(configPath);
        process.StartInfo.ArgumentList.Add("--port");
        process.StartInfo.ArgumentList.Add("0");
        process.StartInfo.Environment["CLAUDE_CONFIG_DIR"] = live;
        process.Start().ShouldBeTrue();

        StringBuilder output = new();
        TaskCompletionSource<string> dashboard = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        Task stdout = ReadLinesAsync(process.StandardOutput, output, dashboard, cancellationToken);
        Task stderr = ReadLinesAsync(process.StandardError, output, dashboard, cancellationToken);
        string? token = null;
        try
        {
            string? url = await WaitForDashboardAsync(process, dashboard, cancellationToken);
            url.ShouldNotBeNull(Text(output));
            url.ShouldStartWith("http://127.0.0.1:");
            token = (await File.ReadAllLinesAsync(Path.Combine(appData, "instance.url"), cancellationToken))[1].Trim();

            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage response = await client.GetAsync(new Uri(url + "/api/dashboard"), cancellationToken);
            ((int)response.StatusCode).ShouldBe(200, Text(output));

            (await DetachedLeader.ProbeAsync(url, token, cancellationToken)).ShouldBeTrue(Text(output));
            (await DetachedLeader.ProbeAsync(url, "not-this-instance", cancellationToken)).ShouldBeFalse();

            using HttpRequestMessage boundOrigin = new(HttpMethod.Post, new Uri(url + "/api/accounts/not-an-email/switch"));
            boundOrigin.Headers.TryAddWithoutValidation(SameOriginMutationFilter.HeaderName, "1");
            boundOrigin.Headers.TryAddWithoutValidation("Origin", url);
            using HttpResponseMessage posted = await client.SendAsync(boundOrigin, cancellationToken);
            ((int)posted.StatusCode).ShouldBe(400, Text(output));

            int boundPort = new Uri(url).Port;
            if (boundPort != 48211)
            {
                using HttpRequestMessage configuredOrigin = new(HttpMethod.Post, new Uri(url + "/api/accounts/not-an-email/switch"));
                configuredOrigin.Headers.TryAddWithoutValidation(SameOriginMutationFilter.HeaderName, "1");
                configuredOrigin.Headers.TryAddWithoutValidation("Origin", "http://127.0.0.1:48211");
                using HttpResponseMessage rejected = await client.SendAsync(configuredOrigin, cancellationToken);
                ((int)rejected.StatusCode).ShouldBe(403, Text(output));
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            await stdout;
            await stderr;
            if (token is not null)
            {
                Text(output).ShouldNotContain(token);
            }
        }
    }

    private static async Task ReadLinesAsync(StreamReader reader, StringBuilder output, TaskCompletionSource<string> dashboard, CancellationToken cancellationToken)
    {
        const string prefix = "Dashboard: ";
        try
        {
            while (await reader.ReadLineAsync(cancellationToken) is string line)
            {
                lock (output)
                {
                    output.AppendLine(line);
                }

                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    dashboard.TrySetResult(line[prefix.Length..]);
                }
            }
        }
        catch (OperationCanceledException exception)
        {
            _ = exception;
        }
    }

    private static string Text(StringBuilder output)
    {
        lock (output)
        {
            return output.ToString();
        }
    }

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Test helper awaits a TaskCompletionSource signaled by the concurrent stdout reader task; no UI SynchronizationContext exists.")]
    private static async Task<string?> WaitForDashboardAsync(Process process, TaskCompletionSource<string> dashboard, CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            Task exit = process.WaitForExitAsync(linked.Token);
            Task winner = await Task.WhenAny(dashboard.Task, exit);
            if (winner == dashboard.Task)
            {
                return await dashboard.Task;
            }

            await exit;
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        return dashboard.Task.IsCompleted ? await dashboard.Task : null;
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "Symbolic links are the Unix form of this cleanup")]
    public void DeleteTreeUnlinksADirectorySymlinkWithoutDeletingItsTarget()
    {
        string target = Path.Combine(_root, "link-target");
        Directory.CreateDirectory(target);
        string kept = Path.Combine(target, "keep.txt");
        File.WriteAllText(kept, "keep");
        string parent = Path.Combine(_root, "link-parent");
        Directory.CreateDirectory(parent);
        Directory.CreateSymbolicLink(Path.Combine(parent, "via"), target);

        WindowsJunction.DeleteTree(parent);

        File.Exists(kept).ShouldBeTrue();
        Directory.Exists(parent).ShouldBeFalse();
    }

    [Fact]
    public async Task LegacyConfigOmittingTierPolicyKeysLoadsWithDefaultsAndValidates()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("{}");
        Result<Unit, string> validated = _workspace.Validate(loaded.Value);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        loaded.Value.AdmittedSubscriptionTiers.ShouldBeNull();
        loaded.Value.AdmittedRateLimitTiers.ShouldBeNull();
        validated.IsSuccess.ShouldBeTrue(validated.IsFailure ? validated.Error : "");
    }

    [Fact]
    public async Task CustomConsumerTierPolicyKeysLoadAndValidateCleanly()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("""{"admittedSubscriptionTiers":["max","ultra","consumer_plus"],"admittedRateLimitTiers":["claude_max","claude_ultra"]}""");
        Result<Unit, string> validated = _workspace.Validate(loaded.Value);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        loaded.Value.AdmittedSubscriptionTiers.ShouldBe(["max", "ultra", "consumer_plus"]);
        loaded.Value.AdmittedRateLimitTiers.ShouldBe(["claude_max", "claude_ultra"]);
        validated.IsSuccess.ShouldBeTrue(validated.IsFailure ? validated.Error : "");
    }

    [Theory]
    [InlineData("""{"admittedSubscriptionTiers":"max"}""")]
    [InlineData("""{"admittedSubscriptionTiers":[123]}""")]
    [InlineData("""{"admittedRateLimitTiers":"claude_max"}""")]
    [InlineData("""{"admittedRateLimitTiers":[true]}""")]
    public async Task MalformedTierPolicyArraysFailOnLoad(string json)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);

        loaded.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("""{"admittedSubscriptionTiers":["max","team"]}""")]
    [InlineData("""{"admittedSubscriptionTiers":["enterprise"]}""")]
    [InlineData("""{"admittedSubscriptionTiers":[]}""")]
    [InlineData("""{"admittedSubscriptionTiers":["max","   "]}""")]
    [InlineData("""{"admittedRateLimitTiers":["claude_team"]}""")]
    [InlineData("""{"admittedRateLimitTiers":["default_claude_enterprise_5x"]}""")]
    [InlineData("""{"admittedRateLimitTiers":[]}""")]
    [InlineData("""{"admittedRateLimitTiers":["claude_max",""]}""")]
    public async Task CommercialEmptyOrBlankTierPoliciesFailClosedInValidation(string json)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");

        Result<Unit, string> validated = _workspace.Validate(loaded.Value);

        validated.IsFailure.ShouldBeTrue();
    }

    public void Dispose() => _workspace.Dispose();

    private static void CreateJunctionOrSkip(string junction, string target)
    {
        if (!WindowsJunction.TryCreate(junction, target))
        {
            Assert.Skip("This process cannot create a directory junction.");
        }
    }

    private string RefusalWithoutPaths(ClaudeCodeAccountRotationConfiguration configuration, string link, string real)
    {
        Result<Unit, string> verdict = _workspace.Validate(configuration);

        verdict.IsFailure.ShouldBeTrue();
        verdict.Error.ShouldNotContain(link);
        verdict.Error.ShouldNotContain(real);
        return verdict.Error;
    }
}
