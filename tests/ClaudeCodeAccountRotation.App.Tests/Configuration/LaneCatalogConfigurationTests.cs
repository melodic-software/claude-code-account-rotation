using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class LaneCatalogConfigurationTests : IDisposable
{
    private const string Release250Template = """
        {
          "liveConfigDirectory": null,
          "stateFilePath": null,
          "profilesRoot": null,
          "appDataDirectory": null,
          "listenPort": 48211,
          "refreshLockWaitSeconds": 10,
          "claudeExecutable": null,
          "userAgentProductToken": "claude-code-account-rotation",
          "browserExecutables": null,
          "store": {
            "shared": false
          },
          "role": "leader",
          "mailbox": null,
          "peers": null,
          "remoteControlTask": "claude-remote-control",
          "laneRepositories": null
        }
        """;

    private readonly ConfigurationWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private Result<Unit, string> Validate(LaneCatalogSource source) =>
        _workspace.Validate(_workspace.Defaults() with { LaneCatalog = source });

    [Fact]
    public async Task A250FileWithoutTheKeyLoadsUnchangedWithNoCatalog()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(Release250Template);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        loaded.Value.LaneCatalog.ShouldBeNull();
        (await File.ReadAllTextAsync(_workspace.ConfigPath, TestContext.Current.CancellationToken)).ShouldBe(Release250Template);
    }

    [Fact]
    public async Task TheCatalogNamesItsRepositoryPathAndRef()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(
            """{"laneCatalog": {"repository": " melodic-software/claude-code-plugins ", "path": ".github/lane-funding.json", "ref": "feat/lane-funding-catalog"}}""");

        loaded.Value.LaneCatalog.ShouldBe(new LaneCatalogSource("melodic-software/claude-code-plugins", ".github/lane-funding.json", "feat/lane-funding-catalog"));
    }

    [Fact]
    public async Task ACatalogWithNoRefReadsTheDefaultBranch()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("""{"laneCatalog": {"repository": "octo/lanes", "path": "lane-funding.json"}}""");

        loaded.Value.LaneCatalog.ShouldBe(new LaneCatalogSource("octo/lanes", "lane-funding.json", null));
    }

    [Theory]
    [InlineData("\"octo/lanes\"")]
    [InlineData("[]")]
    [InlineData("{\"repository\": \"octo/lanes\"}")]
    [InlineData("{\"path\": \"lane-funding.json\"}")]
    [InlineData("{\"repository\": 7, \"path\": \"lane-funding.json\"}")]
    [InlineData("{\"repository\": \"octo/lanes\", \"path\": \"lane-funding.json\", \"ref\": 7}")]
    public async Task AValueThatIsNotACatalogSourceIsRefused(string value)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("{\"laneCatalog\": " + value + "}");

        loaded.Error.ShouldContain("laneCatalog that is not an object with repository and path strings");
    }

    [Theory]
    [InlineData("octo", "lane-funding.json", null)]
    [InlineData("octo/..", "lane-funding.json", null)]
    [InlineData("octo/lanes", "../lane-funding.json", null)]
    [InlineData("octo/lanes", "/lane-funding.json", null)]
    [InlineData("octo/lanes", "a/./lane-funding.json", null)]
    [InlineData("octo/lanes", "lane funding.json", null)]
    [InlineData("octo/lanes", "lane-funding.json?ref=x", null)]
    [InlineData("octo/lanes", "lane-funding.json", "main&x=1")]
    [InlineData("octo/lanes", "lane-funding.json", "a/../b")]
    [InlineData("octo/lanes", "lane-funding.json", "-main")]
    public void APartThatCouldLeaveTheContentsPathIsRefused(string repository, string path, string? reference) =>
        Validate(new LaneCatalogSource(repository, path, reference)).Error.ShouldContain("laneCatalog");

    [Theory]
    [InlineData("melodic-software/claude-code-plugins", ".github/lane-funding.json", null)]
    [InlineData("octo/lanes", "lane-funding.json", "feat/lane-funding-catalog")]
    [InlineData("octo/lanes", "a/b_c-d.json", "v2.5.0")]
    public void ACatalogSourceIsAccepted(string repository, string path, string? reference)
    {
        Result<Unit, string> verdict = Validate(new LaneCatalogSource(repository, path, reference));

        (verdict.IsFailure ? verdict.Error : string.Empty).ShouldNotContain("laneCatalog");
    }

    [Fact]
    public async Task TokenOnlyRolePrefixesRoundTripAndValidate()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(
            """{"tokenOnlyRolePrefixes": [" REVIEWS ", "ISSUE_LANE"]}""");

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : string.Empty);
        loaded.Value.TokenOnlyRolePrefixes.ShouldBe(["REVIEWS", "ISSUE_LANE"]);
        _workspace.Validate(loaded.Value).IsSuccess.ShouldBeTrue();

        Result<ClaudeCodeAccountRotationConfiguration, string> allKeyed = await _workspace.LoadAsync(
            """{"tokenOnlyRolePrefixes": []}""");
        allKeyed.IsSuccess.ShouldBeTrue(allKeyed.IsFailure ? allKeyed.Error : string.Empty);
        allKeyed.Value.TokenOnlyRolePrefixes.ShouldBeEmpty();
        _workspace.Validate(allKeyed.Value).IsSuccess.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { TokenOnlyRolePrefixes = ["9INVALID"] })
            .Error.ShouldContain("tokenOnlyRolePrefixes");

        foreach (string blankJson in new[] { """{"tokenOnlyRolePrefixes": [""]}""", """{"tokenOnlyRolePrefixes": [" "]}""" })
        {
            Result<ClaudeCodeAccountRotationConfiguration, string> blankLoaded = await _workspace.LoadAsync(blankJson);
            blankLoaded.IsSuccess.ShouldBeTrue(blankLoaded.IsFailure ? blankLoaded.Error : string.Empty);
            blankLoaded.Value.TokenOnlyRolePrefixes.ShouldBe([""]);
            _workspace.Validate(blankLoaded.Value).Error.ShouldContain("tokenOnlyRolePrefixes");
        }
    }
}
