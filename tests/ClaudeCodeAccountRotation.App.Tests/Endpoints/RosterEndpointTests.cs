using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class RosterEndpointTests
{
    private const string LiveEmail = "live@example.com";
    private const string NewEmail = "new@example.com";
    private const string ParkedEmail = "parked@example.com";

    private static readonly Uri _accounts = new("/api/accounts", UriKind.Relative);

    private static Uri Account(string email, string suffix = "") =>
        new("/api/accounts/" + Uri.EscapeDataString(email) + suffix, UriKind.Relative);

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    private static string FolderOf(AppFactory factory, string email) =>
        Path.Combine(factory.ProfilesRoot, ProfileFolderName.FromEmail(Email(email)));

    private static async Task<AppFactory> LiveOnAsync(CancellationToken cancellationToken)
    {
        AppFactory factory = new();
        await factory.MakeLiveAsync(LiveEmail, cancellationToken);
        return factory;
    }

    private static async Task<Roster> StoredRosterAsync(AppFactory factory, CancellationToken cancellationToken)
    {
        using RosterFile file = new(factory.AppData);
        return await file.ReadAsync(cancellationToken);
    }

    private static async Task<RosterEntry?> StoredAsync(AppFactory factory, string email) =>
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(email));

    private static async Task StrandAsync(
        AppFactory factory,
        string folder,
        string parkedRefreshToken,
        string rotatedRefreshToken,
        CancellationToken cancellationToken) =>
        (await factory.Services.GetRequiredService<RecoveryFiles>().WriteAsync(
            folder,
            RefreshTokenFingerprint.FromRefreshToken(parkedRefreshToken),
            CredentialFiles.Pair(rotatedRefreshToken),
            cancellationToken)).ShouldBeTrue();

    private static async Task<JsonObject?> CardAsync(HttpClient client, string email, CancellationToken cancellationToken)
    {
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), cancellationToken))!;
        return dashboard["accounts"]!.AsArray()
            .FirstOrDefault(card => card!["email"]!.GetValue<string>() == email) as JsonObject;
    }

    [Fact]
    public async Task AddCreatesTheProfileFolderAndPutsTheAccountOnTheRoster()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            _accounts,
            new { email = NewEmail, alias = "weekly", browser = "brave", browserProfileDirectory = "Profile 3" },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Directory.Exists(FolderOf(factory, NewEmail)).ShouldBeTrue();
        RosterEntry? stored = await StoredAsync(factory, NewEmail);
        stored.ShouldNotBeNull();
        stored.Alias.ShouldBe("weekly");
        stored.Browser.ShouldBe(BrowserFamily.Brave);
        stored.BrowserProfileDirectory.ShouldBe("Profile 3");

        JsonObject card = (await CardAsync(client, NewEmail, TestContext.Current.CancellationToken))!;
        card["hasCredentials"]!.GetValue<bool>().ShouldBeFalse();
        card["roster"]!["browserProfileDirectory"]!.GetValue<string>().ShouldBe("Profile 3");
    }

    [Fact]
    public async Task TheCardAddHandsBackNamesBothLoginInstantsAndKnowsNeither()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            _accounts,
            new { email = NewEmail },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject card = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        card.ContainsKey("loginExpiresAt").ShouldBeTrue();
        card["loginExpiresAt"].ShouldBeNull();
        card.ContainsKey("loggedInAt").ShouldBeTrue();
        card["loggedInAt"].ShouldBeNull();
    }

    [Fact]
    public async Task AddingTheSameAccountTwiceIsRefused()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);

        using HttpResponseMessage second = await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);

        second.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("team")]
    [InlineData("enterprise")]
    public async Task AddRefusesANonMaxAccountWithTheReason(string subscriptionType)
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        factory.Cli.SubscriptionType = subscriptionType;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["refusal"]!.GetValue<string>().ShouldBe("NotAMaxAccount");
        body["message"]!.GetValue<string>().ShouldContain(subscriptionType);
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task AddAdmitsUltraConsumerTierByDefault()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        factory.Cli.SubscriptionType = "ultra";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, ParkedEmail)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AddHonorsConfiguredCustomAdmittedSubscriptionTiers()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        factory.EditConfiguration(static config => config["admittedSubscriptionTiers"] = new JsonArray("max", "pro_plus"));
        await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        factory.Cli.SubscriptionType = "pro_plus";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, ParkedEmail)).ShouldNotBeNull();
    }

    [Fact]
    public async Task PauseRoundTripsThroughTheRosterFileAndOntoTheCard()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(Account(ParkedEmail), new { paused = true }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, ParkedEmail))!.Paused.ShouldBeTrue();
        JsonObject card = (await CardAsync(client, ParkedEmail, TestContext.Current.CancellationToken))!;
        card["roster"]!["paused"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Theory]
    [InlineData("../../Other")]
    [InlineData("Profile 3/..")]
    [InlineData("Profile\\3")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData(" Profile 3")]
    [InlineData("Profile 3 ")]
    [InlineData("Profile 3.")]
    [InlineData("Default::$INDEX_ALLOCATION")]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("COM1.txt")]
    [InlineData("LPT²")]
    [InlineData("nul.txt")]
    [InlineData("COM¹")]
    [InlineData("LPT².txt")]
    [InlineData("Profile\t3")]
    public async Task AddRefusesADirectoryThatIsNotASinglePathSegment(string directory)
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(
            _accounts,
            new { email = NewEmail, browser = "edge", browserProfileDirectory = directory },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["error"]!.GetValue<string>().ShouldContain("directory");
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Entries.ShouldBeEmpty();
        Directory.Exists(FolderOf(factory, NewEmail)).ShouldBeFalse();
    }

    [Fact]
    public async Task PatchRefusesADirectoryThatIsNotASinglePathSegmentAndKeepsTheOldOne()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail, browser = "edge", browserProfileDirectory = "Profile 3" }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(Account(NewEmail), new { browserProfileDirectory = "..\\Profile 4" }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        RosterEntry stored = (await StoredAsync(factory, NewEmail))!;
        stored.BrowserProfileDirectory.ShouldBe("Profile 3");
    }

    [Fact]
    public async Task PatchRefusesANonStringBrowserInsteadOfClearingIt()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail, browser = "edge" }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(Account(NewEmail), new { browser = 123 }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredAsync(factory, NewEmail))!.Browser.ShouldBe(BrowserFamily.Edge);
    }

    [Fact]
    public async Task PatchRefusesANonStringProfileDirectoryInsteadOfClearingIt()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail, browser = "edge", browserProfileDirectory = "Profile 3" }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(Account(NewEmail), new { browserProfileDirectory = 123 }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredAsync(factory, NewEmail))!.BrowserProfileDirectory.ShouldBe("Profile 3");
    }

    [Fact]
    public async Task PatchLeavesTheFieldsItDoesNotMention()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail, alias = "weekly", browser = "chrome" }, TestContext.Current.CancellationToken);

        await client.PatchAsJsonAsync(Account(NewEmail), new { paused = true }, TestContext.Current.CancellationToken);

        RosterEntry stored = (await StoredAsync(factory, NewEmail))!;
        stored.Alias.ShouldBe("weekly");
        stored.Browser.ShouldBe(BrowserFamily.Chrome);
    }

    [Fact]
    public async Task PatchStoresNotesAndClearsAPresentAliasWithoutChangingTheOther()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(
            _accounts,
            new { email = NewEmail, alias = "weekly", notes = "not the other seat" },
            TestContext.Current.CancellationToken);

        using HttpResponseMessage renamed = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { alias = "weekly seat" },
            TestContext.Current.CancellationToken);

        renamed.StatusCode.ShouldBe(HttpStatusCode.OK);
        RosterEntry stored = (await StoredAsync(factory, NewEmail))!;
        stored.Alias.ShouldBe("weekly seat");
        stored.Notes.ShouldBe("not the other seat");
        JsonObject card = (await CardAsync(client, NewEmail, TestContext.Current.CancellationToken))!;
        card["roster"]!["notes"]!.GetValue<string>().ShouldBe("not the other seat");

        using HttpResponseMessage cleared = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { alias = (string?)null },
            TestContext.Current.CancellationToken);

        cleared.StatusCode.ShouldBe(HttpStatusCode.OK);
        stored = (await StoredAsync(factory, NewEmail))!;
        stored.Alias.ShouldBeNull();
        stored.Notes.ShouldBe("not the other seat");

        using HttpResponseMessage clearedNotes = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { notes = "   " },
            TestContext.Current.CancellationToken);

        clearedNotes.StatusCode.ShouldBe(HttpStatusCode.OK);
        stored = (await StoredAsync(factory, NewEmail))!;
        stored.Notes.ShouldBeNull();
        stored.Alias.ShouldBeNull();
    }

    [Fact]
    public async Task PatchMarksTheCiTokenHolderAndClearsAnyOtherHolder()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);
        await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);
        await client.PatchAsJsonAsync(Account(NewEmail), new { ciTokenGeneratedOn = "2026-01-15" }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(
            Account(ParkedEmail),
            new { ciTokenGeneratedOn = "2026-06-01" },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Roster stored = await StoredRosterAsync(factory, TestContext.Current.CancellationToken);
        stored.Find(Email(ParkedEmail))!.CiTokenGeneratedOn.ShouldBe(new DateOnly(2026, 6, 1));
        stored.Find(Email(NewEmail))!.CiTokenGeneratedOn.ShouldBeNull();
        JsonObject card = (await CardAsync(client, ParkedEmail, TestContext.Current.CancellationToken))!;
        card["roster"]!["ciTokenGeneratedOn"]!.GetValue<string>().ShouldBe("2026-06-01");
    }

    [Fact]
    public async Task PatchRefusesAnUnparsableCiTokenDate()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { ciTokenGeneratedOn = "not a date" },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredAsync(factory, NewEmail))!.CiTokenGeneratedOn.ShouldBeNull();
    }

    [Fact]
    public async Task PatchRefusesANonStringCiTokenDateInsteadOfClearingIt()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);
        await client.PatchAsJsonAsync(Account(NewEmail), new { ciTokenGeneratedOn = "2026-01-15" }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { ciTokenGeneratedOn = 123 },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredAsync(factory, NewEmail))!.CiTokenGeneratedOn.ShouldBe(new DateOnly(2026, 1, 15));
    }

    [Fact]
    public async Task PatchClearsTheCiTokenDateWhenTheBodyNamesItNull()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);
        await client.PatchAsJsonAsync(Account(NewEmail), new { ciTokenGeneratedOn = "2026-01-15" }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { ciTokenGeneratedOn = (string?)null },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, NewEmail))!.CiTokenGeneratedOn.ShouldBeNull();
    }

    [Fact]
    public async Task PatchNamesTheCiSecretAndMovesItFromItsPreviousHolder()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);
        await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);
        var secret = new { name = "CLAUDE_CODE_OAUTH_TOKEN", repository = "octo/lane-one" };
        await client.PatchAsJsonAsync(Account(NewEmail), new { ciTokenGeneratedOn = "2026-01-15", ciTokenSecret = secret }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(
            Account(ParkedEmail),
            new { ciTokenGeneratedOn = "2026-10-06", ciTokenSecret = secret },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Roster stored = await StoredRosterAsync(factory, TestContext.Current.CancellationToken);
        stored.Find(Email(ParkedEmail))!.CiTokenSecret.ShouldBe(new CiTokenSecret("CLAUDE_CODE_OAUTH_TOKEN", CiSecretScope.Repository, "octo/lane-one"));
        stored.Find(Email(NewEmail))!.CiTokenSecret.ShouldBeNull();
        stored.Find(Email(NewEmail))!.CiTokenGeneratedOn.ShouldBeNull();
    }

    [Fact]
    public async Task PatchRefusesACiSecretWithoutADate()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { ciTokenSecret = new { name = "TOKEN", organization = "octo" } },
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredAsync(factory, NewEmail))!.CiTokenSecret.ShouldBeNull();
    }

    [Theory]
    [InlineData("{\"ciTokenGeneratedOn\":\"2026-10-06\",\"ciTokenSecret\":\"TOKEN\"}")]
    [InlineData("{\"ciTokenGeneratedOn\":\"2026-10-06\",\"ciTokenSecret\":{\"name\":\"GITHUB_X\",\"organization\":\"octo\"}}")]
    [InlineData("{\"ciTokenGeneratedOn\":\"2026-10-06\",\"ciTokenSecret\":{\"name\":\"TOKEN\"}}")]
    public async Task PatchRefusesACiSecretGitHubWouldRefuse(string json)
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);
        using StringContent content = new(json, System.Text.Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.PatchAsync(Account(NewEmail), content, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredAsync(factory, NewEmail))!.CiTokenGeneratedOn.ShouldBeNull();
    }

    [Fact]
    public async Task ClearingTheCiTokenDateClearsItsSecret()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);
        await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { ciTokenGeneratedOn = "2026-01-15", ciTokenSecret = new { name = "TOKEN", organization = "octo" } },
            TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(Account(NewEmail), new { ciTokenGeneratedOn = (string?)null }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, NewEmail))!.CiTokenSecret.ShouldBeNull();
    }

    [Fact]
    public async Task PatchOnAnAccountThatIsNotOnTheRosterIsNotFound()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PatchAsJsonAsync(Account(NewEmail), new { paused = true }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("POST", "/accounts", """{ "email": "new@example.com" }""")]
    [InlineData("PATCH", "/accounts/parked@example.com", """{ "paused": true }""")]
    [InlineData("DELETE", "/accounts/parked@example.com", null)]
    [InlineData("POST", "/accounts/live@example.com/adopt-live", null)]
    [InlineData("PUT", "/accounts/parked@example.com/api-key", """{ "key": "sk-ant-api03-planted" }""")]
    [InlineData("DELETE", "/accounts/parked@example.com/api-key", null)]
    [InlineData("POST", "/accounts/parked@example.com/api-key/push", null)]
    [InlineData("POST", "/accounts/parked@example.com/ci-token", """{ "roles": [ { "prefix": "REVIEWS", "organization": "octo" } ] }""")]
    [InlineData("POST", "/accounts/parked@example.com/assign", """{ "role": { "prefix": "REVIEWS", "organization": "octo" }, "halves": "token" }""")]
    [InlineData("POST", "/ci/smart-rotate", "{}")]
    public async Task AChangeIsRefusedBeforeAnyEffectWhileTheRosterFileCannotBeReadInFull(string method, string route, string? body)
    {
        const string json = """{ "accounts": [ { "email": "parked@example.com" }, { "email": "damaged.example.com", "alias": "home" } ] }""";
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        InMemorySecretStore store = new();
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<ISecretStore>(store));
        string rosterPath = Path.Combine(factory.AppData, RosterFile.FileName);
        await File.WriteAllTextAsync(rosterPath, json, TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpRequestMessage request = new(new HttpMethod(method), new Uri("/api" + route, UriKind.Relative))
        {
            Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        string answer = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, answer);
        JsonNode refusal = JsonNode.Parse(answer)!;
        refusal["refusal"]!.GetValue<string>().ShouldBe("RosterUnreadable");
        refusal["message"]!.GetValue<string>().ShouldContain("account 2 has no valid email address");
        (await File.ReadAllTextAsync(rosterPath, TestContext.Current.CancellationToken)).ShouldBe(json);
        Directory.Exists(folder).ShouldBeTrue();
        Directory.Exists(FolderOf(factory, NewEmail)).ShouldBeFalse();
        factory.Cli.LogoutCalls.ShouldBeEmpty();
        store.Items.ShouldBeEmpty();
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("{ not json", "it is not valid JSON at line 1")]
    [InlineData("""{ "accounts": [ { "alias": "home" } ] }""", "account 1 has no valid email address")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "email": "b@example.com" } ] }""", "it names a field twice in one entry")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "alias": "café" } ] }""", "it is not valid UTF-8 text")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com", "alias": "\uD800" } ] }""", "it holds an incomplete character escape")]
    [InlineData("""{ "accounts": [ { "email": "a@example.com" }, { "email": "a@example.com" } ] }""", "account 2 has the same email address as an account before it")]
    public async Task TheDashboardSaysWhyTheRosterFileCannotBeReadAndWhatToDo(string json, string reason)
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(factory.AppData, RosterFile.FileName), json, Encoding.Latin1, TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), TestContext.Current.CancellationToken))!;

        string warning = dashboard["warnings"]!.AsArray().Select(static item => item!.GetValue<string>())
            .Single(static item => item.Contains(RosterFile.FileName, StringComparison.Ordinal));
        warning.ShouldContain(reason);
        warning.ShouldContain("Correct");
    }

    [Fact]
    public async Task RemoveLogsOutAndDeletesTheFolder()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.DeleteAsync(Account(ParkedEmail), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Directory.Exists(folder).ShouldBeFalse();
        (await StoredAsync(factory, ParkedEmail)).ShouldBeNull();
        factory.Cli.LogoutCalls.ShouldBe([folder]);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["loggedOut"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task AFailedLogoutKeepsTheFolderRatherThanSkippingLogoutSilently()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        factory.Cli.LogoutError = "the CLI could not reach the token endpoint";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.DeleteAsync(Account(ParkedEmail), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        Directory.Exists(folder).ShouldBeTrue();
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["refusal"]!.GetValue<string>().ShouldBe("LogoutFailed");
        string message = body["message"]!.GetValue<string>();
        message.ShouldContain("could not be logged out");
        message.ShouldNotContain("revok", Case.Insensitive);
    }

    [Fact]
    public async Task ARemovalPutsAStrandedPairBackBeforeLoggingOut()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        factory.Cli.LogoutError = "the CLI could not reach the token endpoint";
        using HttpClient client = factory.CreateMutatingClient();
        await StrandAsync(factory, folder, "refresh-parked", "refresh-rotated", TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.DeleteAsync(Account(ParkedEmail), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        factory.Cli.LogoutCalls.ShouldBe([folder]);
        (await CredentialFiles.FingerprintAsync(folder, TestContext.Current.CancellationToken))
            .ShouldBe(RefreshTokenFingerprint.FromRefreshToken("refresh-rotated"));
        factory.Services.GetRequiredService<RecoveryFiles>().HasRecoveryFor(folder).ShouldBeFalse();
    }

    [Fact]
    public async Task ARemovalIsRefusedWhileARecoveryFileCannotBeApplied()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await StrandAsync(factory, folder, "refresh-parked", "refresh-rotated", TestContext.Current.CancellationToken);
        File.Delete(Path.Combine(folder, CredentialFiles.FileName));

        using HttpResponseMessage response = await client.DeleteAsync(Account(ParkedEmail), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["refusal"]!.GetValue<string>().ShouldBe("StrandedInRecovery");
        string message = body["message"]!.GetValue<string>();
        message.ShouldContain("recovery");
        message.ShouldContain("log out");
        message.ShouldNotContain("revok", Case.Insensitive);
        Directory.Exists(folder).ShouldBeTrue();
        factory.Cli.LogoutCalls.ShouldBeEmpty();
        factory.Services.GetRequiredService<RecoveryFiles>().HasRecoveryFor(folder).ShouldBeTrue();
    }

    [Fact]
    public async Task RemoveWithLogoutFalseDeletesTheFolderAndSaysTheTokenStaysValid()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.DeleteAsync(Account(ParkedEmail, "?logout=false"), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Directory.Exists(folder).ShouldBeFalse();
        factory.Cli.LogoutCalls.ShouldBeEmpty();
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["loggedOut"]!.GetValue<bool>().ShouldBeFalse();
        body["warning"]!.GetValue<string>().ShouldContain("stays valid");
    }

    [Fact]
    public async Task RemovingAnAccountThatHasNeverLoggedInRunsNoLogout()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.DeleteAsync(Account(NewEmail), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Directory.Exists(FolderOf(factory, NewEmail)).ShouldBeFalse();
        factory.Cli.LogoutCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task RemovingTheLiveAccountIsRefused()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.DeleteAsync(Account(LiveEmail), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("AccountIsLive");
        factory.Cli.LogoutCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task RemovingAnAccountIsRefusedWhileAnotherCredentialChangeHoldsTheGate()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);
        using IDisposable permit = await factory.Services
            .GetRequiredService<CredentialMutationGate>()
            .AcquireAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.DeleteAsync(Account(ParkedEmail), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!
            .GetValue<string>().ShouldBe("MutationInProgress");
        Directory.Exists(folder).ShouldBeTrue();
        factory.Cli.LogoutCalls.ShouldBeEmpty();
        (await StoredAsync(factory, ParkedEmail)).ShouldNotBeNull();
    }

    [Fact]
    public async Task RemovingAnAccountALoginIsRunningAgainstIsRefused()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);
        using HttpResponseMessage started = await client.PostAsync(Account(ParkedEmail, "/login"), content: null, TestContext.Current.CancellationToken);
        started.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage response = await client.DeleteAsync(Account(ParkedEmail), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!
            .GetValue<string>().ShouldBe("LoginInProgress");
        Directory.Exists(folder).ShouldBeTrue();
        factory.Cli.LogoutCalls.ShouldBeEmpty();
        (await StoredAsync(factory, ParkedEmail)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AdoptLivePutsTheLiveAccountOnTheRoster()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(Account(LiveEmail, "/adopt-live"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredAsync(factory, LiveEmail)).ShouldNotBeNull();
        JsonObject card = (await CardAsync(client, LiveEmail, TestContext.Current.CancellationToken))!;
        card["isLive"]!.GetValue<bool>().ShouldBeTrue();
        card["roster"]!["email"]!.GetValue<string>().ShouldBe(LiveEmail);
    }

    [Fact]
    public async Task AdoptLiveRefusesANonMaxSeatWithTheReason()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        factory.Cli.SubscriptionType = "enterprise";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(Account(LiveEmail, "/adopt-live"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["refusal"]!.GetValue<string>().ShouldBe("NotAMaxAccount");
        body["message"]!.GetValue<string>().ShouldContain("enterprise");
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task AdoptLiveOnAnAccountThatIsNotLiveIsRefused()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(Account(NewEmail, "/adopt-live"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("NotTheLiveAccount");
    }

    [Fact]
    public async Task ARosterMutationWithoutTheCustomHeaderIsForbidden()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_accounts, new { email = NewEmail }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        Directory.Exists(FolderOf(factory, NewEmail)).ShouldBeFalse();
    }
}
