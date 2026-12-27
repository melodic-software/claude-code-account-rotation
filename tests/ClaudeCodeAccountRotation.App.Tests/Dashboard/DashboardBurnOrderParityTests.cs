using System.Net;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Dashboard;

public sealed class DashboardBurnOrderParityTests
{
    private const string LiveEmail = "live-holder@example.com";
    private const string TiedLowHeadroomEmail = "aaa-tied-low@example.com";
    private const string TiedHighHeadroomEmail = "zzz-tied-high@example.com";
    private const string LaterEmail = "later-reset@example.com";
    private const string ExhaustedEmail = "exhausted@example.com";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DashboardMatchesBurnOrderPlannerAndRecommendationsOnSameResetHeadroomTieAndBurnNow()
    {
        await using AppFactory factory = new();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        DateTimeOffset tiedReset = now.AddHours(20);
        DateTimeOffset laterReset = now.AddDays(5);

        await factory.WriteStateFileAsync(LiveEmail, Token);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "live-token", Token);
        _ = await factory.ParkedProfileAsync(TiedLowHeadroomEmail, "tok-low", Token);
        _ = await factory.ParkedProfileAsync(TiedHighHeadroomEmail, "tok-high", Token);
        _ = await factory.ParkedProfileAsync(LaterEmail, "tok-later", Token);
        _ = await factory.ParkedProfileAsync(ExhaustedEmail, "tok-exhausted", Token);

