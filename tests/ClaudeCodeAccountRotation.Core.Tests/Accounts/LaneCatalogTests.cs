using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.Core.Tests.Accounts;

/// <summary>
/// The lane catalog, against <c>Fixtures/lane-funding.json</c>: claude-code-plugins'
/// <c>.github/lane-funding.json</c> as its pull request #9234 wrote it at
/// 6ace56521427502cd367752d253a7bd5e62a7830.
/// </summary>
public sealed class LaneCatalogTests
{
    private static string Fixture => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "lane-funding.json"));

    private static LaneCatalog Catalog => LaneCatalog.Parse(Fixture).Value;

    private static CiRole Org(string prefix, string organization = "melodic-software") => new(prefix, CiSecretScope.Organization, organization);

    private static string Minimal(string roles, string version = "1", string org = "\"octo\"") =>
        "{ \"version\": " + version + ", \"org\": " + org + ", \"roles\": [" + roles + "] }";

    private static string Role(
        string prefix,
        string keyed = "true",
        string? token = null,
        string? key = null,
        string currentSecrets = "",
        string workflow = "implement-work-item.yml",
        string launcher = "run-agent-stage") =>
        "{ \"id\": \"r\", \"secretPrefix\": \"" + prefix + "\", \"tokenSecret\": \"" + (token ?? prefix + "_CLAUDE_CODE_OAUTH_TOKEN")
        + "\", \"keySecret\": \"" + (key ?? prefix + "_CLAUDE_API_KEY") + "\", \"keyed\": " + keyed + ", \"category\": \"c\", \"lanes\": [ { \"id\": \"l\", \"workflow\": \"" + workflow + "\", \"launcher\": \"" + launcher + "\", \"currentSecrets\": [" + currentSecrets + "] } ] }";

    [Fact]
    public void TheCatalogNamesItsOrganizationAndEachRoleInOrder()
    {
        LaneCatalog catalog = Catalog;

        catalog.Organization.ShouldBe("melodic-software");
        catalog.Roles.Select(static role => role.Prefix).ShouldBe(["REVIEWS", "REVIEWS_SECURITY", "ISSUE_LANE", "INTAKE", "PR_UNBLOCK", "PR_VERIFY", "AUTOMATIONS"]);
        catalog.Roles.Single(static role => role.Prefix == "PR_UNBLOCK").Lanes.Count.ShouldBe(9);
    }

    [Theory]
    [InlineData("INTAKE", true)]
    [InlineData("PR_UNBLOCK", true)]
    [InlineData("pr_verify", true)]
    [InlineData("AUTOMATIONS", true)]
    [InlineData("REVIEWS", false)]
    [InlineData("REVIEWS_SECURITY", false)]
    [InlineData("ISSUE_LANE", false)]
    [InlineData("", false)]
    [InlineData("NOT_IN_CATALOG", false)]
    public void ARoleIsKeyedWhenTheCatalogSaysSoOrALaneStillReadsItsKey(string prefix, bool keyed) =>
        Catalog.IsKeyed(Org(prefix)).ShouldBe(keyed);

    [Fact]
    public void ARoleNoLaneReadsTheKeyOfIsNotKeyedWhenTheCatalogSaysSo()
    {
        LaneCatalog catalog = LaneCatalog.Parse(Minimal(Role("AUTOMATIONS", keyed: "false") + "," + Role("INTAKE", currentSecrets: "\"INTAKE_CLAUDE_API_KEY\""))).Value;

        catalog.IsKeyed(Org("AUTOMATIONS", "octo")).ShouldBe(false);
        catalog.IsKeyed(Org("INTAKE", "octo")).ShouldBe(true);
    }

    [Fact]
    public void TheCatalogSpeaksOnlyForItsOwnOrganization()
    {
        Catalog.IsKeyed(Org("INTAKE", "other-org")).ShouldBeNull();
        Catalog.IsKeyed(new CiRole("INTAKE", CiSecretScope.Repository, "melodic-software/repo")).ShouldBeNull();
    }

    [Theory]
    [InlineData("intake", "Melodic-Software", true)]
    [InlineData("REVIEWS", "melodic-software", true)]
    [InlineData("NOT_IN_CATALOG", "melodic-software", false)]
    [InlineData("INTAKE", "other-org", false)]
    public void ARoleIsListedWhenTheCatalogNamesItsPrefixInItsOwnOrganization(string prefix, string organization, bool listed) =>
        Catalog.Lists(Org(prefix, organization)).ShouldBe(listed);

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{ \"org\": \"octo\", \"roles\": [] }")]
    public void AFileThatIsNoCatalogIsRefused(string json) =>
        LaneCatalog.Parse(json).IsFailure.ShouldBeTrue();

    [Fact]
    public void AnUnknownVersionIsRefused() =>
        LaneCatalog.Parse(Minimal(Role("INTAKE"), version: "2")).Error.ShouldContain("version 2");

    [Theory]
    [InlineData("\"not a login!\"")]
    [InlineData("null")]
    public void AnOrganizationThatIsNoGitHubLoginIsRefused(string org) =>
        LaneCatalog.Parse(Minimal(Role("INTAKE"), org: org)).IsFailure.ShouldBeTrue();

    [Fact]
    public void ATokenSecretThatIsNotThePrefixsIsRefused() =>
        LaneCatalog.Parse(Minimal(Role("INTAKE", token: "OTHER_CLAUDE_CODE_OAUTH_TOKEN"))).Error.ShouldContain("INTAKE_CLAUDE_CODE_OAUTH_TOKEN");

    [Fact]
    public void AKeySecretThatIsNotThePrefixsIsRefused() =>
        LaneCatalog.Parse(Minimal(Role("INTAKE", key: "INTAKE_KEY"))).Error.ShouldContain("INTAKE_CLAUDE_API_KEY");

    [Theory]
    [InlineData("9LIVES")]
    [InlineData("GITHUB")]
    [InlineData("WITH SPACE")]
    public void APrefixGitHubWouldRefuseIsRefused(string prefix) =>
        LaneCatalog.Parse(Minimal(Role(prefix))).IsFailure.ShouldBeTrue();

    [Fact]
    public void APrefixNamedTwiceIsRefused() =>
        LaneCatalog.Parse(Minimal(Role("INTAKE") + "," + Role("intake"))).Error.ShouldContain("twice");

    [Fact]
    public void AKeyedFlagThatIsNotABooleanIsRefused() =>
        LaneCatalog.Parse(Minimal(Role("INTAKE", keyed: "\"yes\""))).IsFailure.ShouldBeTrue();

    [Theory]
    [InlineData("\"lanes\": [ { \"id\": \"l\", \"currentSecrets\": \"INTAKE_CLAUDE_API_KEY\" } ]")]
    [InlineData("\"lanes\": { \"id\": \"l\" }")]
    public void AListThatIsNotAnArrayIsRefused(string lanes) =>
        LaneCatalog.Parse(Minimal("{ \"id\": \"r\", \"secretPrefix\": \"INTAKE\", \"tokenSecret\": \"INTAKE_CLAUDE_CODE_OAUTH_TOKEN\", \"keySecret\": \"INTAKE_CLAUDE_API_KEY\", \"keyed\": false, " + lanes + " }"))
            .Error.ShouldContain("not a list");

    [Fact]
    public void ACurrentSecretThatIsNoSecretNameIsRefused() =>
        LaneCatalog.Parse(Minimal(Role("INTAKE", currentSecrets: "\"not a name\""))).IsFailure.ShouldBeTrue();

    [Theory]
    [InlineData("implement-work-item.yml", true)]
    [InlineData("review-pull-request.yml", true)]
    [InlineData("run-checks.yml", true)]
    [InlineData("triage-work-item.yml", true)]
    [InlineData("unblock-pull-request.yml", true)]
    [InlineData("merge-pull-request.yml", true)]
    [InlineData("explore.yml", true)]
    [InlineData("research.yml", true)]
    [InlineData("admit-work-items.yml", true)]
    [InlineData("analyze-telemetry.yml", true)]
    [InlineData("simplify-code.yml", true)]
    [InlineData("tidy-code.yml", true)]
    [InlineData("scan-architecture.yml", true)]
    [InlineData("run-mutation-tests.yml", true)]
    [InlineData("verify-trigger.yml", true)]
    [InlineData("run-agent-stage.yml", true)]
    [InlineData("melodic-software/ci-workflows/.github/workflows/implement-work-item.yml@main", true)]
    [InlineData("upstream-apply-changelog.yml", false)]
    [InlineData("melodic-software/claude-code-plugins/.github/workflows/on-claude-code-release.yml@main", false)]
    public void Wave1CapabilityWorkflowsAreRecognizedCleanly(
        string workflow,
        bool expectedCanonical)
    {
        LaneCatalog.CanonicalCapabilityWorkflows.Count.ShouldBe(16);
        LaneCatalog parsed = LaneCatalog.Parse(Minimal(Role("AUTOMATIONS", keyed: "true", workflow: workflow, launcher: expectedCanonical ? "run-agent-stage" : "run-claude-cli"))).Value;
        LaneCatalogLane lane = parsed.Roles.Single().Lanes.Single();

        lane.IsCanonicalCapability.ShouldBe(expectedCanonical);
        parsed.IsKeyed(Org("AUTOMATIONS", "octo")).ShouldBe(true);
    }

    [Fact]
    public void CatalogDistinguishesCanonicalCapabilitiesFromRepoLocalWorkflows()
    {
        string json = """
            {
              "version": 1,
              "org": "octo",
              "roles": [
                {
                  "id": "automations",
                  "secretPrefix": "AUTOMATIONS",
                  "tokenSecret": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN",
                  "keySecret": "AUTOMATIONS_CLAUDE_API_KEY",
                  "keyed": false,
                  "category": "maintenance",
                  "lanes": [
                    { "id": "work", "workflow": "melodic-software/ci-workflows/.github/workflows/implement-work-item.yml@main", "launcher": "run-agent-stage", "currentSecrets": ["AUTOMATIONS_CLAUDE_API_KEY"] },
                    { "id": "changelog", "workflow": "upstream-apply-changelog.yml", "launcher": "run-claude-cli", "currentSecrets": ["AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN"] }
                  ]
                }
              ]
            }
            """;

        LaneCatalog catalog = LaneCatalog.Parse(json).Value;
        IReadOnlyList<LaneCatalogLane> lanes = catalog.Roles.Single().Lanes;

        lanes[0].WorkflowFile.ShouldBe("implement-work-item.yml");
        lanes[0].IsCanonicalCapability.ShouldBeTrue();
        lanes[1].WorkflowFile.ShouldBe("upstream-apply-changelog.yml");
        lanes[1].IsCanonicalCapability.ShouldBeFalse();
        catalog.IsKeyed(Org("AUTOMATIONS", "octo")).ShouldBe(true);
    }
}
