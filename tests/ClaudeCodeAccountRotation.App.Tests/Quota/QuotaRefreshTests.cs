using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

/// <summary>
/// The refresh pass over a real credential store on disk, with the two outbound
/// ports scripted. The facts here are the security-sensitive ones: exactly one
/// token POST per account per pass, the rotated pair written back or parked
/// where it can be recovered, the live pair never refreshed, and no token in a
/// log line or on a card.
/// </summary>
public sealed class QuotaRefreshTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static long Epoch(DateTimeOffset instant) => instant.ToUnixTimeMilliseconds();

    [Fact]
    public async Task ParkedPairUnauthorizedRefreshesOnceThenRetriesOnce()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.Unauthorized));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.Calls.ShouldBe(2);
        harness.Usage.AccessTokens[1].ShouldBe("access-a2");
        JsonObject oauth = await RefreshHarness.ParkedOAuthAsync(folder, Token);
        oauth["refreshToken"]!.GetValue<string>().ShouldBe("refresh-a2");
        oauth["expiresAt"]!.GetValue<long>().ShouldBe(Epoch(harness.Valid));
        oauth["refreshTokenExpiresAt"]!.GetValue<long>().ShouldBe(Epoch(harness.Clock.GetUtcNow().AddDays(28)));
        oauth["subscriptionType"]!.GetValue<string>().ShouldBe("max");
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        harness.Budget.GapRemaining(RefreshHarness.Email("a@example.com")).ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task AnUnauthorizedReadWhoseRefreshFailsWaitsOutTheGap()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.Unauthorized));
        harness.Tokens.AnswerAt = _ => ScriptedTokens.Failed(UsageReadFailureKind.Transport);

        await harness.Engine.RunAsync(RefreshRequest.All, Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.Calls.ShouldBe(1);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.BudgetRefused);
    }

    [Fact]
    public async Task AnExpiredParkedAccessTokenSkipsTheDoomedRead()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.Calls.ShouldBe(1);
        harness.Usage.AccessTokens.Single().ShouldBe("access-a2");
    }

    [Fact]
    public async Task AResponseWithoutRefreshExpiryKeepsTheOldValue()
    {
        using RefreshHarness harness = new();
        DateTimeOffset loginExpiry = harness.Clock.GetUtcNow().AddDays(10);
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token, loginExpiry);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, loginExpiresAt: null));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        JsonObject oauth = await RefreshHarness.ParkedOAuthAsync(folder, Token);
        oauth["refreshToken"]!.GetValue<string>().ShouldBe("refresh-a2");
        oauth["refreshTokenExpiresAt"]!.GetValue<long>().ShouldBe(Epoch(loginExpiry));
    }

    [Fact]
    public async Task LivePairIsNeverRefreshed()
    {
        using RefreshHarness harness = new();
        await harness.WriteLiveIdentityAsync("live@example.com", Token);
        await harness.WriteLivePairAsync("refresh-live", harness.Expired, Token);

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(0);
        harness.Usage.Calls.ShouldBe(0);
        harness.OutcomeFor("live@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.SessionWillRefresh);
    }

    /// <summary>
    /// A CLI logout leaves a live file with no tokens. The pass used to throw
    /// building its candidates and read nobody; the logged-out account now says
    /// why it was not read and every parked account is read as usual.
    /// </summary>
    [Fact]
    public async Task ALoggedOutLiveFileCostsOnlyTheLiveAccountItsTurn()
    {
        using RefreshHarness harness = new();
        await harness.WriteLiveIdentityAsync("live@example.com", Token);
        await harness.WriteLivePairAsync("refresh-live", harness.Valid, Token);
        string live = Path.Combine(harness.LiveDirectory, CredentialFiles.FileName);
        JsonObject raw = JsonNode.Parse(await File.ReadAllTextAsync(live, Token))!.AsObject();
        raw["claudeAiOauth"]!.AsObject().Remove("accessToken");
        raw["claudeAiOauth"]!.AsObject().Remove("refreshToken");
        await File.WriteAllTextAsync(live, raw.ToJsonString(), Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.OutcomeFor("live@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.NeedsLogin);
        harness.OutcomeFor("live@example.com")!.Message.ShouldBe(RefreshMessages.CliLoggedOut);
        harness.OutcomeFor("b@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        harness.Usage.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task AnUnauthorizedLiveReadDoesNotStartTheGapClock()
    {
        using RefreshHarness harness = new();
        await harness.WriteLiveIdentityAsync("live@example.com", Token);
        await harness.WriteLivePairAsync("refresh-live", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.Unauthorized));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.All, Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Usage.Calls.ShouldBe(2);
        harness.Tokens.Calls.ShouldBe(0);
        harness.OutcomeFor("live@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task AMissingPairUnderTheGateSendsNoTokenPost()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Logins.OnAsk = _ => File.Delete(Path.Combine(folder, CredentialFiles.FileName));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(0);
        harness.Usage.Calls.ShouldBe(0);
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.Skipped);
        outcome.Message.ShouldBe(RefreshMessages.PairChanged);
    }

    [Fact]
    public async Task APairThatChangedUnderTheGateIsNotRewritten()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Logins.OnAsk = _ => File.WriteAllText(
            Path.Combine(folder, CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-somebody-else", harness.Expired, harness.Clock.GetUtcNow().AddDays(28)).ToJsonString());

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(0);
        harness.OutcomeFor("a@example.com")!.Message.ShouldBe(RefreshMessages.PairChanged);
        (await RefreshHarness.ParkedOAuthAsync(folder, Token))["refreshToken"]!.GetValue<string>().ShouldBe("refresh-somebody-else");
    }

    [Fact]
    public async Task ALoginInFlightBlocksTheWriteBack()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Logins.Busy.Add(Path.GetFullPath(folder));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(0);
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.Skipped);
        outcome.Message.ShouldBe(RefreshMessages.LoginInProgress);
    }

    [Fact]
    public async Task AWriteBackExceptionRetriesThenStrands()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Store.ThrowOnWriteWith = FaultyPairStore.Locked;
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Store.WriteAttempts.ShouldBe(3);
        harness.Waits.Requested.Count.ShouldBe(3);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Stranded);
        harness.Recovery.HasRecoveryFor(folder).ShouldBeTrue();
        JsonObject envelope = await RecoveryEnvelopeAsync(harness, "a@example.com");
        CredentialPair rescued = CredentialPair.FromJson(envelope["pair"]!.AsObject()).Value;
        rescued.Fingerprint.ShouldBe(RefreshTokenFingerprint.FromRefreshToken("refresh-a2"));
        envelope["expectedFingerprint"]!.GetValue<string>()
            .ShouldBe(RefreshTokenFingerprint.FromRefreshToken("refresh-a").Sha256Hex);
        harness.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ATornCredentialFileDuringTheWriteBackRetriesThenStrands()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Store.ThrowOnWriteWith = new JsonException("'{' is an invalid start of a value");
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Store.WriteAttempts.ShouldBe(3);
        harness.Waits.Requested.Count.ShouldBe(3);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Stranded);
        harness.Recovery.HasRecoveryFor(folder).ShouldBeTrue();
        CredentialPair rescued = CredentialPair.FromJson((await RecoveryEnvelopeAsync(harness, "a@example.com"))["pair"]!.AsObject()).Value;
        rescued.Fingerprint.ShouldBe(RefreshTokenFingerprint.FromRefreshToken("refresh-a2"));
    }

    [Fact]
    public async Task AnUnexpectedWriteBackFailureStrandsAtOnce()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Store.ThrowOnWriteWith = new InvalidOperationException("the store faulted in a way the retry loop does not name");
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Store.WriteAttempts.ShouldBe(1);
        harness.Waits.Requested.ShouldBeEmpty();
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Stranded);
        harness.Recovery.HasRecoveryFor(folder).ShouldBeTrue();
        CredentialPair rescued = CredentialPair.FromJson((await RecoveryEnvelopeAsync(harness, "a@example.com"))["pair"]!.AsObject()).Value;
        rescued.Fingerprint.ShouldBe(RefreshTokenFingerprint.FromRefreshToken("refresh-a2"));
    }

    [Fact]
    public async Task AWriteBackRefusedByTheStoreStrandsWithoutARetry()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Store.RefuseWriteWith = "the parked pair is no longer the one being replaced";
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Store.WriteAttempts.ShouldBe(1);
        harness.Waits.Requested.ShouldBeEmpty();
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Stranded);
        harness.Recovery.HasRecoveryFor(folder).ShouldBeTrue();
    }

    [Fact]
    public async Task AStrandedFolderIsRestoredOnDemand()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Store.ThrowOnWriteWith = FaultyPairStore.Locked;
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Stranded);

        harness.Store.ThrowOnWriteWith = null;
        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Recovery.HasRecoveryFor(folder).ShouldBeFalse();
        (await RefreshHarness.ParkedOAuthAsync(folder, Token))["refreshToken"]!.GetValue<string>().ShouldBe("refresh-a2");
        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.AccessTokens.Single().ShouldBe("access-a2");
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task AStaleRecoveryFileIsMovedAside()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Store.ThrowOnWriteWith = FaultyPairStore.Locked;
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Store.ThrowOnWriteWith = null;
        await harness.ParkAsync("a@example.com", "refresh-a3", harness.Valid, Token);
        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Recovery.HasRecoveryFor(folder).ShouldBeFalse();
        Directory.GetFiles(Path.Combine(harness.AppData, "recovery", "stale")).Length.ShouldBe(1);
        (await RefreshHarness.ParkedOAuthAsync(folder, Token))["refreshToken"]!.GetValue<string>().ShouldBe("refresh-a3");
        harness.State.RecoveryWarnings().ShouldContain(warning => warning.Contains("a@example.com", StringComparison.Ordinal));
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task ARecoveryWriteFailureReportsLost()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        await File.WriteAllTextAsync(Path.Combine(harness.AppData, "recovery"), "not a directory", Token);
        harness.Store.ThrowOnWriteWith = FaultyPairStore.Locked;
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.Lost);
        outcome.Message.ShouldBe(RefreshMessages.Lost);
        string lost = harness.RefreshLog.Lines.Single(line => line.Contains("is lost", StringComparison.Ordinal));
        lost.ShouldContain(RefreshTokenFingerprint.FromRefreshToken("refresh-a").Sha256Hex[..12]);
        lost.ShouldContain(RefreshTokenFingerprint.FromRefreshToken("refresh-a2").Sha256Hex[..12]);
        lost.ShouldNotContain("refresh-", Case.Sensitive);
    }

    [Fact]
    public async Task AUsageRateLimitEndsThePassAndLocksEveryLaterRead()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Valid, Token);
        await harness.ParkAsync("c@example.com", "refresh-c", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.RateLimited, TimeSpan.FromSeconds(30)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Usage.Calls.ShouldBe(1);
        DateTimeOffset until = harness.Clock.GetUtcNow().AddSeconds(30);
        harness.State.UsageLockedUntil.ShouldBe(until);
        foreach (string email in new[] { "a@example.com", "b@example.com", "c@example.com" })
        {
            RefreshOutcome outcome = harness.OutcomeFor(email)!;
            outcome.Kind.ShouldBe(RefreshOutcomeKind.RateLimited, email);
            outcome.RetryAt.ShouldBe(until);
            outcome.Message.ShouldBe("rate limited, retry in 30 s");
        }
    }

    [Fact]
    public async Task ATokenRateLimitEndsThePass()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Expired, Token);
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.RateLimited, TimeSpan.FromSeconds(30)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.Calls.ShouldBe(0);
        harness.State.TokenLockedUntil.ShouldBe(harness.Clock.GetUtcNow().AddSeconds(30));
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.RateLimited);
        harness.OutcomeFor("b@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.RateLimited);
    }

    [Fact]
    public async Task AMissingRetryAfterLocksForFiveMinutes()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.RateLimited, retryAfter: null));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.State.UsageLockedUntil.ShouldBe(harness.Clock.GetUtcNow().AddSeconds(300));
        harness.OutcomeFor("a@example.com")!.Message.ShouldBe("rate limited, retry in 300 s");
    }

    [Fact]
    public async Task ThreePassesWithARateLimitAtNineReadEveryAccount()
    {
        using RefreshHarness harness = new();
        string[] accounts = [.. Enumerable.Range(0, 10).Select(index => "a" + index + "@example.com")];
        foreach (string account in accounts)
        {
            await harness.ParkAsync(account, "refresh-" + account, harness.Valid, Token);
        }

        int readsThisPass = 0;
        harness.Usage.AnswerAt = _ => ++readsThisPass == 9
            ? ScriptedUsage.Failed(UsageReadFailureKind.RateLimited, retryAfter: null)
            : ScriptedUsage.Ok();

        for (int pass = 0; pass < 3; pass++)
        {
            readsThisPass = 0;
            await harness.Engine.RunAsync(RefreshRequest.All, Token);
            harness.Clock.Advance(TimeSpan.FromSeconds(301));
        }

        harness.Usage.Calls.ShouldBe(27);
        foreach (string account in accounts)
        {
            harness.State.LatestFor(RefreshHarness.Email(account)).ShouldNotBeNull(account);
        }
    }

    [Fact]
    public async Task TheBudgetRefusesASecondReadInsideTheGap()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        string blocked = await harness.ParkAsync("b@example.com", "refresh-b", harness.Expired, Token);
        harness.Logins.Busy.Add(Path.GetFullPath(blocked));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.All, Token);
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Usage.Calls.ShouldBe(1);
        RefreshOutcome refused = harness.OutcomeFor("a@example.com")!;
        refused.Kind.ShouldBe(RefreshOutcomeKind.BudgetRefused);
        refused.Message.ShouldBe("read 0 s ago");
        refused.RetryAt.ShouldBe(harness.Clock.GetUtcNow().AddSeconds(60));
        harness.Budget.GapRemaining(RefreshHarness.Email("b@example.com")).ShouldBeNull();
    }

    [Fact]
    public async Task ADeadLoginCostsTheTokenHostOneRequestAMinute()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Tokens.AnswerAt = _ => ScriptedTokens.Failed(UsageReadFailureKind.Transport);

        await harness.Engine.RunAsync(RefreshRequest.All, Token);
        harness.Clock.Advance(TimeSpan.FromSeconds(30));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.BudgetRefused);

        harness.Clock.Advance(TimeSpan.FromSeconds(30));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(2);
        harness.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ThePassPacesOneSecondBetweenReads()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Valid, Token);
        await harness.ParkAsync("c@example.com", "refresh-c", harness.Valid, Token);
        harness.Usage.AnswerAt = _ => ScriptedUsage.Ok();

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Usage.Calls.ShouldBe(3);
        harness.Waits.Requested.ShouldBe([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)]);
    }

    [Fact]
    public async Task AStoppingTokenEndsThePassBetweenAccounts()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Valid, Token);
        using CancellationTokenSource stopping = new();
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        harness.Usage.BeforeAnswer = stopping.Cancel;

        await harness.Engine.RunAsync(RefreshRequest.All, stopping.Token);

        harness.Usage.Calls.ShouldBe(1);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        harness.OutcomeFor("b@example.com").ShouldBeNull();
    }

    [Fact]
    public async Task APassEndedDuringThePacingWaitGivesTheUnsentReadsReservationBack()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Valid, Token);
        using CancellationTokenSource stopping = new();
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        harness.Waits.DuringWait = stopping.Cancel;

        await harness.Engine.RunAsync(RefreshRequest.All, stopping.Token);

        harness.Usage.Calls.ShouldBe(1);
        harness.Waits.Requested.Count.ShouldBe(1);
        harness.Budget.GapRemaining(RefreshHarness.Email("a@example.com")).ShouldNotBeNull();
        harness.Budget.TryReserve(RefreshHarness.Email("b@example.com")).ShouldBeTrue();
    }

    [Fact]
    public async Task TheLiveAccountIsSkippedWhenItsIdentityIsBusy()
    {
        using RefreshHarness harness = new();
        await harness.WriteLiveIdentityAsync("live@example.com", Token);
        await harness.WriteLivePairAsync("refresh-live", harness.Valid, Token);
        using IDisposable held = await harness.Gate.AcquireAsync(TimeSpan.Zero, Token);

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Usage.Calls.ShouldBe(0);
        RefreshOutcome outcome = harness.OutcomeFor("live@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.Skipped);
        outcome.Message.ShouldBe(RefreshMessages.LiveIdentityBusy);
        harness.RefreshLog.Lines.ShouldContain(line => line.Contains("live@example.com was not read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePassWaitsForAGateHeldBrieflyAndReadsTheLiveAccount()
    {
        using RefreshHarness harness = new();
        await harness.WriteLiveIdentityAsync("live@example.com", Token);
        await harness.WriteLivePairAsync("refresh-live", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        IDisposable held = await harness.Gate.AcquireAsync(TimeSpan.Zero, Token);

        Task pass = harness.Engine.RunAsync(RefreshRequest.All, Token);
        held.Dispose();
        await pass;

        harness.Usage.Calls.ShouldBe(1);
        harness.OutcomeFor("live@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task APausedPairNearLoginExpiryCostsNoTokenRequest()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync(
            "a@example.com",
            "refresh-a",
            harness.Expired,
            Token,
            harness.Clock.GetUtcNow().AddDays(2));
        await harness.PauseAsync("a@example.com", Token);

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(0);
        harness.Usage.Calls.ShouldBe(0);
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.Skipped);
        outcome.Message.ShouldBe(RefreshMessages.Paused);
    }

    [Fact]
    public async Task ASingleAccountRefreshOfAPausedAccountSendsNothing()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync(
            "a@example.com",
            "refresh-a",
            harness.Expired,
            Token,
            harness.Clock.GetUtcNow().AddDays(5));
        await harness.PauseAsync("a@example.com", Token);

        await harness.Engine.RunAsync(RefreshRequest.One(RefreshHarness.Email("a@example.com")), Token);

        harness.Tokens.Calls.ShouldBe(0);
        harness.Usage.Calls.ShouldBe(0);
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.Skipped);
        outcome.Message.ShouldBe(RefreshMessages.Paused);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARestoreWaitsForTheGateAndALoginInFlight(bool loginInFlight)
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Store.ThrowOnWriteWith = FaultyPairStore.Locked;
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Stranded);
        harness.Store.ThrowOnWriteWith = null;
        harness.Clock.Advance(TimeSpan.FromMinutes(2));

        IDisposable? heldGate = null;
        if (loginInFlight)
        {
            harness.Logins.Busy.Add(Path.GetFullPath(folder));
        }
        else
        {
            heldGate = await harness.Gate.AcquireAsync(TimeSpan.Zero, Token);
        }

        try
        {
            await harness.Engine.RunAsync(RefreshRequest.All, Token);
        }
        finally
        {
            heldGate?.Dispose();
        }

        harness.Recovery.HasRecoveryFor(folder).ShouldBeTrue();
        (await RefreshHarness.ParkedOAuthAsync(folder, Token))["refreshToken"]!.GetValue<string>().ShouldBe("refresh-a");
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.Skipped);
        outcome.Message.ShouldBe(loginInFlight ? RefreshMessages.LoginInProgress : RefreshMessages.MutationInProgress);
        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ASecondUnauthorizedAfterARotationStopsWithoutAnotherRefresh()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.Unauthorized));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.Unauthorized));
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.Calls.ShouldBe(2);
        harness.Usage.AccessTokens[1].ShouldBe("access-a2");
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.ReadFailed);
        outcome.Message.ShouldBe(RefreshMessages.ReadFailedUnauthorized);
    }

    [Fact]
    public async Task ATokenHostFailureReportsTokenRefreshFailed()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.Transport));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.Calls.ShouldBe(0);
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.TokenRefreshFailed);
        outcome.Message.ShouldBe(RefreshMessages.TokenRefreshFailed);
        harness.Recovery.HasRecoveryFor(folder).ShouldBeFalse();
        (await RefreshHarness.ParkedOAuthAsync(folder, Token))["refreshToken"]!.GetValue<string>().ShouldBe("refresh-a");
    }

    [Fact]
    public async Task ARejectedRefreshTokenMarksTheLoginDeadAndIsNotSentAgain()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.LoginRejected));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.Usage.Calls.ShouldBe(0);
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.LoginDead);
        outcome.Message.ShouldBe(RefreshMessages.LoginDead);
        CredentialPair parked = (await harness.Store.ReadParkedAsync(folder, Token))!;
        harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), parked.Fingerprint, harness.Clock.GetUtcNow()).ShouldBeTrue();
        harness.RefreshLog.Lines.ShouldContain(line => line.Contains("a@example.com", StringComparison.Ordinal) && line.Contains("is dead", StringComparison.Ordinal));
        harness.RefreshLog.Lines.ShouldAllBe(line => !line.Contains("refresh-a", StringComparison.Ordinal));

        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.LoginDead);
    }

    [Fact]
    public async Task ThreeUnexplainedBadRequestsInARowMarkTheLoginDead()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        CredentialPair parked = (await harness.Store.ReadParkedAsync(folder, Token))!;
        for (int pass = 1; pass <= QuotaRefresh.BadRequestsBeforeDead; pass++)
        {
            harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.RefreshBadRequest));
            await harness.Engine.RunAsync(RefreshRequest.All, Token);
            harness.Clock.Advance(TimeSpan.FromMinutes(5));

            bool last = pass == QuotaRefresh.BadRequestsBeforeDead;
            harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(last ? RefreshOutcomeKind.LoginDead : RefreshOutcomeKind.TokenRefreshFailed);
            harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), parked.Fingerprint, harness.Clock.GetUtcNow()).ShouldBe(last);
            harness.State.IsLoginRejected(RefreshHarness.Email("a@example.com"), parked.Fingerprint).ShouldBeFalse();
            harness.RefreshLog.Lines.ShouldContain(line => line.Contains("(" + pass + " of 3 in a row", StringComparison.Ordinal));
        }

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(QuotaRefresh.BadRequestsBeforeDead);
    }

    [Fact]
    public async Task AMarkFromUnexplainedBadRequestsLapsesAfterSixHours()
    {
        using RefreshHarness harness = new();
        string folder = await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        CredentialPair parked = (await harness.Store.ReadParkedAsync(folder, Token))!;
        for (int pass = 0; pass < QuotaRefresh.BadRequestsBeforeDead; pass++)
        {
            harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.RefreshBadRequest));
            await harness.Engine.RunAsync(RefreshRequest.All, Token);
            harness.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        harness.Clock.Advance(QuotaRefresh.BadRequestMarkLifetime - TimeSpan.FromMinutes(10));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);
        harness.Tokens.Calls.ShouldBe(3);

        harness.Clock.Advance(TimeSpan.FromMinutes(10));
        harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), parked.Fingerprint, harness.Clock.GetUtcNow()).ShouldBeFalse();
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.RefreshBadRequest));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(4);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.LoginDead);
        harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), parked.Fingerprint, harness.Clock.GetUtcNow()).ShouldBeTrue();
    }

    [Fact]
    public async Task APassInWhichEveryRefreshGetsAnUnexplainedBadRequestEndsInLapsingMarksOnly()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Expired, Token);
        harness.Tokens.AnswerAt = static _ => ScriptedTokens.Failed(UsageReadFailureKind.RefreshBadRequest);
        for (int pass = 0; pass < QuotaRefresh.BadRequestsBeforeDead + 1; pass++)
        {
            await harness.Engine.RunAsync(RefreshRequest.All, Token);
            harness.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        harness.Tokens.Calls.ShouldBe(2 * QuotaRefresh.BadRequestsBeforeDead);
        foreach ((string email, string token) in new[] { ("a@example.com", "refresh-a"), ("b@example.com", "refresh-b") })
        {
            RefreshTokenFingerprint pair = CredentialFiles.Pair(token).Fingerprint;
            harness.OutcomeFor(email)!.Kind.ShouldBe(RefreshOutcomeKind.LoginDead);
            harness.OutcomeFor(email)!.Message.ShouldBe(RefreshMessages.LoginPresumedDead);
            harness.State.IsLoginDead(RefreshHarness.Email(email), pair, harness.Clock.GetUtcNow()).ShouldBeTrue();
            harness.State.IsLoginDead(RefreshHarness.Email(email), pair, harness.Clock.GetUtcNow() + QuotaRefresh.BadRequestMarkLifetime).ShouldBeFalse();
            harness.State.IsLoginRejected(RefreshHarness.Email(email), pair).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task AnUnexplainedBadRequestBesideASuccessfulRefreshIsCounted()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Expired, Token);
        harness.Tokens.AnswerAt = _ => harness.Tokens.RefreshTokens[^1] == "refresh-a"
            ? ScriptedTokens.Failed(UsageReadFailureKind.RefreshBadRequest)
            : ScriptedTokens.Rotated("b2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.RefreshLog.Lines.ShouldContain(line => line.Contains("a@example.com", StringComparison.Ordinal) && line.Contains("(1 of 3 in a row", StringComparison.Ordinal));
        harness.State.RecordRefreshBadRequest(RefreshHarness.Email("a@example.com"), CredentialFiles.Pair("refresh-a").Fingerprint).ShouldBe(2);
    }

    [Fact]
    public async Task TwoBadRequestsThenASuccessDoNotMarkTheLoginDead()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.RefreshBadRequest));
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.RefreshBadRequest));
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        for (int pass = 0; pass < 3; pass++)
        {
            await harness.Engine.RunAsync(RefreshRequest.All, Token);
            harness.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        harness.Tokens.Calls.ShouldBe(3);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        RefreshTokenFingerprint original = CredentialFiles.Pair("refresh-a").Fingerprint;
        harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), original, harness.Clock.GetUtcNow()).ShouldBeFalse();
        harness.State.RecordRefreshBadRequest(RefreshHarness.Email("a@example.com"), original).ShouldBe(1);
    }

    private static async Task<(RefreshHarness Harness, RefreshTokenFingerprint Marked)> PausedAsync()
    {
        RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        RefreshTokenFingerprint marked = CredentialFiles.Pair("refresh-a").Fingerprint;
        for (int run = 0; run < QuotaRefresh.BadRequestsBeforeDead; run++)
        {
            harness.State.RecordRefreshBadRequest(RefreshHarness.Email("a@example.com"), marked);
        }

        harness.State.RecordLoginDead(RefreshHarness.Email("a@example.com"), marked, harness.Clock.GetUtcNow() + QuotaRefresh.BadRequestMarkLifetime);
        return (harness, marked);
    }

    [Fact]
    public async Task ASwitchRetryOfAPausedLoginThatRotatesClearsTheMark()
    {
        (RefreshHarness harness, RefreshTokenFingerprint marked) = await PausedAsync();
        using RefreshHarness owned = harness;
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));

        Result<Unit, SwitchRefusal> retried = await harness.Engine.RetryPausedLoginAsync(RefreshHarness.Email("a@example.com"), Token);

        retried.IsSuccess.ShouldBeTrue();
        harness.Tokens.Calls.ShouldBe(1);
        harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), marked, harness.Clock.GetUtcNow()).ShouldBeFalse();
        (await RefreshHarness.ParkedOAuthAsync(harness.FolderFor("a@example.com"), Token))["refreshToken"]!.GetValue<string>().ShouldBe("refresh-a2");
        harness.OutcomeFor("a@example.com").ShouldBeNull();
        harness.State.InProgress.ShouldBeFalse();
    }

    [Theory]
    [InlineData(UsageReadFailureKind.LoginRejected, true)]
    [InlineData(UsageReadFailureKind.RefreshBadRequest, false)]
    public async Task ASwitchRetryTheEndpointRefusesAgainRefusesTheSwitch(UsageReadFailureKind kind, bool permanent)
    {
        (RefreshHarness harness, RefreshTokenFingerprint marked) = await PausedAsync();
        using RefreshHarness owned = harness;
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(kind));
        harness.Clock.Advance(TimeSpan.FromHours(1));

        Result<Unit, SwitchRefusal> retried = await harness.Engine.RetryPausedLoginAsync(RefreshHarness.Email("a@example.com"), Token);

        retried.Error.ShouldBe(SwitchRefusal.TargetLoginExpired);
        harness.Tokens.Calls.ShouldBe(1);
        harness.State.IsLoginRejected(RefreshHarness.Email("a@example.com"), marked).ShouldBe(permanent);
        harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), marked, harness.Clock.GetUtcNow() + QuotaRefresh.BadRequestMarkLifetime - TimeSpan.FromMinutes(1)).ShouldBeTrue();
    }

    [Fact]
    public async Task ASwitchRetryOfAPermanentlyRejectedLoginSendsNothing()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.State.RecordLoginDead(RefreshHarness.Email("a@example.com"), CredentialFiles.Pair("refresh-a").Fingerprint);

        Result<Unit, SwitchRefusal> retried = await harness.Engine.RetryPausedLoginAsync(RefreshHarness.Email("a@example.com"), Token);

        retried.IsSuccess.ShouldBeTrue();
        harness.Tokens.Calls.ShouldBe(0);
    }

    [Theory]
    [InlineData("stranded")]
    [InlineData("roster-paused")]
    [InlineData("live")]
    public async Task ASwitchRetrySendsNothingForAFolderAPassWouldNotRefresh(string why)
    {
        (RefreshHarness harness, RefreshTokenFingerprint marked) = await PausedAsync();
        using RefreshHarness owned = harness;
        switch (why)
        {
            case "stranded":
                (await harness.Recovery.WriteAsync(harness.FolderFor("a@example.com"), marked, CredentialFiles.Pair("refresh-a2"), Token)).ShouldBeTrue();
                break;
            case "roster-paused":
                await harness.PauseAsync("a@example.com", Token);
                break;
            default:
                await harness.WriteLiveIdentityAsync("a@example.com", Token);
                break;
        }

        Result<Unit, SwitchRefusal> retried = await harness.Engine.RetryPausedLoginAsync(RefreshHarness.Email("a@example.com"), Token);

        retried.IsSuccess.ShouldBeTrue();
        harness.Tokens.Calls.ShouldBe(0);
        harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), marked, harness.Clock.GetUtcNow()).ShouldBeTrue();
    }

    [Fact]
    public async Task ASwitchRetryTheBudgetRefusesSendsNothingAndRefusesTheSwitch()
    {
        (RefreshHarness harness, RefreshTokenFingerprint marked) = await PausedAsync();
        using RefreshHarness owned = harness;
        harness.Budget.TryReserve(RefreshHarness.Email("a@example.com")).ShouldBeTrue();

        Result<Unit, SwitchRefusal> retried = await harness.Engine.RetryPausedLoginAsync(RefreshHarness.Email("a@example.com"), Token);

        retried.Error.ShouldBe(SwitchRefusal.LoginRetryNotSent);
        SwitchRefusalView.Of(retried.Error).Message.ShouldContain("request budget");
        harness.Tokens.Calls.ShouldBe(0);
        harness.State.IsLoginDead(RefreshHarness.Email("a@example.com"), marked, harness.Clock.GetUtcNow()).ShouldBeTrue();
        harness.State.InProgress.ShouldBeFalse();
    }

    [Fact]
    public async Task ANewLoginEndsTheDeadMark()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Failed(UsageReadFailureKind.LoginRejected));
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        await harness.ParkAsync("a@example.com", "refresh-b", harness.Expired, Token);
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("b2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());
        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(2);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
    }

    [Fact]
    public async Task AnUnparsableBodyReportsReadFailed()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok("""{"quota":{"five_hour":43}}"""));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Usage.Calls.ShouldBe(1);
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.ReadFailed);
        outcome.Message.ShouldBe(RefreshMessages.ReadFailedMalformed);
        harness.State.LatestFor(RefreshHarness.Email("a@example.com")).ShouldBeNull();
    }

    [Fact]
    public async Task ATransportFailureReportsReadFailed()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        harness.Usage.Answers.Enqueue(ScriptedUsage.Failed(UsageReadFailureKind.Transport));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Usage.Calls.ShouldBe(1);
        harness.Tokens.Calls.ShouldBe(0);
        RefreshOutcome outcome = harness.OutcomeFor("a@example.com")!;
        outcome.Kind.ShouldBe(RefreshOutcomeKind.ReadFailed);
        outcome.Message.ShouldBe(RefreshMessages.ReadFailedTransport);
    }

    [Fact]
    public async Task ASingleAccountRefreshLeavesTheLastPassSummaryAlone()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Valid, Token);
        harness.Usage.AnswerAt = _ => ScriptedUsage.Ok();
        await harness.Engine.RunAsync(RefreshRequest.All, Token);
        IReadOnlyDictionary<RefreshOutcomeKind, int> afterThePass = harness.State.LastPassSummary!;
        afterThePass[RefreshOutcomeKind.Read].ShouldBe(2);

        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        await harness.Engine.RunAsync(RefreshRequest.One(RefreshHarness.Email("a@example.com")), Token);

        harness.Usage.Calls.ShouldBe(3);
        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        harness.State.LastPassSummary.ShouldBeSameAs(afterThePass);
    }

    [Fact]
    public async Task ABudgetRefusalAfterACachedReadSaysHowLongAgoItWasRead()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Valid, Token);
        AccountEmail account = RefreshHarness.Email("a@example.com");
        harness.State.RecordSnapshot(new UsageSnapshot(
            account,
            harness.Clock.GetUtcNow().AddSeconds(-30),
            QuotaSource.Cached,
            [],
            ExtraUsage: null));
        harness.Budget.TryReserve(account).ShouldBeTrue();
        harness.Clock.Advance(TimeSpan.FromSeconds(2));

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Usage.Calls.ShouldBe(0);
        RefreshOutcome refused = harness.OutcomeFor("a@example.com")!;
        refused.Kind.ShouldBe(RefreshOutcomeKind.BudgetRefused);
        refused.Message.ShouldBe("read 32 s ago");
    }

    [Fact]
    public async Task NoLogLineOrOutcomeCarriesAToken()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        await harness.ParkAsync("b@example.com", "refresh-b", harness.Expired, Token);
        harness.Logins.OnAsk = folder =>
            harness.Store.ThrowOnWriteWith = folder.Contains("b@example.com", StringComparison.Ordinal) ? FaultyPairStore.Locked : null;
        harness.Tokens.AnswerAt = call => ScriptedTokens.Rotated("rotated" + call, harness.Valid, harness.Clock.GetUtcNow().AddDays(28));
        harness.Usage.AnswerAt = _ => ScriptedUsage.Ok();

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.OutcomeFor("a@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Read);
        harness.OutcomeFor("b@example.com")!.Kind.ShouldBe(RefreshOutcomeKind.Stranded);
        List<string> everythingWritten =
        [
            .. harness.RefreshLog.Lines,
            .. harness.RecoveryLog.Lines,
            .. harness.State.RecoveryWarnings(),
            harness.OutcomeFor("a@example.com")!.Message,
            harness.OutcomeFor("b@example.com")!.Message,
        ];
        everythingWritten.ShouldNotBeEmpty();
        everythingWritten.ShouldAllBe(line => !line.Contains("refresh-", StringComparison.Ordinal));
        everythingWritten.ShouldAllBe(line => !line.Contains("access-", StringComparison.Ordinal));
    }

    private static async Task<JsonObject> RecoveryEnvelopeAsync(RefreshHarness harness, string email)
    {
        string path = Path.Combine(harness.AppData, "recovery", email + ".credentials.json");
        return JsonNode.Parse(await File.ReadAllTextAsync(path, Token))!.AsObject();
    }
}
