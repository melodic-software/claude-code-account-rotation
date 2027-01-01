using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class RosterCiRoleEndpointTests
{
    private const string LiveEmail = "live@example.com";
    private const string NewEmail = "new@example.com";

    private static readonly AccountEmail _newAccount = AccountEmail.Parse(NewEmail).Value;
    private static readonly AccountEmail _otherAccount = AccountEmail.Parse("other@example.com").Value;
    private static readonly Uri _accounts = new("/api/accounts", UriKind.Relative);
    private static readonly CiRole _automations = new("AUTOMATIONS", CiSecretScope.Organization, "octo");
    private static readonly CiRole _reviews = new("REVIEWS", CiSecretScope.Organization, "octo");

    private const string RepairAutomations =
        """{ "ciTokenGeneratedOn": "2026-10-06", "ciTokenSecret": { "name": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" } }""";

    private static Uri Account(string email) => new("/api/accounts/" + Uri.EscapeDataString(email), UriKind.Relative);

    private static async Task<AppFactory> LiveOnAsync(CancellationToken cancellationToken)
    {
        AppFactory factory = new();
        await factory.MakeLiveAsync(LiveEmail, cancellationToken);
        return factory;
    }

    private static async Task<RosterEntry> StoredAsync(AppFactory factory, CancellationToken cancellationToken)
    {
        using RosterFile file = new(factory.AppData);
        return (await file.ReadAsync(cancellationToken)).Find(_newAccount)!;
    }

    private static async Task<HttpResponseMessage> PatchAsync(HttpClient client, string json)
    {
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");
        return await client.PatchAsync(Account(NewEmail), content, TestContext.Current.CancellationToken);
    }

    private static Task<Roster> SeedAsync(AppFactory factory, Func<Roster, Roster> change, string via = LaneVia.Edit) =>
        factory.Services.GetRequiredService<RosterFile>().UpdateAsync(change, TestContext.Current.CancellationToken, via);

    private static async Task AddThenClaimAsync(AppFactory factory, HttpClient client, Func<RosterEntry, RosterEntry> claim, string via = LaneVia.Edit)
    {
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);
        await SeedAsync(factory, roster => roster.With(claim(roster.Find(_newAccount)!)), via);
    }

    private static Task<Roster> RosterAsync(AppFactory factory) =>
        factory.Services.GetRequiredService<RosterFile>().ReadAsync(TestContext.Current.CancellationToken);

    private static async Task<List<(string? Previous, string? Account)>> MovesAsync(HttpClient client)
    {
        JsonArray history = (await client.GetFromJsonAsync<JsonArray>(new Uri("/api/lane-history", UriKind.Relative), TestContext.Current.CancellationToken))!;
        return [.. history.Select(static line => ((string?)line!["previous"], (string?)line["account"]))];
    }

    private static async Task<JsonObject> DashboardAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), TestContext.Current.CancellationToken))!;

    private static JsonNode RosterOf(JsonObject dashboard) =>
        dashboard["accounts"]!.AsArray().Single(card => card!["email"]!.GetValue<string>() == NewEmail)!["roster"]!;

    [Fact]
    public async Task ARoleHalfTheAccountDoesNotHoldIsRefusedAndNothingChanges()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);
        string rosterPath = Path.Combine(factory.AppData, RosterFile.FileName);
        string handWritten = "{\n    \"accounts\": [ { \"email\": \"" + NewEmail + "\", \"kept\": \"by hand\" } ]\n}\n";
        await File.WriteAllTextAsync(rosterPath, handWritten, TestContext.Current.CancellationToken);
        string historyPath = Path.Combine(factory.AppData, LaneHistoryFile.FileName);
        string? historyBefore = File.Exists(historyPath) ? await File.ReadAllTextAsync(historyPath, TestContext.Current.CancellationToken) : null;

        using HttpResponseMessage response = await PatchAsync(
            client,
            """{ "ciRoles": [ { "prefix": "AUTOMATIONS", "organization": "octo", "keySetOn": "2026-10-01" } ] }""");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("RoleHalfNotHeld");
        (await File.ReadAllTextAsync(rosterPath, TestContext.Current.CancellationToken)).ShouldBe(handWritten);
        (File.Exists(historyPath) ? await File.ReadAllTextAsync(historyPath, TestContext.Current.CancellationToken) : null).ShouldBe(historyBefore);
    }

    [Fact]
    public async Task AnEditWhileTheRosterDoesNotParseIsRefusedAndLeavesTheFileAsItWas()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        string rosterPath = Path.Combine(factory.AppData, RosterFile.FileName);
        const string broken = "{ \"accounts\": [ { \"email\": \"new@example.com\", ";
        await File.WriteAllTextAsync(rosterPath, broken, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await PatchAsync(client, """{ "notes": "edited" }""");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("RosterUnreadable");
        (await File.ReadAllTextAsync(rosterPath, TestContext.Current.CancellationToken)).ShouldBe(broken);
    }

    [Fact]
    public async Task AStaleRepairDoesNotTakeATokenHalfAnotherAccountWasAssignedSince()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        DateTimeOffset assignedAt = new(2026, 10, 6, 9, 0, 0, TimeSpan.Zero);
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_newAccount)));
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_otherAccount).ClaimingToken(_automations, new DateOnly(2026, 10, 6), assignedAt)), LaneVia.Assign);

        using HttpResponseMessage response = await PatchAsync(
            client,
            """{ "ciTokenGeneratedOn": "2026-10-01", "ciTokenSecret": { "name": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" } }""");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("TokenHalfHeldElsewhere");
        Roster roster = await RosterAsync(factory);
        roster.Find(_newAccount)!.CiRoles.ShouldBeEmpty();
        roster.Find(_otherAccount)!.CiRoles.ShouldBe([new CiRoleAssignment(_automations, new DateOnly(2026, 10, 6), assignedAt)]);
        List<(string?, string?)> moves = await MovesAsync(client);
        moves.ShouldNotContain((_otherAccount.Value, _newAccount.Value));
    }

    [Fact]
    public async Task TheRepairAfterAFailedRosterWriteTakesATokenHalfTheToolSetOnAnEarlierDay()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        DateTimeOffset assignedAt = new(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_newAccount)));
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_otherAccount).ClaimingToken(_automations, new DateOnly(2026, 1, 15), assignedAt)), LaneVia.Assign);

        using HttpResponseMessage response = await PatchAsync(client, RepairAutomations);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Roster roster = await RosterAsync(factory);
        roster.Find(_newAccount)!.CiRoles.ShouldBe([new CiRoleAssignment(_automations, new DateOnly(2026, 10, 6))]);
        roster.Find(_otherAccount)!.CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheRepairIsRefusedWhenTheToolSetTheHalfOnTheSameDay()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        DateTimeOffset assignedAt = new(2026, 10, 6, 9, 0, 0, TimeSpan.Zero);
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_newAccount)).With(new RosterEntry(_otherAccount).ClaimingToken(_automations, new DateOnly(2026, 10, 6), assignedAt)));

        using HttpResponseMessage response = await PatchAsync(client, RepairAutomations);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await RosterAsync(factory)).Find(_otherAccount)!.CiRoles.ShouldBe([new CiRoleAssignment(_automations, new DateOnly(2026, 10, 6), assignedAt)]);
    }

    [Fact]
    public async Task TheRepairStillTakesATokenHalfSetByHandOnAnEarlierDay()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_newAccount)).With(new RosterEntry(_otherAccount).ClaimingToken(_automations, new DateOnly(2026, 1, 15), null)));

        using HttpResponseMessage response = await PatchAsync(client, RepairAutomations);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Roster roster = await RosterAsync(factory);
        roster.Find(_newAccount)!.CiRoles.ShouldBe([new CiRoleAssignment(_automations, new DateOnly(2026, 10, 6))]);
        roster.Find(_otherAccount)!.CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepairNamingSeveralRolesRecordsEachInOneWrite()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_newAccount)));

        using HttpResponseMessage response = await PatchAsync(
            client,
            """{ "ciTokenGeneratedOn": "2026-10-06", "ciTokenSecret": { "name": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" }, "ciTokenSecrets": [ { "name": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" } ] }""");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, TestContext.Current.CancellationToken)).CiRoles.ShouldBe([
            new CiRoleAssignment(_automations, new DateOnly(2026, 10, 6)),
            new CiRoleAssignment(_reviews, new DateOnly(2026, 10, 6)),
        ]);
    }

    [Fact]
    public async Task ARepairWithOneRefusedRoleRecordsNoneOfThem()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        DateTimeOffset assignedAt = new(2026, 10, 6, 9, 0, 0, TimeSpan.Zero);
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_newAccount)).With(new RosterEntry(_otherAccount).ClaimingToken(_reviews, new DateOnly(2026, 10, 6), assignedAt)));
        string rosterPath = Path.Combine(factory.AppData, RosterFile.FileName);
        string before = await File.ReadAllTextAsync(rosterPath, TestContext.Current.CancellationToken);
        string historyPath = Path.Combine(factory.AppData, LaneHistoryFile.FileName);
        string historyBefore = await File.ReadAllTextAsync(historyPath, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await PatchAsync(
            client,
            """{ "ciTokenGeneratedOn": "2026-10-06", "ciTokenSecrets": [ { "name": "AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" }, { "name": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" } ] }""");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("TokenHalfHeldElsewhere");
        (await File.ReadAllTextAsync(rosterPath, TestContext.Current.CancellationToken)).ShouldBe(before);
        (await File.ReadAllTextAsync(historyPath, TestContext.Current.CancellationToken)).ShouldBe(historyBefore);
    }

    [Theory]
    [InlineData("""{ "ciTokenGeneratedOn": "2026-10-06", "ciTokenSecrets": { "name": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" } }""")]
    [InlineData("""{ "ciTokenGeneratedOn": "2026-10-06", "ciTokenSecrets": [ "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN" ] }""")]
    [InlineData("""{ "ciTokenGeneratedOn": "2026-10-06", "ciTokenSecret": { "name": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" }, "ciTokenSecrets": [ { "name": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "OCTO" } ] }""")]
    public async Task ARepairListThatIsNotAListOfDistinctSecretsIsRefused(string json)
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_newAccount)));

        using HttpResponseMessage response = await PatchAsync(client, json);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredAsync(factory, TestContext.Current.CancellationToken)).CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task AStaleFormThatUnticksOneRoleLeavesTheRoleAnotherAccountTookSinceWithIt()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        DateOnly january = new(2026, 1, 15);
        await SeedAsync(factory, roster => roster.With(new RosterEntry(_newAccount)
            .ClaimingToken(_automations, january, null).ClaimingKey(_automations, january, null)
            .ClaimingToken(_reviews, january, null).ClaimingKey(_reviews, january, null)));
        DateTimeOffset assignedAt = new(2026, 10, 6, 9, 0, 0, TimeSpan.Zero);
        await SeedAsync(
            factory,
            roster => roster.With(new RosterEntry(_otherAccount).ClaimingToken(_automations, new DateOnly(2026, 10, 6), assignedAt).ClaimingKey(_automations, new DateOnly(2026, 10, 6), assignedAt)),
            LaneVia.Assign);

        using HttpResponseMessage stale = await PatchAsync(
            client,
            """{ "ciRoles": [ { "prefix": "AUTOMATIONS", "organization": "octo", "tokenSetOn": "2026-01-15", "keySetOn": "2026-01-15" } ] }""");
        using HttpResponseMessage removed = await PatchAsync(
            client,
            """{ "removeCiRoles": [ { "tokenSecret": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" } ] }""");

        stale.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        removed.StatusCode.ShouldBe(HttpStatusCode.OK);
        Roster roster = await RosterAsync(factory);
        roster.Find(_newAccount)!.CiRoles.ShouldBeEmpty();
        CiRoleAssignment kept = roster.Find(_otherAccount)!.CiRoles.Single();
        kept.Role.ShouldBe(_automations);
        kept.TokenSetAt.ShouldBe(assignedAt);
        kept.KeySetAt.ShouldBe(assignedAt);
        List<(string?, string?)> moves = await MovesAsync(client);
        moves.ShouldContain((_newAccount.Value, _otherAccount.Value));
        moves.ShouldNotContain((_otherAccount.Value, _newAccount.Value));
    }

    [Theory]
    [InlineData("""{ "ciRoles": [ { "prefix": "AUTOMATIONS", "organization": "octo", "tokenSetAt": "2026-10-01T10:00:00Z" } ] }""")]
    [InlineData("""{ "ciRoles": [ { "prefix": "AUTOMATIONS", "organization": "octo" } ] }""")]
    [InlineData("""{ "ciRoles": [ { "prefix": "", "organization": "octo", "tokenSetOn": "2026-10-01", "keySetOn": "2026-10-01" } ] }""")]
    [InlineData("""{ "ciRoles": [ { "prefix": "AUTOMATIONS", "organization": "octo", "tokenSetOn": "October" } ] }""")]
    [InlineData("""{ "ciRoles": "AUTOMATIONS" }""")]
    public async Task ATokenHalfWithoutItsDateOrARoleWithNoHalfIsRefused(string json)
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await PatchAsync(client, json);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredAsync(factory, TestContext.Current.CancellationToken)).CiRoles.ShouldBeEmpty();
    }

    [Fact]
    public async Task UntickingTheNewestRoleLowersTheTokenDateAndTheLastTokenHalfClearsIt()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await AddThenClaimAsync(factory, client, static entry => entry
            .ClaimingToken(_automations, new DateOnly(2026, 10, 6), null)
            .ClaimingToken(_reviews, new DateOnly(2026, 9, 1), null).ClaimingKey(_reviews, new DateOnly(2026, 9, 1), null));

        (await PatchAsync(
            client,
            """{ "removeCiRoles": [ { "prefix": "AUTOMATIONS", "organization": "octo" } ] }""")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, TestContext.Current.CancellationToken)).CiTokenGeneratedOn.ShouldBe(new DateOnly(2026, 9, 1));

        (await PatchAsync(
            client,
            """{ "ciRoles": [ { "prefix": "REVIEWS", "organization": "octo", "keySetOn": "2026-09-01" } ] }""")).StatusCode.ShouldBe(HttpStatusCode.OK);
        RosterEntry stored = await StoredAsync(factory, TestContext.Current.CancellationToken);
        stored.CiTokenGeneratedOn.ShouldBeNull();
        stored.CiRoles.Single().KeySetOn.ShouldBe(new DateOnly(2026, 9, 1));
    }

    [Fact]
    public async Task OneEditCanUntickTheLastTokenRoleAndNameItsReplacement()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await AddThenClaimAsync(factory, client, static entry => entry.ClaimingToken(_automations, new DateOnly(2026, 1, 15), null));

        using HttpResponseMessage response = await PatchAsync(
            client,
            """{ "ciTokenGeneratedOn": "2026-10-06", "removeCiRoles": [ { "prefix": "AUTOMATIONS", "organization": "octo" } ], "ciTokenSecret": { "name": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "organization": "octo" } }""");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        RosterEntry stored = await StoredAsync(factory, TestContext.Current.CancellationToken);
        stored.CiRoles.ShouldBe([new CiRoleAssignment(_reviews, new DateOnly(2026, 10, 6))]);
        stored.CiTokenGeneratedOn.ShouldBe(new DateOnly(2026, 10, 6));
    }

    [Fact]
    public async Task AnEditWithNoDateKeepsTokenHalvesSetSinceTheFormWasDrawn()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await AddThenClaimAsync(factory, client, static entry => entry.ClaimingToken(_automations, new DateOnly(2026, 10, 6), null), LaneVia.Assign);

        (await PatchAsync(client, """{ "notes": "edited" }""")).StatusCode.ShouldBe(HttpStatusCode.OK);

        RosterEntry stored = await StoredAsync(factory, TestContext.Current.CancellationToken);
        stored.CiRoles.ShouldBe([new CiRoleAssignment(_automations, new DateOnly(2026, 10, 6))]);
        stored.CiTokenGeneratedOn.ShouldBe(new DateOnly(2026, 10, 6));
    }

    [Fact]
    public async Task TheTokenDateIsTheNewestTokenHalfWhenTheBodySendsAnOlderOne()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await AddThenClaimAsync(factory, client, static entry => entry
            .ClaimingToken(_automations, new DateOnly(2026, 10, 6), null)
            .ClaimingToken(_reviews, new DateOnly(2026, 3, 1), null));

        using HttpResponseMessage response = await PatchAsync(client, """{ "ciTokenGeneratedOn": "2026-01-15" }""");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, TestContext.Current.CancellationToken)).CiTokenGeneratedOn.ShouldBe(new DateOnly(2026, 10, 6));
    }

    [Fact]
    public async Task TheDashboardKeepsTheSingleSecretFieldsAndAddsTheRoles()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await AddThenClaimAsync(factory, client, static entry => entry
            .ClaimingToken(_automations, new DateOnly(2026, 10, 6), new DateTimeOffset(2026, 10, 6, 14, 30, 5, TimeSpan.Zero))
            .ClaimingKey(_automations, new DateOnly(2026, 10, 2), null)
            .ClaimingToken(new CiRole(string.Empty, CiSecretScope.Repository, "octo/lane-one"), new DateOnly(2026, 9, 1), null));

        JsonObject dashboard = await DashboardAsync(client);
        JsonNode roster = RosterOf(dashboard);

        roster["ciTokenGeneratedOn"]!.GetValue<string>().ShouldBe("2026-10-06");
        roster["ciTokenSecret"]!["name"]!.GetValue<string>().ShouldBe("AUTOMATIONS_CLAUDE_CODE_OAUTH_TOKEN");
        roster["ciTokenSecret"]!["organization"]!.GetValue<string>().ShouldBe("octo");
        JsonArray roles = roster["ciRoles"]!.AsArray();
        roles.Count.ShouldBe(2);
        roles[0]!["name"]!.GetValue<string>().ShouldBe("AUTOMATIONS");
        roles[0]!["keySecret"]!.GetValue<string>().ShouldBe("AUTOMATIONS_CLAUDE_API_KEY");
        roles[0]!["keySetOn"]!.GetValue<string>().ShouldBe("2026-10-02");
        roles[1]!["name"]!.GetValue<string>().ShouldBe("legacy (review lanes)");
        roles[1]!["repository"]!.GetValue<string>().ShouldBe("octo/lane-one");
        roles[1]!["keySecret"].ShouldBeNull();
    }

    [Fact]
    public async Task TheDashboardShowsNoKeyHalfForAConfiguredTokenOnlyRole()
    {
        await using AppFactory factory = new();
        factory.EditConfiguration(static configuration =>
            configuration["tokenOnlyRolePrefixes"] = new JsonArray("ISSUE_LANE", "REVIEWS", "REVIEWS_SECURITY"));
        await factory.MakeLiveAsync(LiveEmail, TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await AddThenClaimAsync(factory, client, static entry => entry
            .ClaimingToken(_reviews, new DateOnly(2026, 10, 6), null)
            .ClaimingKey(_reviews, new DateOnly(2026, 10, 2), null));

        JsonObject dashboard = await DashboardAsync(client);
        JsonNode role = RosterOf(dashboard)["ciRoles"]!.AsArray().Single()!;

        role["tokenSecret"]!.GetValue<string>().ShouldBe("REVIEWS_CLAUDE_CODE_OAUTH_TOKEN");
        role["tokenSetOn"]!.GetValue<string>().ShouldBe("2026-10-06");
        role["keySecret"].ShouldBeNull();
        role["keySetOn"].ShouldBeNull();
        dashboard["tokenOnlyRolePrefixes"]!.AsArray().Select(static prefix => prefix!.GetValue<string>()).ShouldBe(["ISSUE_LANE", "REVIEWS", "REVIEWS_SECURITY"]);
        (await StoredAsync(factory, TestContext.Current.CancellationToken)).CiRoles.Single().KeySetOn.ShouldBe(new DateOnly(2026, 10, 2));
    }

    [Fact]
    public async Task TheDashboardFailsClosedWithoutCatalogOrTokenOnlyRolePrefixesConfig()
    {
        await using AppFactory factory = new();
        factory.EditConfiguration(static configuration => configuration["tokenOnlyRolePrefixes"] = null);
        await factory.MakeLiveAsync(LiveEmail, TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await AddThenClaimAsync(factory, client, static entry => entry
            .ClaimingToken(_automations, new DateOnly(2026, 10, 6), null)
            .ClaimingKey(_automations, new DateOnly(2026, 10, 2), null));

        JsonObject dashboard = await DashboardAsync(client);
        JsonNode role = RosterOf(dashboard)["ciRoles"]!.AsArray().Single()!;

        dashboard["tokenOnlyRolePrefixes"].ShouldBeNull();
        role["keySecret"].ShouldBeNull();
        role["keySetOn"].ShouldBeNull();
    }
}
