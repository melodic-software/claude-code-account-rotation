using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class FollowerUsageReadTests : IAsyncDisposable
{
    private const string Email = "a@example.com";

    private readonly FollowerAppFactory _factory = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private HttpPeerRotationInstance Side() => new(SideName.Wsl, _factory.CreateClient());

    private LiveOwnerRecord Owner() => new(_factory.Roots.AppData, _factory.Roots.Clock, NullLogger.Instance);

    private static AccountEmail Account(string email) => AccountEmail.Parse(email).Value;

    [Fact]
    public async Task ItReadsWithItsOwnLiveAccessTokenWhenThePairIsTheOneExpected()
    {
        RefreshTokenFingerprint live = await _factory.Roots.WriteLiveAsync(Email, "refresh-a", Token);
        _factory.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account(Email), live, Token);

        read.IsSuccess.ShouldBeTrue(read.IsFailure ? read.Error : null);
        read.Value.Outcome.ShouldBe(PeerUsageOutcome.Read);
        read.Value.Body!["limits"]![0]!["percent"]!.GetValue<double>().ShouldBe(43);
        _factory.Usage.AccessTokens.ShouldBe(["access-refresh-a"]);
    }

    [Fact]
    public async Task ItAnswersWithItsCliReadWhenTheCliAnswersFresh()
    {
        RefreshTokenFingerprint live = await _factory.Roots.WriteLiveAsync(Email, "refresh-a", Token);
        _factory.LiveUsage.Answers.Enqueue(ScriptedLiveUsage.Ok(_factory.Roots.Clock.GetUtcNow(), percent: 61));

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account(Email), live, Token);

        read.Value.Outcome.ShouldBe(PeerUsageOutcome.Read);
        read.Value.Body!["limits"]![0]!["percent"]!.GetValue<double>().ShouldBe(61);
        _factory.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ItReadsARotatedPairItsOwnRecordStillNamesForThatAccount()
    {
        var handedOver = RefreshTokenFingerprint.FromRefreshToken("refresh-a");
        await Owner().WriteAsync(handedOver, Account(Email), account: null, Token);
        _ = await _factory.Roots.WriteLiveAsync(Email, "refresh-a-rotated", Token);
        _factory.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account(Email), handedOver, Token);

        read.Value.Outcome.ShouldBe(PeerUsageOutcome.Read);
        _factory.Usage.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task ItRefusesToReadAPairThatBelongsToAnotherAccount()
    {
        _ = await _factory.Roots.WriteLiveAsync("b@example.com", "refresh-b", Token);

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account(Email), RefreshTokenFingerprint.FromRefreshToken("refresh-a"), Token);

        read.Value.Outcome.ShouldBe(PeerUsageOutcome.NotHeld);
        _factory.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ItRefusesTheLiveFingerprintPairedWithAnAccountItsRecordDoesNotName()
    {
        RefreshTokenFingerprint live = await _factory.Roots.WriteLiveAsync(Email, "refresh-a", Token);
        await Owner().WriteAsync(live, Account(Email), account: null, Token);

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account("b@example.com"), live, Token);

        read.Value.Outcome.ShouldBe(PeerUsageOutcome.NotHeld);
        _factory.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task AnAccountWhoseOwnerRecordWasReleasedForACliLoginIsAnsweredAsNotTheLivePairsOwner()
    {
        LiveOwnerRecord owner = Owner();
        await owner.WriteAsync(RefreshTokenFingerprint.FromRefreshToken("refresh-a"), Account(Email), account: null, Token);
        _factory.Roots.Clock.Advance(TimeSpan.FromMinutes(5));
        await CredentialFiles.WriteAsync(_factory.Roots.LiveDirectory, "refresh-b-cli", Token);
        var login = OAuthAccountBlock.FromJson(AppFactory.AccountJson("b@example.com", _factory.Roots.Clock.GetUtcNow()));
        (await owner.ResolveAsync(RefreshTokenFingerprint.FromRefreshToken("refresh-b-cli"), login, Token)).ShouldBeNull("the CLI's later login releases the record");
        await File.WriteAllTextAsync(
            _factory.Roots.StateFilePath,
            new JsonObject { ["oauthAccount"] = AppFactory.AccountJson("b@example.com", _factory.Roots.Clock.GetUtcNow()) }.ToJsonString(),
            Token);

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account(Email), RefreshTokenFingerprint.FromRefreshToken("refresh-a"), Token);

        read.Value.Outcome.ShouldBe(PeerUsageOutcome.NotHeld);
        read.Value.Detail.ShouldBe("this side's live pair is not a@example.com's and this side released it");
        _factory.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task AnAccountTheOwnerRecordStillNamesIsNeverAnsweredAsReleased()
    {
        var handedOver = RefreshTokenFingerprint.FromRefreshToken("refresh-a");
        await Owner().WriteAsync(handedOver, Account(Email), account: null, Token);
        _ = await _factory.Roots.WriteLiveAsync("b@example.com", "refresh-a-rotated", Token);

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account(Email), handedOver, Token);

        read.Value.Outcome.ShouldBe(PeerUsageOutcome.NotHeld);
        read.Value.Detail.ShouldNotBe(PeerUsageRead.NotOwnedDetail(Account(Email)));
        File.Exists(LiveOwnerRecord.PathUnder(_factory.Roots.AppData)).ShouldBeTrue("a read releases nothing");
    }

    [Fact]
    public async Task AnExpiredAccessTokenIsLeftToTheSessionAndNothingIsSent()
    {
        await File.WriteAllTextAsync(
            _factory.Roots.LivePath,
            CredentialFiles.Shape("refresh-a", accessTokenExpiresAt: _factory.Roots.Clock.GetUtcNow().AddHours(-1)).ToJsonString(),
            Token);
        await _factory.Roots.WriteStateFileAsync(Email, Token);

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account(Email), RefreshTokenFingerprint.FromRefreshToken("refresh-a"), Token);

        read.Value.Outcome.ShouldBe(PeerUsageOutcome.SessionWillRefresh);
        _factory.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ARateLimitIsRelayedWithItsWait()
    {
        RefreshTokenFingerprint live = await _factory.Roots.WriteLiveAsync(Email, "refresh-a", Token);
        _factory.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.RateLimited, TimeSpan.FromSeconds(90)));

        Result<PeerUsageRead, string> read = await Side().ReadUsageAsync(Account(Email), live, Token);

        read.Value.Outcome.ShouldBe(PeerUsageOutcome.RateLimited);
        read.Value.RetryAfter.ShouldBe(TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task TheRouteRefusesACallerWithoutTheMutationHeader()
    {
        _ = await _factory.Roots.WriteLiveAsync(Email, "refresh-a", Token);
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsJsonAsync(new Uri("/api/usage/read", UriKind.Relative), new { email = Email }, Token);

        response.StatusCode.ShouldNotBe(HttpStatusCode.OK);
        _factory.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public void TheFollowerCanReadUsageButCannotRefreshATokenAtAll()
    {
        _factory.Services.GetService<ITokenRefreshClient>().ShouldBeNull();
        _factory.Services.GetService<Func<ITokenRefreshClient>>().ShouldBeNull();
        _factory.Services.GetService<IUsageEndpointClient>().ShouldNotBeNull();
    }

    [Fact]
    public void TheFollowersOwnRegistrationResolvesTheRealUsageClient()
    {
        ServiceCollection services = new();
        App.Hosting.AppComposition.AddUsageClient(services, "test");
        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetService<IUsageEndpointClient>().ShouldBeOfType<AnthropicUsageEndpointClient>();
        provider.GetService<ITokenRefreshClient>().ShouldBeNull();
    }
}
