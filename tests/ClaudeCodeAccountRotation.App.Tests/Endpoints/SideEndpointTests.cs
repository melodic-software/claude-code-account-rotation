using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

/// <summary>
/// A real hand-off between two hosted processes: the Windows leader and the
/// WSL follower, both in this test host, over one store on one temp volume.
/// Nothing here scripts an answer — the coordinator talks to the follower's own
/// routes through the adapter the operator's build uses.
/// </summary>
public sealed class SideEndpointTests
{
    private const string Incoming = "b@example.com";
    private const string Outgoing = "a@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly Uri _dashboard = new("/api/dashboard", UriKind.Relative);

    private static readonly Uri _wslSide = new("/api/sides/wsl", UriKind.Relative);

    private static Uri SwitchUri(string email) =>
        new("/api/sides/wsl/accounts/" + Uri.EscapeDataString(email) + "/switch", UriKind.Relative);

    private static readonly Uri _release = new("/api/sides/wsl/release", UriKind.Relative);

    /// <summary>
    /// The link between the two hosts, standing in for the loopback socket: it
    /// records what crossed it, and can refuse to carry anything, which is what
    /// a stopped distribution looks like from the leader's side.
    /// </summary>
    internal sealed class PeerLink : DelegatingHandler
    {
        public bool Offline { get; set; }

        /// <summary>The route whose request, and every one after it, the link refuses to carry.</summary>
        public string? OfflineFrom { get; set; }

        public List<(string Route, HttpStatusCode Status, bool SentOrigin, bool SentHeader)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (OfflineFrom is string route && request.RequestUri!.AbsolutePath == route)
            {
                Offline = true;
            }

