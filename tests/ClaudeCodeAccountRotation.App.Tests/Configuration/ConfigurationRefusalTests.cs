using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class ConfigurationRefusalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    public ConfigurationRefusalTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("[]", " is not a JSON object")]
    [InlineData("""{"laneRepositories": [null]}""", " has laneRepositories that is not an array of owner/name strings")]
    [InlineData("""{"extraTokenSecrets": {}}""", " has extraTokenSecrets that is not an array of secret names")]
    [InlineData("""{"laneCatalog": []}""", " has laneCatalog that is not an object with repository and path strings (and an optional ref string)")]
    [InlineData("""{"apiKeyAutoRotation": []}""", " has apiKeyAutoRotation that is not an object with an optional enabled boolean and pollIntervalMinutes integer")]
    [InlineData("""{"admittedSubscriptionTiers": [1]}""", " has admittedSubscriptionTiers that is not an array of strings")]
    [InlineData("""{"admittedRateLimitTiers": "max"}""", " has admittedRateLimitTiers that is not an array of strings")]
    public async Task ARefusalNamesTheFileAndTheProblem(string json, string problem)
    {
        string path = Path.Combine(_root, "config.json");
        await File.WriteAllTextAsync(path, json, TestContext.Current.CancellationToken);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(
            path,
            ConfigurationDefaults.ForUser(_root, Path.Combine(_root, "local"), null),
            TestContext.Current.CancellationToken);

        loaded.Error.ShouldBe("the configuration file " + path + problem);
    }
}
