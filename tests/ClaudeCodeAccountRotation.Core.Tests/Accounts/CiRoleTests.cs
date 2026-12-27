using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Tests.Accounts;

public sealed class CiRoleTests
{
    private static readonly DateOnly _january = new(2026, 1, 1);
    private static readonly DateOnly _june = new(2026, 6, 1);

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    private static CiRole Org(string prefix, string organization = "octo") => CiRole.Parse(prefix, null, null, organization).Value;

    private static (RosterEntry TokenHolder, RosterEntry KeyHolder, Roster Split) SplitRole()
    {
        RosterEntry tokenHolder = new RosterEntry(Email("b@example.com")).ClaimingToken(Org("AUTOMATIONS"), _june, null);
        var keyHolder = new RosterEntry(Email("a@example.com")) { CiRoles = [new CiRoleAssignment(Org("AUTOMATIONS"), KeySetOn: _january)] };
        return (tokenHolder, keyHolder, new Roster([tokenHolder, keyHolder]));
    }

    [Theory]
    [InlineData("AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "AUTOMATIONS", "AUTOMATIONS", "AUTOMATIONS_CLAUDE_API_KEY")]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN", "", "legacy (review lanes)", null)]
    [InlineData("MY_TOKEN", "", "MY_TOKEN", null)]
    [InlineData("XCLAUDE_CODE_OAUTH_TOKEN", "", "XCLAUDE_CODE_OAUTH_TOKEN", null)]
    public void ATokenSecretNamesItsRole(string secretName, string prefix, string name, string? keySecret)
    {
        var role = CiRole.FromTokenSecret(CiTokenSecret.Parse(secretName, null, "octo").Value);

        role.Prefix.ShouldBe(prefix);
        role.Name.ShouldBe(name);
        role.TokenSecretName.ShouldBe(secretName);
        role.KeySecretName.ShouldBe(keySecret);
    }

    [Theory]
    [InlineData("REVIEWS", true)]
    [InlineData("reviews_security", true)]
    [InlineData("ISSUE_LANE", true)]
    [InlineData("Automations", true)]
    [InlineData("", false)]
    [InlineData("INTAKE", true)]
    [InlineData("PR_UNBLOCK", true)]
    [InlineData("PR_VERIFY", true)]
    [InlineData("REVIEWS_EXTRA", true)]
    public void WithoutCatalogOrOverridesAnyPrefixedRoleDefaultsToKeyed(string prefix, bool keyed) =>
        Org(prefix).Keyed.ShouldBe(keyed);

    [Theory]
    [InlineData("REVIEWS", false)]
    [InlineData("reviews_security", false)]
    [InlineData("ISSUE_LANE", false)]
    [InlineData("Automations", true)]
    [InlineData("", false)]
    [InlineData("INTAKE", true)]
    [InlineData("REVIEWS_EXTRA", true)]
    public void ConfiguredTokenOnlyPrefixesOverrideRoleKeyingCaseInsensitively(string prefix, bool keyed) =>
        Org(prefix).IsKeyed(["REVIEWS", "REVIEWS_SECURITY", "ISSUE_LANE"]).ShouldBe(keyed);

    [Fact]
    public void CreditStopArtifactPrefixUsesDefaultAndAcceptsConfiguredOverrides()
    {
        CiAutomationOptions defaults = CiAutomationOptions.Default;
        defaults.EffectiveCreditStopArtifactPrefix.ShouldBe("key-credit-stop-");
        defaults.EffectiveCreditStopReason.ShouldBe("key-credit-stop");
        defaults.CreditStopMarkerNameFor("INTAKE_CLAUDE_API_KEY").ShouldBe("key-credit-stop-INTAKE_CLAUDE_API_KEY");
        defaults.IsCreditStopMarker("key-credit-stop-INTAKE_CLAUDE_API_KEY").ShouldBeTrue();
        defaults.IsCreditStopMarker("custom-stop-INTAKE_CLAUDE_API_KEY").ShouldBeFalse();

        CiAutomationOptions custom = defaults with { CreditStopArtifactPrefix = "billing-halt-" };
        custom.EffectiveCreditStopArtifactPrefix.ShouldBe("billing-halt-");
        custom.EffectiveCreditStopReason.ShouldBe("billing-halt");
        custom.CreditStopMarkerNameFor("INTAKE_CLAUDE_API_KEY").ShouldBe("billing-halt-INTAKE_CLAUDE_API_KEY");
        custom.IsCreditStopMarker("billing-halt-INTAKE_CLAUDE_API_KEY").ShouldBeTrue();
        custom.IsCreditStopMarker("key-credit-stop-INTAKE_CLAUDE_API_KEY").ShouldBeFalse();

        CiAutomationOptions.IsValidCreditStopArtifactPrefix("billing-halt-").ShouldBeTrue();
        CiAutomationOptions.IsValidCreditStopArtifactPrefix("---").ShouldBeFalse();
        CiAutomationOptions.IsValidCreditStopArtifactPrefix("bad/prefix-").ShouldBeFalse();
        CiAutomationOptions.IsValidCreditStopArtifactPrefix("x").ShouldBeFalse();
    }

