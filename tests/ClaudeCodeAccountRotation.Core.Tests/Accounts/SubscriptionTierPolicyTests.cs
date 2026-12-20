using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.Core.Tests.Accounts;

public sealed class SubscriptionTierPolicyTests
{
    private static ClaudeAuthStatus Status(string? subscriptionType, bool loggedIn = true) =>
        new(loggedIn, "a@example.com", "claude.ai", "Personal", subscriptionType, null);

    private static OAuthAccountBlock Account(string? tier)
    {
        JsonObject raw = new() { ["emailAddress"] = "a@example.com" };
        if (tier is not null)
        {
            raw["organizationRateLimitTier"] = tier;
        }

        return OAuthAccountBlock.FromJson(raw);
    }

    [Theory]
    [InlineData("max")]
    [InlineData("MAX")]
    [InlineData("ultra")]
    [InlineData("Ultra")]
    public void DefaultPolicyAdmitsMaxAndUltraSubscriptions(string subscriptionType)
    {
        (SubscriptionTierVerdict verdict, string? reason) = SubscriptionTierPolicy.Default.Evaluate(Status(subscriptionType), Account(null));

        verdict.ShouldBe(SubscriptionTierVerdict.Admitted);
        reason.ShouldBeNull();
    }

    [Theory]
    [InlineData("claude_max_20x")]
    [InlineData("claude_max")]
    [InlineData("claude_ultra")]
    [InlineData("default_claude_ultra_tier")]
    public void DefaultPolicyAdmitsConfiguredRateLimitTiersWithoutTheCli(string rateLimitTier)
    {
        (SubscriptionTierVerdict verdict, string? reason) = SubscriptionTierPolicy.Default.Evaluate(null, Account(rateLimitTier));

        verdict.ShouldBe(SubscriptionTierVerdict.Admitted);
        reason.ShouldBeNull();
    }

    [Theory]
    [InlineData("team")]
    [InlineData("enterprise")]
    public void DefaultPolicyRefusesCommercialSeatsWithClearReason(string subscriptionType)
    {
        (SubscriptionTierVerdict verdict, string? reason) = SubscriptionTierPolicy.Default.Evaluate(
            Status(subscriptionType),
            Account("default_claude_ai"));

        verdict.ShouldBe(SubscriptionTierVerdict.Refused);
        reason.ShouldNotBeNull();
        reason.ShouldContain(subscriptionType);
        reason.ShouldContain("Team");
    }

    [Fact]
    public void CommercialSeatsAreRefusedEvenWhenCachedAccountBlockLooksConsumer()
    {
        (SubscriptionTierVerdict verdict, string? reason) = SubscriptionTierPolicy.Default.Evaluate(
            Status("enterprise"),
            Account("claude_max_20x"));

        verdict.ShouldBe(SubscriptionTierVerdict.Refused);
        reason.ShouldNotBeNull();
        reason.ShouldContain("enterprise");
    }

    [Fact]
    public void DefaultPolicyRefusesProSubscriptionWithReason()
    {
        (SubscriptionTierVerdict verdict, string? reason) = SubscriptionTierPolicy.Default.Evaluate(
            Status("pro"),
            Account("default_claude_ai"));

        verdict.ShouldBe(SubscriptionTierVerdict.Refused);
        reason.ShouldNotBeNull();
        reason.ShouldContain("pro");
        reason.ShouldContain("max");
        reason.ShouldContain("ultra");
    }

    [Fact]
    public void FolderWithNoLoginIsUnknownRatherThanRefused()
    {
        SubscriptionTierPolicy.Default.Evaluate(Status(null, loggedIn: false), null).Verdict.ShouldBe(SubscriptionTierVerdict.Unknown);
        SubscriptionTierPolicy.Default.Evaluate(null, null).Verdict.ShouldBe(SubscriptionTierVerdict.Unknown);
        SubscriptionTierPolicy.Default.Evaluate(Status("  "), Account("default_claude_ai")).Verdict.ShouldBe(SubscriptionTierVerdict.Unknown);
    }

