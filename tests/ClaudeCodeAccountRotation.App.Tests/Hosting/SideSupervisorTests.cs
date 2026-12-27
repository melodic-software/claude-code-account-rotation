using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Hosting;

public sealed class SideSupervisorTests
{
    private const string Leader = "2.1.0+new";
    private const string Old = "2.0.9+old";

    [Fact]
    public async Task ASideThatIsNotRunningIsStartedAtStartup()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();

        await supervisor.StartAsync(TestContext.Current.CancellationToken);

        await EventuallyAsync(() => side.Host.Starts == 1);
        side.Instance.Calls.ShouldNotContain("Shutdown");
    }

    [Fact]
    public async Task ASideOnThisVersionIsLeftRunning()
    {
        using var side = Side.Running(Leader, installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);

        outcome.Value.ShouldBe("already running " + Leader);
        side.Host.Starts.ShouldBe(0);
        side.Instance.Calls.ShouldNotContain("Shutdown");
    }

    [Fact]
    public async Task ASideInstalledFirstIsStoppedAndStartedOnTheNewBuildWhenTheLeaderCatchesUp()
    {
        using var side = Side.Running(Old, installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);

        outcome.Value.ShouldBe("started");
        side.Instance.Calls.ShouldContain("Shutdown");
        side.Host.Starts.ShouldBe(1);
        side.Instance.Version.ShouldBe(Leader);
    }

    [Fact]
    public async Task AStaleSideWithTheOldBuildStillInstalledIsRestartedSoItLearnsTheLeadersVersion()
    {
        using var side = Side.Running("2.0.8+older", installed: Old);
        using SideSupervisor supervisor = side.Supervisor();

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);

        outcome.Value.ShouldBe("started");
        side.Host.Starts.ShouldBe(1);
        side.Instance.Version.ShouldBe(Old);
    }

    [Fact]
    public async Task ASideThatRefusesToStopIsLeftRunningAndNotStarted()
    {
        using var side = Side.Running(Old, installed: Leader);
        side.Instance.OnShutdown = static () => Result<string, string>.Failure("a switch or import is in flight");
        using SideSupervisor supervisor = side.Supervisor();

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);

        outcome.IsFailure.ShouldBeTrue();
        outcome.Error.ShouldContain("was left running: a switch or import is in flight");
        side.Host.Starts.ShouldBe(0);
        side.Instance.DashboardError.ShouldBeNull();
    }

    [Fact]
    public async Task ASideThatStillAnswersAfterTheBudgetIsNotStartedASecondTime()
    {
        using var side = Side.Running(Old, installed: Leader);
        side.Instance.OnShutdown = static () => Result<string, string>.Success("stopped");
        using SideSupervisor supervisor = side.Supervisor();

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);

        outcome.IsFailure.ShouldBeTrue();
        outcome.Error.ShouldContain("still answers");
        side.Host.Starts.ShouldBe(0);
    }

    [Fact]
    public async Task TheUpgradeExitStartsTheSideAtOnceWhileOtherExitsWaitForTheDistribution()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);

        side.GoDown();
        side.Host.Exit(0);
        side.Host.Exit(1);
        side.Host.Exit(137);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        side.Host.Starts.ShouldBe(1);

        side.Host.Exit(FollowerUpgrade.ExitCode);
        await EventuallyAsync(() => side.Host.Starts == 2);
    }

    [Fact]
    public async Task AnExitThatIsNotTheUpgradeStartsTheSideOnceItsDistributionRunsAgain()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);

        side.GoDown();
        side.Host.Exit(1);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        side.Host.DistributionRunning = true;

        await EventuallyAsync(() => side.Host.Starts == 2);
        side.Instance.Version.ShouldBe(Leader);
    }

    [Fact]
    public async Task AnExitThatIsNotTheUpgradeStartsNothingWhileTheDistributionIsDown()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);

        side.GoDown();
        side.Host.Exit(1);

        await EventuallyAsync(() => side.Host.DistributionChecks >= 3);
        side.Host.Starts.ShouldBe(1);
    }

    [Fact]
    public async Task RepeatedExitsKeepOneWaitPerSideAndLogItOnce()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);

        side.GoDown();
        side.Host.Exit(0);
        side.Host.Exit(1);
        side.Host.Exit(137);
        await EventuallyAsync(() => side.Host.DistributionChecks >= 5);
        side.Host.DistributionRunning = true;
        await EventuallyAsync(() => side.Host.Starts == 2);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        side.Logger.Lines.Count(static line => line.Contains("waiting for its distribution", StringComparison.Ordinal)).ShouldBe(1);
        side.Logger.Lines.Count(static line => line.Contains("distribution is running again", StringComparison.Ordinal)).ShouldBe(1);
        side.Host.Starts.ShouldBe(2);
    }

    [Fact]
    public async Task AFollowerThatExitsRightAfterAStartStillWaitsForItsDistribution()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        side.GoDown();
        side.Host.ExitOnNextStart = 1;

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);
        await EventuallyAsync(() => side.Host.DistributionChecks >= 3);
        side.Host.DistributionRunning = true;

        outcome.Value.ShouldBe("started");
        await EventuallyAsync(() => side.Host.Starts == 3);
    }

    [Fact]
    public async Task TheWaitEndsWhenTheLeaderStops()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        side.GoDown();
        side.Host.Exit(1);
        await EventuallyAsync(() => side.Host.DistributionChecks >= 1);

        await supervisor.StopAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        int checks = side.Host.DistributionChecks;
        side.Host.DistributionRunning = true;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        side.Host.Starts.ShouldBe(1);
        side.Host.DistributionChecks.ShouldBe(checks);
    }

    [Fact]
    public async Task TheWaitEndsWhenTheSideIsBroughtUpAnotherWay()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        side.GoDown();
        side.Host.Exit(1);
        await EventuallyAsync(() => side.Host.DistributionChecks >= 1);

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        int checks = side.Host.DistributionChecks;
        await Task.Delay(100, TestContext.Current.CancellationToken);

        outcome.Value.ShouldBe("started");
        side.Host.DistributionChecks.ShouldBe(checks);
    }

    [Fact]
    public async Task OverlappingPassesStopAndStartTheSideOnce()
    {
        using var side = Side.Running(Old, installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();

        Result<string, string>[] outcomes = await Task.WhenAll(
            supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken),
            supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken),
            supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken));

        side.Instance.Calls.Count(static call => call == "Shutdown").ShouldBe(1);
        side.Host.Starts.ShouldBe(1);
        outcomes.Count(static outcome => outcome.IsSuccess && outcome.Value == "already running " + Leader).ShouldBe(2);
    }

    [Fact]
    public async Task AStartRequestWithTheOldBuildStillInstalledRestartsTheSideOnce()
    {
        using var side = Side.Running(Old, installed: Old);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);

        outcome.Value.ShouldBe("started");
        side.Host.Starts.ShouldBe(2);
        side.Host.DistributionChecks.ShouldBe(0);
    }

    [Fact]
    public async Task AnExitOfTheStoppedSideThatArrivesAfterItsReplacementStartedStartsNoWait()
    {
        using var side = Side.Running(Old, installed: Old);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        side.Host.HoldExits = true;

        await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);
        side.Host.ReleaseExits();
        await Task.Delay(200, TestContext.Current.CancellationToken);

        side.Host.Starts.ShouldBe(2);
        side.Host.DistributionChecks.ShouldBe(0);
    }

    [Fact]
    public async Task AReplacementThatCrashesRightAfterARestartStillGetsAWait()
    {
        using var side = Side.Running(Old, installed: Old);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        side.Host.ExitOnNextStart = 1;

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);

        outcome.Value.ShouldBe("started");
        await EventuallyAsync(() => side.Host.Starts == 3);
        side.Host.DistributionChecks.ShouldBe(1);
    }

    [Fact]
    public async Task ASideThatWasStoppedAndCouldNotBeStartedIsBroughtUpLater()
    {
        using var side = Side.Running(Old, installed: Old);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        side.Host.StartErrorOnNextStart = "wsl.exe did not start";

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);

        outcome.Error.ShouldBe("wsl.exe did not start");
        await EventuallyAsync(() => side.Host.Starts == 2);
        side.Instance.Version.ShouldBe(Old);
    }

    [Fact]
    public async Task ASideThatWasStoppedByACancelledRequestIsBroughtUpLater()
    {
        using var side = Side.Running(Old, installed: Old);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        using CancellationTokenSource request = new();
        Func<Result<string, string>> shutdown = side.Instance.OnShutdown!;
        side.Instance.OnShutdown = () =>
        {
            Result<string, string> stopped = shutdown();
            request.Cancel();
            return stopped;
        };

        await Should.ThrowAsync<OperationCanceledException>(() => supervisor.BringUpAsync(SideName.Wsl, request.Token));

        await EventuallyAsync(() => side.Host.Starts == 2);
    }

    [Fact]
    public async Task ANonChildSideStoppedByACancelledRequestIsBroughtUpLater()
    {
        using var side = Side.Running(Old, installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        using CancellationTokenSource request = new();
        Func<Result<string, string>> shutdown = side.Instance.OnShutdown!;
        side.Instance.OnShutdown = () =>
        {
            Result<string, string> stopped = shutdown();
            request.Cancel();
            return stopped;
        };

        await Should.ThrowAsync<OperationCanceledException>(() => supervisor.BringUpAsync(SideName.Wsl, request.Token));

        await EventuallyAsync(() => side.Host.Starts == 1);
        side.Instance.Version.ShouldBe(Leader);
    }

    [Fact]
    public async Task AStartRequestWhoseNewChildCrashesAtOnceKeepsThePendingWait()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        side.GoDown();
        side.Host.Exit(1);
        await EventuallyAsync(() => side.Host.DistributionChecks >= 1);
        side.Host.ExitOnNextStart = 1;

        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);
        side.Host.DistributionRunning = true;

        outcome.Value.ShouldBe("started");
        await EventuallyAsync(() => side.Host.Starts == 3);
        side.Instance.Version.ShouldBe(Leader);
    }

    [Fact]
    public async Task ASideThatRefusedToStopAndThenCrashesStillGetsAWait()
    {
        using var side = Side.Running(Old, installed: Old);
        using SideSupervisor supervisor = side.Supervisor();
        await StartedAsync(supervisor, side);
        side.Instance.OnShutdown = static () => Result<string, string>.Failure("a switch or import is in flight");
        Result<string, string> refused = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);
        refused.Error.ShouldContain("was left running");

        side.Instance.DashboardError = "connection refused";
        side.Host.Exit(1);

        await EventuallyAsync(() => side.Host.Starts == 2);
    }

    [Fact]
    public async Task ASideWithNoLaunchIsNeverStartedOrStopped()
    {
        FakePeerRotationInstance instance = new("mailbox") { Version = Old };
        using PeerRegistry peers = new([new Peer(instance, null, "/store")]);
        using SideSupervisor supervisor = new(peers, Leader, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(100), new RecordingLogger<SideSupervisor>(), CancellationToken.None);

        await supervisor.StartAsync(TestContext.Current.CancellationToken);
        Result<string, string> outcome = await supervisor.BringUpAsync(SideName.Wsl, TestContext.Current.CancellationToken);

        outcome.Error.ShouldContain("has no launch configured");
        instance.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task NothingStartsOnceTheLeaderIsStopping()
    {
        using var side = Side.Offline(installed: Leader);
        using SideSupervisor supervisor = side.Supervisor();
        await supervisor.StopAsync(TestContext.Current.CancellationToken);

        side.Host.Exit(FollowerUpgrade.ExitCode);
        side.Host.Exit(1);
        await Task.Delay(100, TestContext.Current.CancellationToken);

        side.Host.Starts.ShouldBe(0);
        side.Host.DistributionChecks.ShouldBe(0);
    }

    private static async Task StartedAsync(SideSupervisor supervisor, Side side)
    {
        await supervisor.StartAsync(TestContext.Current.CancellationToken);
        await EventuallyAsync(() => side.Host.Starts == 1);
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        DateTimeOffset deadline = TimeProvider.System.GetUtcNow().AddSeconds(5);
        while (!condition())
        {
            TimeProvider.System.GetUtcNow().ShouldBeLessThan(deadline, "the condition did not hold in time");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private sealed class Side : IDisposable
    {
        private readonly PeerRegistry _registry;

        private Side(FakePeerRotationInstance instance, string installed)
        {
            Instance = instance;
            Host = new FakeHost(instance, installed);
            _registry = new PeerRegistry([new Peer(Instance, Host, "/store")]);
        }

        public FakePeerRotationInstance Instance { get; }

        public FakeHost Host { get; }

        public RecordingLogger<SideSupervisor> Logger { get; } = new();

        public static Side Offline(string installed) =>
            new(new FakePeerRotationInstance("mailbox") { DashboardError = "connection refused" }, installed);

        public static Side Running(string version, string installed)
        {
            var side = new Side(new FakePeerRotationInstance("mailbox") { Version = version }, installed);
            side.Instance.OnShutdown = () =>
            {
                side.Instance.DashboardError = "connection refused";
                if (side.Host.IsRunning)
                {
                    side.Host.Exit(0);
                }

                return Result<string, string>.Success("stopped");
            };
            return side;
        }

        public SideSupervisor Supervisor() => new(
            _registry,
            Leader,
            TimeSpan.FromMilliseconds(5),
            TimeSpan.FromMilliseconds(100),
            Logger,
            CancellationToken.None);

        public void GoDown()
        {
            Host.DistributionRunning = false;
            Instance.DashboardError = "connection refused";
        }

        public void Dispose() => _registry.Dispose();
    }

    private sealed class FakeHost(FakePeerRotationInstance instance, string installed) : IPeerProcessHost
    {
        private readonly List<PeerExitedEventArgs> _held = [];
        private int _starts;
        private int _distributionChecks;
        private volatile bool _distributionRunning = true;

        public int Starts => Volatile.Read(ref _starts);

        public int DistributionChecks => Volatile.Read(ref _distributionChecks);

        public bool DistributionRunning
        {
            get => _distributionRunning;
            set => _distributionRunning = value;
        }

        public Task<bool> IsDistributionRunningAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _distributionChecks);
            return Task.FromResult(DistributionRunning);
        }

        public SideName Side => SideName.Wsl;

        public bool IsRunning { get; private set; }

        public int Generation { get; private set; }

        public bool HoldExits { get; set; }

        public event EventHandler<PeerExitedEventArgs>? Exited;

        public int? ExitOnNextStart { get; set; }

        public string? StartErrorOnNextStart { get; set; }

        public Task<Result<Unit, string>> StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (StartErrorOnNextStart is string error)
            {
                StartErrorOnNextStart = null;
                return Task.FromResult(Result<Unit, string>.Failure(error));
            }

            Generation++;
            IsRunning = true;
            instance.Version = installed;
            instance.DashboardError = null;
            Interlocked.Increment(ref _starts);
            if (ExitOnNextStart is int code)
            {
                ExitOnNextStart = null;
                instance.DashboardError = "connection refused";
                Exit(code);
            }

            return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
        }

        public void Exit(int code)
        {
            IsRunning = false;
            PeerExitedEventArgs exited = new(code, Generation);
            if (HoldExits)
            {
                _held.Add(exited);
                return;
            }

            Exited?.Invoke(this, exited);
        }

        public void ReleaseExits()
        {
            HoldExits = false;
            foreach (PeerExitedEventArgs exited in _held)
            {
                Exited?.Invoke(this, exited);
            }
        }
    }
}
