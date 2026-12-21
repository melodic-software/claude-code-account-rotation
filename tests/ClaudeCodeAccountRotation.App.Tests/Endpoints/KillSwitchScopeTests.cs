using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>
/// Scope path resolution and view projection for <see cref="KillSwitchScope"/>,
/// including enterprise-scoped Actions variables alongside organization and
/// repository scopes.
/// </summary>
public sealed class KillSwitchScopeTests
{
    [Theory]
    [InlineData("Organization", "octo", "AUTOMATION_LANES_ENABLED", "orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED")]
    [InlineData("Enterprise", "acme-ent", "AUTOMATION_LANES_ENABLED", "enterprises/acme-ent/actions/variables/AUTOMATION_LANES_ENABLED")]
    [InlineData("Repository", "octo/lanes", "AUTOMATION_LANES_REPO_ENABLED", "repos/octo/lanes/actions/variables/AUTOMATION_LANES_REPO_ENABLED")]
    public void PathInRoutesEachScopeThroughActionsScopePath(string scopeName, string owner, string name, string expectedPath)
    {
        KillSwitchScope scope = Enum.Parse<KillSwitchScope>(scopeName);
        KillSwitch kill = new(name, scope, static value => string.Equals(value, "true", StringComparison.Ordinal), Writable: false, RunningValue: true, Kind: "cost-gate");

        string path = kill.PathIn(owner);

        path.ShouldBe(expectedPath);
        ActionsScopePath.Variable(kill.TargetIn(owner), name).ShouldBe(expectedPath);
    }

    [Theory]
    [InlineData("Organization", "octo", "Organization")]
    [InlineData("Enterprise", "acme-ent", "Enterprise")]
    [InlineData("Repository", "octo/lanes", "Repository")]
    public void TargetInMapsEachKillSwitchScopeToItsMatchingGitHubScopeTarget(string scopeName, string owner, string expectedKindName)
    {
        KillSwitchScope scope = Enum.Parse<KillSwitchScope>(scopeName);
        GitHubScopeKind expectedKind = Enum.Parse<GitHubScopeKind>(expectedKindName);
        KillSwitch kill = new("AUTOMATION_LANES_ENABLED", scope, static value => string.Equals(value, "true", StringComparison.Ordinal), Writable: false, RunningValue: true, Kind: "cost-gate");

        GitHubScopeTarget target = kill.TargetIn(owner);

        target.Scope.ShouldBe(expectedKind);
        target.Owner.ShouldBe(owner);
    }

    [Theory]
    [InlineData("true", true, "running")]
    [InlineData("false", true, "stopped")]
    [InlineData(null, false, "stopped")]
    [InlineData("unexpected", true, "unexpected value")]
    public void KillSwitchViewOfProjectsEnterpriseScopeWithStateAndNoToggle(string? value, bool exists, string expectedState)
    {
        KillSwitch kill = new("AUTOMATION_LANES_ENABLED", KillSwitchScope.Enterprise, static raw => string.Equals(raw, "true", StringComparison.Ordinal), Writable: true, RunningValue: true, Kind: "cost-gate");

        var view = KillSwitchView.Of(kill, "acme-ent", Result<string?, GhApiFailure>.Success(value));

        view.Scope.ShouldBe("enterprise");
        view.Owner.ShouldBe("acme-ent");
        view.Exists.ShouldBe(exists);
        view.State.ShouldBe(expectedState);
        view.ToggleValue.ShouldBeNull();
        view.Error.ShouldBeNull();
    }

    [Fact]
    public void KillSwitchViewOfReportsEnterpriseReadFailureWithoutState()
    {
        KillSwitch kill = new("AUTOMATION_LANES_ENABLED", KillSwitchScope.Enterprise, static raw => string.Equals(raw, "true", StringComparison.Ordinal), Writable: false, RunningValue: true, Kind: "cost-gate");
        GhApiFailure failure = new("GitHub answered HTTP 403", RateLimited: false, Status: 403);

        var view = KillSwitchView.Of(kill, "acme-ent", Result<string?, GhApiFailure>.Failure(failure));

        view.Scope.ShouldBe("enterprise");
        view.Owner.ShouldBe("acme-ent");
        view.Exists.ShouldBeFalse();
        view.State.ShouldBeNull();
        view.ToggleValue.ShouldBeNull();
        view.Error.ShouldBe("GitHub answered HTTP 403");
    }

    [Fact]
    public void EnterpriseScopeCatalogQueryLeavesOrganizationAndRepositoryCatalogUnchanged()
    {
        KillSwitches.ForScope(KillSwitchScope.Enterprise).ShouldBeEmpty();
        KillSwitches.ForScope(KillSwitchScope.Organization).ShouldNotBeEmpty();
        KillSwitches.ForScope(KillSwitchScope.Repository).ShouldNotBeEmpty();
    }
}
