using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class CiTokenEndpointTests
{
    private const string Email = "lane@example.com";
    private const string Code = "one-time-code#state";

    private static readonly Uri _accounts = new("/api/accounts", UriKind.Relative);
    private static readonly string[] _laneRepositories = ["lane-one", "lane-two"];

    private static Uri Start(string email = Email) => new("/api/accounts/" + Uri.EscapeDataString(email) + "/ci-token", UriKind.Relative);

    private static Uri CodePath(string id) => new("/api/ci-token-sessions/" + id + "/code", UriKind.Relative);

    private static async Task<AppFactory> RosteredAsync(CancellationToken cancellationToken)
    {
        AppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync(
            _accounts,
            new { email = Email, browser = "edge", browserProfileDirectory = "Profile 2" },
            cancellationToken);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);
        return factory;
    }

    private static async Task<Roster> StoredRosterAsync(AppFactory factory, CancellationToken cancellationToken) =>
        await factory.Services.GetRequiredService<RosterFile>().ReadAsync(cancellationToken);

    [Fact]
    public async Task TheTokenGoesToGhAndTheRosterRecordsTheSecretButThePageNeverSeesIt()
    {
        await using AppFactory factory = await RosteredAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage started = await client.PostAsJsonAsync(
            Start(),
            new { secretName = "CLAUDE_CODE_OAUTH_TOKEN", organization = "octo", visibility = "selected", repositories = _laneRepositories },
            TestContext.Current.CancellationToken);
        started.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject session = (await started.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;

        (BrowserFamily browser, string? profile, Uri url) = factory.Browser.Launched.Single();
        browser.ShouldBe(BrowserFamily.Edge);
        profile.ShouldBe("Profile 2");
        url.AbsoluteUri.ShouldBe(SetupTokenScript.SignInUrl + "&login_hint=lane%40example.com");

        using HttpResponseMessage answered = await client.PostAsJsonAsync(
            CodePath(session["id"]!.GetValue<string>()),
            new { code = Code },
            TestContext.Current.CancellationToken);
        string body = await answered.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        answered.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonNode.Parse(body)!["state"]!.GetValue<string>().ShouldBe("Completed");
        body.ShouldNotContain("sk-ant");
        body.ShouldNotContain(Code);

        (CiTokenSecret secret, OrgSecretVisibility? visibility, IReadOnlyList<string> repositories, string value) = factory.Secrets.Sets.Single();
        value.ShouldBe(SetupTokenScript.Token);
        secret.ShouldBe(new CiTokenSecret("CLAUDE_CODE_OAUTH_TOKEN", CiSecretScope.Organization, "octo"));
        visibility.ShouldBe(OrgSecretVisibility.Selected);
        repositories.ShouldBe(["lane-one", "lane-two"]);

        RosterEntry entry = (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(AccountEmail.Parse(Email).Value)!;
        entry.CiTokenSecret.ShouldBe(secret);
        entry.CiTokenGeneratedOn.ShouldNotBeNull();

        string dashboard = await client.GetStringAsync(new Uri("/api/dashboard", UriKind.Relative), TestContext.Current.CancellationToken);
        dashboard.ShouldContain("\"ciTokenSecret\":{\"name\":\"CLAUDE_CODE_OAUTH_TOKEN\",\"repository\":null,\"organization\":\"octo\"}");
        factory.Logs.Lines.ShouldAllBe(line => !line.Contains("sk-ant", StringComparison.Ordinal) && !line.Contains(Code, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{\"secretName\":\"GITHUB_TOKEN\",\"repository\":\"octo/repo\"}")]
    [InlineData("{\"secretName\":\"1BAD\",\"repository\":\"octo/repo\"}")]
    [InlineData("{\"secretName\":\"OK\"}")]
    [InlineData("{\"secretName\":\"OK\",\"repository\":\"octo/repo\",\"organization\":\"octo\"}")]
    [InlineData("{\"secretName\":\"OK\",\"repository\":\"octo/repo; rm -rf\"}")]
    [InlineData("{\"secretName\":\"OK\",\"repository\":\"octo/repo\",\"visibility\":\"all\"}")]
    [InlineData("{\"secretName\":\"OK\",\"organization\":\"octo\",\"visibility\":\"selected\"}")]
    [InlineData("{\"secretName\":\"OK\",\"organization\":\"octo\",\"visibility\":\"public\"}")]
    public async Task ATargetGitHubWouldRefuseIsRefusedBeforeAnythingStarts(string json)
    {
        await using AppFactory factory = await RosteredAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(
            Start(),
            content,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        factory.SetupToken.Children.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("{\"secretName\":\"LANE_TOKEN\",\"repository\":\"octo/lane-one\"}")]
    [InlineData("{\"secretName\":\"CLAUDE_TOKEN\",\"repository\":\"octo/repo\"}")]
    [InlineData("{\"secretName\":\"CLAUDE_CODE_OAUTH_TOKEN\",\"repository\":\"octo/repo\"}")]
    [InlineData("{\"secretName\":\"reviews_claude_code_oauth_token\",\"repository\":\"octo/repo\"}")]
    [InlineData("{\"secretName\":\"INTAKE_CLAUDE_API_KEY\",\"repository\":\"octo/repo\",\"force\":true,\"allowRepoScope\":true}")]
    public async Task ASecretInOneRepositoryIsRefusedBeforeAnythingStartsWhateverItsName(string json)
    {
        await using AppFactory factory = await RosteredAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(Start(), content, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["error"]!.GetValue<string>()
            .ShouldBe(CiTokenSecret.RepositorySecretRefusal);
        factory.SetupToken.Children.ShouldBeEmpty();
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAccountOffTheRosterIsRefused()
    {
        await using AppFactory factory = await RosteredAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            Start("stranger@example.com"),
            new { secretName = "CLAUDE_CODE_OAUTH_TOKEN", organization = "octo", visibility = "all" },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        factory.SetupToken.Children.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACrossOriginStartIsRefused()
    {
        await using AppFactory factory = await RosteredAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            Start(),
            new { secretName = "CLAUDE_CODE_OAUTH_TOKEN", organization = "octo", visibility = "all" },
            TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeFalse();
        factory.SetupToken.Children.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnknownSessionIsNotFound()
    {
        await using AppFactory factory = await RosteredAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(CodePath("nope"), new { code = Code }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CancellingOrReplacingACiTokenSessionUnblocksStartingANewOne()
    {
        await using AppFactory factory = await RosteredAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        object body = new { secretName = "CLAUDE_CODE_OAUTH_TOKEN", organization = "octo", visibility = "all" };

        using HttpResponseMessage first = await client.PostAsJsonAsync(Start(), body, TestContext.Current.CancellationToken);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        string firstId = (await first.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["id"]!.GetValue<string>();
        ScriptedSetupTokenChild firstChild = factory.SetupToken.Last;

        using HttpResponseMessage blocked = await client.PostAsJsonAsync(Start(), body, TestContext.Current.CancellationToken);
        blocked.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await blocked.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!
            .GetValue<string>().ShouldBe("LoginInProgress");

        using HttpResponseMessage cancelled = await client.PostAsync(
            new Uri("/api/ci-token-sessions/" + firstId + "/cancel", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);
        cancelled.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await cancelled.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["state"]!
            .GetValue<string>().ShouldBe(nameof(LoginSessionState.Cancelled));
        firstChild.Killed.ShouldBeTrue();

        using HttpResponseMessage second = await client.PostAsJsonAsync(Start(), body, TestContext.Current.CancellationToken);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        string secondId = (await second.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["id"]!.GetValue<string>();
        ScriptedSetupTokenChild secondChild = factory.SetupToken.Last;

        using HttpResponseMessage replaced = await client.PostAsJsonAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(Email) + "/ci-token?replace=true", UriKind.Relative),
            body,
            TestContext.Current.CancellationToken);
        replaced.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await replaced.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["id"]!
            .GetValue<string>().ShouldNotBe(secondId);
        secondChild.Killed.ShouldBeTrue();
    }
}
