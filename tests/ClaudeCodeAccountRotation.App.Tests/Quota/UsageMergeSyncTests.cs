using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

public sealed class UsageMergeSyncTests : IDisposable
{
    private static readonly DateTimeOffset _t0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static AccountEmail Email(string value) => AccountEmail.Parse(value).Value;

    private static UsageLimit Session(double percent) =>
        new("session", LimitKind.Session, "session", percent, "ok", _t0.AddHours(4), null, IsActive: true);

    private static UsageLimit Weekly(double percent) =>
        new("weekly_all", LimitKind.WeeklyAll, "weekly", percent, "ok", _t0.AddDays(5), null, IsActive: true);

    private static UsageLimit Fable(double percent) =>
        new("weekly_scoped", LimitKind.WeeklyScoped, "weekly", percent, "ok", _t0.AddDays(5), "Fable", IsActive: true);

    private static UsageLimit SessionOf(UsageSnapshot snapshot) => snapshot.Limits.Single(static l => l.Kind == LimitKind.Session);

    private static UsageLimit WeeklyOf(UsageSnapshot snapshot) => snapshot.Limits.Single(static l => l.Kind == LimitKind.WeeklyAll);

    private static UsageLimit FableOf(UsageSnapshot snapshot) => snapshot.Limits.Single(static l => l.ScopeDisplayName == "Fable");

    private UsageSnapshotCache Cache() => new(new SwitchOptions(
        Path.Combine(_root, "live"),
        Path.Combine(_root, ".claude.json"),
        Path.Combine(_root, "profiles"),
        _root,
        TimeSpan.FromSeconds(2),
        TimeSpan.Zero));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void QuotaStateMergeSnapshotMergesPerBucketByNewestCaptureWithoutClobberingMissingBuckets()
    {
        AccountEmail alice = Email("alice@example.com");
        QuotaState state = new();

        state.RecordSnapshot(new UsageSnapshot(
            alice,
            _t0,
            QuotaSource.OnDemandRefresh,
            [Session(10), Weekly(20), Fable(30)],
            new ExtraUsageState(IsEnabled: true, null, SpendLimitReached: false)));

        UsageSnapshot afterFirst = state.MergeSnapshot(new UsageSnapshot(
            alice,
            _t0.AddMinutes(10),
            QuotaSource.Cached,
            [Session(50), Weekly(40)],
            ExtraUsage: null));

        afterFirst.Source.ShouldBe(QuotaSource.OnDemandRefresh, "OnDemandRefresh must never be downgraded to Cached");
        afterFirst.CapturedAt.ShouldBe(_t0.AddMinutes(10));
        SessionOf(afterFirst).Percent.ShouldBe(50);
        WeeklyOf(afterFirst).Percent.ShouldBe(40);
        FableOf(afterFirst).Percent.ShouldBe(30);
        afterFirst.ExtraUsage!.IsEnabled.ShouldBeTrue();

        UsageSnapshot afterSecond = state.MergeSnapshot(new UsageSnapshot(
            alice,
            _t0.AddMinutes(5),
            QuotaSource.OnDemandRefresh,
            [Session(25), Weekly(25), Fable(65)],
            ExtraUsage: null));

        SessionOf(afterSecond).Percent.ShouldBe(50);
        WeeklyOf(afterSecond).Percent.ShouldBe(40);
        FableOf(afterSecond).Percent.ShouldBe(65);
    }

