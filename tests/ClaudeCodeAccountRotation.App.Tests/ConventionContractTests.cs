using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeCodeAccountRotation.App.Tests;

public sealed partial class ConventionContractTests
{
    [Fact]
    public void DotnetEcosystemSdkPinMatchesGlobalJson()
    {
        string root = LocateRepositoryRoot();
        using var globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        string expectedSdk = globalJson.RootElement.GetProperty("sdk").GetProperty("version").GetString()!;

        string dotnetYaml = File.ReadAllText(Path.Combine(root, "docs", "conventions", "ecosystems", "dotnet.yaml"));
        Match match = DotnetSdkPinPattern().Match(dotnetYaml);
        match.Success.ShouldBeTrue("dotnet.yaml should pin dotnet-sdk matching global.json");
        match.Groups[1].Value.ShouldBe(expectedSdk);
    }

    [Fact]
    public void AgentInstructionFilesStayWithinAutomationContextBudget()
    {
        string root = LocateRepositoryRoot();
        using var automationJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "automation.json")));
        int budgetKb = automationJson.RootElement
            .GetProperty("checks")
            .GetProperty("ratchets")
            .GetProperty("contextBudgetsKb")
            .GetProperty("AGENTS.md")
            .GetInt32();
        int maxBytes = budgetKb * 1024;

        byte[] agentsBytes = File.ReadAllBytes(Path.Combine(root, "AGENTS.md"));
        byte[] claudeBytes = File.ReadAllBytes(Path.Combine(root, "CLAUDE.md"));

        agentsBytes.Length.ShouldBeLessThanOrEqualTo(maxBytes);
        claudeBytes.Length.ShouldBeLessThanOrEqualTo(maxBytes);
    }

    [Fact]
    public void EcosystemRecordsDoNotDuplicateDriftingClaudeCliVersionPin()
    {
        string root = LocateRepositoryRoot();
        using var cliPkg = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "eng", "claude-cli", "package.json")));
        string cliVersion = cliPkg.RootElement.GetProperty("dependencies").GetProperty("@anthropic-ai/claude-code").GetString()!;
        cliVersion.ShouldNotBeNullOrWhiteSpace();

        string dotnetYaml = File.ReadAllText(Path.Combine(root, "docs", "conventions", "ecosystems", "dotnet.yaml"));
        dotnetYaml.ShouldNotContain("claude-code:");
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ClaudeCodeAccountRotation.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing ClaudeCodeAccountRotation.slnx.");
    }

    [GeneratedRegex(@"^\s*dotnet-sdk:\s*""([^""]+)""", RegexOptions.Multiline)]
    private static partial Regex DotnetSdkPinPattern();
}