        var storedOn = DateOnly.FromDateTime(now.UtcDateTime);
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            _ => new Roster([
                new RosterEntry(AccountEmail.Parse(LiveEmail).Value) { CiTokenStoredOn = storedOn, ConsoleApiKeySetOn = storedOn },
                new RosterEntry(AccountEmail.Parse(TiedLowHeadroomEmail).Value) { CiTokenStoredOn = storedOn, ConsoleApiKeySetOn = storedOn },
                new RosterEntry(AccountEmail.Parse(TiedHighHeadroomEmail).Value) { CiTokenStoredOn = storedOn },
                new RosterEntry(AccountEmail.Parse(LaterEmail).Value) { CiTokenStoredOn = storedOn, ConsoleApiKeySetOn = storedOn },
                new RosterEntry(AccountEmail.Parse(ExhaustedEmail).Value) { CiTokenStoredOn = storedOn, ConsoleApiKeySetOn = storedOn },
            ]),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(LiveEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 10, "ok", now.AddHours(12), null, IsActive: true)],
            ExtraUsage: null));
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(TiedLowHeadroomEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 65, "ok", tiedReset, null, IsActive: true)],
            ExtraUsage: null));
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(TiedHighHeadroomEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 15, "ok", tiedReset, null, IsActive: true)],
            ExtraUsage: null));
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(LaterEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 20, "ok", laterReset, null, IsActive: true)],
            ExtraUsage: null));
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(ExhaustedEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 100, "critical", now.AddHours(6), null, IsActive: true)],
            ExtraUsage: null));

        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage dashResponse = await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative), Token);
        using HttpResponseMessage recResponse = await client.GetAsync(new Uri("/api/recommendations", UriKind.Relative), Token);

        dashResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        recResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var dashDoc = JsonDocument.Parse(await dashResponse.Content.ReadAsStringAsync(Token));
        using var recDoc = JsonDocument.Parse(await recResponse.Content.ReadAsStringAsync(Token));

        List<JsonElement> dashCards = [.. dashDoc.RootElement.GetProperty("accounts").EnumerateArray()];
        List<JsonElement> recRanked = [.. recDoc.RootElement.GetProperty("ranked").EnumerateArray()];

        string[] expectedOrder =
        [
            LiveEmail,
            TiedHighHeadroomEmail,
            TiedLowHeadroomEmail,
            LaterEmail,
            ExhaustedEmail,
        ];

        dashCards.Select(static c => c.GetProperty("email").GetString()).ShouldBe(expectedOrder);
        recRanked.Select(static r => r.GetProperty("email").GetString()).ShouldBe(expectedOrder);

        dashCards.Select(static c => c.GetProperty("burnOrderRank").GetInt32()).ShouldBe([1, 2, 3, 4, 5]);
        dashCards.Select(static c => c.GetProperty("isBurnNow").GetBoolean())
            .ShouldBe(recRanked.Select(static r => r.GetProperty("isBurnNow").GetBoolean()));

        dashCards[0].GetProperty("isBurnNow").GetBoolean().ShouldBeFalse();
        dashCards[1].GetProperty("isBurnNow").GetBoolean().ShouldBeTrue();
        dashCards[2].GetProperty("isBurnNow").GetBoolean().ShouldBeTrue();
        dashCards[3].GetProperty("isBurnNow").GetBoolean().ShouldBeFalse();
        dashCards[4].GetProperty("isBurnNow").GetBoolean().ShouldBeFalse();

        JsonElement ciRecommendations = dashDoc.RootElement.GetProperty("ciRecommendations");
        JsonElement avoidLive = ciRecommendations.GetProperty("avoidLiveHolders");
        avoidLive.GetProperty("keyedAccount").GetString().ShouldBe(TiedLowHeadroomEmail);
        avoidLive.GetProperty("tokenOnlyAccount").GetString().ShouldBe(TiedHighHeadroomEmail);

        JsonElement allowOverlap = ciRecommendations.GetProperty("allowLiveOverlap");
        allowOverlap.GetProperty("keyedAccount").GetString().ShouldBe(LiveEmail);
        allowOverlap.GetProperty("tokenOnlyAccount").GetString().ShouldBe(LiveEmail);
    }

    [Fact]
    public async Task DashboardSuppressesIsBurnNowWhenParkedAccountHasNoCredentials()
    {
        await using AppFactory factory = new();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        const string noCredsEmail = "no-creds@example.com";

        await factory.WriteStateFileAsync(LiveEmail, Token);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "live-token", Token);
        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            _ => new Roster([
                new RosterEntry(AccountEmail.Parse(LiveEmail).Value),
                new RosterEntry(AccountEmail.Parse(noCredsEmail).Value),
            ]),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(noCredsEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 10, "ok", now.AddHours(12), null, IsActive: true)],
            ExtraUsage: null));

        using HttpClient client = factory.CreateClient();
        using var dashDoc = JsonDocument.Parse(
            await client.GetStringAsync(new Uri("/api/dashboard", UriKind.Relative), Token));

        JsonElement card = dashDoc.RootElement.GetProperty("accounts").EnumerateArray()
            .Single(static c => c.GetProperty("email").GetString() == noCredsEmail);
        card.GetProperty("hasCredentials").GetBoolean().ShouldBeFalse();
        card.GetProperty("isBurnNow").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task DashboardKeepsUnreadOfflineHeldAndCliLoggedOutLiveCardsContiguousBeforeExhaustedAndIdleUnread()
    {
        const string usableEmail = "usable@example.com";
        const string offlineHeldEmail = "mmm-offline-held@example.com";
        const string loggedOutLiveEmail = "zzz-live-loggedout@example.com";
        const string exhaustedCardEmail = "exhausted@example.com";
        const string idleUnreadEmail = "aaa-idle-unread@example.com";

        FakePeerRotationInstance offlineSide = new(SideName.Wsl.Value)
        {
            DashboardError = "the distribution is not running",
        };
        await using AppFactory factory = new(sharedStore: true);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(
            new PeerRegistry([new Peer(offlineSide, null, factory.ProfilesRoot)])));

        DateTimeOffset now = factory.Clock.GetUtcNow();
        await factory.WriteStateFileAsync(loggedOutLiveEmail, Token);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "live-token", Token);
        _ = await factory.ParkedProfileAsync(usableEmail, "tok-usable", Token);
        _ = await factory.ParkedProfileAsync(exhaustedCardEmail, "tok-exhausted", Token);
        _ = await factory.ParkedProfileAsync(idleUnreadEmail, "tok-idle", Token);
        await factory.HeldProfileAsync(
            offlineHeldEmail,
            new HolderRecord(SideName.Wsl, CredentialFiles.Pair("tok-held").Fingerprint, now.AddMinutes(-10)),
            Token);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            _ => new Roster([
                new RosterEntry(AccountEmail.Parse(idleUnreadEmail).Value),
                new RosterEntry(AccountEmail.Parse(exhaustedCardEmail).Value),
                new RosterEntry(AccountEmail.Parse(loggedOutLiveEmail).Value),
                new RosterEntry(AccountEmail.Parse(offlineHeldEmail).Value),
                new RosterEntry(AccountEmail.Parse(usableEmail).Value),
            ]),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(usableEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 25, "ok", now.AddDays(3), null, IsActive: true)],
            ExtraUsage: null));
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(exhaustedCardEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 100, "critical", now.AddHours(6), null, IsActive: true)],
            ExtraUsage: null));

        CliLogoutMonitor logoutMonitor = factory.Services.GetRequiredService<CliLogoutMonitor>();
        logoutMonitor.ObservePair();
        File.Delete(Path.Combine(factory.LiveDirectory, CredentialFiles.FileName));
        await logoutMonitor.ObserveTokenAbsenceAsync(Token);

        using HttpClient client = factory.CreateClient();
        using var dashDoc = JsonDocument.Parse(
            await client.GetStringAsync(new Uri("/api/dashboard", UriKind.Relative), Token));

        List<JsonElement> cards = [.. dashDoc.RootElement.GetProperty("accounts").EnumerateArray()];
        cards.Select(static c => c.GetProperty("email").GetString()).ShouldBe([
            usableEmail,
            offlineHeldEmail,
            loggedOutLiveEmail,
            exhaustedCardEmail,
            idleUnreadEmail,
        ]);

        JsonElement offlineCard = cards.Single(static c => c.GetProperty("email").GetString() == offlineHeldEmail);
        offlineCard.GetProperty("standing").GetString().ShouldBe("unread");
        offlineCard.GetProperty("heldAway").GetBoolean().ShouldBeTrue();

        JsonElement loggedOutCard = cards.Single(static c => c.GetProperty("email").GetString() == loggedOutLiveEmail);
        loggedOutCard.GetProperty("standing").GetString().ShouldBe("unread");
        loggedOutCard.GetProperty("isLive").GetBoolean().ShouldBeTrue();
        loggedOutCard.GetProperty("cliLoggedOut").GetString().ShouldNotBeNullOrWhiteSpace();
        loggedOutCard.GetProperty("isBurnNow").GetBoolean().ShouldBeFalse();

        string[] groupKeys =
        [
            .. cards.Select(static c =>
                c.GetProperty("standing").GetString() == "unread" && c.GetProperty("isInUse").GetBoolean()
                    ? "unread-in-use"
                    : c.GetProperty("standing").GetString()!),
        ];
        groupKeys.ShouldBe(["usable", "unread-in-use", "unread-in-use", "exhausted", "unread"]);
    }

    [Fact]
    public async Task DashboardMarksRemotePeerUnreadAsInUseAndAllowsCliLoggedOutOverlapForCiPicks()
    {
        const string loggedOutLiveEmail = "live-loggedout-ci@example.com";
        const string remotePeerUnreadEmail = "mmm-remote-unread@example.com";
        const string exhaustedCardEmail = "exhausted@example.com";
        const string idleUnreadEmail = "aaa-idle-unread@example.com";

        MachineId remoteId = MachineId.Parse("laptop-01").Value;
        using var keys = PeerKeyMaterial.Generate();
        RemotePeerConfiguration remotePeer = new(
            remoteId,
            "Laptop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://laptop.local/"), keys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));

        await using AppFactory factory = new();
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([remotePeer])));
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var storedOn = DateOnly.FromDateTime(now.UtcDateTime);

        await factory.WriteStateFileAsync(loggedOutLiveEmail, Token);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "live-token", Token);
        _ = await factory.ParkedProfileAsync(exhaustedCardEmail, "tok-exhausted", Token);
        _ = await factory.ParkedProfileAsync(idleUnreadEmail, "tok-idle", Token);

        RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
        await rosterFile.UpdateAsync(
            _ => new Roster([
                new RosterEntry(AccountEmail.Parse(idleUnreadEmail).Value),
                new RosterEntry(AccountEmail.Parse(exhaustedCardEmail).Value),
                new RosterEntry(AccountEmail.Parse(remotePeerUnreadEmail).Value),
                new RosterEntry(AccountEmail.Parse(loggedOutLiveEmail).Value) { CiTokenStoredOn = storedOn, ConsoleApiKeySetOn = storedOn },
            ]),
            Token);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(loggedOutLiveEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 20, "ok", now.AddHours(18), null, IsActive: true)],
            ExtraUsage: null));
        quota.RecordSnapshot(new UsageSnapshot(
            AccountEmail.Parse(exhaustedCardEmail).Value,
            now.AddMinutes(-5),
            QuotaSource.OnDemandRefresh,
            [new UsageLimit("weekly_all", LimitKind.WeeklyAll, "weekly", 100, "critical", now.AddHours(6), null, IsActive: true)],
            ExtraUsage: null));

        PeerTelemetryCache cache = factory.Services.GetRequiredService<PeerTelemetryCache>();
        _ = await cache.UpsertAsync(
            new PeerTelemetrySnapshot(
                remoteId,
                "Laptop",
                Online: true,
                LastSeenAt: now,
                LastSyncedAt: now,
                LastSyncError: null,
                AppVersion: "1.0.0",
                Sides: [new PeerSideTelemetry("windows", Online: true, LiveAccount: remotePeerUnreadEmail)],
                LoggedInAccounts: [remotePeerUnreadEmail],
                StoredSecretAccounts: [],
                ApiKeyAutoRotation: null,
                ParkedPullableAccounts: []),
            Token);

        CliLogoutMonitor logoutMonitor = factory.Services.GetRequiredService<CliLogoutMonitor>();
        logoutMonitor.ObservePair();
        File.Delete(Path.Combine(factory.LiveDirectory, CredentialFiles.FileName));
        await logoutMonitor.ObserveTokenAbsenceAsync(Token);

        using HttpClient client = factory.CreateClient();
        using var dashDoc = JsonDocument.Parse(
            await client.GetStringAsync(new Uri("/api/dashboard", UriKind.Relative), Token));

        List<JsonElement> cards = [.. dashDoc.RootElement.GetProperty("accounts").EnumerateArray()];
        cards.Select(static c => c.GetProperty("email").GetString()).ShouldBe([
            loggedOutLiveEmail,
            remotePeerUnreadEmail,
            exhaustedCardEmail,
            idleUnreadEmail,
        ]);

        JsonElement remoteCard = cards.Single(static c => c.GetProperty("email").GetString() == remotePeerUnreadEmail);
        remoteCard.GetProperty("standing").GetString().ShouldBe("unread");
        remoteCard.GetProperty("isLive").GetBoolean().ShouldBeFalse();
        remoteCard.GetProperty("heldAway").GetBoolean().ShouldBeFalse();
        remoteCard.GetProperty("isInUse").GetBoolean().ShouldBeTrue();

        JsonElement idleCard = cards.Single(static c => c.GetProperty("email").GetString() == idleUnreadEmail);
        idleCard.GetProperty("isInUse").GetBoolean().ShouldBeFalse();

        JsonElement liveCard = cards.Single(static c => c.GetProperty("email").GetString() == loggedOutLiveEmail);
        liveCard.GetProperty("cliLoggedOut").GetString().ShouldNotBeNullOrWhiteSpace();
        liveCard.GetProperty("isBurnNow").GetBoolean().ShouldBeFalse();

        JsonElement ciRecommendations = dashDoc.RootElement.GetProperty("ciRecommendations");
        ciRecommendations.GetProperty("avoidLiveHolders").GetProperty("keyedAccount").ValueKind.ShouldBe(JsonValueKind.Null);
        ciRecommendations.GetProperty("allowLiveOverlap").GetProperty("keyedAccount").GetString().ShouldBe(loggedOutLiveEmail);
        ciRecommendations.GetProperty("allowLiveOverlap").GetProperty("tokenOnlyAccount").GetString().ShouldBe(loggedOutLiveEmail);
    }
}
