using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.Core.Tests.Accounts;

public sealed class LaneCatalogTests
{
    private static LaneCatalog Catalog => LaneCatalog.Parse(Minimal(
        Role("INTAKE") + "," + Role("PR_VERIFY", keyed: "false", currentSecrets: "\"PR_VERIFY_CLAUDE_API_KEY\"") + "," + Role("REVIEWS", keyed: "false"),
        org: "\"melodic-software\"")).Value;

    private static CiRole Org(string prefix, string organization = "melodic-software") => new(prefix, CiSecretScope.Organization, organization);

    private static string Minimal(string roles, string version = "1", string org = "\"octo\"") =>
        "{ \"version\": " + version + ", \"org\": " + org + ", \"roles\": [" + roles + "] }";

    private static string Role(
        string prefix,
        string keyed = "true",
        string? token = null,
        string? key = null,
        string currentSecrets = "") =>
        "{ \"id\": \"r\", \"secretPrefix\": \"" + prefix + "\", \"tokenSecret\": \"" + (token ?? prefix + "_CLAUDE_CODE_OAUTH_TOKEN")
        + "\", \"keySecret\": \"" + (key ?? prefix + "_CLAUDE_API_KEY") + "\", \"keyed\": " + keyed + ", \"category\": \"c\", \"lanes\": [ { \"id\": \"l\", \"workflow\": \"implement-work-item.yml\", \"launcher\": \"run-agent-stage\", \"currentSecrets\": [" + currentSecrets + "] } ] }";

    [Theory]
    [InlineData("INTAKE", true)]
    [InlineData("pr_verify", true)]
    [InlineData("REVIEWS", false)]
    [InlineData("", false)]
    [InlineData("NOT_IN_CATALOG", false)]
    public void ARoleIsKeyedWhenTheCatalogSaysSoOrALaneStillReadsItsKey(string prefix, bool keyed) =>
        Catalog.IsKeyed(Org(prefix)).ShouldBe(keyed);

    [Fact]
    public void ARoleAndFieldsThisReleaseDoesNotKnowAreAccepted()
    {
        string json = """
            {
              "version": 1,
              "org": "octo",
              "updated": "2030-01-01",
              "roles": [
                {
                  "id": "new-role",
                  "secretPrefix": "NEW_ROLE",
                  "tokenSecret": "NEW_ROLE_CLAUDE_CODE_OAUTH_TOKEN",
                  "keySecret": "NEW_ROLE_CLAUDE_API_KEY",
                  "keyed": false,
                  "category": "new-category",
                  "owner": "octocat",
                  "lanes": [
                    { "id": "new-lane", "workflow": "new.yml", "launcher": "new-launcher", "triggers": ["schedule", "workflow_dispatch"], "currentSecrets": ["NEW_ROLE_CLAUDE_API_KEY"] }
                  ]
                }
              ]
            }
            """;

        LaneCatalog catalog = LaneCatalog.Parse(json).Value;

        catalog.Lists(Org("NEW_ROLE", "octo")).ShouldBeTrue();
        catalog.IsKeyed(Org("NEW_ROLE", "octo")).ShouldBe(true);
    }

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

    [Fact]
    public void TheCanonicalCapabilityWorkflowsAreTheOnesThatExist() =>
        LaneCatalog.CanonicalCapabilityWorkflows.ShouldBe(
            [
                "implement-work-item.yml",
                "review-pull-request.yml",
                "run-checks.yml",
                "triage-work-item.yml",
                "unblock-pull-request.yml",
                "merge-pull-request.yml",
                "explore.yml",
                "research.yml",
                "analyze-telemetry.yml",
                "simplify-code.yml",
                "tidy-code.yml",
                "scan-architecture.yml",
                "verify-trigger.yml",
            ],
            ignoreOrder: true);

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
                    { "id": "custom", "workflow": "repo-local-maintenance.yml", "launcher": "run-claude-cli", "currentSecrets": ["AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN"] }
                  ]
                }
              ]
            }
            """;

        LaneCatalog catalog = LaneCatalog.Parse(json).Value;
        IReadOnlyList<LaneCatalogLane> lanes = catalog.Roles.Single().Lanes;

        lanes[0].WorkflowFile.ShouldBe("implement-work-item.yml");
        lanes[0].IsCanonicalCapability.ShouldBeTrue();
        lanes[1].WorkflowFile.ShouldBe("repo-local-maintenance.yml");
        lanes[1].IsCanonicalCapability.ShouldBeFalse();
        catalog.IsKeyed(Org("AUTOMATIONS", "octo")).ShouldBe(true);
    }
}
