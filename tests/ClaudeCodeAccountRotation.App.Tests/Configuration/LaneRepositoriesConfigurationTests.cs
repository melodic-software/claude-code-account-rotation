using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class LaneRepositoriesConfigurationTests : IDisposable
{
    private const string Release220Template = """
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
          "remoteControlTask": "claude-remote-control"
        }
        """;

    private readonly ConfigurationWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task A220FileWithoutTheKeyLoadsUnchangedWithNoLaneRepositories()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(Release220Template);

        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : "");
        (loaded.Value.LaneRepositories ?? []).ShouldBeEmpty();
        loaded.Value.RemoteControlTask.ShouldBe("claude-remote-control");
        loaded.Value.ListenPort.ShouldBe(48211);
        (await File.ReadAllTextAsync(_workspace.ConfigPath, TestContext.Current.CancellationToken)).ShouldBe(Release220Template);
    }

    [Fact]
    public async Task EntriesAreTrimmedAndBlanksSkipped()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("""{"laneRepositories": [" octo/lanes ", "", "octo/other"]}""");

        loaded.Value.LaneRepositories.ShouldBe(["octo/lanes", "octo/other"]);
    }

    [Theory]
    [InlineData("\"octo/lanes\"")]
    [InlineData("{\"repository\": \"octo/lanes\"}")]
    [InlineData("[\"octo/lanes\", 7]")]
    [InlineData("[\"octo/lanes\", null]")]
    [InlineData("[[\"octo/lanes\"]]")]
    public async Task AValueThatIsNotAnArrayOfStringsIsRefused(string value)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("{\"laneRepositories\": " + value + "}");

        loaded.Error.ShouldContain("laneRepositories that is not an array of owner/name strings");
    }

    [Fact]
    public async Task ANullValueLoadsAsNoLaneRepositories()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("""{"laneRepositories": null}""");

        (loaded.Value.LaneRepositories ?? []).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("octo")]
    [InlineData("octo/..")]
    [InlineData("octo/.")]
    [InlineData("../octo")]
    [InlineData("octo/lanes/actions")]
    [InlineData("octo/lanes?x=1")]
    public void AnEntryThatIsNotARepositoryIsRefused(string repository)
    {
        ClaudeCodeAccountRotationConfiguration configuration = _workspace.Defaults() with { LaneRepositories = [repository] };

        Result<Unit, string> verdict = _workspace.Validate(configuration);

        verdict.Error.ShouldContain("laneRepositories entries are written owner/name");
    }

    [Theory]
    [InlineData("octo/lanes")]
    [InlineData("melodic-software/claude-code-account-rotation")]
    [InlineData("octo/a.b_c-d")]
    public void ARepositoryNameIsAccepted(string repository)
    {
        ClaudeCodeAccountRotationConfiguration configuration = _workspace.Defaults() with { LaneRepositories = [repository] };

        Result<Unit, string> verdict = _workspace.Validate(configuration);

        (verdict.IsFailure ? verdict.Error : string.Empty).ShouldNotContain("laneRepositories");
    }
}
