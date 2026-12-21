using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

/// <summary>
/// Routing across organization, enterprise, and repository scopes through
/// <see cref="GitHubScopeTarget"/> and <see cref="ActionsScopePath"/> in
/// <see cref="GhApiReads"/>, <see cref="GhVariableWriter"/>, and
/// <see cref="GhSecretWriter"/>.
/// </summary>
[Collection(StandInScripts.Name)]
public sealed class GitHubScopeTargetRoutingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly GhWriteGate _gate = new(TimeProvider.System);

    public GitHubScopeTargetRoutingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _gate.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    public static bool OnUnix => !OperatingSystem.IsWindows();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ActionsScopePathBuildsNativePathsForEveryScope()
    {
        var org = GitHubScopeTarget.Organization("octo");
        var enterprise = GitHubScopeTarget.Enterprise("acme-ent");
        var repo = GitHubScopeTarget.Repository("octo/lanes");

        ActionsScopePath.Prefix(org).ShouldBe("orgs/octo");
        ActionsScopePath.Prefix(enterprise).ShouldBe("enterprises/acme-ent");
        ActionsScopePath.Prefix(repo).ShouldBe("repos/octo/lanes");

        ActionsScopePath.Variable(org, "AUTOMATION_LANES_ENABLED").ShouldBe("orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED");
        ActionsScopePath.Variable(enterprise, "AUTOMATION_LANES_ENABLED").ShouldBe("enterprises/acme-ent/actions/variables/AUTOMATION_LANES_ENABLED");
        ActionsScopePath.Variable(repo, "AUTOMATION_LANES_REPO_ENABLED").ShouldBe("repos/octo/lanes/actions/variables/AUTOMATION_LANES_REPO_ENABLED");

        ActionsScopePath.SecretsPage(org, 100, 1).ShouldBe("orgs/octo/actions/secrets?per_page=100&page=1");
        ActionsScopePath.SecretsPage(enterprise, 100, 2).ShouldBe("enterprises/acme-ent/actions/secrets?per_page=100&page=2");
        ActionsScopePath.SecretsPage(repo, 100, 1).ShouldBe("repos/octo/lanes/actions/secrets?per_page=100&page=1");

        ActionsScopePath.Secret(org, "TOKEN").ShouldBe("orgs/octo/actions/secrets/TOKEN");
        ActionsScopePath.Secret(enterprise, "TOKEN").ShouldBe("enterprises/acme-ent/actions/secrets/TOKEN");
        ActionsScopePath.Secret(repo, "TOKEN").ShouldBe("repos/octo/lanes/actions/secrets/TOKEN");
    }

    [Fact]
    public void GitHubScopeTargetRejectsBlankInvalidOwnersUnknownScopesAndUnsafeNames()
    {
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Organization(" "));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Enterprise(string.Empty));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Repository(" "));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Organization("--org"));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Organization("octo/../evil"));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Enterprise("acme?x=1"));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Enterprise("acme#frag"));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Repository("octo"));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Repository("octo/.."));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Repository("octo/."));
        Should.Throw<ArgumentException>(() => GitHubScopeTarget.Repository("--flag/repo"));
        Should.Throw<ArgumentOutOfRangeException>(() => new GitHubScopeTarget((GitHubScopeKind)99, "octo"));

        var org = GitHubScopeTarget.Organization("octo");
        Should.Throw<ArgumentException>(() => ActionsScopePath.Variable(org, "--flag"));
        Should.Throw<ArgumentException>(() => ActionsScopePath.Variable(org, "VAR/../OTHER"));
        Should.Throw<ArgumentException>(() => ActionsScopePath.Variable(org, "VAR?x=1"));
        Should.Throw<ArgumentException>(() => ActionsScopePath.Secret(org, "SEC#frag"));
        Should.Throw<ArgumentException>(() => ActionsScopePath.Secret(org, "1STARTS_WITH_DIGIT"));
    }

    [Fact]
    public async Task GhApiReadsGetVariableRoutesOrganizationAndRepositoryAndRefusesEnterprise()
    {
        RecordingApiReader reader = new();
        reader.ByPath["orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED"] = VariableNode("true");
        reader.ByPath["repos/octo/lanes/actions/variables/AUTOMATION_LANES_REPO_ENABLED"] = NotFound();

        Result<string?, GhApiFailure> orgRead = await reader.GetVariableAsync(GitHubScopeTarget.Organization("octo"), "AUTOMATION_LANES_ENABLED", Token);
        Result<string?, GhApiFailure> enterpriseRead = await reader.GetVariableAsync(GitHubScopeTarget.Enterprise("acme-ent"), "AUTOMATION_LANES_ENABLED", Token);
        Result<string?, GhApiFailure> repoRead = await reader.GetVariableAsync(GitHubScopeTarget.Repository("octo/lanes"), "AUTOMATION_LANES_REPO_ENABLED", Token);

        orgRead.IsSuccess.ShouldBeTrue();
        orgRead.Value.ShouldBe("true");
        enterpriseRead.IsFailure.ShouldBeTrue();
        enterpriseRead.Error.Message.ShouldBe(ActionsScopePath.EnterpriseVariablesRefusal);
        repoRead.IsSuccess.ShouldBeTrue();
        repoRead.Value.ShouldBeNull();
        reader.Paths.ShouldBe([
            "orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED",
            "repos/octo/lanes/actions/variables/AUTOMATION_LANES_REPO_ENABLED",
        ]);
    }

    [Fact]
    public async Task GhApiReadsListSecretsRoutesOrganizationAndRepositoryAndRefusesEnterprise()
    {
        RecordingApiReader reader = new();
        reader.ByPath["orgs/octo/actions/secrets?per_page=100&page=1"] = SecretsPage("ORG_SECRET");
        reader.ByPath["repos/octo/lanes/actions/secrets?per_page=100&page=1"] = SecretsPage("REPO_SECRET");

        Result<OrganizationSecrets, GhApiFailure> orgSecrets = await reader.ListOrganizationSecretsAsync("octo", Token);
        Result<OrganizationSecrets, GhApiFailure> entSecrets = await reader.ListSecretsAsync(GitHubScopeTarget.Enterprise("acme-ent"), Token);
        Result<OrganizationSecrets, GhApiFailure> repoSecrets = await reader.ListSecretsAsync(GitHubScopeTarget.Repository("octo/lanes"), Token);

        orgSecrets.Value.Secrets.Select(static secret => secret.Name).ShouldBe(["ORG_SECRET"]);
        entSecrets.IsFailure.ShouldBeTrue();
        entSecrets.Error.Message.ShouldBe(ActionsScopePath.EnterpriseSecretsRefusal);
        repoSecrets.Value.Organization.ShouldBe("octo/lanes");
        repoSecrets.Value.Secrets.Select(static secret => secret.Name).ShouldBe(["REPO_SECRET"]);
        reader.Paths.ShouldBe([
            "orgs/octo/actions/secrets?per_page=100&page=1",
            "repos/octo/lanes/actions/secrets?per_page=100&page=1",
        ]);
    }

    [Fact]
    public async Task GhApiReadsGetVariableVisibilityRoutesOrganizationAndRefusesEnterpriseAndRepository()
    {
        RecordingApiReader reader = new();
        reader.ByPath["orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED"] = Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["name"] = "AUTOMATION_LANES_ENABLED",
            ["value"] = "true",
            ["visibility"] = "selected",
        });
        reader.ByPath["orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED/repositories?per_page=100&page=1"] = Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["total_count"] = 1,
            ["repositories"] = new JsonArray(new JsonObject { ["id"] = 42, ["name"] = "lanes" }),
        });

        Result<VariableVisibility, GhApiFailure> orgVisibility = await reader.GetVariableVisibilityAsync(
            GitHubScopeTarget.Organization("octo"),
            "AUTOMATION_LANES_ENABLED",
            Token);
        Result<VariableVisibility, GhApiFailure> enterpriseVisibility = await reader.GetVariableVisibilityAsync(
            GitHubScopeTarget.Enterprise("acme-ent"),
            "AUTOMATION_LANES_ENABLED",
            Token);
        Result<VariableVisibility, GhApiFailure> repoVisibility = await reader.GetVariableVisibilityAsync(
            GitHubScopeTarget.Repository("octo/lanes"),
            "AUTOMATION_LANES_REPO_ENABLED",
            Token);

        orgVisibility.IsSuccess.ShouldBeTrue();
        orgVisibility.Value.Kind.ShouldBe("selected");
        orgVisibility.Value.SelectedRepositoryIds.ShouldBe([42L]);

        enterpriseVisibility.IsFailure.ShouldBeTrue();
        enterpriseVisibility.Error.Message.ShouldBe(ActionsScopePath.EnterpriseVariablesRefusal);

        repoVisibility.IsFailure.ShouldBeTrue();
        repoVisibility.Error.Message.ShouldContain("repository variables do not carry visibility");
        reader.Paths.ShouldBe([
            "orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED",
            "orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED/repositories?per_page=100&page=1",
        ]);
    }

    [Fact]
    public void GhVariableWriterArgumentsRouteOrganizationAndRepositoryAndRefuseEnterprise()
    {
        GhVariableWriter.Arguments(GitHubScopeTarget.Organization("octo"), "AUTOMATION_LANES_ENABLED", true, new VariableVisibility("all", []))
            .ShouldBe(["api", "--method", "PATCH", "orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED", "-f", "value=true", "-f", "visibility=all"]);

        GhVariableWriter.Arguments(GitHubScopeTarget.Organization("octo"), "AUTOMATION_LANES_ENABLED", false, new VariableVisibility("selected", [101, 202]))
            .ShouldBe([
                "api", "--method", "PATCH", "orgs/octo/actions/variables/AUTOMATION_LANES_ENABLED",
                "-f", "value=false", "-f", "visibility=selected",
                "-F", "selected_repository_ids[]=101", "-F", "selected_repository_ids[]=202",
            ]);

        GhVariableWriter.Arguments(GitHubScopeTarget.Repository("octo/lanes"), "AUTOMATION_LANES_REPO_ENABLED", true)
            .ShouldBe(["api", "--method", "PATCH", "repos/octo/lanes/actions/variables/AUTOMATION_LANES_REPO_ENABLED", "-f", "value=true"]);

        NotSupportedException enterpriseError = Should.Throw<NotSupportedException>(() =>
            GhVariableWriter.Arguments(GitHubScopeTarget.Enterprise("acme-ent"), "AUTOMATION_LANES_ENABLED", true));
        enterpriseError.Message.ShouldBe(GhVariableWriter.EnterpriseVariableRefusal);

        Should.Throw<ArgumentNullException>(() => GhVariableWriter.Arguments(GitHubScopeTarget.Organization("octo"), "AUTOMATION_LANES_ENABLED", "true", visibility: null));
    }

    [Fact]
    public void GhSecretWriterArgumentsRouteOrganizationAndRefuseRepositoryAndEnterprise()
    {
        GhSecretWriter.Arguments(GitHubScopeTarget.Organization("octo"), "TOKEN", OrgSecretVisibility.All, [])
            .ShouldBe(["secret", "set", "TOKEN", "--app", "actions", "--org", "octo", "--visibility", "all"]);

        GhSecretWriter.Arguments(GitHubScopeTarget.Organization("octo"), "TOKEN", OrgSecretVisibility.Selected, ["one", "two"])
            .ShouldBe(["secret", "set", "TOKEN", "--app", "actions", "--org", "octo", "--repos", "one,two"]);

        ArgumentException repoError = Should.Throw<ArgumentException>(() =>
            GhSecretWriter.Arguments(GitHubScopeTarget.Repository("octo/lanes"), "TOKEN"));
        repoError.Message.ShouldContain(CiTokenSecret.RepositorySecretRefusal);

        NotSupportedException enterpriseError = Should.Throw<NotSupportedException>(() =>
            GhSecretWriter.Arguments(GitHubScopeTarget.Enterprise("acme-ent"), "TOKEN", OrgSecretVisibility.All, []));
        enterpriseError.Message.ShouldBe(GhSecretWriter.EnterpriseSecretRefusal);

        Should.Throw<ArgumentException>(() =>
            GhSecretWriter.Arguments(CiTokenSecret.Parse("LANE_TOKEN", "octo/lanes", null).Value, null, []));
    }

    [Fact]
    public async Task UnavailableWritersPreserveFailureAndEnterpriseRefusal()
    {
        UnavailableGhVariableWriter unavailableVariables = new("gh missing");
        UnavailableCiSecretWriter unavailableSecrets = new("gh missing");

        Result<Unit, GhApiFailure> enterpriseVariableResult = await unavailableVariables.SetVariableAsync(
            GitHubScopeTarget.Enterprise("acme-ent"),
            "AUTOMATION_LANES_ENABLED",
            "true",
            visibility: null,
            Token);
        Result<Unit, GhApiFailure> repoVariableResult = await unavailableVariables.SetVariableAsync(
            GitHubScopeTarget.Repository("octo/lanes"),
            "AUTOMATION_LANES_REPO_ENABLED",
            "true",
            visibility: null,
            Token);
        Result<Unit, string> enterpriseSecretResult = await unavailableSecrets.SetScopedAsync(
            GitHubScopeTarget.Enterprise("acme-ent"),
            "TOKEN",
            SecretScopeOptions.None,
            "value",
            Token);
        Result<Unit, string> repoSecretResult = await unavailableSecrets.SetScopedAsync(
            GitHubScopeTarget.Repository("octo/lanes"),
            "TOKEN",
            SecretScopeOptions.None,
            "value",
            Token);

        enterpriseVariableResult.Error.Message.ShouldBe(GhVariableWriter.EnterpriseVariableRefusal);
        repoVariableResult.Error.Message.ShouldBe("gh missing");
        enterpriseSecretResult.Error.ShouldBe(GhSecretWriter.EnterpriseSecretRefusal);
        repoSecretResult.Error.ShouldBe(CiTokenSecret.RepositorySecretRefusal);
    }

    [Fact(SkipUnless = nameof(OnUnix), Skip = "The stand-in gh is a shell script")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task StandInGhExecutesScopedVariableAndSecretWritesCleanly()
    {
        string calls = Path.Combine(_root, "calls");
        string stdinFile = Path.Combine(_root, "stdin");
        string gh = Path.Combine(_root, "gh");
        await File.WriteAllTextAsync(
            gh,
            "#!/bin/sh\n"
            + "echo \"$*\" >> '" + calls + "'\n"
            + "cat > '" + stdinFile + "'\n"
            + "exit 0\n",
            Token);
        File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        GhVariableWriter variables = new(gh, TimeSpan.FromSeconds(30), _gate);
        GhSecretWriter secrets = new(gh, TimeSpan.FromSeconds(30), _gate);

        Result<Unit, GhApiFailure> enterpriseVar = await variables.SetVariableAsync(
            GitHubScopeTarget.Enterprise("acme-ent"),
            "AUTOMATION_LANES_ENABLED",
            "true",
            visibility: null,
            Token);
        Result<Unit, GhApiFailure> repoVar = await variables.SetVariableAsync(
            GitHubScopeTarget.Repository("octo/lanes"),
            "AUTOMATION_LANES_REPO_ENABLED",
            "true",
            visibility: null,
            Token);
        Result<Unit, string> enterpriseSecret = await secrets.SetScopedAsync(
            GitHubScopeTarget.Enterprise("acme-ent"),
            "TOKEN",
            SecretScopeOptions.None,
            "secret-value",
            Token);
        Result<Unit, string> repoSecret = await secrets.SetScopedAsync(
            GitHubScopeTarget.Repository("octo/lanes"),
            "TOKEN",
            SecretScopeOptions.None,
            "secret-value",
            Token);
        Result<Unit, string> orgSecret = await secrets.SetScopedAsync(
            GitHubScopeTarget.Organization("octo"),
            "TOKEN",
            new SecretScopeOptions(OrgSecretVisibility.All, []),
            "secret-value",
            Token);

        enterpriseVar.IsFailure.ShouldBeTrue();
        enterpriseVar.Error.Message.ShouldBe(GhVariableWriter.EnterpriseVariableRefusal);
        repoVar.IsSuccess.ShouldBeTrue();
        enterpriseSecret.IsFailure.ShouldBeTrue();
        enterpriseSecret.Error.ShouldBe(GhSecretWriter.EnterpriseSecretRefusal);
        repoSecret.IsFailure.ShouldBeTrue();
        repoSecret.Error.ShouldBe(CiTokenSecret.RepositorySecretRefusal);
        orgSecret.IsSuccess.ShouldBeTrue();

        (await File.ReadAllLinesAsync(calls, Token)).ShouldBe([
            "api --method PATCH repos/octo/lanes/actions/variables/AUTOMATION_LANES_REPO_ENABLED -f value=true",
            "secret set TOKEN --app actions --org octo --visibility all",
        ]);
        (await File.ReadAllTextAsync(stdinFile, Token)).ShouldBe("secret-value");
    }

    private static Result<JsonNode, GhApiFailure> VariableNode(string value) =>
        Result<JsonNode, GhApiFailure>.Success(new JsonObject { ["value"] = value });

    private static Result<JsonNode, GhApiFailure> NotFound() =>
        Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 404", RateLimited: false, Status: 404));

    private static Result<JsonNode, GhApiFailure> SecretsPage(string name) =>
        Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["total_count"] = 1,
            ["secrets"] = new JsonArray(new JsonObject { ["name"] = name, ["updated_at"] = "2026-10-01T00:00:00Z" }),
        });

    private sealed class RecordingApiReader : IGhApiReader
    {
        public List<string> Paths { get; } = [];

        public Dictionary<string, Result<JsonNode, GhApiFailure>> ByPath { get; } = new(StringComparer.Ordinal);

        public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return Task.FromResult(ByPath.TryGetValue(path, out Result<JsonNode, GhApiFailure> answer)
                ? answer
                : NotFound());
        }
    }
}