    [Fact]
    public void QuotaStateMergeSnapshotPreservesUltraSessionlessReadSemantics()
    {
        AccountEmail ultra = Email("ultra@example.com");
        QuotaState state = new();

        state.RecordSnapshot(new UsageSnapshot(
            ultra,
            _t0,
            QuotaSource.Cached,
            [Session(90), Weekly(10)],
            ExtraUsage: null));

        state.MergeSnapshot(new UsageSnapshot(
            ultra,
            _t0.AddMinutes(5),
            QuotaSource.OnDemandRefresh,
            [Weekly(15), Fable(22)],
            ExtraUsage: null));

        UsageSnapshot merged = state.MergeSnapshot(new UsageSnapshot(
            ultra,
            _t0.AddMinutes(10),
            QuotaSource.Cached,
            [Weekly(18)],
            ExtraUsage: null));

        merged.Source.ShouldBe(QuotaSource.OnDemandRefresh);
        merged.Limits.ShouldNotContain(static l => l.Kind == LimitKind.Session);
        WeeklyOf(merged).Percent.ShouldBe(18);
        FableOf(merged).Percent.ShouldBe(22);

        state.MergeSnapshot(new UsageSnapshot(
            ultra,
            _t0.AddMinutes(2),
            QuotaSource.Cached,
            [Session(77)],
            ExtraUsage: null));

        MergedUsage mergedView = state.MergedFor(ultra).ShouldNotBeNull();
        mergedView.SessionlessRead.ShouldNotBeNull();
        mergedView.Rows.ShouldNotContain(static r => r.Limit.Kind == LimitKind.Session);

        state.MergeSnapshot(new UsageSnapshot(
            ultra,
            _t0.AddMinutes(20),
            QuotaSource.StatuslineSnapshot,
            [Session(33)],
            ExtraUsage: null));
        MergedUsage afterNewSession = state.MergedFor(ultra).ShouldNotBeNull();
        afterNewSession.SessionlessRead.ShouldBeNull();
        afterNewSession.Rows.Single(static r => r.Limit.Kind == LimitKind.Session).Limit.Percent.ShouldBe(33);
    }

    [Fact]
    public async Task UsageSnapshotCacheMergeAsyncMergesPerBucketAndPreservesOnDemandRefresh()
    {
        using UsageSnapshotCache cache = Cache();
        AccountEmail ultra = Email("ultra@example.com");

        UsageSnapshot first = await cache.MergeAsync(
            new UsageSnapshot(ultra, _t0, QuotaSource.OnDemandRefresh, [Weekly(12), Fable(44)], ExtraUsage: null),
            Token);
        first.Source.ShouldBe(QuotaSource.OnDemandRefresh);

        UsageSnapshot second = await cache.MergeAsync(
            new UsageSnapshot(ultra, _t0.AddMinutes(10), QuotaSource.Cached, [Weekly(28)], ExtraUsage: null),
            Token);

        second.Source.ShouldBe(QuotaSource.OnDemandRefresh);
        second.CapturedAt.ShouldBe(_t0.AddMinutes(10));
        WeeklyOf(second).Percent.ShouldBe(28);
        FableOf(second).Percent.ShouldBe(44);
        second.Limits.ShouldNotContain(static l => l.Kind == LimitKind.Session);

        UsageSnapshot third = await cache.MergeAsync(
            new UsageSnapshot(ultra, _t0.AddMinutes(5), QuotaSource.OnDemandRefresh, [Weekly(15), Fable(55)], ExtraUsage: null),
            Token);

        WeeklyOf(third).Percent.ShouldBe(28);
        FableOf(third).Percent.ShouldBe(55);

        IReadOnlyList<UsageSnapshot> loaded = await cache.LoadAsync(Token);
        loaded.ShouldHaveSingleItem().Source.ShouldBe(QuotaSource.Cached);
        FableOf(loaded[0]).Percent.ShouldBe(55);
    }

