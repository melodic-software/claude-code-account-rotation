using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>
/// The #586 reproduction through the hosted app. The leader handed
/// a@example.com to wsl, so a's slot holds only its holder record. Inside wsl the
/// CLI then logged in as b@example.com, whose first family is still parked here,
/// overwriting a's pair, and the follower released its owner record for a. The
/// side now reports b live on a second family, and answers a read of a with the
/// release.
/// </summary>
public sealed class CliLoginOnTheOtherSideTests
{
    private const string Handed = "a@example.com";
    private const string LoggedIn = "b@example.com";
    private const string Spare = "d@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static RefreshTokenFingerprint SideFamily => CredentialFiles.Pair("refresh-b-cli").Fingerprint;

    private static Uri LoginUri(string email) => new("/api/accounts/" + Uri.EscapeDataString(email) + "/login", UriKind.Relative);

    private static Uri SideSwitchUri(string email, string query = "") =>
        new("/api/sides/wsl/accounts/" + Uri.EscapeDataString(email) + "/switch" + query, UriKind.Relative);

    private static async Task<AppFactory> SetUpAsync()
    {
        AppFactory factory = new(sharedStore: true);
        FakePeerRotationInstance side = new(FileSystemCredentialPairStore.MailboxPath(factory.ProfilesRoot, SideName.Wsl))
        {
            OutgoingEmail = LoggedIn,
            OutgoingRefreshToken = "refresh-b-cli",
        };
        side.UsageAnswers.Enqueue(Result<PeerUsageRead, string>.Success(
            new PeerUsageRead(PeerUsageOutcome.NotHeld, null, null, "this side's live pair is not " + Handed + "'s and this side released it")));
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(
            new PeerRegistry([new Peer(side, null, factory.ProfilesRoot)])));

        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-c", Token);
        await factory.WriteStateFileAsync("c@example.com", Token);
        factory.Cli.Email = "c@example.com";
        string handed = Path.Combine(factory.ProfilesRoot, Handed);
        Directory.CreateDirectory(handed);
        await File.WriteAllTextAsync(Path.Combine(handed, ProfileFolderStore.ProfileFileName), AppFactory.AccountJson(Handed).ToJsonString(), Token);
        await HolderRecordFile.WriteAsync(handed, new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-a").Fingerprint, factory.Clock.GetUtcNow()), Token);
        await factory.ParkedProfileAsync(LoggedIn, "refresh-b", Token);
        await factory.ParkedProfileAsync(Spare, "refresh-d", Token);

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = Handed, browser = "brave", browserProfileDirectory = "Profile 3" },
            Token);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);
        return factory;
    }

    private static Task RefreshHandedAsync(AppFactory factory) =>
        factory.Services.GetRequiredService<QuotaRefresh>().RunAsync(RefreshRequest.One(AccountEmail.Parse(Handed).Value), Token);

    private static async Task<string?> RefusalAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonObject>(Token))?["refusal"]?.GetValue<string>();

    [Fact]
    public async Task TheRefreshDropsTheStaleHolderRecordSoTheHandedAccountCanBeLoggedInAgainHere()
    {
        using AppFactory factory = await SetUpAsync();
        using HttpClient client = factory.CreateMutatingClient();
        using (HttpResponseMessage before = await client.PostAsync(LoginUri(Handed), content: null, Token))
        {
            (await RefusalAsync(before)).ShouldBe("HeldByOtherSide", "the stale record blocks the login until the refresh");
        }

        await RefreshHandedAsync(factory);

        File.Exists(HolderRecordFile.PathIn(Path.Combine(factory.ProfilesRoot, Handed))).ShouldBeFalse();
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        JsonObject card = dashboard["accounts"]!.AsArray().Single(account => account!["email"]!.GetValue<string>() == Handed)!.AsObject();
        card["heldAway"]!.GetValue<bool>().ShouldBeFalse("a card held away offers no login");
        card["liveOn"].ShouldBeNull("a card live on a side offers no login");
        card["hasCredentials"]!.GetValue<bool>().ShouldBeFalse("the page offers the login for a card without credentials");
        card["roster"].ShouldNotBeNull();
        using HttpResponseMessage login = await client.PostAsync(LoginUri(Handed), content: null, Token);
        login.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.LoginChild.Children.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task ASwitchOfThatSideIsRefusedAsAForeignFamilyAndWithQuarantineMovesTheCliLoginIntoIt()
    {
        using AppFactory factory = await SetUpAsync();
        using HttpClient client = factory.CreateMutatingClient();
        await RefreshHandedAsync(factory);

        using (HttpResponseMessage refused = await client.PostAsync(SideSwitchUri(Spare), content: null, Token))
        {
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await RefusalAsync(refused)).ShouldBe(nameof(SwitchRefusal.ForeignFamily));
        }

        using HttpResponseMessage switched = await client.PostAsync(SideSwitchUri(Spare, "?quarantineForeignFamily=true"), content: null, Token);

        switched.StatusCode.ShouldBe(HttpStatusCode.OK, await switched.Content.ReadAsStringAsync(Token));
        string quarantined = Path.Combine(factory.AppData, "quarantine", "superseded", LoggedIn + "-" + SideFamily.Sha256Hex[..12]);
        (await CredentialFiles.FingerprintAsync(quarantined, Token)).ShouldBe(SideFamily);
        string parked = Path.Combine(factory.ProfilesRoot, LoggedIn);
        (await CredentialFiles.FingerprintAsync(parked, Token)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint, "b's first family stays parked");
        File.Exists(SupersededFamilyFile.PathIn(parked)).ShouldBeFalse();
        (await HolderRecordFile.ReadAsync(Path.Combine(factory.ProfilesRoot, Spare), Token))!.Side.ShouldBe(SideName.Wsl);
    }

    /// <summary>
    /// The page's sentence is the operator's only way out, so it names a step
    /// that clears the refusal. Restarting sessions changes neither fingerprint.
    /// </summary>
    [Fact]
    public void TheAmbiguousRefusalNamesALogoutOnThatSideAndNotARestart()
    {
        string message = SwitchRefusalView.Of(SwitchRefusal.SideLiveAccountAmbiguous).Message;

        message.ShouldContain("/logout");
        message.ShouldNotContain("restart", Case.Insensitive);
    }
}