    [Fact]
    public void CustomPolicyAdmitsConfiguredTiersAndRefusesUnlistedOnes()
    {
        SubscriptionTierPolicy custom = new(["pro", "custom-tier"], ["claude_pro"]);

        custom.Evaluate(Status("pro"), null).Verdict.ShouldBe(SubscriptionTierVerdict.Admitted);
        custom.Evaluate(Status("custom-tier"), null).Verdict.ShouldBe(SubscriptionTierVerdict.Admitted);
        custom.Evaluate(null, Account("claude_pro_v2")).Verdict.ShouldBe(SubscriptionTierVerdict.Admitted);

        (SubscriptionTierVerdict maxVerdict, string? maxReason) = custom.Evaluate(Status("max"), Account("claude_max_20x"));
        maxVerdict.ShouldBe(SubscriptionTierVerdict.Refused);
        maxReason.ShouldNotBeNull();
        maxReason.ShouldContain("max");

        custom.Evaluate(Status("team"), null).Verdict.ShouldBe(SubscriptionTierVerdict.Refused);
    }

    [Fact]
    public void CustomPolicyNeverPermitsCommercialSeatsInAllowlist()
    {
        Should.Throw<ArgumentException>(() => new SubscriptionTierPolicy(["max", "team"], ["claude_max"]));
        Should.Throw<ArgumentException>(() => new SubscriptionTierPolicy(["enterprise"], ["claude_max"]));
        Should.Throw<ArgumentException>(() => new SubscriptionTierPolicy(["max"], ["claude_team"]));
        Should.Throw<ArgumentException>(() => new SubscriptionTierPolicy(["max"], ["enterprise_tier"]));
    }

    [Fact]
    public void CreateReturnsDefaultWhenBothListsAreNull()
    {
        Result<SubscriptionTierPolicy, string> result = SubscriptionTierPolicy.Create(null, null);

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeSameAs(SubscriptionTierPolicy.Default);
    }

    [Fact]
    public void CreateFallsBackToDefaultForEachOmittedHalf()
    {
        Result<SubscriptionTierPolicy, string> subsOnly = SubscriptionTierPolicy.Create(["pro"], null);
        subsOnly.IsSuccess.ShouldBeTrue();
        subsOnly.Value.AdmittedSubscriptionTypes.ShouldBe(["pro"]);
        subsOnly.Value.AdmittedRateLimitTierTokens.ShouldBe(["claude_max", "claude_ultra"]);

        Result<SubscriptionTierPolicy, string> tokensOnly = SubscriptionTierPolicy.Create(null, ["claude_pro"]);
        tokensOnly.IsSuccess.ShouldBeTrue();
        tokensOnly.Value.AdmittedSubscriptionTypes.ShouldBe(["max", "ultra"]);
        tokensOnly.Value.AdmittedRateLimitTierTokens.ShouldBe(["claude_pro"]);
    }

    [Fact]
    public void CreateFailsClosedOnEmptyBlankOrCommercialEntries()
    {
        SubscriptionTierPolicy.Create([], null).IsFailure.ShouldBeTrue();
        SubscriptionTierPolicy.Create(null, []).IsFailure.ShouldBeTrue();
        SubscriptionTierPolicy.Create(["max", "  "], null).IsFailure.ShouldBeTrue();
        SubscriptionTierPolicy.Create(null, [""]).IsFailure.ShouldBeTrue();
        SubscriptionTierPolicy.Create(["team"], null).IsFailure.ShouldBeTrue();
        SubscriptionTierPolicy.Create(["Enterprise"], null).IsFailure.ShouldBeTrue();
        SubscriptionTierPolicy.Create(null, ["claude_team_20x"]).IsFailure.ShouldBeTrue();
        SubscriptionTierPolicy.Create(null, ["default_enterprise"]).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("claude_team")]
    [InlineData("default_claude_enterprise_tier")]
    [InlineData("claude_max_team")]
    public void BroadCustomRateLimitTokenStillRefusesCommercialRateLimitTiersWhenCliStatusIsAbsent(string rateLimitTier)
    {
        SubscriptionTierPolicy broad = new(["max", "ultra"], ["claude", "max"]);

        (SubscriptionTierVerdict verdict, string? reason) = broad.Evaluate(null, Account(rateLimitTier));

        verdict.ShouldBe(SubscriptionTierVerdict.Refused);
        reason.ShouldNotBeNull();
        reason.ShouldContain(rateLimitTier);
        reason.ShouldContain("Team and Enterprise");
    }
}
