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
        catalog.CostGate.InvertedLegacyAliases.ShouldBe(["CLAUDE_API_KEYS_DISABLED"]);
        catalog.Find("PR_REVIEW_DISABLED")!.CanExistAt(ConfigurationSwitchScope.Organization).ShouldBeTrue();
        catalog.Find("SECURITY_REVIEW_DISABLED")!.CanExistAt(ConfigurationSwitchScope.Organization).ShouldBeTrue();
    }

    [Theory]
    [InlineData("METERED_API_KEYS_ENABLED", "true", true)]
    [InlineData("METERED_API_KEYS_ENABLED", "True", false)]
    [InlineData("METERED_API_KEYS_ENABLED", " true", false)]
    [InlineData("METERED_API_KEYS_ENABLED", "false", false)]
    [InlineData("METERED_API_KEYS_ENABLED", null, false)]
    [InlineData("PR_REVIEW_DISABLED", "true", false)]
    [InlineData("PR_REVIEW_DISABLED", "false", true)]
    [InlineData("PR_REVIEW_DISABLED", "True", true)]
    [InlineData("PR_REVIEW_DISABLED", null, true)]
    public void ExactLowercaseTrueGovernsCanonicalPolarity(string name, string? rawValue, bool expectedRunning)
    {
        ConfigurationSwitchDefinition definition = ConfigurationSwitchCatalog.Default.Find(name)!;
        definition.IsRunning(rawValue).ShouldBe(expectedRunning);
    }

    [Theory]
    [InlineData("true", null, true)]
    [InlineData("true", "false", true)]
    [InlineData("true", "true", false)]
    [InlineData("false", "false", false)]
    [InlineData("false", null, false)]
    [InlineData(null, "false", true)]
    [InlineData(null, "true", false)]
    [InlineData(null, null, false)]
    public void CostGateCutoverFailsClosedAcrossCanonicalAndInvertedLegacyStates(
        string? canonicalValue,
        string? legacyDisabledValue,
        bool expectedActive)
    {
        ConfigurationSwitchDefinition costGate = ConfigurationSwitchCatalog.Default.CostGate;
        costGate.IsActiveDuringCutover(canonicalValue, [], [legacyDisabledValue]).ShouldBe(expectedActive);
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
              "name": "FIRST_ENABLED",
              "scope": "organization",
              "kind": "safety-brake",
              "polarity": "enabled",
              "failClosed": true,
              "unsetState": "disabled",
              "activationValue": "true",
              "legacyAliases": ["SHARED_ALIAS_ENABLED"],
              "description": "first"
            },
            {
              "name": "SECOND_ENABLED",
              "scope": "organization",
              "kind": "safety-brake",
              "polarity": "enabled",
              "failClosed": true,
              "unsetState": "disabled",
              "activationValue": "true",
              "legacyAliases": ["SHARED_ALIAS_ENABLED"],
              "description": "second"
            }
          ]
        }
        """, "more than once")]
    public void MalformedOrContractViolatingManifestIsRefused(string json, string expectedError) =>
        ConfigurationSwitchCatalog.Parse(json).Error.ShouldContain(expectedError);
}