    [Fact]
    public async Task UsageSnapshotCacheAndQuotaStateAgreeOnSessionlessCutoffExtraUsageTimestampAndSameInstantCommutativity()
    {
        using UsageSnapshotCache cache = Cache();
        QuotaState state = new();
        AccountEmail ultra = Email("ultra@example.com");

        UsageSnapshot s1 = new(ultra, _t0.AddMinutes(5), QuotaSource.OnDemandRefresh, [Weekly(15)], new ExtraUsageState(true, null, false));
        UsageSnapshot s2 = new(ultra, _t0.AddMinutes(10), QuotaSource.Cached, [Weekly(25)], ExtraUsage: null);
        UsageSnapshot s3 = new(ultra, _t0.AddMinutes(8), QuotaSource.StatuslineSnapshot, [Session(33)], new ExtraUsageState(false, "off", false));

        state.MergeSnapshot(s1);
        state.MergeSnapshot(s2);
        UsageSnapshot stateMerged = state.MergeSnapshot(s3);

        await cache.MergeAsync(s1, Token);
        await cache.MergeAsync(s2, Token);
        UsageSnapshot cacheMerged = await cache.MergeAsync(s3, Token);

        SessionOf(stateMerged).Percent.ShouldBe(33);
        stateMerged.ExtraUsage!.IsEnabled.ShouldBeFalse();

        SessionOf(cacheMerged).Percent.ShouldBe(33);
        cacheMerged.ExtraUsage!.IsEnabled.ShouldBeFalse();

        AccountEmail tieAccount = Email("tie@example.com");
        UsageSnapshot withSession = new(tieAccount, _t0, QuotaSource.Cached, [Session(50), Weekly(20)], null);
        UsageSnapshot sessionless = new(tieAccount, _t0, QuotaSource.OnDemandRefresh, [Weekly(20)], null);

        QuotaState leftFirst = new();
        leftFirst.MergeSnapshot(withSession);
        UsageSnapshot lr = leftFirst.MergeSnapshot(sessionless);

        QuotaState rightFirst = new();
        rightFirst.MergeSnapshot(sessionless);
        UsageSnapshot rl = rightFirst.MergeSnapshot(withSession);

        lr.Limits.Any(static l => l.Kind == LimitKind.Session).ShouldBe(rl.Limits.Any(static l => l.Kind == LimitKind.Session));
    }

    [Fact]
    public async Task QuotaStateThreePeerTransitiveMergePreservesPerBucketFreshness()
    {
        AccountEmail alice = Email("alice@example.com");
        QuotaState peerA = new();
        QuotaState peerC = new();

        peerA.MergeSnapshot(new UsageSnapshot(
            alice,
            _t0,
            QuotaSource.OnDemandRefresh,
            [Fable(30)],
            ExtraUsage: null));
        peerA.MergeSnapshot(new UsageSnapshot(
            alice,
            _t0.AddMinutes(10),
            QuotaSource.OnDemandRefresh,
            [Weekly(40)],
            ExtraUsage: null));

        peerC.MergeSnapshot(new UsageSnapshot(
            alice,
            _t0.AddMinutes(5),
            QuotaSource.OnDemandRefresh,
            [Fable(65)],
            ExtraUsage: null));

        UsageSnapshot exportedFromA = peerA.AllLatest().ShouldHaveSingleItem();
        exportedFromA.CapturedAt.ShouldBe(_t0.AddMinutes(10));
        WeeklyOf(exportedFromA).CapturedAt.ShouldBe(_t0.AddMinutes(10));
        FableOf(exportedFromA).CapturedAt.ShouldBe(_t0);

        UsageSnapshot mergedOnC = peerC.MergeSnapshot(exportedFromA);
        WeeklyOf(mergedOnC).Percent.ShouldBe(40);
        WeeklyOf(mergedOnC).CapturedAt.ShouldBe(_t0.AddMinutes(10));
        FableOf(mergedOnC).Percent.ShouldBe(65);
        FableOf(mergedOnC).CapturedAt.ShouldBe(_t0.AddMinutes(5));

        UsageSnapshot exportedFromC = peerC.AllLatest().ShouldHaveSingleItem();
        UsageSnapshot mergedOnA = peerA.MergeSnapshot(exportedFromC);
        WeeklyOf(mergedOnA).Percent.ShouldBe(40);
        FableOf(mergedOnA).Percent.ShouldBe(65);

        using UsageSnapshotCache cacheC = Cache();
        await cacheC.MergeAsync(new UsageSnapshot(alice, _t0.AddMinutes(5), QuotaSource.OnDemandRefresh, [Fable(65)], null), Token);
        UsageSnapshot cacheMerged = await cacheC.MergeAsync(exportedFromA, Token);
        WeeklyOf(cacheMerged).Percent.ShouldBe(40);
        FableOf(cacheMerged).Percent.ShouldBe(65);
    }
}
