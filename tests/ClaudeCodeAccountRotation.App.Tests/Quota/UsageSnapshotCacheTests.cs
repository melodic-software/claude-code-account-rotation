using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

public sealed class UsageSnapshotCacheTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset _now = new(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ASavedSnapshotComesBackCachedWithItsOriginalCaptureTime()
    {
        using CacheFixture fixture = new();
        DateTimeOffset capturedA = _now.AddHours(-3);
        DateTimeOffset capturedB = _now.AddMinutes(-20);
        await fixture.Cache.SaveAsync(Email("a@example.com"), Snapshot("a@example.com", capturedA, Session(43)));
        await fixture.Cache.SaveAsync(Email("b@example.com"), Snapshot("b@example.com", capturedB, Scoped(61)));

        IReadOnlyList<UsageSnapshot> loaded = await fixture.Cache.LoadAsync(Token);

        loaded.Count.ShouldBe(2);
        UsageSnapshot a = loaded.Single(snapshot => snapshot.Account.Value == "a@example.com");
        a.Source.ShouldBe(QuotaSource.Cached);
        a.CapturedAt.ShouldBe(capturedA);
        UsageLimit limit = a.Limits.Single();
        limit.RawKind.ShouldBe("session");
        limit.Kind.ShouldBe(LimitKind.Session);
        limit.Group.ShouldBe("session");
        limit.Percent.ShouldBe(43);
        limit.Severity.ShouldBe("ok");
        limit.ResetsAt.ShouldBe(_now.AddHours(2));
        limit.IsActive.ShouldBeTrue();
        a.ExtraUsage!.IsEnabled.ShouldBeTrue();
        a.ExtraUsage.DisabledReason.ShouldBe("not_configured");
        a.ExtraUsage.SpendLimitReached.ShouldBeFalse();

        UsageSnapshot b = loaded.Single(snapshot => snapshot.Account.Value == "b@example.com");
        b.CapturedAt.ShouldBe(capturedB);
        b.Limits.Single().ScopeDisplayName.ShouldBe("Fable");
        b.Limits.Single().Kind.ShouldBe(LimitKind.WeeklyScoped);
    }

    [Fact]
    public async Task ATornFileLoadsNothing()
    {
        using CacheFixture fixture = new();
        await fixture.WriteRawAsync("""{"a@example.com": {"capturedAt": "2026-09-07T09:0""");

        IReadOnlyList<UsageSnapshot> loaded = await fixture.Cache.LoadAsync(Token);

        loaded.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASecondSaveForOneAccountReplacesItsEntryAndKeepsTheOther()
    {
        using CacheFixture fixture = new();
        await fixture.Cache.SaveAsync(Email("a@example.com"), Snapshot("a@example.com", _now.AddHours(-3), Session(43)));
        await fixture.Cache.SaveAsync(Email("b@example.com"), Snapshot("b@example.com", _now.AddHours(-2), Session(12)));
        await fixture.Cache.SaveAsync(Email("a@example.com"), Snapshot("a@example.com", _now, Session(77)));

        IReadOnlyList<UsageSnapshot> loaded = await fixture.Cache.LoadAsync(Token);

        loaded.Count.ShouldBe(2);
        UsageSnapshot a = loaded.Single(snapshot => snapshot.Account.Value == "a@example.com");
        a.Limits.Single().Percent.ShouldBe(77);
        a.CapturedAt.ShouldBe(_now);
        loaded.Single(snapshot => snapshot.Account.Value == "b@example.com").Limits.Single().Percent.ShouldBe(12);
    }

    [Fact]
    public async Task AnEntryWhosePercentIsOutsideTheScaleIsNotLoaded()
    {
        using CacheFixture fixture = new();
        await fixture.WriteRawAsync("""
            {
              "a@example.com": {
                "capturedAt": "2026-09-07T09:00:00.0000000+00:00",
                "source": "OnDemandRefresh",
                "limits": [
                  { "rawKind": "session", "kind": "Session", "group": null, "percent": 140, "severity": null, "resetsAt": null, "scopeDisplayName": null, "isActive": true }
                ],
                "extraUsage": null
              },
              "b@example.com": {
                "capturedAt": "2026-09-07T09:00:00.0000000+00:00",
                "source": "OnDemandRefresh",
                "limits": [
                  { "rawKind": "session", "kind": "Session", "group": null, "percent": 12, "severity": null, "resetsAt": null, "scopeDisplayName": null, "isActive": true }
                ],
                "extraUsage": null
              }
            }
            """);

        IReadOnlyList<UsageSnapshot> loaded = await fixture.Cache.LoadAsync(Token);

        loaded.Single().Account.Value.ShouldBe("b@example.com");
    }

    [Fact]
    public async Task APassThatRotatedAPairLeavesNoTokenInTheCacheFile()
    {
        using RefreshHarness harness = new();
        await harness.ParkAsync("a@example.com", "refresh-a", harness.Expired, Token);
        harness.Tokens.Answers.Enqueue(ScriptedTokens.Rotated("a2", harness.Valid, harness.Clock.GetUtcNow().AddDays(28)));
        harness.Usage.Answers.Enqueue(ScriptedUsage.Ok());

        await harness.Engine.RunAsync(RefreshRequest.All, Token);

        harness.Tokens.Calls.ShouldBe(1);
        string cached = await File.ReadAllTextAsync(
            Path.Combine(harness.AppData, "state", UsageSnapshotCache.FileName),
            Token);
        cached.ShouldContain("a@example.com");
        cached.ShouldContain("43");
        cached.ShouldNotContain("refresh-");
        cached.ShouldNotContain("access-");
    }

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    private static UsageLimit Session(double percent) =>
        new("session", LimitKind.Session, "session", percent, "ok", _now.AddHours(2), null, IsActive: true);

    private static UsageLimit Scoped(double percent) =>
        new("weekly_scoped", LimitKind.WeeklyScoped, "weekly", percent, "warning", _now.AddDays(4), "Fable", IsActive: true);

    private static UsageSnapshot Snapshot(string email, DateTimeOffset capturedAt, params UsageLimit[] limits) =>
        new(Email(email), capturedAt, QuotaSource.OnDemandRefresh, limits, new ExtraUsageState(IsEnabled: true, "not_configured", SpendLimitReached: false));

    private sealed class CacheFixture : IDisposable
    {
        public CacheFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Cache = new UsageSnapshotCache(new SwitchOptions(
                Path.Combine(Root, "live"),
                Path.Combine(Root, ".claude.json"),
                Path.Combine(Root, "profiles"),
                Root,
                TimeSpan.FromSeconds(2),
                MutationGateTimeout: TimeSpan.Zero));
        }

        public string Root { get; }

        public UsageSnapshotCache Cache { get; }

        public string FilePath => Path.Combine(Root, "state", UsageSnapshotCache.FileName);

        public async Task WriteRawAsync(string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            await File.WriteAllTextAsync(FilePath, content, TestContext.Current.CancellationToken);
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
