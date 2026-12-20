using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.DependencyInjection;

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
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-live", cancellationToken);
        await factory.WriteStateFileAsync(LiveEmail, cancellationToken);
        factory.Cli.Email = LiveEmail;
        return factory;
    }

    private static async Task<Roster> StoredRosterAsync(AppFactory factory, CancellationToken cancellationToken)
    {
        using RosterFile file = new(factory.AppData);
        return await file.ReadAsync(cancellationToken);
    }

    /// <summary>
    /// Strands a rotated pair for a folder, the state a write-back that could not
    /// land leaves behind. Written after the host has started, because startup's
    /// own sweep would otherwise apply it before the request under test.
    /// </summary>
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
        RosterEntry? stored = (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail));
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(ParkedEmail)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AddHonorsConfiguredCustomAdmittedSubscriptionTiers()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        JsonObject config = JsonNode.Parse(await File.ReadAllTextAsync(factory.ConfigPath, TestContext.Current.CancellationToken))!.AsObject();
        config["admittedSubscriptionTiers"] = new JsonArray("max", "pro_plus");
        await File.WriteAllTextAsync(factory.ConfigPath, config.ToJsonString(), TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync(ParkedEmail, "refresh-parked", TestContext.Current.CancellationToken);
        factory.Cli.SubscriptionType = "pro_plus";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(_accounts, new { email = ParkedEmail }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(ParkedEmail)).ShouldNotBeNull();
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(ParkedEmail))!.Paused.ShouldBeTrue();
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
        RosterEntry stored = (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!;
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!.Browser.ShouldBe(BrowserFamily.Edge);
    }

    [Fact]
    public async Task PatchRefusesANonStringProfileDirectoryInsteadOfClearingIt()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail, browser = "edge", browserProfileDirectory = "Profile 3" }, TestContext.Current.CancellationToken);

        using HttpResponseMessage response = await client.PatchAsJsonAsync(Account(NewEmail), new { browserProfileDirectory = 123 }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!.BrowserProfileDirectory.ShouldBe("Profile 3");
    }

    [Fact]
    public async Task PatchLeavesTheFieldsItDoesNotMention()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        await client.PostAsJsonAsync(_accounts, new { email = NewEmail, alias = "weekly", browser = "chrome" }, TestContext.Current.CancellationToken);

        await client.PatchAsJsonAsync(Account(NewEmail), new { paused = true }, TestContext.Current.CancellationToken);

        RosterEntry stored = (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!;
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
        RosterEntry stored = (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!;
        stored.Alias.ShouldBe("weekly seat");
        stored.Notes.ShouldBe("not the other seat");
        JsonObject card = (await CardAsync(client, NewEmail, TestContext.Current.CancellationToken))!;
        card["roster"]!["notes"]!.GetValue<string>().ShouldBe("not the other seat");

        using HttpResponseMessage cleared = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { alias = (string?)null },
            TestContext.Current.CancellationToken);

        cleared.StatusCode.ShouldBe(HttpStatusCode.OK);
        stored = (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!;
        stored.Alias.ShouldBeNull();
        stored.Notes.ShouldBe("not the other seat");

        using HttpResponseMessage clearedNotes = await client.PatchAsJsonAsync(
            Account(NewEmail),
            new { notes = "   " },
            TestContext.Current.CancellationToken);

        clearedNotes.StatusCode.ShouldBe(HttpStatusCode.OK);
        stored = (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!;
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!.CiTokenGeneratedOn.ShouldBeNull();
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!.CiTokenGeneratedOn.ShouldBe(new DateOnly(2026, 1, 15));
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!.CiTokenGeneratedOn.ShouldBeNull();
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!.CiTokenSecret.ShouldBeNull();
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!.CiTokenGeneratedOn.ShouldBeNull();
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(NewEmail))!.CiTokenSecret.ShouldBeNull();
    }

    [Fact]
    public async Task PatchOnAnAccountThatIsNotOnTheRosterIsNotFound()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PatchAsJsonAsync(Account(NewEmail), new { paused = true }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(ParkedEmail)).ShouldBeNull();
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(ParkedEmail)).ShouldNotBeNull();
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
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(ParkedEmail)).ShouldNotBeNull();
    }

    [Fact]
    public async Task AdoptLivePutsTheLiveAccountOnTheRoster()
    {
        await using AppFactory factory = await LiveOnAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(Account(LiveEmail, "/adopt-live"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StoredRosterAsync(factory, TestContext.Current.CancellationToken)).Find(Email(LiveEmail)).ShouldNotBeNull();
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
    public async Task ThePageDrivesEveryRosterOperationAndTheLogin()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);
        string script = await client.GetStringAsync(new Uri("/app.js", UriKind.Relative), TestContext.Current.CancellationToken);
        string drawer = await client.GetStringAsync(new Uri("/modules/inspector-drawer.js", UriKind.Relative), TestContext.Current.CancellationToken);
        string secrets = await client.GetStringAsync(new Uri("/modules/drawer-secrets.js", UriKind.Relative), TestContext.Current.CancellationToken);

        html.ShouldContain("Add an account");
        script.ShouldContain("/api/accounts");
        script.ShouldContain("adopt-live");
        script.ShouldContain("\"PATCH\"");
        script.ShouldContain("\"DELETE\"");
        script.ShouldContain("\"/login\"");
        script.ShouldContain("startLogin");
        secrets.ShouldContain("signInUrl");
        secrets.ShouldContain("/api/login-sessions/");
        secrets.ShouldContain("paste the code here");
        secrets.ShouldContain("{ code: trimmed }");
        drawer.ShouldContain("buildLoginCodePanel");
    }

    [Fact]
    public async Task ThePageRenamesFromTheHeadingAndKeepsNotesOnTheEditPanel()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string format = await client.GetStringAsync(new Uri("/modules/format.js", UriKind.Relative), TestContext.Current.CancellationToken);
        string dom = await client.GetStringAsync(new Uri("/modules/dom.js", UriKind.Relative), TestContext.Current.CancellationToken);
        string drawer = await client.GetStringAsync(new Uri("/modules/inspector-drawer.js", UriKind.Relative), TestContext.Current.CancellationToken);

        format.ShouldContain("function localPart");
        format.ShouldContain("function displayName");
        format.ShouldContain("alias || localPart(account.email)");
        drawer.ShouldContain("wrappableEmail(account.email)");
        drawer.ShouldContain("Rename this account");
        drawer.ShouldContain("rename-input");
        drawer.ShouldContain("{ alias }");
        drawer.ShouldContain("labeled(form, \"Notes\", notes)");
        drawer.ShouldContain("body.notes = notes.value.trim() || null");
        dom.ShouldContain("labeled(container, \"Display name\", alias)");
        drawer.ShouldContain("ciToken.type = \"date\"");
        drawer.ShouldContain("changedCiTokenDate(account.roster, ciToken.value)");
        drawer.ShouldContain("badge ci ");
        drawer.ShouldContain("drawer-accordion");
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
