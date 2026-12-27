using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Cli;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Sandbox;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed partial class ConfigurationSwitchDerivationContractTests
{
    private const string SyntheticCatalogJson = """
        {
          "schemaVersion": 1,
          "switches": [
            {
              "name": "SYNTHETIC_ORG_BRAKE_ENABLED",
              "scope": "organization",
              "kind": "safety-brake",
              "polarity": "enabled",
              "failClosed": true,
              "unsetState": "disabled",
              "activationValue": "true",
              "description": "Synthetic org safety brake."
            },
            {
              "name": "SYNTHETIC_COST_GATE_ENABLED",
              "scope": "organization",
              "kind": "cost-gate",
              "polarity": "enabled",
              "failClosed": true,
              "unsetState": "disabled",
              "activationValue": "true",
              "description": "Synthetic org cost gate."
            },
            {
              "name": "SYNTHETIC_REPO_GATE_ENABLED",
              "scope": "repository",
              "kind": "safety-brake",
              "polarity": "enabled",
              "failClosed": true,
              "unsetState": "disabled",
              "activationValue": "true",
              "description": "Synthetic repo safety gate."
            },
            {
              "name": "SYNTHETIC_REPO_OPT_IN_ENABLED",
              "scope": "repository",
              "kind": "capability-opt-in",
              "polarity": "enabled",
              "failClosed": true,
              "unsetState": "disabled",
              "activationValue": "true",
              "description": "Synthetic repo opt-in."
            },
            {
              "name": "SYNTHETIC_STAGE_OPT_OUT_DISABLED",
              "scope": "repository",
              "overrideScopes": ["organization"],
              "kind": "stage-opt-out",
              "polarity": "disabled",
              "failClosed": false,
              "unsetState": "enabled",
              "activationValue": "true",
              "description": "Synthetic stage opt-out."
            }
          ]
        }
        """;

    [Theory]
    [InlineData("src/ClaudeCodeAccountRotation.App/Sandbox/SandboxScenario.cs")]
    [InlineData("src/ClaudeCodeAccountRotation.App/Cli/CliCommands.Snapshot.cs")]
    [InlineData("src/ClaudeCodeAccountRotation.App/Endpoints/KillSwitches.cs")]
    public void DerivedSwitchConsumersContainZeroHardcodedCanonicalSwitchLiterals(string relativePath)
    {
        string fullPath = Path.Combine(LocateRepositoryRoot(), relativePath);
        string source = File.ReadAllText(fullPath);

        string[] matches = [.. SwitchLiteralPattern().Matches(source).Select(static match => match.Value)];

        matches.ShouldBeEmpty($"{relativePath} must derive switch names from ConfigurationSwitchCatalog rather than hardcoding literals.");
    }

    [Fact]
    public void SyntheticCatalogFlowsIntoSandboxSnapshotAndKillSwitchMetadata()
    {
        ConfigurationSwitchCatalog synthetic = ConfigurationSwitchCatalog.Parse(SyntheticCatalogJson).Value;
        DateTimeOffset now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);

        var sandbox = SandboxScenario.CreateDefault(now, synthetic);
        sandbox.OrgKillSwitches.Select(static sw => (sw.Name, sw.Value)).ShouldBe([
            ("SYNTHETIC_ORG_BRAKE_ENABLED", "true"),
            ("SYNTHETIC_COST_GATE_ENABLED", "false"),
            ("SYNTHETIC_STAGE_OPT_OUT_DISABLED", "false"),
        ]);
        sandbox.RepoOverrides.Select(static r => (r.Repository, r.Name, r.Value)).ShouldBe([
            (sandbox.LaneRepositories[0], "SYNTHETIC_REPO_GATE_ENABLED", "true"),
            (sandbox.LaneRepositories[0], "SYNTHETIC_REPO_OPT_IN_ENABLED", "false"),
            (sandbox.LaneRepositories[1], "SYNTHETIC_STAGE_OPT_OUT_DISABLED", "true"),
        ]);

        JsonObject dashboard = new()
        {
            ["capturedAt"] = "2026-09-07T12:00:00Z",
            ["accounts"] = new JsonArray(),
        };
        JsonObject status = new()
        {
            ["localSide"] = "local",
            ["activeSides"] = new JsonArray(),
        };
        SandboxScenario snapshot = CliSnapshotCommand.RedactToScenario(dashboard, status, switchCatalog: synthetic);
        snapshot.OrgKillSwitches.Select(static sw => (sw.Name, sw.Value)).ShouldBe([
            ("SYNTHETIC_ORG_BRAKE_ENABLED", "true"),
            ("SYNTHETIC_COST_GATE_ENABLED", "false"),
            ("SYNTHETIC_STAGE_OPT_OUT_DISABLED", "false"),
        ]);
        snapshot.RepoOverrides.Select(static r => (r.Repository, r.Name, r.Value)).ShouldBe([
            (snapshot.LaneRepositories[0], "SYNTHETIC_REPO_GATE_ENABLED", "true"),
            (snapshot.LaneRepositories[0], "SYNTHETIC_REPO_OPT_IN_ENABLED", "false"),
            (snapshot.LaneRepositories[1], "SYNTHETIC_STAGE_OPT_OUT_DISABLED", "true"),
        ]);

        IReadOnlyList<KillSwitch> switches = KillSwitches.BuildFrom(synthetic);
        switches.Single(static s => s.Scope == KillSwitchScope.Organization && s.Name == "SYNTHETIC_ORG_BRAKE_ENABLED")
            .NeedsExplicitValue.ShouldBeFalse();
        switches.Single(static s => s.Scope == KillSwitchScope.Repository && s.Name == "SYNTHETIC_REPO_GATE_ENABLED")
            .NeedsExplicitValue.ShouldBeTrue();
        switches.Single(static s => s.Scope == KillSwitchScope.Repository && s.Name == "SYNTHETIC_REPO_OPT_IN_ENABLED")
            .NeedsExplicitValue.ShouldBeTrue();
        switches.Single(static s => s.Scope == KillSwitchScope.Repository && s.Name == "SYNTHETIC_STAGE_OPT_OUT_DISABLED")
            .NeedsExplicitValue.ShouldBeFalse();
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ClaudeCodeAccountRotation.slnx")))
        {
            directory = directory.Parent;
        }

        return directory.ShouldNotBeNull().FullName;
    }

    [GeneratedRegex(@"\b[A-Z][A-Z0-9_]*_(?:ENABLED|DISABLED)\b")]
    private static partial Regex SwitchLiteralPattern();
}