            if (Offline)
            {
                throw new HttpRequestException("the distribution is not running");
            }

            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            Sent.Add((
                request.RequestUri!.AbsolutePath,
                response.StatusCode,
                request.Headers.Contains("Origin"),
                request.Headers.Contains(SameOriginMutationFilter.HeaderName)));
            return response;
        }
    }

    /// <summary>
    /// The leader over the follower's own store, with its peer registry built
    /// over the follower's client. Both sides are the same assembly, so the
    /// version check the coordinator runs before anything moves passes.
    /// </summary>
    internal static AppFactory LeaderOver(FollowerAppFactory follower, PeerLink link)
    {
        AppFactory leader = new(sharedStore: true, profilesRoot: follower.Roots.Store, peerStorePath: follower.Roots.Store);
        HttpClient toFollower = follower.CreateDefaultClient(link);
        leader.Overrides = services => services.Replace(ServiceDescriptor.Singleton(
            new PeerRegistry([new Peer(new HttpPeerRotationInstance(SideName.Wsl, toFollower), null, follower.Roots.Store)])));
        return leader;
    }

    private static JsonObject Card(JsonObject dashboard, string email) =>
        dashboard["accounts"]!.AsArray().Single(card => card!["email"]!.GetValue<string>() == email)!.AsObject();

    [Fact]
    public async Task AReadThatFailsBeforeItsBoundNamesTheFailureNotATimeout()
    {
        using PeerLink link = new() { Offline = true };
        using HttpClient client = new(link) { BaseAddress = new Uri("http://127.0.0.1/") };

        Result<PeerDashboard, string> read = await new HttpPeerRotationInstance(SideName.Wsl, client).ReadDashboardAsync(Token);

        read.Error.ShouldBe("/api/dashboard: the distribution is not running");
    }

    [Fact]
    public async Task ASwitchOfTheWslSideThroughTheRouteMovesOnePairEachWay()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        RefreshTokenFingerprint outgoing = await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        leader.RemoteControl.Running = true;
        using HttpClient client = leader.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri(Incoming), content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["now"]!.GetValue<string>().ShouldBe(Incoming);
        body["parkedAs"]!.GetValue<string>().ShouldBe(Outgoing);
        leader.RemoteControl.Restarts.ShouldBe(0);

        (await FollowerRoots.FingerprintOfAsync(follower.Roots.LivePath, Token))
            .ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        JsonNode state = JsonNode.Parse(await File.ReadAllTextAsync(follower.Roots.StateFilePath, Token))!;
        state["oauthAccount"]!["emailAddress"]!.GetValue<string>().ShouldBe(Incoming);
        File.Exists(follower.Roots.StagingPath).ShouldBeFalse();
        string store = follower.Roots.Store;
        (await HolderRecordFile.ReadAsync(Path.Combine(store, Incoming), Token))!.Side.ShouldBe(SideName.Wsl);
        File.Exists(Path.Combine(store, Incoming, CredentialFiles.FileName)).ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(Path.Combine(store, Outgoing), Token)).ShouldBe(outgoing);
        Directory.GetFiles(follower.Roots.Mailbox).ShouldBeEmpty();
        (await CredentialFiles.FingerprintAsync(leader.LiveDirectory, Token)).ShouldBe(CredentialFiles.Pair("refresh-w").Fingerprint);
    }

    /// <summary>
    /// The park-back over the real wire, and the state the whole route exists
    /// for: WSL holds exactly one account, and the operator wants it back
    /// without shuffling that side onto another one.
    /// </summary>
    [Fact]
    public async Task AReleaseOfTheWslSideThroughTheRouteMovesOnePairBackAndLeavesThatSideEmpty()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        RefreshTokenFingerprint held = await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        string slot = Path.Combine(follower.Roots.Store, Outgoing);
        Directory.CreateDirectory(slot);
        await File.WriteAllTextAsync(
            Path.Combine(slot, ProfileFolderStore.ProfileFileName),
            new JsonObject { ["accountUuid"] = "uuid", ["emailAddress"] = Outgoing }.ToJsonString(),
            Token);
        await HolderRecordFile.WriteAsync(slot, new HolderRecord(SideName.Wsl, held, DateTimeOffset.UtcNow), Token);
        using HttpClient client = leader.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(_release, content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["now"].ShouldBeNull();
        body["parkedAs"]!.GetValue<string>().ShouldBe(Outgoing);

        File.Exists(follower.Roots.LivePath).ShouldBeFalse();
        File.Exists(follower.Roots.StagingPath).ShouldBeFalse();
        JsonNode state = JsonNode.Parse(await File.ReadAllTextAsync(follower.Roots.StateFilePath, Token))!;
        state["oauthAccount"]!["emailAddress"].ShouldBeNull();
        (await CredentialFiles.FingerprintAsync(slot, Token)).ShouldBe(held);
        File.Exists(HolderRecordFile.PathIn(slot)).ShouldBeFalse();
        Directory.GetFiles(follower.Roots.Mailbox).ShouldBeEmpty();
        (await CredentialFiles.FingerprintAsync(leader.LiveDirectory, Token)).ShouldBe(CredentialFiles.Pair("refresh-w").Fingerprint);
        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!;
        Card(dashboard, Outgoing)["slot"]!.GetValue<string>().ShouldBe("parked");
        Card(dashboard, Outgoing)["chip"]!.GetValue<string>().ShouldBe("parked");
        dashboard.ToJsonString().ShouldNotContain("refresh-a");
    }

    [Fact]
    public async Task AReleaseOfASideHoldingNothingIsRefusedWithItsOwnSentence()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        using HttpClient client = leader.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(_release, content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(Token))!;
        body["refusal"]!.GetValue<string>().ShouldBe(nameof(SwitchRefusal.NothingToRelease));
        body["message"]!.GetValue<string>().ShouldContain("nothing to hand back");
    }

    [Fact]
    public async Task AfterTheSwitchTheDashboardReportsTheAccountAsHeldByTheOtherSide()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        using HttpClient client = leader.CreateMutatingClient();
        (await client.PostAsync(SwitchUri(Incoming), content: null, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!;

        Card(dashboard, Incoming)["slot"]!.GetValue<string>().ShouldBe("held-elsewhere");
        Card(dashboard, Outgoing)["slot"]!.GetValue<string>().ShouldBe("parked");
        dashboard.ToJsonString().ShouldNotContain("refresh-");
    }

    /// <summary>
    /// Design 12 across the real wire: the leader reads no usage for a pair the
    /// other side holds, so that card's figures are the follower's own
    /// rate-limits tee, carried on the follower's dashboard and merged
    /// here with the age it was taken at.
    /// </summary>
    [Fact]
    public async Task AHeldAccountsFiguresOnThePageComeFromTheFollowersOwnTee()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        using HttpClient client = leader.CreateMutatingClient();
        (await client.PostAsync(SwitchUri(Incoming), content: null, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        string tee = Path.Combine(follower.Roots.LiveDirectory, "rate-limits", "rate-limits.json");
        Directory.CreateDirectory(Path.GetDirectoryName(tee)!);
        await File.WriteAllTextAsync(tee, RateLimitsTeeFileReaderTests.Tee(Incoming), Token);

        JsonObject card = Card((await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!, Incoming);

        card["usage"]!["source"]!.GetValue<string>().ShouldBe("snapshot");
        card["usage"]!["capturedAt"]!.GetValue<DateTimeOffset>()
            .ShouldBe(DateTimeOffset.Parse("2026-09-07T15:33:52Z", System.Globalization.CultureInfo.InvariantCulture));
        card["usage"]!["limits"]![0]!["percent"]!.GetValue<double>().ShouldBe(69);
        card["usageNote"]!.GetValue<string>().ShouldBe("in use by wsl; figures come from wsl sessions and from Refresh");
        card["chip"]!.GetValue<string>().ShouldBe("in use by wsl");
        card["loginExpiresAt"]!.GetValue<DateTimeOffset>()
            .ShouldBe((await FollowerRoots.LoginExpiryOfAsync(follower.Roots.LivePath, Token))!.Value);
    }

    /// <summary>
    /// A card's Refresh for the account the distribution holds reads it there,
    /// across the real wire, with that side's live access token (#185). The
    /// leader's own usage client and token client are never called, and the
    /// card then shows a fresh read rather than "unknown".
    /// </summary>
    [Fact]
    public async Task RefreshingAHeldAccountReadsItThroughTheSideThatHoldsIt()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        using HttpClient client = leader.CreateMutatingClient();
        (await client.PostAsync(SwitchUri(Incoming), content: null, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        follower.Usage.Answers.Enqueue(Quota.ScriptedUsage.Ok());
        int outboundBefore = leader.Outbound.Requests.Count;

        using HttpResponseMessage started = await client.PostAsync(new Uri("/api/accounts/" + Incoming + "/refresh", UriKind.Relative), content: null, Token);
        started.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await leader.Services.GetRequiredService<App.Quota.QuotaState>().CurrentRun;

        follower.Usage.AccessTokens.ShouldBe(["access-refresh-b"]);
        leader.Outbound.Requests.Count.ShouldBe(outboundBefore);
        JsonObject card = Card((await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!, Incoming);
        card["usage"]!["source"]!.GetValue<string>().ShouldBe("refresh");
        card["refresh"]!["state"]!.GetValue<string>().ShouldBe("read");
    }

    /// <summary>
    /// A session in the distribution that was mid-turn at the switch writes the
    /// outgoing account's windows under the incoming account's name. The switch
    /// route remembers that side's windows from before the swap, so the
    /// incoming card does not show them.
    /// </summary>
    [Fact]
    public async Task TheOutgoingWindowsWrittenUnderTheIncomingNameAfterAWslSwitchAreNotShown()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        string tee = Path.Combine(follower.Roots.LiveDirectory, "rate-limits", "rate-limits.json");
        Directory.CreateDirectory(Path.GetDirectoryName(tee)!);
        await File.WriteAllTextAsync(tee, RateLimitsTeeFileReaderTests.Tee(Outgoing), Token);
        using HttpClient client = leader.CreateMutatingClient();
        (await client.PostAsync(SwitchUri(Incoming), content: null, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await File.WriteAllTextAsync(tee, RateLimitsTeeFileReaderTests.Tee(Incoming), Token);

        JsonObject card = Card((await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!, Incoming);

        card["usage"]!["source"].ShouldBeNull();
    }

    /// <summary>
    /// A hand-off whose commit answer was lost stays journaled and is finished
    /// by a later poll, after the swap already ran over there. The guard has to
    /// be standing then too, or the outgoing windows land on the incoming card.
    /// </summary>
    [Fact]
    public async Task TheGuardStandsForAHandOffAPollFinishesAfterTheSwitchRequestFailed()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new() { OfflineFrom = "/api/import/commit" };
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        string tee = Path.Combine(follower.Roots.LiveDirectory, "rate-limits", "rate-limits.json");
        Directory.CreateDirectory(Path.GetDirectoryName(tee)!);
        await File.WriteAllTextAsync(tee, RateLimitsTeeFileReaderTests.Tee(Outgoing), Token);
        using HttpClient client = leader.CreateMutatingClient();
        (await client.PostAsync(SwitchUri(Incoming), content: null, Token)).IsSuccessStatusCode.ShouldBeFalse();

        link.Offline = false;
        link.OfflineFrom = null;
        await File.WriteAllTextAsync(tee, RateLimitsTeeFileReaderTests.Tee(Incoming), Token);
        JsonObject card = [];
        for (int attempt = 0; attempt < 5; attempt++)
        {
            card = Card((await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!, Incoming);
        }

        card["usage"]!["source"].ShouldBeNull();
    }

    [Fact]
    public async Task AMutationCarryingTheCustomHeaderAndNoOriginIsNeitherRefusedNorRejected()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        using HttpClient client = leader.CreateMutatingClient();

        (await client.PostAsync(SwitchUri(Incoming), content: null, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (string Route, HttpStatusCode Status, bool SentOrigin, bool SentHeader) import =
            link.Sent.First(sent => sent.Route == "/api/import");
        import.SentHeader.ShouldBeTrue();
        import.SentOrigin.ShouldBeFalse();
        import.Status.ShouldNotBe(HttpStatusCode.BadRequest);
        import.Status.ShouldNotBe(HttpStatusCode.Forbidden);
        import.Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StoppingTheOtherSideFlipsItsLineToOffline()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        using HttpClient client = leader.CreateClient();

        JsonObject running = (await client.GetFromJsonAsync<JsonObject>(_wslSide, Token))!;
        running["online"]!.GetValue<bool>().ShouldBeTrue();
        running["liveAccount"]!.GetValue<string>().ShouldBe(Outgoing);

        link.Offline = true;
        JsonObject stopped = (await client.GetFromJsonAsync<JsonObject>(_wslSide, Token))!;

        stopped["online"]!.GetValue<bool>().ShouldBeFalse();
        stopped["detail"]!.GetValue<string>().ShouldContain("offline");
    }

    [Fact]
    public async Task ThePageListsEachConfiguredSideAndNoneWhenPeersIsEmpty()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        using HttpClient client = leader.CreateClient();
        using AppFactory alone = new();
        using HttpClient aloneClient = alone.CreateClient();

        JsonArray sides = (await client.GetFromJsonAsync<JsonArray>(new Uri("/api/sides", UriKind.Relative), Token))!;
        JsonArray none = (await aloneClient.GetFromJsonAsync<JsonArray>(new Uri("/api/sides", UriKind.Relative), Token))!;
        string script = await client.GetStringAsync(new Uri("/app.js", UriKind.Relative), Token);

        JsonObject wsl = sides.ShouldHaveSingleItem()!.AsObject();
        wsl["side"]!.GetValue<string>().ShouldBe("wsl");
        wsl["online"]!.GetValue<bool>().ShouldBeTrue();
        wsl["liveAccount"]!.GetValue<string>().ShouldBe(Outgoing);
        wsl["canStart"]!.GetValue<bool>().ShouldBeFalse();
        none.ShouldBeEmpty();
        script.ShouldContain("/api/sides");
        script.ShouldContain("/switch");
        script.ShouldContain("/start");
    }

    [Fact]
    public async Task AHandOffLeftInTransitByAnOfflineSideIsOnThePageUntilItResolves()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        using HttpClient client = leader.CreateMutatingClient();
        link.OfflineFrom = "/api/import";
        (await client.PostAsync(SwitchUri(Incoming), content: null, Token)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        JsonObject stranded = (await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!;

        string[] warnings = [.. stranded["warnings"]!.AsArray().Select(warning => warning!.GetValue<string>())];
        warnings.ShouldContain(warning => warning.Contains(Incoming, StringComparison.Ordinal) && warning.Contains("in transit", StringComparison.Ordinal));
        Card(stranded, Incoming)["slot"]!.GetValue<string>().ShouldBe("in-transit");

        link.OfflineFrom = null;
        link.Offline = false;

        using (await leader.Services.GetRequiredService<CredentialMutationGate>().AcquireAsync(TimeSpan.FromSeconds(5), Token))
        {
            JsonObject deferred = (await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!;
            deferred["warnings"]!.AsArray().ShouldContain(warning => warning!.GetValue<string>().Contains("in transit", StringComparison.Ordinal));
        }

        (await PollUntilNoLineIsInTransitAsync(client)).ShouldBeTrue();
    }

    private static async Task<bool> PollUntilNoLineIsInTransitAsync(HttpClient client)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(_dashboard, Token))!;
            if (!dashboard["warnings"]!.AsArray().Any(warning => warning!.GetValue<string>().Contains("in transit", StringComparison.Ordinal)))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), Token);
        }

        return false;
    }

    [Fact]
    public async Task AnImportStatusReadOverTheWireCarriesTheOtherSidesLiveAccount()
    {
        await using FollowerAppFactory follower = new();
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        HttpPeerRotationInstance peer = new(SideName.Wsl, follower.CreateDefaultClient());

        Core.Result<Core.Peers.ImportStatus, string> status = await peer.ImportStatusAsync(new AccountEmail(Incoming), Token);

        status.IsSuccess.ShouldBeTrue(status.IsFailure ? status.Error : null);
        status.Value.LiveFingerprint.ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        status.Value.LiveAccount?.Email?.Value.ShouldBe(Outgoing);
    }

    [Fact]
    public async Task FollowerDashboardEmitsCurrentProtocolVersionAndHttpPeerReadsIt()
    {
        await using FollowerAppFactory follower = new();
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        HttpPeerRotationInstance peer = new(SideName.Wsl, follower.CreateDefaultClient());

        Core.Result<Core.Peers.PeerDashboard, string> dashboard = await peer.ReadDashboardAsync(Token);

        dashboard.IsSuccess.ShouldBeTrue(dashboard.IsFailure ? dashboard.Error : null);
        dashboard.Value.ProtocolVersion.ShouldBe(Core.Fleet.ProtocolVersion.Current.Value);
        dashboard.Value.EffectiveProtocolVersion.ShouldBe(Core.Fleet.ProtocolVersion.Current);
    }

    [Fact]
    public async Task SideEndpointsSurfaceNonBlockingVersionDriftWhileRemainingOnline()
    {
        await using AppFactory leader = new(sharedStore: true);
        Switching.FakePeerRotationInstance drifting = new(Path.Combine(leader.ProfilesRoot, ".transit", "wsl"))
        {
            OutgoingEmail = Outgoing,
            OutgoingRefreshToken = "refresh-a",
            Version = "0.0.0-drifted",
            ProtocolVersion = Core.Fleet.ProtocolVersion.Current.Value,
        };
        leader.Overrides = services => services.Replace(ServiceDescriptor.Singleton(
            new PeerRegistry([new Peer(drifting, null, leader.ProfilesRoot)])));
        using HttpClient client = leader.CreateClient();

        JsonArray sides = (await client.GetFromJsonAsync<JsonArray>(new Uri("/api/sides", UriKind.Relative), Token))!;
        JsonObject single = (await client.GetFromJsonAsync<JsonObject>(_wslSide, Token))!;

        JsonObject line = sides.ShouldHaveSingleItem()!.AsObject();
        line["online"]!.GetValue<bool>().ShouldBeTrue();
        line["versionDrift"]!.GetValue<string>().ShouldContain("0.0.0-drifted");
        single["online"]!.GetValue<bool>().ShouldBeTrue();
        single["versionDrift"]!.GetValue<string>().ShouldContain("0.0.0-drifted");
    }

    [Fact]
    public async Task NoLineTheOtherSideLoggedNamesTheCliLoginCommand()
    {
        await using FollowerAppFactory follower = new();
        PeerLink link = new();
        await using AppFactory leader = LeaderOver(follower, link);
        await follower.Roots.WriteLiveAsync(Outgoing, "refresh-a", Token);
        await CredentialFiles.WriteAsync(leader.LiveDirectory, "refresh-w", Token);
        await leader.WriteStateFileAsync("w@example.com", Token);
        await leader.ParkedProfileAsync(Incoming, "refresh-b", Token);
        using HttpClient client = leader.CreateMutatingClient();

        (await client.PostAsync(SwitchUri(Incoming), content: null, Token)).StatusCode.ShouldBe(HttpStatusCode.OK);

        follower.Logs.Lines.Count(line => line.Contains("auth login", StringComparison.OrdinalIgnoreCase)).ShouldBe(0);
        follower.Logs.Lines.ShouldNotBeEmpty("a log with nothing in it would pass this for the wrong reason");
    }
}
