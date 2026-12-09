using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>
/// A held lane catalog re-read once it is older than ten minutes, and a re-read
/// that fails leaving the last good catalog in charge of token-only writes
/// while every write that sends an API key half still refuses.
/// </summary>
public sealed partial class CiTokenRoleEndpointTests
{
    private static readonly object _reviews = new { prefix = "REVIEWS", organization = "octo" };

    private static readonly Uri _refresh = new("/api/lane-catalog/refresh", UriKind.Relative);

    private static async Task LoadCatalogAsync(HttpClient client)
    {
        using HttpResponseMessage loaded = await client.PostAsync(_refresh, content: null, TestContext.Current.CancellationToken);
        loaded.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static void FailCatalog(PathReader reader) =>
        reader.Answers[CatalogPath] = Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 502", RateLimited: false, Status: 502));

    private static async Task<string?> RefusalAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]?.GetValue<string>();

    /// <summary>An account with a stored Console key and a pasted CI token, the catalog read once, then eleven minutes later the catalog unreadable.</summary>
    private static async Task<(AppFactory Factory, PathReader Reader, HttpClient Client)> StaleAndUnreadableAsync()
    {
        (AppFactory factory, PathReader reader) = await StartAsync(withKey: true, TestContext.Current.CancellationToken, withCatalog: true);
        AnswerCatalog(reader);
        AnswerAll(reader, "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "REVIEWS_CLAUDE_API_KEY", "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "AUTOMATIONS_CLAUDE_API_KEY");
        HttpClient client = factory.CreateMutatingClient();
        using (HttpResponseMessage pasted = await PasteTokenAsync(client, _pastedToken))
        {
            pasted.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await LoadCatalogAsync(client);
        factory.Clock.Advance(TimeSpan.FromMinutes(11));
        FailCatalog(reader);
        return (factory, reader, client);
    }

    [Fact]
    public async Task AStaleCatalogThatCannotBeReReadStillLetsATokenOnlyAssignThrough()
    {
        (AppFactory factory, PathReader reader, HttpClient client) = await StaleAndUnreadableAsync();
        await using AppFactory host = factory;
        using HttpClient owned = client;

        using HttpResponseMessage assigned = await AssignRoleAsync(client, _reviews, "token");

        assigned.StatusCode.ShouldBe(HttpStatusCode.OK, await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        factory.Secrets.Sets.Select(static set => (set.Secret.Name, set.Value)).ShouldBe([("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", _pastedToken)]);
        reader.Paths.Count(static path => path == CatalogPath).ShouldBe(2, "the write re-read the stale catalog before using the last good one");
        JsonObject view = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/lane-catalog", UriKind.Relative), TestContext.Current.CancellationToken))!;
        view["error"]!.GetValue<string>().ShouldContain("HTTP 502");
        view["readAt"]!.GetValue<DateTimeOffset>().ShouldBe(new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("key")]
    [InlineData("both")]
    public async Task AStaleCatalogThatCannotBeReReadRefusesAnAssignThatSendsAKey(string halves)
    {
        (AppFactory factory, _, HttpClient client) = await StaleAndUnreadableAsync();
        await using AppFactory host = factory;
        using HttpClient owned = client;

        using HttpResponseMessage assigned = await AssignRoleAsync(client, _reviews, halves);

        assigned.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await RefusalAsync(assigned)).ShouldBe("CatalogUnreadable");
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedManualRefreshLetsATokenOnlyAssignThroughOnTheLastGoodCatalog()
    {
        (AppFactory factory, PathReader reader) = await StartAsync(withKey: false, TestContext.Current.CancellationToken, withCatalog: true);
        await using AppFactory host = factory;
        AnswerCatalog(reader);
        AnswerAll(reader, "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN");
        using HttpClient client = factory.CreateMutatingClient();
        using (HttpResponseMessage pasted = await PasteTokenAsync(client, _pastedToken))
        {
            pasted.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await LoadCatalogAsync(client);
        FailCatalog(reader);
        using (HttpResponseMessage failed = await client.PostAsync(_refresh, content: null, TestContext.Current.CancellationToken))
        {
            failed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }

        using HttpResponseMessage assigned = await AssignRoleAsync(client, new { prefix = "AUTOMATIONS", organization = "octo" }, "token");

        assigned.StatusCode.ShouldBe(HttpStatusCode.OK, await assigned.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN"]);
    }

    [Fact]
    public async Task AStaleCatalogThatCannotBeReReadStillGeneratesForATokenOnlyRoleButNotAKeyedOne()
    {
        (AppFactory factory, _, HttpClient client) = await StaleAndUnreadableAsync();
        await using AppFactory host = factory;
        using HttpClient owned = client;

        List<string> bodies = await AssignAsync(client, new { roles = new[] { new { prefix = "AUTOMATIONS", organization = "octo" } } }, TestContext.Current.CancellationToken);
        using HttpResponseMessage keyed = await client.PostAsJsonAsync(Account(Email, "/ci-token"), Confirmed(new { roles = new[] { _reviews } }), TestContext.Current.CancellationToken);

        keyed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await RefusalAsync(keyed)).ShouldBe("CatalogUnreadable");
        JsonNode.Parse(bodies[^1])!["state"]!.GetValue<string>().ShouldBe("Completed");
        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN"]);
    }

    [Fact]
    public async Task PushRefusesWhenAStaleCatalogCannotBeReRead()
    {
        (AppFactory factory, _, HttpClient client) = await StaleAndUnreadableAsync();
        await using AppFactory host = factory;
        using HttpClient owned = client;
        RosterEntry held = (await RosterAsync(factory)).Find(Parse(Email))!;
        await SeedAsync(factory, held.ClaimingToken(new CiRole("REVIEWS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 6, 1), null));

        using HttpResponseMessage pushed = await PushAsync(client);

        pushed.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await RefusalAsync(pushed)).ShouldBe("CatalogUnreadable");
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACatalogReadWithinTenMinutesIsNotReadAgainForAWrite()
    {
        (AppFactory factory, PathReader reader) = await StartAsync(withKey: false, TestContext.Current.CancellationToken, withCatalog: true);
        await using AppFactory host = factory;
        AnswerCatalog(reader);
        AnswerAll(reader, "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN");
        using HttpClient client = factory.CreateMutatingClient();
        using (HttpResponseMessage pasted = await PasteTokenAsync(client, _pastedToken))
        {
            pasted.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await LoadCatalogAsync(client);
        factory.Clock.Advance(TimeSpan.FromMinutes(9));

        using HttpResponseMessage assigned = await AssignRoleAsync(client, new { prefix = "AUTOMATIONS", organization = "octo" }, "token");

        assigned.StatusCode.ShouldBe(HttpStatusCode.OK);
        reader.Paths.Count(static path => path == CatalogPath).ShouldBe(1);
    }

    [Fact]
    public async Task AStaleCatalogIsReReadBeforeAWriteAndTheWriteFollowsTheNewOne()
    {
        (AppFactory factory, PathReader reader) = await StartAsync(withKey: true, TestContext.Current.CancellationToken, withCatalog: true);
        await using AppFactory host = factory;
        AnswerCatalog(reader);
        AnswerAll(reader, "REVIEWS_CLAUDE_API_KEY", "AUTOMATIONS_CLAUDE_API_KEY");
        RosterEntry held = (await RosterAsync(factory)).Find(Parse(Email))!;
        await SeedAsync(factory, held
            .ClaimingToken(new CiRole("REVIEWS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 6, 1), null)
            .ClaimingToken(new CiRole("AUTOMATIONS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 6, 1), null));
        using HttpClient client = factory.CreateMutatingClient();
        await LoadCatalogAsync(client);
        factory.Clock.Advance(TimeSpan.FromMinutes(11));
        reader.Answers[CatalogPath] = Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["type"] = "file",
            ["encoding"] = "base64",
            ["content"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(CatalogJson.Replace("\"keyed\": false", "\"keyed\": true", StringComparison.Ordinal))),
        });

        using HttpResponseMessage pushed = await PushAsync(client);

        pushed.StatusCode.ShouldBe(HttpStatusCode.OK, await pushed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        factory.Secrets.Sets.Select(static set => set.Secret.Name).ShouldBe(["REVIEWS_CLAUDE_API_KEY", "AUTOMATIONS_CLAUDE_API_KEY"]);
        reader.Paths.Count(static path => path == CatalogPath).ShouldBe(2);
    }
}
