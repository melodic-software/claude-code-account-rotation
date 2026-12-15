using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.Core.Tests.Configuration;

/// <summary>
/// Contract and polarity tests for the canonical <c>switches.json</c> manifest
/// embedded from <c>standards/components/configuration-switches/switches.json</c>.
/// </summary>
public sealed class ConfigurationSwitchCatalogTests
{
    [Fact]
    public void EmbeddedCatalogLoadsAllTenCanonicalSwitches()
    {
        ConfigurationSwitchCatalog catalog = ConfigurationSwitchCatalog.Default;

        catalog.Switches.Select(static item => item.Name).ShouldBe([
            "AUTOMATION_LANES_ENABLED",
            "AUTOMATION_LANES_REPO_ENABLED",
            "METERED_API_KEYS_ENABLED",
            "LOCAL_CODEX_RUNNER_ENABLED",
            "LOCAL_GEMINI_RUNNER_ENABLED",
            "PR_REVIEW_DISABLED",
            "SECURITY_REVIEW_DISABLED",
            "ANTHROPIC_PROVIDER_DISABLED",
            "OPENAI_PROVIDER_DISABLED",
            "GOOGLE_PROVIDER_DISABLED",
        ]);
    }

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
    public void RetiredAliasFieldsInSyncedOrParsedManifestsExposeNoSwitches()
    {
        ConfigurationSwitchCatalog catalog = ConfigurationSwitchCatalog.Default;

        using Stream stream = typeof(ConfigurationSwitchCatalog).Assembly
            .GetManifestResourceStream("ClaudeCodeAccountRotation.Core.Configuration.switches.json")!;
        using StreamReader reader = new(stream);
        JsonObject root = JsonNode.Parse(reader.ReadToEnd())!.AsObject();
        foreach (JsonNode? entryNode in root["switches"]!.AsArray())
        {
            if (entryNode is not JsonObject entry)
            {
                continue;
            }

            foreach (string key in (string[])["legacyAliases", "invertedLegacyAliases"])
            {
                if (entry[key] is JsonArray aliases)
                {
                    foreach (JsonNode? alias in aliases)
                    {
                        catalog.Find(alias!.GetValue<string>()).ShouldBeNull();
                    }
                }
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

        parsed.Switches.Select(static item => item.Name).ShouldBe(["CANONICAL_SWITCH_ENABLED"]);
        parsed.Find("RETIRED_ALIAS_ENABLED").ShouldBeNull();
        parsed.Find("RETIRED_INVERTED_DISABLED").ShouldBeNull();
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
    [InlineData("LOCAL_CODEX_RUNNER_ENABLED", "true", true)]
    [InlineData("LOCAL_CODEX_RUNNER_ENABLED", null, false)]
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
