using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Tests.Accounts;

public sealed class RetiredRolesTests
{
    private const string Org = "octo";
    private static readonly DateOnly _setOn = new(2026, 12, 1);
    private static readonly LaneCatalog _catalog = new(Org, [new LaneCatalogRole("reviews", "REVIEWS", Keyed: true, "review", [])]);
    private static readonly CiRole _reviews = new("REVIEWS", CiSecretScope.Organization, Org);
    private static readonly CiRole _maintenance = new("MAINTENANCE", CiSecretScope.Organization, Org);
    private static readonly CiRole _legacy = new(string.Empty, CiSecretScope.Organization, Org);

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    private static RosterEntry Holding(string email, params CiRole[] roles) =>
        new(Email(email)) { CiRoles = [.. roles.Select(static role => new CiRoleAssignment(role, TokenSetOn: _setOn))] };

    private static IReadOnlyList<OrganizationSecrets> Listed(params string[] names) =>
        [new OrganizationSecrets(Org, [.. names.Select(static name => new ListedSecret(name, null))])];

    private static bool NoExtras(CiRole role) => false;

    [Fact]
    public void ARoleTheCatalogDroppedWithBothSecretsGoneIsRetired()
    {
        Roster roster = new([Holding("a@example.com", _reviews, _maintenance)]);

        RetiredRoles.Find(roster, _catalog, NoExtras, Listed("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN")).ShouldBe([_maintenance]);
    }

    [Theory]
    [InlineData("MAINTENANCE_CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData("MAINTENANCE_CLAUDE_API_KEY")]
    public void ADroppedRoleWithEitherSecretStillInTheOrganizationIsKept(string remaining)
    {
        Roster roster = new([Holding("a@example.com", _maintenance)]);

        RetiredRoles.Find(roster, _catalog, NoExtras, Listed(remaining)).ShouldBeEmpty();
    }

    [Fact]
    public void AnExtraTokenSecretIsNeverRetired()
    {
        Roster roster = new([Holding("a@example.com", _legacy)]);

        RetiredRoles.Find(roster, _catalog, role => role.Equals(_legacy), Listed()).ShouldBeEmpty();
    }

    [Fact]
    public void ARoleInAnOrganizationThatWasNotListedIsKept()
    {
        CiRole elsewhere = new("MAINTENANCE", CiSecretScope.Organization, "other");
        Roster roster = new([Holding("a@example.com", elsewhere)]);

        RetiredRoles.Find(roster, _catalog, NoExtras, Listed()).ShouldBeEmpty();
    }

    [Fact]
    public void ReleaseDropsOnlyTheRetiredRolesFromEveryHolder()
    {
        Roster roster = new([Holding("a@example.com", _reviews, _maintenance), Holding("b@example.com", _maintenance)]);

        Roster released = RetiredRoles.Release(roster, [_maintenance]);

        released.Find(Email("a@example.com"))!.CiRoles.Select(static held => held.Role).ShouldBe([_reviews]);
        released.Find(Email("b@example.com"))!.CiRoles.ShouldBeEmpty();
    }
}
