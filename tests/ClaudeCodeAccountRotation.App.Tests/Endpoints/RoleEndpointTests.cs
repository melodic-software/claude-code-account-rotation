using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class RoleEndpointTests
{
    private const string LiveEmail = "live@example.com";
    private const string HolderEmail = "holder@example.com";

    private static readonly Uri _check = new("/api/roles/check", UriKind.Relative);

    private static async Task<(AppFactory Factory, SpyReader Reader)> StartAsync(
        CancellationToken cancellationToken,
        IReadOnlyList<string>? tokenOnlyRolePrefixes = null)
    {
        AppFactory factory = new();
        if (tokenOnlyRolePrefixes is not null)
        {
            factory.EditConfiguration(configuration =>
                configuration["tokenOnlyRolePrefixes"] = new JsonArray([.. tokenOnlyRolePrefixes.Select(static prefix => (JsonNode)prefix)]));
        }

        SpyReader reader = new();
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IGhApiReader>(reader));
        await factory.MakeLiveAsync(LiveEmail, cancellationToken);
        return (factory, reader);
    }

    private static Task<Roster> HoldAsync(AppFactory factory, params CiRoleAssignment[] roles) =>
        factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(new RosterEntry(AccountEmail.Parse(HolderEmail).Value).WithCiRoles(roles)),
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task TheDashboardNeverStartsGh()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(TestContext.Current.CancellationToken);
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateClient();
        await HoldAsync(factory, new CiRoleAssignment(new CiRole("AUTOMATIONS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 10, 1)));

        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        reader.Paths.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithNoOrganizationNamedNothingIsRead()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(TestContext.Current.CancellationToken);
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { organization = "  " }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        reader.Paths.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOrganizationThatIsNotALoginIsRefusedBeforeAnyRead()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(TestContext.Current.CancellationToken);
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { organization = "octo/../users" }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        reader.Paths.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARateLimitEndsTheCheckAfterThatCall()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(TestContext.Current.CancellationToken);
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory, new CiRoleAssignment(new CiRole("AUTOMATIONS", CiSecretScope.Organization, "alpha"), new DateOnly(2026, 10, 1)));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true)));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { organization = "beta" }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["message"]!.GetValue<string>().ShouldBe(GhApiReader.RateLimitMessage);
        reader.Paths.ShouldBe(["orgs/alpha/actions/secrets?per_page=100&page=1"]);
    }

    [Fact]
    public async Task TheCheckListsRolesWithHoldersAndVerdicts()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(TestContext.Current.CancellationToken);
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory, new CiRoleAssignment(
            new CiRole("AUTOMATIONS", CiSecretScope.Organization, "octo"),
            new DateOnly(2026, 10, 1),
            new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero)));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SpyReader.SecretsPage(
            3,
            ("AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T09:10:00Z"),
            ("INTAKE_CLAUDE_CODE_OAUTH_TOKEN", "2026-09-01T00:00:00Z"),
            ("INTAKE_CLAUDE_API_KEY", "2026-09-01T00:00:00Z"))));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        JsonArray roles = body["roles"]!.AsArray();
        roles.Select(static role => (
            role!["name"]!.GetValue<string>(),
            role["holder"]?.GetValue<string>(),
            role["token"]?.GetValue<string>(),
            role["key"]?.GetValue<string>())).ShouldBe([
                ("AUTOMATIONS", HolderEmail, "changed", null),
                ("INTAKE", null, "unclaimed", "unclaimed"),
            ]);
        reader.Paths.ShouldBe([
            "orgs/octo/actions/secrets?per_page=100&page=1",
            .. KillSwitches.ForScope(KillSwitchScope.Organization).Select(static kill => kill.PathIn("octo")),
        ]);
    }

    [Fact]
    public async Task ARoleTheCatalogDroppedWithNoSecretLeftIsReleasedFromTheRoster()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(TestContext.Current.CancellationToken);
        await using AppFactory _ = factory;
        factory.EditConfiguration(static configuration => configuration["laneCatalog"] = new JsonObject { ["repository"] = "octo/lanes", ["path"] = "lane-funding.json" });
        using HttpClient client = factory.CreateMutatingClient();
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole maintenance = new("MAINTENANCE", CiSecretScope.Organization, "octo");
        await HoldAsync(factory, new CiRoleAssignment(reviews, new DateOnly(2026, 10, 1)), new CiRoleAssignment(maintenance, new DateOnly(2026, 10, 1)));
        const string catalog = """
            { "version": 1, "org": "octo", "roles": [
              { "id": "reviews", "secretPrefix": "REVIEWS", "tokenSecret": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "keySecret": "REVIEWS_CLAUDE_API_KEY",
                "keyed": true, "category": "review", "lanes": [] } ] }
            """;
        reader.Answers.Enqueue(SpyReader.RepositoryFile(catalog));
        using HttpResponseMessage loaded = await client.PostAsync(new Uri("/api/lane-catalog/refresh", UriKind.Relative), null, TestContext.Current.CancellationToken);
        loaded.StatusCode.ShouldBe(HttpStatusCode.OK, await loaded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SpyReader.SecretsPage(1, ("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T00:00:00Z"))));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["released"]!.AsArray().Select(static name => name!.GetValue<string>()).ShouldBe(["MAINTENANCE in org octo"]);
        body["roles"]!.AsArray().Select(static role => role!["name"]!.GetValue<string>()).ShouldBe(["REVIEWS"]);
        Roster roster = await factory.Services.GetRequiredService<RosterFile>().ReadAsync(TestContext.Current.CancellationToken);
        roster.Find(AccountEmail.Parse(HolderEmail).Value)!.CiRoles.Select(static held => held.Role).ShouldBe([reviews]);
    }

    [Fact]
    public async Task ATokenOnlyRoleHasNoKeyHalfToJudge()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(
            TestContext.Current.CancellationToken,
            tokenOnlyRolePrefixes: ["ISSUE_LANE", "REVIEWS"]);
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        await HoldAsync(factory, new CiRoleAssignment(reviews, new DateOnly(2026, 10, 1), new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero), new DateOnly(2026, 10, 1), null));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SpyReader.SecretsPage(
            3,
            ("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T09:00:30Z"),
            ("ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN", "2026-09-01T00:00:00Z"),
            ("ISSUE_LANE_CLAUDE_API_KEY", "2026-09-01T00:00:00Z"))));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, TestContext.Current.CancellationToken);

        JsonArray roles = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["roles"]!.AsArray();
        roles.Select(static role => (
            role!["name"]!.GetValue<string>(),
            role["token"]?.GetValue<string>(),
            role["keySecret"]?.GetValue<string>(),
            role["hasKey"]!.GetValue<bool>(),
            role["key"]?.GetValue<string>())).ShouldBe([
                ("ISSUE_LANE", "unclaimed", null, false, null),
                ("REVIEWS", "ok", null, false, null),
            ]);
    }

    [Fact]
    public async Task TheUnclaimedRolesCheckRolesFindsAreRecordedOnACardInOneSave()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(TestContext.Current.CancellationToken);
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        await HoldAsync(factory);
        JsonObject listing = SpyReader.SecretsPage(
            3,
            ("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T12:00:00Z"),
            ("ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T12:00:00Z"),
            ("AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T12:00:00Z"));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(listing.DeepClone()));

        using HttpResponseMessage first = await client.PostAsJsonAsync(_check, new { organization = "octo" }, TestContext.Current.CancellationToken);
        JsonArray unclaimed = (await first.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["roles"]!.AsArray();
        unclaimed.Select(static role => (role!["name"]!.GetValue<string>(), role["token"]?.GetValue<string>())).ShouldBe([
            ("AUTOMATIONS", "unclaimed"),
            ("ISSUE_LANE", "unclaimed"),
            ("REVIEWS", "unclaimed"),
        ]);

        JsonObject repair = new()
        {
            ["ciTokenGeneratedOn"] = "2026-10-01",
            ["ciTokenSecrets"] = new JsonArray([.. unclaimed.Select(static role => (JsonNode)new JsonObject
            {
                ["name"] = role!["tokenSecret"]!.GetValue<string>(),
                ["organization"] = role["organization"]!.GetValue<string>(),
            })]),
        };
        using HttpResponseMessage saved = await client.PatchAsJsonAsync(new Uri("/api/accounts/" + Uri.EscapeDataString(HolderEmail), UriKind.Relative), repair, TestContext.Current.CancellationToken);

        saved.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), TestContext.Current.CancellationToken))!;
        dashboard["accounts"]!.AsArray().Single(card => card!["email"]!.GetValue<string>() == HolderEmail)!["roster"]!["ciRoles"]!.AsArray()
            .Select(static role => (role!["tokenSecret"]!.GetValue<string>(), role["tokenSetOn"]!.GetValue<string>()))
            .OrderBy(static role => role.Item1, StringComparer.Ordinal)
            .ShouldBe([
                ("AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01"),
                ("ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01"),
                ("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01"),
            ]);
        JsonArray history = (await client.GetFromJsonAsync<JsonArray>(new Uri("/api/lane-history", UriKind.Relative), TestContext.Current.CancellationToken))!;
        history.Select(static line => ((string?)line!["account"], (string?)line["via"])).ShouldBe([(HolderEmail, "edit"), (HolderEmail, "edit"), (HolderEmail, "edit")]);

        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(listing));
        using HttpResponseMessage second = await client.PostAsJsonAsync(_check, new { organization = "octo" }, TestContext.Current.CancellationToken);
        (await second.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["roles"]!.AsArray()
            .Select(static role => (role!["name"]!.GetValue<string>(), role["holder"]?.GetValue<string>(), role["token"]?.GetValue<string>()))
            .ShouldBe([
                ("AUTOMATIONS", HolderEmail, "unknown"),
                ("ISSUE_LANE", HolderEmail, "unknown"),
                ("REVIEWS", HolderEmail, "unknown"),
            ]);
    }

    [Fact]
    public async Task AnUnknownHalfCarriesItsReason()
    {
        (AppFactory factory, SpyReader reader) = await StartAsync(TestContext.Current.CancellationToken);
        await using AppFactory _ = factory;
        using HttpClient client = factory.CreateMutatingClient();
        DateTimeOffset setAt = new(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        await HoldAsync(
            factory,
            new CiRoleAssignment(new CiRole("AUTOMATIONS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 10, 1), null, new DateOnly(2026, 10, 1), setAt),
            new CiRoleAssignment(new CiRole("ISSUE_LANE", CiSecretScope.Organization, "octo"), new DateOnly(2026, 10, 1), setAt));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SpyReader.SecretsPage(
            3,
            ("AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T12:00:00Z"),
            ("AUTOMATIONS_CLAUDE_API_KEY", "2026-10-01T08:00:00Z"),
            ("ISSUE_LANE_CLAUDE_CODE_OAUTH_TOKEN", "not a time"))));

        using HttpResponseMessage response = await client.PostAsJsonAsync(_check, new { }, TestContext.Current.CancellationToken);

        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["roles"]!.AsArray().Select(static role => (
            role!["name"]!.GetValue<string>(),
            role["token"]?.GetValue<string>(),
            role["tokenReason"]?.GetValue<string>(),
            role["key"]?.GetValue<string>(),
            role["keyReason"]?.GetValue<string>())).ShouldBe([
                ("AUTOMATIONS", "unknown", "noInstant", "unknown", "olderThanWrite"),
                ("ISSUE_LANE", "unknown", "noListedTime", null, null),
            ]);
    }

    private static JsonObject FullPage(int total, string stem) =>
        SpyReader.SecretsPage(total, [.. Enumerable.Range(0, 100).Select(index => (stem + index + "_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T00:00:00Z"))]);

    [Fact]
    public async Task ATooLowTotalStopsTheListingOnlyAtAShortPage()
    {
        SpyReader reader = new();
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(FullPage(1, "A")));
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SpyReader.SecretsPage(1, ("B_CLAUDE_CODE_OAUTH_TOKEN", "2026-10-01T00:00:00Z"))));

        Result<OrganizationSecrets, GhApiFailure> listed = await reader.ListOrganizationSecretsAsync("octo", TestContext.Current.CancellationToken);

        listed.Value.Secrets.Count.ShouldBe(101);
        listed.Value.Secrets[^1].Name.ShouldBe("B_CLAUDE_CODE_OAUTH_TOKEN");
        reader.Paths.ShouldBe([
            "orgs/octo/actions/secrets?per_page=100&page=1",
            "orgs/octo/actions/secrets?per_page=100&page=2",
        ]);
    }

    [Fact]
    public async Task AListingPastFiftyPagesIsReportedAndNotUsed()
    {
        SpyReader reader = new();
        for (int page = 0; page < 51; page++)
        {
            reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(FullPage(6000, "P" + page + "_")));
        }

        Result<OrganizationSecrets, GhApiFailure> listed = await reader.ListOrganizationSecretsAsync("octo", TestContext.Current.CancellationToken);

        listed.Error.Message.ShouldContain("50 pages");
        listed.Error.RateLimited.ShouldBeFalse();
        reader.Paths.Count.ShouldBe(50);
    }

    [Fact]
    public async Task ASecretWithAnUnreadableTimeIsKeptWithNone()
    {
        SpyReader reader = new();
        reader.Answers.Enqueue(Result<JsonNode, GhApiFailure>.Success(SpyReader.SecretsPage(1, ("A_CLAUDE_CODE_OAUTH_TOKEN", "not a time"))));

        Result<OrganizationSecrets, GhApiFailure> listed = await reader.ListOrganizationSecretsAsync("octo", TestContext.Current.CancellationToken);

        listed.Value.Secrets.ShouldBe([new ListedSecret("A_CLAUDE_CODE_OAUTH_TOKEN", null)]);
    }
}
