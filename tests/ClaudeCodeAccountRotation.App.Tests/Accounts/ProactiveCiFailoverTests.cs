using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.DependencyInjection;
using static ClaudeCodeAccountRotation.App.Tests.Accounts.CiFailoverArrangement;
using static ClaudeCodeAccountRotation.App.Tests.Quota.WeeklyUsage;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

public sealed class ProactiveCiFailoverTests
{
    private static readonly AccountEmail _current = AccountEmail.Parse("current@example.com").Value;
    private static readonly AccountEmail _spare = AccountEmail.Parse("spare@example.com").Value;
    private static readonly AccountEmail _live = AccountEmail.Parse("live@example.com").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SplitSessionThresholdPrefersDisjointSpareDespiteEarlierLiveReset()
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: true, sparePercent: 93, livePercent: 10);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        UsageSnapshot source = new(
            _current, now, QuotaSource.OnDemandRefresh,
            [
                Weekly(93, now.AddDays(2)),
                new UsageLimit("five_hour", LimitKind.Session, null, 88, null, now.AddHours(2), null, IsActive: true),
            ],
            ExtraUsage: null);
        SmartRotateResult? result = await factory.Services.GetRequiredService<CiFailoverRunner>()
            .EvaluateAccountAsync(_current, source, Token);

        result.ShouldNotBeNull().TargetAccount.ShouldBe(_spare.Value);
        result.RotatedCount.ShouldBe(1);
        IReadOnlyList<AppEvent> events = factory.Services.GetRequiredService<AppEventBus>().Recent();
        events.ShouldContain(evt => evt.Type == AppEventTypes.CiThresholdHit
            && evt.Payload["window"]!.GetValue<string>() == "5-hour"
            && evt.Payload["threshold"]!.GetValue<int>() == 88);
        events.ShouldNotContain(evt => evt.Type == AppEventTypes.OverlapFallbackUsed);
    }

    [Fact]
    public async Task RecommendationsReserveActiveCiRoleAccountsFromLocalPicks()
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: false, sparePercent: 30, livePercent: 10);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        factory.Services.GetRequiredService<QuotaState>().RecordSnapshot(WeeklySnapshot(_current, now, 20, now.AddHours(1)));
        using HttpClient client = factory.CreateClient();

        JsonNode recommendations = JsonNode.Parse(await client.GetStringAsync(new Uri("/api/recommendations", UriKind.Relative), Token))!;
        recommendations["nextLocalPick"]!.GetValue<string>().ShouldBe(_spare.Value);
    }

    [Fact]
    public async Task WeeklyThresholdExcludesNearLimitSpareFromRecommendationsAndUsesOptedInOverlap()
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: true, sparePercent: 94, livePercent: 40);
        using HttpClient client = factory.CreateClient();
        JsonNode recommendations = JsonNode.Parse(await client.GetStringAsync(new Uri("/api/recommendations", UriKind.Relative), Token))!;
        recommendations["nextCiPick"].ShouldBeNull();
        recommendations["nextLocalPick"].ShouldBeNull();
        JsonNode dashboard = JsonNode.Parse(await client.GetStringAsync(new Uri("/api/dashboard", UriKind.Relative), Token))!;
        dashboard["ciRecommendations"]!["avoidLiveHolders"]!["tokenOnlyAccount"].ShouldBeNull();
        JsonNode spareCard = dashboard["accounts"]!.AsArray().Single(card => card!["email"]!.GetValue<string>() == _spare.Value)!;
        spareCard["standing"]!.GetValue<string>().ShouldBe("usable");

        SmartRotateResult result = await EvaluateWeeklyAsync(factory);
        result.TargetAccount.ShouldBe(_live.Value);
        result.RotatedCount.ShouldBe(1);
        factory.Services.GetRequiredService<AppEventBus>().Recent().ShouldContain(evt =>
            evt.Type == AppEventTypes.OverlapFallbackUsed && evt.Payload["targetAccount"]!.GetValue<string>() == _live.Value);
    }

    [Theory]
    [InlineData(false, 20)]
    [InlineData(true, 96)]
    public async Task NoDisjointSpareFailsClosedWithoutOverlapOrAtEmergencyCeiling(bool allowOverlap, int livePercent)
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap, sparePercent: 98, livePercent);

        SmartRotateResult result = await EvaluateWeeklyAsync(factory);
        result.Refusal.ShouldBe("NoEligibleCiAccount");
        factory.Secrets.Sets.ShouldBeEmpty();
        IReadOnlyList<AppEvent> events = factory.Services.GetRequiredService<AppEventBus>().Recent();
        events.ShouldContain(evt => evt.Type == AppEventTypes.FleetExhausted);
        events.ShouldContain(evt => evt.Type == AppEventTypes.CiRotationFailed
            && evt.Payload["refusal"]!.GetValue<string>() == "NoEligibleCiAccount");
        events.ShouldNotContain(evt => evt.Type == AppEventTypes.OverlapFallbackUsed);
    }

    [Fact]
    public async Task OverlapNeverBouncesBetweenTwoBreachedSessionWindows()
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: true, sparePercent: 98, livePercent: 90);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        UsageSnapshot Session(AccountEmail account, double used) => new(
            account, now, QuotaSource.OnDemandRefresh,
            [new UsageLimit("five_hour", LimitKind.Session, null, used, null, now.AddHours(2), null, IsActive: true)], null);
        QuotaState state = factory.Services.GetRequiredService<QuotaState>();
        UsageSnapshot current = Session(_current, 89);
        UsageSnapshot live = Session(_live, 90);
        state.RecordSnapshot(current);
        state.RecordSnapshot(live);
        CiFailoverRunner runner = factory.Services.GetRequiredService<CiFailoverRunner>();

        SmartRotateResult? first = await runner.EvaluateAccountAsync(_current, current, Token);
        SmartRotateResult? second = await runner.EvaluateAccountAsync(_live, live, Token);
        first.ShouldNotBeNull().Refusal.ShouldBe("NoEligibleCiAccount");
        second.ShouldBeNull();
        factory.Secrets.Sets.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverlapCooldownFollowsOnlyTheMovedRoleAcrossHolderChanges(bool hasAnotherRole)
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: true, sparePercent: 98, livePercent: 40);
        (await EvaluateWeeklyAsync(factory)).TargetAccount.ShouldBe(_live.Value);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        if (hasAnotherRole)
        {
            CiRole other = new("TRIAGE", CiSecretScope.Organization, "octo");
            await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
                roster => roster.With(roster.Find(_live)!.ClaimingToken(other, DateOnly.FromDateTime(now.UtcDateTime), now)), Token);
        }

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(WeeklySnapshot(_current, now, 35, now.AddDays(2)));
        UsageSnapshot next = WeeklySnapshot(_live, now, 96, now.AddDays(1));
        quota.RecordSnapshot(next);
        CiFailoverRunner runner = factory.Services.GetRequiredService<CiFailoverRunner>();
        factory.Clock.Advance(CiFailoverRunner.AutoRetryBackoff + TimeSpan.FromSeconds(1));
        SmartRotateResult during = (await runner.EvaluateAccountAsync(_live, next, Token)).ShouldNotBeNull();
        during.SkippedRoles.ShouldBe(["REVIEWS"]);
        during.RotatedRoles.ShouldBe(hasAnotherRole ? ["TRIAGE"] : Array.Empty<string>());
        factory.Secrets.Sets.Count.ShouldBe(hasAnotherRole ? 2 : 1);
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        SmartRotateResult after = (await runner.EvaluateAccountAsync(_live, next, Token)).ShouldNotBeNull();
        after.TargetAccount.ShouldBe(_current.Value);
        after.RotatedRoles.ShouldBe(["REVIEWS"]);
        factory.Secrets.Sets.Count.ShouldBe(hasAnotherRole ? 3 : 2);
    }

    [Fact]
    public async Task ExhaustedWindowRetriesWithoutRepeatingEscalationsUntilTheRefusalChanges()
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: false, sparePercent: 98, livePercent: 90);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        UsageSnapshot source = WeeklySnapshot(_current, now, 99, now.AddDays(2));
        CiFailoverRunner runner = factory.Services.GetRequiredService<CiFailoverRunner>();
        AppEventBus bus = factory.Services.GetRequiredService<AppEventBus>();
        async Task<SmartRotateResult> RetryAsync()
        {
            factory.Clock.Advance(CiFailoverRunner.AutoRetryBackoff + TimeSpan.FromSeconds(1));
            return (await runner.EvaluateAccountAsync(_current, source, Token)).ShouldNotBeNull();
        }

        (await RetryAsync()).Refusal.ShouldBe("NoEligibleCiAccount");
        (await RetryAsync()).Refusal.ShouldBe("NoEligibleCiAccount");
        bus.Recent().Count(evt => evt.Type == AppEventTypes.FleetExhausted).ShouldBe(1);
        bus.Recent().Count(evt => evt.Type == AppEventTypes.CiRotationFailed).ShouldBe(1);

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(WeeklySnapshot(_spare, now, 20, now.AddDays(2)));
        factory.Secrets.SetError = "write failed";
        (await RetryAsync()).Failed.ShouldBe(1);
        (await RetryAsync()).Failed.ShouldBe(1);
        bus.Recent().Count(evt => evt.Type == AppEventTypes.CiRotationFailed).ShouldBe(2);
        quota.RecordSnapshot(WeeklySnapshot(_spare, now, 98, now.AddDays(2)));
        (await RetryAsync()).Refusal.ShouldBe("NoEligibleCiAccount");
        bus.Recent().Count(evt => evt.Type == AppEventTypes.FleetExhausted).ShouldBe(2);
        bus.Recent().Count(evt => evt.Type == AppEventTypes.CiRotationFailed).ShouldBe(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatuslineUpdatesRequireASeparateFailoverOptIn(bool enabled)
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: false, sparePercent: 20, livePercent: 30);
        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        runtime.CiAutomation.StatuslineFailoverEnabled.ShouldBeFalse();
        if (enabled)
        {
            (await runtime.UpdateCiAutomationAsync(runtime.CiAutomation with { StatuslineFailoverEnabled = true }, Token)).IsSuccess.ShouldBeTrue();
        }

        AppEventBus bus = factory.Services.GetRequiredService<AppEventBus>();
        TaskCompletionSource handled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.RegisterHandler((evt, _) =>
        {
            if (evt.Type == AppEventTypes.QuotaUpdated && evt.Payload["source"]?.GetValue<string>() == "statusline")
            {
                handled.TrySetResult();
            }

            return Task.CompletedTask;
        });
        DateTimeOffset now = factory.Clock.GetUtcNow();
        factory.Services.GetRequiredService<QuotaState>().RecordObservation(
            WeeklySnapshot(_current, now, 97, now.AddDays(1)) with { Source = QuotaSource.StatuslineSnapshot });
        await handled.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        factory.Secrets.Sets.Count.ShouldBe(enabled ? 1 : 0);
        bus.Recent().Any(evt => evt.Type == AppEventTypes.CiThresholdHit).ShouldBe(enabled);
    }

    [Fact]
    public async Task FailedWriteRaisesCiFailureWithoutReportingFleetExhaustion()
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: false, sparePercent: 25, livePercent: 20);
        factory.Secrets.SetError = "write failed";

        SmartRotateResult result = await EvaluateWeeklyAsync(factory);
        result.Failed.ShouldBe(1);
        IReadOnlyList<AppEvent> events = factory.Services.GetRequiredService<AppEventBus>().Recent();
        events.ShouldContain(evt => evt.Type == AppEventTypes.CiRotationFailed && evt.Payload["failed"]!.GetValue<int>() == 1);
        events.ShouldNotContain(evt => evt.Type == AppEventTypes.FleetExhausted);
    }

    [Fact]
    public async Task FailedSecretWriteWithOverlapEnabledEmitsZeroOverlapFallbackUsedEvents()
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: true, sparePercent: 98, livePercent: 40);
        factory.Secrets.SetError = "write failed";

        SmartRotateResult result = await EvaluateWeeklyAsync(factory);
        result.Failed.ShouldBe(1);
        IReadOnlyList<AppEvent> events = factory.Services.GetRequiredService<AppEventBus>().Recent();
        events.ShouldNotContain(evt => evt.Type == AppEventTypes.OverlapFallbackUsed);
        events.ShouldContain(evt => evt.Type == AppEventTypes.CiRotationFailed);
    }

    [Fact]
    public async Task PartialReadAccessFailureAcrossTwoRolesCountsFailureAndEmitsCiRotationFailed()
    {
        await using var factory = new AppFactory();
        var reader = new ScriptedGhApiReader();
        InstallCiFakes(factory, reader, new InMemorySecretStore());
        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, _current.Value, SetupTokenScript.FakeToken('A', 60));
        await AddAndStoreTokenAsync(client, _spare.Value, SetupTokenScript.FakeToken('B', 60));

        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        CiRole reviews = new("REVIEWS", CiSecretScope.Organization, "octo");
        CiRole triage = new("TRIAGE", CiSecretScope.Organization, "octo");
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(roster.Find(_current)!.ClaimingToken(reviews, today, now).ClaimingToken(triage, today, now)),
            Token);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(WeeklySnapshot(_spare, now, 20, now.AddDays(3)));

        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtime.UpdateCiAutomationAsync(runtime.CiAutomation with
        {
            OAuthCiAutoRotationEnabled = true,
            RequeueLimitFailedRuns = false,
            SevenDayThresholdPercent = 94,
        }, Token);

        SmartRotateResult result = await EvaluateWeeklyAsync(factory);
        result.RotatedRoles.ShouldBe(["REVIEWS"]);
        result.SkippedRoles.ShouldContain("TRIAGE");
        result.Failed.ShouldBe(1);
        factory.Services.GetRequiredService<AppEventBus>().Recent().ShouldContain(evt =>
            evt.Type == AppEventTypes.CiRotationFailed && evt.Payload["failed"]!.GetValue<int>() == 1);
    }

    [Fact]
    public async Task FlatHundredPercentStatuslineHeartbeatRetriesAfterAutoRetryBackoff()
    {
        await using var factory = new AppFactory();
        await ArrangeAsync(factory, allowOverlap: false, sparePercent: 20, livePercent: 30);
        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        (await runtime.UpdateCiAutomationAsync(runtime.CiAutomation with { StatuslineFailoverEnabled = true }, Token)).IsSuccess.ShouldBeTrue();

        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        DateTimeOffset reset = now.AddDays(1);
        factory.Secrets.SetError = "transient write error";

        AppEventBus bus = factory.Services.GetRequiredService<AppEventBus>();
        TaskCompletionSource failedOnce = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource rotated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.RegisterHandler((evt, _) =>
        {
            if (evt.Type == AppEventTypes.CiRotationFailed)
            {
                failedOnce.TrySetResult();
            }
            else if (evt.Type == AppEventTypes.CiRotated)
            {
                rotated.TrySetResult();
            }

            return Task.CompletedTask;
        });

        UsageSnapshot first = WeeklySnapshot(_current, now, 100, reset) with { Source = QuotaSource.StatuslineSnapshot };
        quota.RecordObservation(first);
        await failedOnce.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        factory.Secrets.SetError = null;
        factory.Clock.Advance(CiFailoverRunner.AutoRetryBackoff + TimeSpan.FromSeconds(2));
        UsageSnapshot unchangedHeartbeat = WeeklySnapshot(_current, factory.Clock.GetUtcNow(), 100, reset) with { Source = QuotaSource.StatuslineSnapshot };
        quota.RecordObservation(unchangedHeartbeat);

        await rotated.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        (await factory.Services.GetRequiredService<RosterFile>().ReadAsync(Token)).Find(_spare)!.BacksCiRole.ShouldBeTrue();
        bus.Recent().Count(evt => evt.Type == AppEventTypes.CiRotated).ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeyOnlyOverlapRequiresVerifiedExtraUsageOff(bool extraUsageEnabled)
    {
        await using var factory = new AppFactory();
        var reader = new ScriptedGhApiReader();
        var store = new InMemorySecretStore();
        InstallCiFakes(factory, reader, store);
        reader.Respond("orgs/octo/actions/secrets/EVALS_CLAUDE_API_KEY", new JsonObject { ["visibility"] = "all" });
        reader.Respond("orgs/octo/actions/variables/METERED_API_KEYS_ENABLED", new JsonObject { ["value"] = "true" });
        await factory.WriteStateFileAsync(_live.Value, Token);
        DateTimeOffset now = factory.Clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        CiRole role = new("EVALS", CiSecretScope.Organization, "octo");
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster
                .With(new RosterEntry(_current).ClaimingKey(role, today, now))
                .With(new RosterEntry(_live) { ConsoleApiKeySetOn = today, CostSettingsConfirmedOn = today }),
            Token);
        _ = await store.WriteAsync(SecretKind.ConsoleApiKey, _live, "test-key", Token);
        ExtraUsageState extraUsage = new(extraUsageEnabled, DisabledReason: null, SpendLimitReached: false);
        factory.Services.GetRequiredService<QuotaState>().RecordSnapshot(WeeklySnapshot(_live, now, 25, now.AddDays(3), extraUsage));
        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtime.UpdateCiAutomationAsync(runtime.CiAutomation with
        {
            ApiKeyAutoRotationEnabled = true,
            RequeueLimitFailedRuns = false,
            SevenDayThresholdPercent = 94,
            AllowOverlapFallback = true,
        }, Token);

        SmartRotateResult result = await EvaluateWeeklyAsync(factory);
        if (extraUsageEnabled)
        {
            result.Refusal.ShouldBe("NoEligibleCiAccount");
            factory.Secrets.Sets.ShouldBeEmpty();
        }
        else
        {
            result.TargetAccount.ShouldBe(_live.Value);
            factory.Secrets.Sets.Single().Secret.Name.ShouldBe("EVALS_CLAUDE_API_KEY");
        }
    }

    private static async Task<SmartRotateResult> EvaluateWeeklyAsync(AppFactory factory)
    {
        DateTimeOffset now = factory.Clock.GetUtcNow();
        SmartRotateResult? result = await factory.Services.GetRequiredService<CiFailoverRunner>()
            .EvaluateAccountAsync(_current, WeeklySnapshot(_current, now, 94, now.AddDays(2)), Token);
        return result.ShouldNotBeNull();
    }

    private static async Task ArrangeAsync(AppFactory factory, bool allowOverlap, int sparePercent, int livePercent)
    {
        var reader = new ScriptedGhApiReader();
        InstallCiFakes(factory, reader, new InMemorySecretStore());
        reader.Respond("orgs/octo/actions/secrets/REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        reader.Respond("orgs/octo/actions/secrets/TRIAGE_CLAUDE_CODE_OAUTH_TOKEN", new JsonObject { ["visibility"] = "all" });
        using HttpClient client = factory.CreateMutatingClient();
        await AddAndStoreTokenAsync(client, _current.Value, SetupTokenScript.FakeToken('A', 60));
        await AddAndStoreTokenAsync(client, _spare.Value, SetupTokenScript.FakeToken('B', 60));
        await AddAndStoreTokenAsync(client, _live.Value, SetupTokenScript.FakeToken('C', 60));
        await factory.WriteStateFileAsync(_live.Value, Token);

        DateTimeOffset now = factory.Clock.GetUtcNow();
        CiRole role = new("REVIEWS", CiSecretScope.Organization, "octo");
        await factory.Services.GetRequiredService<RosterFile>().UpdateAsync(
            roster => roster.With(roster.Find(_current)!.ClaimingToken(role, DateOnly.FromDateTime(now.UtcDateTime), now)),
            Token);
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        quota.RecordSnapshot(WeeklySnapshot(_spare, now, sparePercent, now.AddDays(3)));
        quota.RecordSnapshot(WeeklySnapshot(_live, now, livePercent, now.AddDays(1)));

        FleetRuntimeConfig runtime = factory.Services.GetRequiredService<FleetRuntimeConfig>();
        _ = await runtime.UpdateCiAutomationAsync(runtime.CiAutomation with
        {
            OAuthCiAutoRotationEnabled = true,
            RequeueLimitFailedRuns = false,
            FiveHourThresholdPercent = 88,
            SevenDayThresholdPercent = 94,
            AllowOverlapFallback = allowOverlap,
            OverlapMaxUsedPercent = 96,
        }, Token);
    }
}
