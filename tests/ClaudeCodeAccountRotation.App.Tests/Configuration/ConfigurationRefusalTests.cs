using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class ConfigurationRefusalTests : IDisposable
{
    private readonly ConfigurationWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Theory]
    [InlineData("[]", "JSON object")]
    [InlineData("""{"apiKeyAutoRotation": []}""", "apiKeyAutoRotation")]
    public async Task ARefusalNamesTheFileAndTheProblem(string json, string problem)
    {
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);

        loaded.Error.ShouldContain(_workspace.ConfigPath);
        loaded.Error.ShouldContain(problem);
    }
}
