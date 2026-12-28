using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Fleet.Sync;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Quota;

public sealed class UsageMergeRulesTests : IDisposable
{
    private const QuotaSource Read = QuotaSource.OnDemandRefresh;
    private const QuotaSource Held = QuotaSource.Cached;
    private const QuotaSource Tee = QuotaSource.StatuslineSnapshot;

    private static readonly DateTimeOffset _t0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly AccountEmail _alice = AccountEmail.Parse("alice@example.com").Value;
    private static readonly AccountEmail _bob = AccountEmail.Parse("bob@example.com").Value;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static UsageLimit Session(double percent) =>
        new("session", LimitKind.Session, "session", percent, "ok", _t0.AddHours(4), null, IsActive: true);

    private static UsageLimit Weekly(double percent) =>
        new("weekly_all", LimitKind.WeeklyAll, "weekly", percent, "ok", _t0.AddDays(5), null, IsActive: true);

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

    [Theory]
    [InlineData(Read, Read, true, Read, Read)]
    [InlineData(Read, Held, true, Read, Read)]
    [InlineData(Held, Read, true, Read, Read)]
    [InlineData(Read, Tee, true, Tee, Read)]
    [InlineData(Tee, Read, true, Read, Tee)]
    [InlineData(Held, Held, true, Held, Held)]
    [InlineData(Held, Tee, true, Tee, Held)]
    [InlineData(Tee, Held, true, Held, Tee)]
    [InlineData(Tee, Tee, true, Tee, Tee)]
    [InlineData(Read, Read, false, Read, Read)]
    [InlineData(Read, Held, false, Read, Read)]
    [InlineData(Held, Read, false, Read, Read)]
    [InlineData(Read, Tee, false, Read, Read)]
    [InlineData(Tee, Read, false, Read, Read)]
    [InlineData(Held, Held, false, Held, Held)]
    [InlineData(Held, Tee, false, Tee, Held)]
    [InlineData(Tee, Held, false, Held, Tee)]
    [InlineData(Tee, Tee, false, Tee, Tee)]
    public async Task MemoryAndTheCacheFileNameTheSameMergedSource(
        QuotaSource existing,
        QuotaSource incoming,
        bool hasSession,
        QuotaSource whenIncomingIsNewer,
        QuotaSource whenExistingIsNewer)
    {
        UsageLimit[] limits = hasSession ? [Session(10), Weekly(20)] : [Weekly(20)];
        using UsageSnapshotCache cache = Cache();
        QuotaState state = new();

        UsageSnapshot older = new(_alice, _t0, existing, limits, ExtraUsage: null);
        UsageSnapshot newer = new(_alice, _t0.AddMinutes(5), incoming, limits, ExtraUsage: null);
        state.MergeSnapshot(older);
        state.MergeSnapshot(newer).Source.ShouldBe(whenIncomingIsNewer);
        await cache.MergeAsync(older, Token);
        (await cache.MergeAsync(newer, Token)).Source.ShouldBe(whenIncomingIsNewer);

        UsageSnapshot first = new(_bob, _t0.AddMinutes(5), existing, limits, ExtraUsage: null);
        UsageSnapshot late = new(_bob, _t0, incoming, limits, ExtraUsage: null);
        state.MergeSnapshot(first);
        state.MergeSnapshot(late).Source.ShouldBe(whenExistingIsNewer);
        await cache.MergeAsync(first, Token);
        (await cache.MergeAsync(late, Token)).Source.ShouldBe(whenExistingIsNewer);
    }

    [Fact]
    public async Task APeerSyncStoresEveryAccountsUsageInTheCacheFile()
    {
        await using var mesh = InProcessPeerMesh.Create();

        IncomingSyncResult result = await ReceiveAliceAndBobAsync(mesh.Laptop.Services, Token);

        result.StatusCode.ShouldBe(StatusCodes.Status200OK);
        IReadOnlyList<UsageSnapshot> stored = await mesh.Laptop.Services.GetRequiredService<UsageSnapshotCache>().LoadAsync(Token);
        stored.Select(static snapshot => snapshot.Account).ShouldBe([_alice, _bob]);
        stored[0].Limits.Select(static limit => limit.Percent).ShouldBe([10, 20]);
        stored[1].CapturedAt.ShouldBe(_t0.AddMinutes(1));
    }

    [Fact]
    public async Task IncomingPeerSyncPropagatesCancellation()
    {
        await using var mesh = InProcessPeerMesh.Create();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            ReceiveAliceAndBobAsync(mesh.Laptop.Services, new CancellationToken(canceled: true)));
    }

    private static Task<IncomingSyncResult> ReceiveAliceAndBobAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        AuthenticatedPeerContext caller = new(
            services.GetRequiredService<RemotePeerRegistry>().ForMachine(InProcessPeerMesh.DesktopId).ShouldNotBeNull(),
            "test-key");
        JsonObject body = new()
        {
            ["usageSnapshots"] = new JsonArray(
                PeerSyncJson.UsageSnapshotToJson(new UsageSnapshot(_alice, _t0, Read, [Session(10), Weekly(20)], ExtraUsage: null)),
                PeerSyncJson.UsageSnapshotToJson(new UsageSnapshot(_bob, _t0.AddMinutes(1), Read, [Weekly(30)], ExtraUsage: null))),
        };

        return services.GetRequiredService<PeerSynchronizer>().HandleIncomingSyncAsync(caller, body, cancellationToken);
    }
}
