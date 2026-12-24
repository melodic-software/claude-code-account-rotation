using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class ExtraTokenSecretsConfigurationTests : IDisposable
{
    private readonly ConfigurationWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task AFileWithoutTheKeyGetsTheSharedReviewTokenAndTheFallback()
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync("{}");

        loaded.Value.ExtraTokenSecrets.ShouldBe(["CLAUDE_CODE_OAUTH_TOKEN", "FALLBACK_CLAUDE_CODE_OAUTH_TOKEN"]);
    }

    [Fact]
    public async Task AListReplacesTheDefaultsAndAnEmptyOneTurnsThemOff()
    {
        (await _workspace.LoadAsync("""{"extraTokenSecrets": [" SPARE_CLAUDE_CODE_OAUTH_TOKEN "]}""")).Value.ExtraTokenSecrets.ShouldBe(["SPARE_CLAUDE_CODE_OAUTH_TOKEN"]);
        (await _workspace.LoadAsync("""{"extraTokenSecrets": []}""")).Value.ExtraTokenSecrets.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("\"FALLBACK_CLAUDE_CODE_OAUTH_TOKEN\"")]
    [InlineData("[7]")]
    public async Task AValueThatIsNotAListOfNamesIsRefused(string value) =>
        (await _workspace.LoadAsync("{\"extraTokenSecrets\": " + value + "}")).Error.ShouldContain("extraTokenSecrets that is not an array of secret names");

    [Theory]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("has space")]
    [InlineData("--org=evil")]
    public void ANameGitHubWouldRefuseFailsValidation(string name) =>
        _workspace.Validate(_workspace.Defaults() with { ExtraTokenSecrets = [name] })
            .Error.ShouldContain("extraTokenSecrets");
}