    [Fact]
    public void ATokenOnlyRoleUnderItsLiteralNameIsNotKeyed() =>
        CiRole.FromTokenSecret(CiTokenSecret.Parse("MY_TOKEN", null, "octo").Value).Keyed.ShouldBeFalse();

    [Fact]
    public void ATokenOnlyRoleIsNotThePrefixRoleOfTheSameName()
    {
        var literal = CiRole.FromTokenSecret(CiTokenSecret.Parse("MY_TOKEN", null, "octo").Value);

        literal.ShouldNotBe(Org("MY_TOKEN"));
    }

    [Theory]
    [InlineData("9LIVES")]
    [InlineData("WITH SPACE")]
    [InlineData("GITHUB")]
    public void APrefixGitHubWouldRefuseIsRefused(string prefix) =>
        CiRole.Parse(prefix, null, null, "octo").IsSuccess.ShouldBeFalse();

    [Fact]
    public void ClaimingAHalfTakesThatHalfOffItsHolderWhateverTheDatesAndLeavesItsOtherRoles()
    {
        RosterEntry holder = new RosterEntry(Email("a@example.com"))
            .ClaimingToken(Org("AUTOMATIONS"), _january, null)
            .ClaimingKey(Org("AUTOMATIONS"), _june, null)
            .ClaimingToken(Org("REVIEWS"), _june, null);
        var keyClaimant = new RosterEntry(Email("b@example.com")) { CiRoles = [new CiRoleAssignment(Org("AUTOMATIONS"), KeySetOn: _january)] };

        Roster keyMoved = Roster.Empty.With(holder).With(keyClaimant);

        RosterEntry a = keyMoved.Find(Email("a@example.com"))!;
        a.CiRoles.Select(static held => (held.Role.Prefix, held.HasToken, held.HasKey)).ShouldBe([("AUTOMATIONS", true, false), ("REVIEWS", true, false)]);
        a.CiTokenGeneratedOn.ShouldBe(_june);
        keyMoved.Find(Email("b@example.com"))!.CiRoles.Single().ShouldBe(new CiRoleAssignment(Org("AUTOMATIONS"), KeySetOn: _january));

        var bothClaimant = new RosterEntry(Email("c@example.com")) { CiRoles = [new CiRoleAssignment(Org("AUTOMATIONS"), _january, KeySetOn: _january)] };

        Roster bothMoved = Roster.Empty.With(holder).With(bothClaimant);

        bothMoved.Find(Email("a@example.com"))!.CiRoles.Select(static held => held.Role.Prefix).ShouldBe(["REVIEWS"]);
        bothMoved.Find(Email("a@example.com"))!.CiTokenGeneratedOn.ShouldBe(_june);
    }

    [Fact]
    public void TheSamePrefixInAnotherOrganizationIsAnotherRole()
    {
        RosterEntry holder = new RosterEntry(Email("a@example.com")).ClaimingToken(Org("AUTOMATIONS", "octo"), _january, null);
        RosterEntry other = new RosterEntry(Email("b@example.com")).ClaimingToken(Org("AUTOMATIONS", "acme"), _june, null);

        Roster roster = Roster.Empty.With(holder).With(other);

        roster.Find(Email("a@example.com"))!.CiRoles.Single().Role.Owner.ShouldBe("octo");
        roster.Find(Email("a@example.com"))!.CiTokenGeneratedOn.ShouldBe(_january);
    }

