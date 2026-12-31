using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.Core.Tests.Configuration;

public sealed partial class ConfigurationSwitchCatalogTests
{
    [Fact]
    public void EverySwitchNamedInTheSourceIsInTheCatalog()
    {
        string root = LocateRepositoryRoot();
        string sourceRoot = Path.Combine(root, "src");
        string[] files =
        [
            .. Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories)
                .Where(file => !IsBuildOutput(Path.GetRelativePath(sourceRoot, file))
                    && Path.GetExtension(file) is ".cs" or ".js"),
        ];

        files.ShouldNotBeEmpty("src holds no .cs or .js file, so this test checks nothing. Point it at the folder that holds the source; deleting this assertion is not a fix.");
        files.SelectMany(file => SwitchNamesIn(File.ReadAllText(file))
                .Where(static name => ConfigurationSwitchCatalog.Default.Find(name) is null)
                .Select(name => Path.GetRelativePath(root, file) + " names " + name + ", which is not in switches.json."))
            .ShouldBeEmpty(
                "Names that end in _ENABLED or _DISABLED are for switches in the switch catalog. "
                + "Correct the name, or stop using a switch that was removed. "
                + "For a new switch, add it to components/configuration-switches/switches.json in melodic-software/standards. "
                + "After that merges, record its commit in shared-files.json, or wait until the standards sync does so on main. "
                + "For an environment variable of another program, write the name directly in Environment[\"NAME\"], GetEnvironmentVariable(\"NAME\") or SetEnvironmentVariable(\"NAME\", ...). "
                + "Editing the fetched file reaches nobody else, so it is not a fix. Excluding the name from this test is not a fix either.");
    }

    [Theory]
    [InlineData("Find(\"PR_REVIEW_DISABLED\")", "PR_REVIEW_DISABLED")]
    [InlineData("\"orgs/o/actions/variables/PR_REVIEW_DISABLED\"", "PR_REVIEW_DISABLED")]
    [InlineData("<c>METERED_API_KEYS_ENABLED=false</c>", "METERED_API_KEYS_ENABLED")]
    [InlineData("name.EndsWith(\"_ENABLED\")", null)]
    [InlineData("startInfo.Environment[\"GH_PROMPT_DISABLED\"] = \"1\";", null)]
    [InlineData("Environment.GetEnvironmentVariable(\"OTEL_SDK_DISABLED\")", null)]
    [InlineData("Environment.SetEnvironmentVariable(\"OTEL_SDK_DISABLED\", \"true\")", null)]
    public void SwitchNamesAreFoundExceptInEnvironmentVariableAccess(string source, string? expected) =>
        SwitchNamesIn(source).ShouldBe(expected is null ? [] : [expected]);

    [Fact]
    public void ABuildInACloneFetchesTheSwitchListBeforeEmbeddingIt()
    {
        var project = XDocument.Load(Path.Combine(LocateRepositoryRoot(), "src", "ClaudeCodeAccountRotation.Core", "ClaudeCodeAccountRotation.Core.csproj"));

        XElement fetch = project.Descendants("Target")
            .Where(static target => target.Elements("Exec").Any(static exec => ((string?)exec.Attribute("Command"))?.Contains("fetch-shared-files.mjs", StringComparison.Ordinal) == true))
            .ShouldHaveSingleItem("Without this target, a build in a clone embeds a missing switch list, or one older than shared-files.json records.");

        ((string?)fetch.Attribute("BeforeTargets")).ShouldBe("PrepareForBuild");
        ((string?)fetch.Attribute("Condition")).ShouldBe(
            "'$(CI)' != 'true' and '$(DesignTimeBuild)' != 'true' and Exists('$(MSBuildThisFileDirectory)../../.git')",
            "Only CI, where a workflow step fetches the list, a design-time build and a folder that is no clone may skip the fetch.");
    }

    private static readonly char[] _pathSeparators = ['/', '\\'];

    private static bool IsBuildOutput(string relativePath)
    {
        string[] segments = relativePath.Split(_pathSeparators);
        return segments.Length >= 2
            && (string.Equals(segments[1], "obj", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segments[1], "bin", StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<string> SwitchNamesIn(string source) =>
        SwitchName().Matches(source).Select(static match => match.Value);

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "ClaudeCodeAccountRotation.slnx")))
        {
            directory = directory.Parent;
        }

        return directory.ShouldNotBeNull().FullName;
    }

    [GeneratedRegex(@"(?<!Environment(?:\[|Variable\()"")\b[A-Z][A-Z0-9_]*_(?:ENABLED|DISABLED)\b")]
    private static partial Regex SwitchName();

    [Fact]
    public void EmbeddedCatalogEnforcesSuffixPolarityAndOrgLockInvariants()
    {
        ConfigurationSwitchCatalog catalog = ConfigurationSwitchCatalog.Default;

        foreach (ConfigurationSwitchDefinition entry in catalog.Switches)
        {
            entry.ActivationValue.ShouldBe("true");
            if (entry.Name.EndsWith("_ENABLED", StringComparison.Ordinal))
            {
                entry.Polarity.ShouldBe(ConfigurationSwitchPolarity.Enabled);
                entry.FailClosed.ShouldBeTrue();
                entry.UnsetState.ShouldBe("disabled");
                entry.RunningValue.ShouldBeTrue();
            }
            else
            {
                entry.Name.ShouldEndWith("_DISABLED");
                entry.Polarity.ShouldBe(ConfigurationSwitchPolarity.Disabled);
                entry.FailClosed.ShouldBeFalse();
                entry.UnsetState.ShouldBe("enabled");
                entry.RunningValue.ShouldBeFalse();
            }

            if (entry.Scope == ConfigurationSwitchScope.Organization
                && (entry.Kind == "cost-gate" || entry.Kind == "safety-brake"))
            {
                entry.OverrideScopes.ShouldBeEmpty();
            }
        }

        catalog.CostGate.Name.ShouldBe("METERED_API_KEYS_ENABLED");
        catalog.Find("PR_REVIEW_DISABLED")!.CanExistAt(ConfigurationSwitchScope.Organization).ShouldBeTrue();
        catalog.Find("SECURITY_REVIEW_DISABLED")!.CanExistAt(ConfigurationSwitchScope.Organization).ShouldBeTrue();
    }

    [Fact]
    public void EmbeddedManifestOmitsRetiredAliasesAndParserExposesNoSwitches()
    {
        using Stream stream = typeof(ConfigurationSwitchCatalog).Assembly
            .GetManifestResourceStream("ClaudeCodeAccountRotation.Core.Configuration.switches.json")!;
        using StreamReader reader = new(stream);
        JsonObject root = JsonNode.Parse(reader.ReadToEnd())!.AsObject();
        JsonArray switches = root["switches"]!.AsArray();
        switches.ShouldNotBeEmpty();
        foreach (JsonNode? entryNode in switches)
        {
            JsonObject entry = entryNode.ShouldBeOfType<JsonObject>();
            foreach (string key in (string[])["legacyAliases", "invertedLegacyAliases"])
            {
                entry.ContainsKey(key).ShouldBeFalse();
            }
        }

        ConfigurationSwitchCatalog parsed = ConfigurationSwitchCatalog.Parse("""
            {
              "schemaVersion": 1,
              "switches": [{
                "name": "CANONICAL_SWITCH_ENABLED",
                "scope": "organization",
                "kind": "safety-brake",
                "polarity": "enabled",
                "failClosed": true,
                "unsetState": "disabled",
                "activationValue": "true",
                "legacyAliases": ["RETIRED_ALIAS_ENABLED"],
                "invertedLegacyAliases": ["RETIRED_INVERTED_DISABLED"],
                "description": "canonical only"
              }]
            }
            """).Value;

        Assert.Equal("CANONICAL_SWITCH_ENABLED", Assert.Single(parsed.Switches).Name);
        Assert.Null(parsed.Find("RETIRED_ALIAS_ENABLED"));
        Assert.Null(parsed.Find("RETIRED_INVERTED_DISABLED"));
    }

    [Theory]
    [InlineData("AUTOMATION_LANES_ENABLED", "true", true)]
    [InlineData("AUTOMATION_LANES_ENABLED", "True", false)]
    [InlineData("AUTOMATION_LANES_ENABLED", null, false)]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", "true", true)]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", "false", false)]
    [InlineData("METERED_API_KEYS_ENABLED", "true", true)]
    [InlineData("METERED_API_KEYS_ENABLED", "True", false)]
    [InlineData("METERED_API_KEYS_ENABLED", " true", false)]
    [InlineData("METERED_API_KEYS_ENABLED", "false", false)]
    [InlineData("METERED_API_KEYS_ENABLED", null, false)]
    [InlineData("AUTOMATION_LANES_REPO_ENABLED", null, false)]
    [InlineData("PR_REVIEW_DISABLED", "true", false)]
    [InlineData("PR_REVIEW_DISABLED", "false", true)]
    [InlineData("PR_REVIEW_DISABLED", "True", true)]
    [InlineData("PR_REVIEW_DISABLED", null, true)]
    [InlineData("SECURITY_REVIEW_DISABLED", "true", false)]
    [InlineData("SECURITY_REVIEW_DISABLED", null, true)]
    [InlineData("ANTHROPIC_PROVIDER_DISABLED", "true", false)]
    [InlineData("ANTHROPIC_PROVIDER_DISABLED", null, true)]
    public void ExactLowercaseTrueGovernsCanonicalPolarity(string name, string? rawValue, bool expectedRunning)
    {
        ConfigurationSwitchDefinition definition = ConfigurationSwitchCatalog.Default.Find(name)!;
        definition.IsRunning(rawValue).ShouldBe(expectedRunning);
    }

    [Theory]
    [InlineData("{}", "must have schemaVersion 1")]
    [InlineData("""{"schemaVersion": 1, "extra": true, "switches": []}""", "unknown property")]
    [InlineData("""
        {
          "schemaVersion": 1,
          "switches": [{
            "name": "BAD_ENABLED",
            "scope": "organization",
            "kind": "safety-brake",
            "polarity": "disabled",
            "failClosed": false,
            "unsetState": "enabled",
            "activationValue": "true",
            "description": "mismatched"
          }]
        }
        """, "violates suffix polarity")]
    [InlineData("""
        {
          "schemaVersion": 1,
          "switches": [{
            "name": "ORG_LOCKED_ENABLED",
            "scope": "organization",
            "overrideScopes": ["repository"],
            "kind": "cost-gate",
            "polarity": "enabled",
            "failClosed": true,
            "unsetState": "disabled",
            "activationValue": "true",
            "description": "disallowed override"
          }]
        }
        """, "forbids overrideScopes")]
    [InlineData("""
        {
          "schemaVersion": 1,
          "switches": [
            {
              "name": "SHARED_ENABLED",
              "scope": "organization",
              "kind": "safety-brake",
              "polarity": "enabled",
              "failClosed": true,
              "unsetState": "disabled",
              "activationValue": "true",
              "description": "first"
            },
            {
              "name": "SHARED_ENABLED",
              "scope": "organization",
              "kind": "safety-brake",
              "polarity": "enabled",
              "failClosed": true,
              "unsetState": "disabled",
              "activationValue": "true",
              "description": "second"
            }
          ]
        }
        """, "more than once")]
    public void MalformedOrContractViolatingManifestIsRefused(string json, string expectedError) =>
        ConfigurationSwitchCatalog.Parse(json).Error.ShouldContain(expectedError);
}
