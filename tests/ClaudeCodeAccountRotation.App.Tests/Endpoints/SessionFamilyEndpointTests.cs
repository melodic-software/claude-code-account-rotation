using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class SessionFamilyEndpointTests
{
    private const string Alice = "alice@example.com";
    private const string Code = "654321-valid-code";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Uri SessionsLoginUri(string email) =>
        new("/api/accounts/" + Uri.EscapeDataString(email) + "/sessions/login", UriKind.Relative);

    private static Uri DeleteSessionUri(string email, string familyId) =>
        new("/api/accounts/" + Uri.EscapeDataString(email) + "/sessions/" + Uri.EscapeDataString(familyId), UriKind.Relative);

    private static Uri CodeUri(string id) => new("/api/login-sessions/" + id + "/code", UriKind.Relative);

    private static readonly Uri _dashboard = new("/api/dashboard", UriKind.Relative);

    private static async Task<AppFactory> LiveAliceFactoryAsync(bool sharedStore = true)
    {
        AppFactory factory = new(sharedStore: sharedStore);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-alice-live", Token);
        await factory.WriteStateFileAsync(Alice, Token);
        factory.Cli.Email = Alice;
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage adopted = await client.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(Alice) + "/adopt-live", UriKind.Relative),
            content: null,
            Token);
        adopted.StatusCode.ShouldBe(HttpStatusCode.OK);
        return factory;
    }

    private static JsonObject Card(JsonObject dashboard, string email) =>
        dashboard["accounts"]!.AsArray().Single(card => card!["email"]!.GetValue<string>() == email)!.AsObject();

    [Fact]
    public async Task SessionsLoginMintsIndependentSecondaryFamilyWhileAccountIsLiveAndDashboardExposesSummary()
    {
        await using AppFactory factory = await LiveAliceFactoryAsync();
        factory.LoginChild.OnCode = async (child, _) =>
        {
            await CredentialFiles.WriteAsync(child.ConfigDirectory, "refresh-alice-s2-new", CancellationToken.None);
            JsonObject state = new() { ["oauthAccount"] = AppFactory.AccountJson(Alice) };
            await File.WriteAllTextAsync(Path.Combine(child.ConfigDirectory, ".claude.json"), state.ToJsonString(), CancellationToken.None);
            child.Exit();
        };

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage startedResponse = await client.PostAsync(SessionsLoginUri(Alice), content: null, Token);

        startedResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject started = (await startedResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        started["sessionFamily"]!.GetValue<string>().ShouldBe("s2");
        string sessionId = started["id"]!.GetValue<string>();
        string stagingDir = factory.LoginChild.Last.ConfigDirectory;
        stagingDir.ShouldNotBe(factory.LiveDirectory);
        stagingDir.ShouldNotBe(Path.Combine(factory.ProfilesRoot, Alice));

        using HttpResponseMessage codeResponse = await client.PostAsJsonAsync(CodeUri(sessionId), new { code = Code }, Token);
        codeResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject completed = (await codeResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        completed["state"]!.GetValue<string>().ShouldBe(nameof(LoginSessionState.Completed));

        var runner = (ClaudeCliLoginSessionRunner)factory.Services.GetRequiredService<ILoginSessionRunner>();
        await runner.FinishedAsync(new LoginSessionId(sessionId));

        string s2Path = Path.Combine(factory.ProfilesRoot, Alice, "sessions", "s2", CredentialFiles.FileName);
        File.Exists(s2Path).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(Path.GetDirectoryName(s2Path)!, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alice-s2-new").Fingerprint);
        Directory.Exists(stagingDir).ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alice-live").Fingerprint);

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!;
        dashboard.ToJsonString().ShouldNotContain("refresh-");
        JsonObject card = Card(dashboard, Alice);
        card["sessionFamilyCount"]!.GetValue<int>().ShouldBe(2);
        card["parkedSessionCount"]!.GetValue<int>().ShouldBe(1);
        card["isMultiActive"]!.GetValue<bool>().ShouldBeFalse();
        string localSideLabel = SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName);
        card["activeHolders"]!.AsArray().Select(static n => n!.GetValue<string>()).ShouldBe([localSideLabel]);
        JsonArray families = card["sessionFamilies"]!.AsArray();
        families.Count.ShouldBe(2);
        families[0]!["id"]!.GetValue<string>().ShouldBe("default");
        families[0]!["state"]!.GetValue<string>().ShouldBe("active");
        families[0]!["heldBy"]!.GetValue<string>().ShouldBe(localSideLabel);
        families[1]!["id"]!.GetValue<string>().ShouldBe("s2");
        families[1]!["state"]!.GetValue<string>().ShouldBe("parked");
    }

    [Fact]
    public async Task SessionsLoginRefusesDuplicateRefreshTokenFingerprintAndCleansUpStaging()
    {
        await using AppFactory factory = await LiveAliceFactoryAsync();
        factory.LoginChild.OnCode = async (child, _) =>
        {
            await CredentialFiles.WriteAsync(child.ConfigDirectory, "refresh-alice-live", CancellationToken.None);
            JsonObject state = new() { ["oauthAccount"] = AppFactory.AccountJson(Alice) };
            await File.WriteAllTextAsync(Path.Combine(child.ConfigDirectory, ".claude.json"), state.ToJsonString(), CancellationToken.None);
            child.Exit();
        };

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage startedResponse = await client.PostAsync(SessionsLoginUri(Alice), content: null, Token);
        startedResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        string sessionId = (await startedResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!["id"]!.GetValue<string>();
        string stagingDir = factory.LoginChild.Last.ConfigDirectory;

        using HttpResponseMessage codeResponse = await client.PostAsJsonAsync(CodeUri(sessionId), new { code = Code }, Token);
        codeResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject settled = (await codeResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        settled["state"]!.GetValue<string>().ShouldBe(nameof(LoginSessionState.Failed));
        settled["message"]!.GetValue<string>().ShouldContain("same refresh-token family");

        var runner = (ClaudeCliLoginSessionRunner)factory.Services.GetRequiredService<ILoginSessionRunner>();
        await runner.FinishedAsync(new LoginSessionId(sessionId));

        Directory.Exists(stagingDir).ShouldBeFalse();
        Directory.Exists(Path.Combine(factory.ProfilesRoot, Alice, "sessions", "s2")).ShouldBeFalse();
        factory.Cli.LogoutCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task DeleteSessionRemovesIdleSecondaryAndRefusesHeldOrDefaultSession()
    {
        await using AppFactory factory = await LiveAliceFactoryAsync();
        string accountFolder = Path.Combine(factory.ProfilesRoot, Alice);
        string s2Folder = SessionFamilyStore.SlotPathFor(accountFolder, SessionFamilyId.Parse("s2").Value);
        string s3Folder = SessionFamilyStore.SlotPathFor(accountFolder, SessionFamilyId.Parse("s3").Value);
        Directory.CreateDirectory(s2Folder);
        Directory.CreateDirectory(s3Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-alice-s2", Token);
        await HolderRecordFile.WriteAsync(
            s3Folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-alice-s3").Fingerprint, factory.Clock.GetUtcNow(), SessionFamily: SessionFamilyId.Parse("s3").Value),
            Token);

        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage deleteDefault = await client.DeleteAsync(DeleteSessionUri(Alice, "default"), Token);
        deleteDefault.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await deleteDefault.Content.ReadFromJsonAsync<JsonObject>(Token))!["refusal"]!.GetValue<string>()
            .ShouldBe("CannotRemoveDefaultSession");

        using HttpResponseMessage deleteHeld = await client.DeleteAsync(DeleteSessionUri(Alice, "s3"), Token);
        deleteHeld.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await deleteHeld.Content.ReadFromJsonAsync<JsonObject>(Token))!["refusal"]!.GetValue<string>()
            .ShouldBe("SessionFamilyHeld");

        using HttpResponseMessage deleteIdle = await client.DeleteAsync(DeleteSessionUri(Alice, "s2"), Token);
        deleteIdle.StatusCode.ShouldBe(HttpStatusCode.OK);
        Directory.Exists(s2Folder).ShouldBeFalse();
        factory.Cli.LogoutCalls.ShouldContain(s2Folder);

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!;
        JsonObject card = Card(dashboard, Alice);
        card["isMultiActive"]!.GetValue<bool>().ShouldBeTrue();
        card["activeHolders"]!.AsArray().Select(static n => n!.GetValue<string>())
            .ShouldBe([SessionFamilyStore.HolderDisplayLabel(PeerV2ImportHandler.LocalSideName), "WSL"]);
    }

    [Fact]
    public async Task DeleteAccountRefusesWhileSecondarySessionLoginIsRunningAndLogsOutSecondaryFamiliesOnceIdle()
    {
        await using AppFactory factory = new(sharedStore: true);
        string aliceFolder = await factory.ParkedProfileAsync(Alice, "refresh-alice-default", Token);
        await factory.WriteStateFileAsync("bob@example.com", Token);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-bob-live", Token);
        string s2Folder = SessionFamilyStore.SlotPathFor(aliceFolder, SessionFamilyId.Parse("s2").Value);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-alice-s2", Token);

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = Alice }, Token);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage started = await client.PostAsync(SessionsLoginUri(Alice), content: null, Token);
        started.StatusCode.ShouldBe(HttpStatusCode.OK);
        string sessionId = (await started.Content.ReadFromJsonAsync<JsonObject>(Token))!["id"]!.GetValue<string>();

        using HttpResponseMessage refusedDelete = await client.DeleteAsync(new Uri("/api/accounts/" + Uri.EscapeDataString(Alice), UriKind.Relative), Token);
        refusedDelete.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await refusedDelete.Content.ReadFromJsonAsync<JsonObject>(Token))!["refusal"]!.GetValue<string>()
            .ShouldBe("LoginInProgress");
        Directory.Exists(aliceFolder).ShouldBeTrue();

        factory.LoginChild.Last.Exit();
        var runner = (ClaudeCliLoginSessionRunner)factory.Services.GetRequiredService<ILoginSessionRunner>();
        await runner.FinishedAsync(new LoginSessionId(sessionId));

        using HttpResponseMessage deleted = await client.DeleteAsync(new Uri("/api/accounts/" + Uri.EscapeDataString(Alice), UriKind.Relative), Token);
        deleted.StatusCode.ShouldBe(HttpStatusCode.OK);
        Directory.Exists(aliceFolder).ShouldBeFalse();
        factory.Cli.LogoutCalls.ShouldContain(aliceFolder);
        factory.Cli.LogoutCalls.ShouldContain(s2Folder);
    }

    [Fact]
    public async Task DeleteSessionRefusesWhenLiveOwnerIsMissingAndWindowsHoldsSecondaryFamilyWithRotatedToken()
    {
        await using AppFactory factory = await LiveAliceFactoryAsync();
        string accountFolder = Path.Combine(factory.ProfilesRoot, Alice);
        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(accountFolder, s2);
        Directory.CreateDirectory(s2Folder);

        await HolderRecordFile.WriteAsync(
            accountFolder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-alice-default-wsl").Fingerprint, factory.Clock.GetUtcNow()),
            Token);
        await HolderRecordFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-alice-s2-before-rotation").Fingerprint, factory.Clock.GetUtcNow(), SessionFamily: s2),
            Token);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-alice-s2-rotated", Token);

        string liveOwnerPath = Path.Combine(factory.AppData, "state", "live-owner.json");
        if (File.Exists(liveOwnerPath))
        {
            File.Delete(liveOwnerPath);
        }

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage response = await client.DeleteAsync(DeleteSessionUri(Alice, "s2"), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["refusal"]!.GetValue<string>()
            .ShouldBe("SessionFamilyHeld");
        Directory.Exists(s2Folder).ShouldBeTrue();
        File.Exists(HolderRecordFile.PathIn(s2Folder)).ShouldBeTrue();
    }

    [Fact]
    public async Task SessionsLoginRefusesTokenMatchingInTransitExport()
    {
        await using AppFactory factory = await LiveAliceFactoryAsync();
        string transitDir = Path.Combine(factory.ProfilesRoot, FileSystemCredentialPairStore.TransitDirectoryName, "wsl");
        Directory.CreateDirectory(transitDir);
        string exportPath = Path.Combine(
            transitDir,
            FileSystemCredentialPairStore.ClaimedFileName(Alice) + FileSystemCredentialPairStore.IncomingSuffix);
        await File.WriteAllTextAsync(exportPath, CredentialFiles.Shape("refresh-alice-transit-rotated").ToJsonString(), Token);

        factory.LoginChild.OnCode = async (child, _) =>
        {
            await CredentialFiles.WriteAsync(child.ConfigDirectory, "refresh-alice-transit-rotated", CancellationToken.None);
            JsonObject state = new() { ["oauthAccount"] = AppFactory.AccountJson(Alice) };
            await File.WriteAllTextAsync(Path.Combine(child.ConfigDirectory, ".claude.json"), state.ToJsonString(), CancellationToken.None);
            child.Exit();
        };

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage started = await client.PostAsync(SessionsLoginUri(Alice), content: null, Token);
        started.StatusCode.ShouldBe(HttpStatusCode.OK);
        string sessionId = (await started.Content.ReadFromJsonAsync<JsonObject>(Token))!["id"]!.GetValue<string>();

        using HttpResponseMessage codeResponse = await client.PostAsJsonAsync(CodeUri(sessionId), new { code = Code }, Token);
        codeResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject settled = (await codeResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        settled["state"]!.GetValue<string>().ShouldBe(nameof(LoginSessionState.Failed));
        settled["message"]!.GetValue<string>().ShouldContain("same refresh-token family");
    }

    [Fact]
    public async Task DeleteSessionRefusesWhileSupersededFamilyIsStandingOnSecondarySlot()
    {
        await using AppFactory factory = await LiveAliceFactoryAsync();
        string aliceFolder = Path.Combine(factory.ProfilesRoot, Alice);
        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(aliceFolder, s2);
        Directory.CreateDirectory(s2Folder);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-alice-s2-parked", Token);
        await SupersededFamilyFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("refresh-alice-wsl-superseded").Fingerprint, factory.Clock.GetUtcNow()),
            Token);

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage response = await client.DeleteAsync(DeleteSessionUri(Alice, "s2"), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!["refusal"]!.GetValue<string>()
            .ShouldBe("SupersededFamilyStanding");
        Directory.Exists(s2Folder).ShouldBeTrue();
        File.Exists(SupersededFamilyFile.PathIn(s2Folder)).ShouldBeTrue();
        factory.Cli.LogoutCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task DashboardEvaluatesParkedDefaultUsabilityIndependentlyOfLiveSecondaryPair()
    {
        await using AppFactory factory = new(sharedStore: true);
        FakePeerRotationInstance side = new(mailbox: Path.GetTempPath()) { OutgoingEmail = null, OutgoingRefreshToken = null };
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(
            new PeerRegistry([new Peer(side, null, factory.ProfilesRoot)])));
        string aliceFolder = Path.Combine(factory.ProfilesRoot, Alice);
        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(aliceFolder, s2);
        Directory.CreateDirectory(s2Folder);

        await factory.WriteStateFileAsync(Alice, Token);
        await File.WriteAllTextAsync(
            Path.Combine(factory.LiveDirectory, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-alice-s2-expired", factory.Clock.GetUtcNow().AddHours(-1), factory.Clock.GetUtcNow().AddHours(-1)).ToJsonString(),
            Token);
        await HolderRecordFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-alice-s2-expired").Fingerprint, factory.Clock.GetUtcNow(), SessionFamily: s2),
            Token);
        await File.WriteAllTextAsync(
            Path.Combine(aliceFolder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-alice-default-healthy", factory.Clock.GetUtcNow().AddHours(6), factory.Clock.GetUtcNow().AddDays(28)).ToJsonString(),
            Token);
        await File.WriteAllTextAsync(
            Path.Combine(aliceFolder, ProfileFolderStore.ProfileFileName),
            new JsonObject { ["emailAddress"] = Alice }.ToJsonString(),
            Token);

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage response1 = await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative), Token);
        response1.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject dash1 = (await response1.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        JsonObject alice1 = dash1["accounts"]!.AsArray().Select(static node => node!.AsObject()).Single(static a => a["email"]!.GetValue<string>() == Alice);
        alice1["offeredTo"]!.AsArray().Select(static node => node!.GetValue<string>()).ShouldContain("wsl");

        await File.WriteAllTextAsync(
            Path.Combine(factory.LiveDirectory, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-alice-s2-healthy", factory.Clock.GetUtcNow().AddHours(6), factory.Clock.GetUtcNow().AddDays(28)).ToJsonString(),
            Token);
        await HolderRecordFile.WriteAsync(
            s2Folder,
            new HolderRecord(SideName.Windows, CredentialFiles.Pair("refresh-alice-s2-healthy").Fingerprint, factory.Clock.GetUtcNow(), SessionFamily: s2),
            Token);
        await File.WriteAllTextAsync(
            Path.Combine(aliceFolder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-alice-default-expired", factory.Clock.GetUtcNow().AddHours(-1), factory.Clock.GetUtcNow().AddHours(-1)).ToJsonString(),
            Token);

        using HttpResponseMessage response2 = await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative), Token);
        response2.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject dash2 = (await response2.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        JsonObject alice2 = dash2["accounts"]!.AsArray().Select(static node => node!.AsObject()).Single(static a => a["email"]!.GetValue<string>() == Alice);
        alice2["offeredTo"]!.AsArray().Select(static node => node!.GetValue<string>()).ShouldNotContain("wsl");
    }

    [Fact]
    public async Task RejectedPrimaryLoginPreservesExistingSecondarySessionFamiliesAndProfile()
    {
        await using AppFactory factory = new(sharedStore: true);
        string aliceFolder = Path.Combine(factory.ProfilesRoot, Alice);
        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(aliceFolder, s2);
        Directory.CreateDirectory(s2Folder);
        await File.WriteAllTextAsync(
            Path.Combine(aliceFolder, ProfileFolderStore.ProfileFileName),
            AppFactory.AccountJson(Alice).ToJsonString(),
            Token);
        await CredentialFiles.WriteAsync(s2Folder, "refresh-alice-s2-keep", Token);

        factory.LoginChild.OnCode = async (child, _) =>
        {
            await CredentialFiles.WriteAsync(child.ConfigDirectory, "refresh-wrong-account", CancellationToken.None);
            JsonObject state = new() { ["oauthAccount"] = AppFactory.AccountJson("wrong@example.com") };
            await File.WriteAllTextAsync(Path.Combine(child.ConfigDirectory, ".claude.json"), state.ToJsonString(), CancellationToken.None);
            child.Exit();
        };
        factory.Cli.Email = "wrong@example.com";

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email = Alice, browser = "chrome", browserProfileDirectory = "Profile 1" },
            Token);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);
        using HttpResponseMessage started = await client.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(Alice) + "/login", UriKind.Relative),
            content: null,
            Token);
        started.StatusCode.ShouldBe(HttpStatusCode.OK);
        string sessionId = (await started.Content.ReadFromJsonAsync<JsonObject>(Token))!["id"]!.GetValue<string>();

        using HttpResponseMessage codeResponse = await client.PostAsJsonAsync(CodeUri(sessionId), new { code = Code }, Token);
        codeResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await codeResponse.Content.ReadFromJsonAsync<JsonObject>(Token))!["state"]!.GetValue<string>()
            .ShouldBe(nameof(LoginSessionState.Failed));

        File.Exists(Path.Combine(aliceFolder, CredentialFiles.FileName)).ShouldBeFalse();
        File.Exists(Path.Combine(s2Folder, CredentialFiles.FileName)).ShouldBeTrue();
        (await CredentialFiles.FingerprintAsync(s2Folder, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-alice-s2-keep").Fingerprint);
        (await File.ReadAllTextAsync(Path.Combine(aliceFolder, ProfileFolderStore.ProfileFileName), Token))
            .ShouldContain(Alice);
    }

    [Fact]
    public async Task DashboardReportsHealthyCardHealthWhenDefaultIsExpiredOrDeadButSecondaryIsHealthy()
    {
        await using AppFactory factory = new(sharedStore: true);
        string aliceFolder = Path.Combine(factory.ProfilesRoot, Alice);
        SessionFamilyId s2 = SessionFamilyId.Parse("s2").Value;
        string s2Folder = SessionFamilyStore.SlotPathFor(aliceFolder, s2);
        Directory.CreateDirectory(s2Folder);
        await File.WriteAllTextAsync(
            Path.Combine(aliceFolder, ProfileFolderStore.ProfileFileName),
            AppFactory.AccountJson(Alice).ToJsonString(),
            Token);
        await File.WriteAllTextAsync(
            Path.Combine(aliceFolder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-alice-default-expired", factory.Clock.GetUtcNow().AddHours(-2), factory.Clock.GetUtcNow().AddHours(-1)).ToJsonString(),
            Token);
        DateTimeOffset healthyExpiry = factory.Clock.GetUtcNow().AddDays(28);
        await File.WriteAllTextAsync(
            Path.Combine(s2Folder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-alice-s2-healthy", factory.Clock.GetUtcNow().AddHours(6), healthyExpiry).ToJsonString(),
            Token);

        ClaudeCodeAccountRotation.App.Quota.QuotaState quotaState = factory.Services.GetRequiredService<ClaudeCodeAccountRotation.App.Quota.QuotaState>();
        quotaState.RecordLoginDead(AccountEmail.Parse(Alice).Value, CredentialFiles.Pair("refresh-alice-default-expired").Fingerprint);

        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative), Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject dash = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        JsonObject alice = dash["accounts"]!.AsArray().Select(static node => node!.AsObject()).Single(static a => a["email"]!.GetValue<string>() == Alice);
        alice["loginDead"]!.GetValue<bool>().ShouldBeFalse();
        alice["loginPaused"]!.GetValue<bool>().ShouldBeFalse();
        alice["loginExpiresAt"]!.GetValue<DateTimeOffset>().ShouldBe(healthyExpiry);
        alice["canSwitchHere"]!.GetValue<bool>().ShouldBeTrue();
    }
}