    [Fact]
    public void AnAccountLosesItsTokenDateOnlyWithItsLastTokenHalf()
    {
        var holder = new RosterEntry(Email("a@example.com"), CiTokenGeneratedOn: _january)
        {
            CiRoles =
            [
                new CiRoleAssignment(Org("AUTOMATIONS"), TokenSetOn: _january),
                new CiRoleAssignment(Org("REVIEWS"), KeySetOn: _january),
            ],
        };

        Roster roster = Roster.Empty
            .With(holder)
            .With(new RosterEntry(Email("b@example.com")).ClaimingToken(Org("AUTOMATIONS"), _june, null));

        RosterEntry a = roster.Find(Email("a@example.com"))!;
        a.CiRoles.Single().Role.Prefix.ShouldBe("REVIEWS");
        a.CiTokenGeneratedOn.ShouldBeNull();
    }

    [Fact]
    public void ClaimingTheRoleTheDateCameFromLowersTheHoldersDateToItsNewestRemainingToken()
    {
        RosterEntry holder = new RosterEntry(Email("a@example.com"))
            .ClaimingToken(Org("REVIEWS"), _january, null)
            .ClaimingToken(Org("AUTOMATIONS"), _june, null);

        Roster roster = Roster.Empty
            .With(holder)
            .With(new RosterEntry(Email("b@example.com")).ClaimingToken(Org("AUTOMATIONS"), new DateOnly(2026, 10, 6), null));

        roster.Find(Email("a@example.com"))!.CiTokenGeneratedOn.ShouldBe(_january);
    }

    [Fact]
    public void ARoleAnEntryAlreadyHeldUnchangedTakesNothingFromTheHolderOfItsOtherHalf()
    {
        (RosterEntry tokenHolder, RosterEntry keyHolder, Roster split) = SplitRole();

        Roster edited = split.With(keyHolder with { Alias = "renamed" }).With(tokenHolder with { Notes = "edited" });

        edited.Find(Email("a@example.com"))!.CiRoles.Single().HasKey.ShouldBeTrue();
        edited.Find(Email("b@example.com"))!.CiRoles.Single().HasToken.ShouldBeTrue();

        Roster repaired = edited.With(edited.Find(Email("b@example.com"))!.ClaimingKey(Org("AUTOMATIONS"), _june, null));

        repaired.Find(Email("a@example.com"))!.CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public void ReSendingOneHalfOfASplitRoleTakesOnlyThatHalf()
    {
        (RosterEntry tokenHolder, RosterEntry keyHolder, Roster split) = SplitRole();

        Roster keyResent = split.With(keyHolder.ClaimingKey(Org("AUTOMATIONS"), _june, null));
        Roster tokenResent = split.With(tokenHolder.ClaimingToken(Org("AUTOMATIONS"), new DateOnly(2026, 10, 6), null));

        keyResent.Find(Email("b@example.com"))!.CiRoles.ShouldBe([new CiRoleAssignment(Org("AUTOMATIONS"), _june)]);
        keyResent.Find(Email("a@example.com"))!.CiRoles.ShouldBe([new CiRoleAssignment(Org("AUTOMATIONS"), KeySetOn: _june)]);
        tokenResent.Find(Email("a@example.com"))!.CiRoles.ShouldBe([new CiRoleAssignment(Org("AUTOMATIONS"), KeySetOn: _january)]);
    }

    [Fact]
    public void ARoleClaimLeavesAHandMarkerAlone()
    {
        Roster roster = Roster.Empty
            .With(new RosterEntry(Email("a@example.com"), CiTokenGeneratedOn: _january))
            .With(new RosterEntry(Email("b@example.com")).ClaimingToken(Org("AUTOMATIONS"), _june, null));

        roster.Find(Email("a@example.com"))!.CiTokenGeneratedOn.ShouldBe(_january);
    }

    [Fact]
    public void TheCiSecretOfAnEntryIsItsNewestTokenHalf()
    {
        RosterEntry entry = new RosterEntry(Email("a@example.com"))
            .ClaimingToken(Org("REVIEWS"), _june, null)
            .ClaimingToken(Org("AUTOMATIONS"), _january, null);

        entry.CiTokenSecret.ShouldBe(new CiTokenSecret("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", CiSecretScope.Organization, "octo"));
    }
}
