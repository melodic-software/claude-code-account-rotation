using System.Net;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;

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
}
