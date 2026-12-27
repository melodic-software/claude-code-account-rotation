using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class PeerDrainTests
{
    private static readonly MachineId _coordinatorMachine = MachineId.Parse("desktop-01").Value;
    private static readonly MachineId _peerOneMachine = MachineId.Parse("laptop-01").Value;
    private static readonly MachineId _peerTwoMachine = MachineId.Parse("laptop-02").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoPhaseDrainCommitsBothPeersWhenBothAreIdle()
    {
        using var coordinatorKeys = PeerKeyMaterial.Generate();
        using var peerOneKeys = PeerKeyMaterial.Generate();
        using var peerTwoKeys = PeerKeyMaterial.Generate();

        await using AppFactory peerOne = CreateRemotePeer(_peerOneMachine, peerOneKeys, coordinatorKeys);
        await using AppFactory peerTwo = CreateRemotePeer(_peerTwoMachine, peerTwoKeys, coordinatorKeys);
        using HttpClient httpOne = peerOne.CreateAnonymousClient();
        using HttpClient httpTwo = peerTwo.CreateAnonymousClient();
        IHostApplicationLifetime lifeOne = peerOne.Services.GetRequiredService<IHostApplicationLifetime>();
        IHostApplicationLifetime lifeTwo = peerTwo.Services.GetRequiredService<IHostApplicationLifetime>();

        IPeerDrainClient clientOne = CreateDrainClient(_peerOneMachine, coordinatorKeys, peerOneKeys, httpOne, peerOne.Clock);
        IPeerDrainClient clientTwo = CreateDrainClient(_peerTwoMachine, coordinatorKeys, peerTwoKeys, httpTwo, peerTwo.Clock);

        Result<IReadOnlyList<string>, string> drained = await PeerDrainCoordinator.DrainPeersAsync([clientOne, clientTwo], Token);

        drained.IsSuccess.ShouldBeTrue(drained.IsFailure ? drained.Error : null);
        drained.Value.Count.ShouldBe(2);
        (await WaitStoppingAsync(lifeOne, Token)).ShouldBeTrue();
        (await WaitStoppingAsync(lifeTwo, Token)).ShouldBeTrue();
    }

    [Fact]
    public async Task TwoPhaseDrainCancelsFirstPeerAndLeavesOpenJournalUnmodifiedWhenSecondPeerRefuses()
    {
        using var coordinatorKeys = PeerKeyMaterial.Generate();
        using var peerOneKeys = PeerKeyMaterial.Generate();
        using var peerTwoKeys = PeerKeyMaterial.Generate();

        await using AppFactory peerOne = CreateRemotePeer(_peerOneMachine, peerOneKeys, coordinatorKeys);
        await using AppFactory peerTwo = CreateRemotePeer(_peerTwoMachine, peerTwoKeys, coordinatorKeys);

        string journalPath = Path.Combine(peerTwo.AppData, "state", "switch-journal.json");
        await new SwitchJournal(peerTwo.AppData).WriteAsync(
            new SwitchJournalEntry(
                new AccountEmail("a@example.com"),
                new RefreshTokenFingerprint("1111111111111111111111111111111111111111111111111111111111111111"),
                Path.Combine(peerTwo.ProfilesRoot, "a@example.com"),
                new AccountEmail("b@example.com"),
                new RefreshTokenFingerprint("2222222222222222222222222222222222222222222222222222222222222222"),
                Path.Combine(peerTwo.ProfilesRoot, "b@example.com"),
                SwitchStep.Parked,
                DateTimeOffset.UnixEpoch),
            Token);
        byte[] journalBefore = await File.ReadAllBytesAsync(journalPath, Token);

        using HttpClient httpOne = peerOne.CreateAnonymousClient();
        using HttpClient httpTwo = peerTwo.CreateAnonymousClient();
        IHostApplicationLifetime lifeOne = peerOne.Services.GetRequiredService<IHostApplicationLifetime>();
        IHostApplicationLifetime lifeTwo = peerTwo.Services.GetRequiredService<IHostApplicationLifetime>();

        IPeerDrainClient clientOne = CreateDrainClient(_peerOneMachine, coordinatorKeys, peerOneKeys, httpOne, peerOne.Clock);
        IPeerDrainClient clientTwo = CreateDrainClient(_peerTwoMachine, coordinatorKeys, peerTwoKeys, httpTwo, peerTwo.Clock);

        Result<IReadOnlyList<string>, string> drained = await PeerDrainCoordinator.DrainPeersAsync([clientOne, clientTwo], Token);

        drained.IsFailure.ShouldBeTrue();
        drained.Error.ShouldContain("laptop-02");
        lifeOne.ApplicationStopping.IsCancellationRequested.ShouldBeFalse();
        lifeTwo.ApplicationStopping.IsCancellationRequested.ShouldBeFalse();
        (await File.ReadAllBytesAsync(journalPath, Token)).ShouldBe(journalBefore);
        using IDisposable gateCheck = await peerOne.Services.GetRequiredService<CredentialMutationGate>().AcquireAsync(TimeSpan.Zero, Token);
        gateCheck.ShouldNotBeNull();
    }

    [Fact]
    public async Task PreparedDrainLeaseAutoExpiresAndReleasesGateAfterLeaseDuration()
    {
        TestClock clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        using CredentialMutationGate gate = new();
        using FakeLifetime lifetime = new();
        using PeerDrainCoordinator coordinator = new(
            gate,
            static _ => Task.FromResult(false),
            assignJobs: null,
            clock,
            lifetime);

        PeerDrainPrepareResult prepared = await coordinator.PrepareAsync(Token);
        prepared.Ready.ShouldBeTrue();
        prepared.Token.ShouldNotBeNull();

        clock.Advance(PeerDrainCoordinator.DefaultLeaseDuration + TimeSpan.FromSeconds(1));

        PeerDrainCommitResult lateCommit = await coordinator.CommitAsync(prepared.Token, scheduleStop: null, Token);
        lateCommit.Stopped.ShouldBeFalse();
        lifetime.Stopped.ShouldBeFalse();

        using IDisposable permit = await gate.AcquireAsync(TimeSpan.Zero, Token);
        permit.ShouldNotBeNull();
    }

    [Fact]
    public async Task AbandonedPreparedLeaseActivelyReleasesGateAndAssignJobsWithoutIncomingDrainRequests()
    {
        TimerDrivenClock clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        using CredentialMutationGate gate = new();
        AssignJobs assignJobs = new(clock, NullLogger<AssignJobs>.Instance);
        using FakeLifetime lifetime = new();
        using PeerDrainCoordinator coordinator = new(
            gate,
            static _ => Task.FromResult(false),
            assignJobs,
            clock,
            lifetime);

        PeerDrainPrepareResult prepared = await coordinator.PrepareAsync(Token);
        prepared.Ready.ShouldBeTrue();
        prepared.Token.ShouldNotBeNull();

        await Should.ThrowAsync<TimeoutException>(() => gate.AcquireAsync(TimeSpan.Zero, Token));
        CiRole role = new("REVIEWS", CiSecretScope.Organization, "octo");
        Result<AssignJobView, AssignRefusal> blockedJob = assignJobs.Start([("a@example.com", role)], static _ => Task.CompletedTask);
        blockedJob.IsFailure.ShouldBeTrue();
        blockedJob.Error.ShouldBe(AssignRefusal.Stopping);

        clock.Advance(PeerDrainCoordinator.DefaultLeaseDuration);

        using IDisposable permit = await gate.AcquireAsync(TimeSpan.Zero, Token);
        permit.ShouldNotBeNull();
        Result<AssignJobView, AssignRefusal> admittedJob = assignJobs.Start([("a@example.com", role)], static _ => Task.CompletedTask);
        admittedJob.IsSuccess.ShouldBeTrue();
        lifetime.Stopped.ShouldBeFalse();
    }

    [Theory]
    [InlineData(401, "{\"error\":\"unauthorized\"}")]
    [InlineData(403, "{\"error\":\"forbidden\"}")]
    [InlineData(409, "{\"ready\":false,\"detail\":\"busy\"}")]
    [InlineData(500, "internal server error")]
    public async Task RemotePeerDrainClientReturnsFailureOnNon2xxForPrepareCommitAndCancel(int statusCode, string responseBody)
    {
        TestClock clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        StaticStatusTransport transport = new(statusCode, System.Text.Encoding.UTF8.GetBytes(responseBody));
        RemotePeerDrainClient client = new(_peerOneMachine, transport, clock);

        Result<PeerDrainPrepareResult, string> prepared = await client.PrepareAsync(Token);
        prepared.IsFailure.ShouldBeTrue();
        prepared.Error.ShouldContain(statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        prepared.Error.ShouldContain(responseBody);

        Result<PeerDrainCommitResult, string> committed = await client.CommitAsync("tok-1", Token);
        committed.IsFailure.ShouldBeTrue();
        committed.Error.ShouldContain(statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        committed.Error.ShouldContain(responseBody);

        Result<Unit, string> cancelled = await client.CancelAsync("tok-1", Token);
        cancelled.IsFailure.ShouldBeTrue();
        cancelled.Error.ShouldContain(statusCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cancelled.Error.ShouldContain(responseBody);
    }

    [Theory]
    [InlineData("not json", ": not json")]
    [InlineData("null", ": null")]
    public async Task RemotePeerDrainClientRefusesASuccessReplyItCannotRead(string responseBody, string suffix)
    {
        TestClock clock = new(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        StaticStatusTransport transport = new(200, System.Text.Encoding.UTF8.GetBytes(responseBody));
        RemotePeerDrainClient client = new(_peerOneMachine, transport, clock);

        (await client.PrepareAsync(Token)).Error.ShouldBe("peer drain prepare returned HTTP 200" + suffix);
        (await client.CommitAsync("tok-1", Token)).Error.ShouldBe("peer drain commit returned HTTP 200" + suffix);
        (await client.CancelAsync("tok-1", Token)).IsSuccess.ShouldBeTrue();
    }

    private static AppFactory CreateRemotePeer(MachineId machineId, PeerKeyMaterial serverKeys, PeerKeyMaterial coordinatorKeys)
    {
        AppFactory server = new();
        server.ConfigureMachine(machineId, machineId.Value, MachineRole.Edge);
        RemotePeerConfiguration coordinator = new(
            _coordinatorMachine,
            "Desktop",
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://desktop.local/"), coordinatorKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));
        server.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(serverKeys));
            services.Replace(ServiceDescriptor.Singleton(new RemotePeerRegistry([coordinator])));
        };
        return server;
    }

    private static RemotePeerDrainClient CreateDrainClient(
        MachineId targetMachine,
        PeerKeyMaterial coordinatorKeys,
        PeerKeyMaterial peerKeys,
        HttpClient client,
        TimeProvider clock)
    {
        RemotePeerConfiguration peer = new(
            targetMachine,
            targetMachine.Value,
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, client.BaseAddress!, peerKeys.PublicBundle.ToPinnedString()),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget));
        RemotePeerRegistry registry = new([peer]);
        EcdsaEcdhPeerCrypto crypto = new(coordinatorKeys, registry.PinnedBundles());
        DirectMeshHttpsTransport transport = new(crypto, client, registry, clock);
        return new RemotePeerDrainClient(targetMachine, transport, clock);
    }

    private static async Task<bool> WaitStoppingAsync(IHostApplicationLifetime lifetime, CancellationToken cancellationToken)
    {
        if (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), linked.Token);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                _ = exception;
            }
        }

        return lifetime.ApplicationStopping.IsCancellationRequested;
    }

    private sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();

        public bool Stopped { get; private set; }

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
            Stopped = true;
            _stopping.Cancel();
        }

        public void Dispose() => _stopping.Dispose();
    }

    private sealed class StaticStatusTransport(int statusCode, byte[] body) : IPeerTransport
    {
        public PeerTransportKind Kind => PeerTransportKind.DirectMesh;

        public Task<Result<PeerTransportResponse, string>> SendAsync(PeerTransportRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(Result<PeerTransportResponse, string>.Success(new PeerTransportResponse(statusCode, body)));

        public Task<Result<Unit, string>> ProbeAsync(TargetId target, CancellationToken cancellationToken) =>
            Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }

    internal sealed class TimerDrivenClock(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _mutex = new();
        private readonly List<ScheduledTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_mutex)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ScheduledTimer timer = new(this, callback, state);
            lock (_mutex)
            {
                _timers.Add(timer);
            }

            _ = timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan amount)
        {
            List<ScheduledTimer> ready = [];
            lock (_mutex)
            {
                _now += amount;
                foreach (ScheduledTimer timer in _timers)
                {
                    if (!timer.Disposed && timer.DueAt is DateTimeOffset dueAt && _now >= dueAt)
                    {
                        timer.DueAt = null;
                        ready.Add(timer);
                    }
                }
            }

            foreach (ScheduledTimer timer in ready)
            {
                timer.Invoke();
            }
        }

        private sealed class ScheduledTimer(TimerDrivenClock owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? DueAt { get; set; }

            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _ = period;
                lock (owner._mutex)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    return true;
                }
            }

            public void Invoke() => callback(state);

            public void Dispose()
            {
                lock (owner._mutex)
                {
                    Disposed = true;
                    DueAt = null;
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
