using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal sealed partial class SideSupervisor : IHostedService, IDisposable
{
    private readonly PeerRegistry _peers;
    private readonly string _version;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _stopBudget;
    private readonly TimeSpan _distributionPoll;
    private readonly ILogger<SideSupervisor> _logger;
    private readonly Dictionary<SideName, SemaphoreSlim> _gates;
    private readonly Lock _pendingMutex = new();
    private readonly List<Task> _pending = [];
    private readonly Dictionary<SideName, CancellationTokenSource> _waits = [];
    private readonly Dictionary<SideName, long> _exitSequences = [];
    private readonly Dictionary<SideName, OwnStop> _ownStops = [];

    private readonly CancellationToken _stopping;
    private volatile bool _stopped;

    public SideSupervisor(PeerRegistry peers, string version, ILogger<SideSupervisor> logger, CancellationToken stopping)
        : this(peers, version, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), logger, stopping)
    {
    }

    internal SideSupervisor(PeerRegistry peers, string version, TimeSpan pollInterval, TimeSpan stopBudget, ILogger<SideSupervisor> logger, CancellationToken stopping)
        : this(peers, version, pollInterval, stopBudget, pollInterval, logger, stopping)
    {
    }

    private SideSupervisor(PeerRegistry peers, string version, TimeSpan pollInterval, TimeSpan stopBudget, TimeSpan distributionPoll, ILogger<SideSupervisor> logger, CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(logger);
        _peers = peers;
        _version = version;
        _stopping = stopping;
        _pollInterval = pollInterval;
        _stopBudget = stopBudget;
        _distributionPoll = distributionPoll;
        _logger = logger;
        _gates = peers.All.ToDictionary(static peer => peer.Side, static _ => new SemaphoreSlim(1, 1));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (Peer peer in _peers.All)
        {
            if (peer.Host is null)
            {
                continue;
            }

            IPeerProcessHost host = peer.Host;
            host.Exited += (_, exited) => OnSideExited(peer, host, exited);
            Track(peer, "startup");
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopped = true;
        Task[] pending;
        lock (_pendingMutex)
        {
            EndAllWaits();
            pending = [.. _pending];
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException exception)
        {
            _ = exception;
        }
    }

    public async Task<Result<string, string>> BringUpAsync(SideName side, CancellationToken cancellationToken)
    {
        if (_peers.For(side) is not Peer peer)
        {
            return Result<string, string>.Failure("no peer is configured for " + side.Value);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping);
        return await BringUpAsync(peer, linked.Token);
    }

    private async Task<Result<string, string>> BringUpAsync(Peer peer, CancellationToken cancellationToken)
    {
        CancellationTokenSource? before;
        long exitSequenceBefore;
        lock (_pendingMutex)
        {
            before = _waits.GetValueOrDefault(peer.Side);
            exitSequenceBefore = _exitSequences.GetValueOrDefault(peer.Side);
        }

        Result<string, string> outcome = await PassAsync(peer, cancellationToken);
        if (outcome.IsSuccess && before is not null)
        {
            lock (_pendingMutex)
            {
                if (ReferenceEquals(_waits.GetValueOrDefault(peer.Side), before)
                    && _exitSequences.GetValueOrDefault(peer.Side) == exitSequenceBefore)
                {
                    EndWait(peer.Side);
                }
            }
        }

        return outcome;
    }

    private async Task<Result<string, string>> PassAsync(Peer peer, CancellationToken cancellationToken)
    {
        if (peer.Host is not IPeerProcessHost host)
        {
            return Result<string, string>.Failure("the " + peer.Side.Value + " side has no launch configured, so it cannot be started from here");
        }

        SemaphoreSlim gate = _gates[peer.Side];
        await gate.WaitAsync(cancellationToken);
        try
        {
            Result<PeerDashboard, string> read = await peer.Instance.ReadDashboardAsync(cancellationToken);
            if (read.IsSuccess)
            {
                if (string.Equals(read.Value.Version, _version, StringComparison.Ordinal))
                {
                    return Result<string, string>.Success("already running " + _version);
                }

                return await RestartAsync(peer, host, read.Value.Version ?? "(none)", cancellationToken);
            }

            return await StartSideAsync(host, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<Result<string, string>> RestartAsync(Peer peer, IPeerProcessHost host, string running, CancellationToken cancellationToken)
    {
        LogStale(peer.Side.Value, running, _version);
        OwnStop own = new(host.Generation);
        lock (_pendingMutex)
        {
            _ownStops[peer.Side] = own;
        }

        bool mayHaveStopped = true;
        bool restarted = false;
        try
        {
            Result<string, string> stop = await peer.Instance.ShutdownAsync(cancellationToken);
            if (stop.IsFailure)
            {
                mayHaveStopped = false;
                return Result<string, string>.Failure("the " + peer.Side.Value + " side runs " + running + " and was left running: " + stop.Error);
            }

            if (stop.Value != "stopped" && !stop.Value.StartsWith("not running", StringComparison.Ordinal))
            {
                mayHaveStopped = false;
                return Result<string, string>.Failure("the " + peer.Side.Value + " side runs " + running + " and " + stop.Value);
            }

            bool gone = await WaitUntilGoneAsync(peer, host, cancellationToken);
            if (!gone)
            {
                mayHaveStopped = false;
                return Result<string, string>.Failure(
                    "the " + peer.Side.Value + " side was asked to stop and still answers after "
                    + _stopBudget.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s");
            }

            Result<string, string> started = await StartSideAsync(host, cancellationToken);
            restarted = started.IsSuccess;
            return started;
        }
        finally
        {
            if (!restarted)
            {
                AbandonOwnStop(peer, host, own, mayHaveStopped);
            }
        }
    }

    private static async Task<Result<string, string>> StartSideAsync(IPeerProcessHost host, CancellationToken cancellationToken)
    {
        Result<Unit, string> started = await host.StartAsync(cancellationToken);
        return started.IsSuccess
            ? Result<string, string>.Success("started")
            : Result<string, string>.Failure(started.Error);
    }

    private void AbandonOwnStop(Peer peer, IPeerProcessHost host, OwnStop own, bool gone)
    {
        lock (_pendingMutex)
        {
            _ownStops.Remove(peer.Side);
            if ((gone || own.Exited) && BeginWait(peer, host))
            {
                LogWaitingAfterFailedRestart(peer.Side.Value, _distributionPoll.TotalSeconds);
            }
        }
    }

    private async Task<bool> WaitUntilGoneAsync(Peer peer, IPeerProcessHost host, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = TimeProvider.System.GetUtcNow() + _stopBudget;
        while (true)
        {
            await Task.Delay(_pollInterval, cancellationToken);
            if (!host.IsRunning && (await peer.Instance.ReadDashboardAsync(cancellationToken)).IsFailure)
            {
                return true;
            }

            if (TimeProvider.System.GetUtcNow() >= deadline)
            {
                return false;
            }
        }
    }

    private void OnSideExited(Peer peer, IPeerProcessHost host, PeerExitedEventArgs exited)
    {
        if (Stopping)
        {
            return;
        }

        if (exited.ExitCode == FollowerUpgrade.ExitCode)
        {
            LogUpgradeExit(peer.Side.Value);
            Track(peer, "upgrade");
            return;
        }

        lock (_pendingMutex)
        {
            if (_ownStops.TryGetValue(peer.Side, out OwnStop? own) && own.Generation == exited.Generation)
            {
                own.Exited = true;
                return;
            }

            _exitSequences[peer.Side] = _exitSequences.GetValueOrDefault(peer.Side) + 1;
            if (BeginWait(peer, host))
            {
                LogWaitingForDistribution(peer.Side.Value, exited.ExitCode, _distributionPoll.TotalSeconds);
            }
        }
    }

    private bool BeginWait(Peer peer, IPeerProcessHost host)
    {
        if (Stopping || _waits.ContainsKey(peer.Side))
        {
            return false;
        }

        var wait = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        CancellationToken token = wait.Token;
        _waits.Add(peer.Side, wait);
        _pending.RemoveAll(static task => task.IsCompleted);
        _pending.Add(Task.Run(() => WaitForDistributionAsync(peer, host, token), token));
        return true;
    }

    private async Task WaitForDistributionAsync(Peer peer, IPeerProcessHost host, CancellationToken token)
    {
        try
        {
            do
            {
                await Task.Delay(_distributionPoll, token);
            }
            while (!await host.IsDistributionRunningAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
#pragma warning disable CA1031 // A failed wait must not fault the shutdown that awaits it; the failure is logged here.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            EndOwnWait(peer.Side, token);
            LogNotBroughtUp(peer.Side.Value, "restart", exception.GetType().Name);
            return;
        }

        if (EndOwnWait(peer.Side, token))
        {
            LogDistributionRunning(peer.Side.Value);
            Track(peer, "restart");
        }
    }

    private bool EndOwnWait(SideName side, CancellationToken token)
    {
        lock (_pendingMutex)
        {
            if (token.IsCancellationRequested)
            {
                return false;
            }

            EndWait(side);
            return true;
        }
    }

    private void EndWait(SideName side)
    {
        if (_waits.Remove(side, out CancellationTokenSource? wait))
        {
            wait.Cancel();
            wait.Dispose();
        }
    }

    private void EndAllWaits()
    {
        foreach (SideName side in _waits.Keys.ToArray())
        {
            EndWait(side);
        }
    }

    private void Track(Peer peer, string reason)
    {
        lock (_pendingMutex)
        {
            if (Stopping)
            {
                return;
            }

            _pending.RemoveAll(static task => task.IsCompleted);
            _pending.Add(Task.Run(() => RunAsync(peer, reason), _stopping));
        }
    }

    private async Task RunAsync(Peer peer, string reason)
    {
        try
        {
            Result<string, string> outcome = await BringUpAsync(peer, _stopping);
            if (outcome.IsSuccess)
            {
                LogBroughtUp(peer.Side.Value, reason, outcome.Value);
            }
            else
            {
                LogNotBroughtUp(peer.Side.Value, reason, outcome.Error);
            }
        }
        catch (OperationCanceledException exception) when (Stopping)
        {
            _ = exception;
        }
#pragma warning disable CA1031 // A failed start must not fault the shutdown that awaits it; the failure is logged here.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogNotBroughtUp(peer.Side.Value, reason, exception.GetType().Name);
        }
    }

    private sealed class OwnStop(int generation)
    {
        public int Generation { get; } = generation;

        public bool Exited { get; set; }
    }

    private bool Stopping => _stopped || _stopping.IsCancellationRequested;

    public void Dispose()
    {
        _stopped = true;
        lock (_pendingMutex)
        {
            EndAllWaits();
        }

        foreach (SemaphoreSlim gate in _gates.Values)
        {
            gate.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "the {Side} side runs {Running} and this leader runs {Version}: stopping it to start it again")]
    private partial void LogStale(string side, string running, string version);

    [LoggerMessage(Level = LogLevel.Information, Message = "the {Side} side stopped to take an installed build; starting it again")]
    private partial void LogUpgradeExit(string side);

    [LoggerMessage(Level = LogLevel.Information, Message = "the {Side} side exited with code {ExitCode}; waiting for its distribution to run, checking every {Seconds} s")]
    private partial void LogWaitingForDistribution(string side, int exitCode, double seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "the {Side} side was stopped and not started again; waiting for its distribution to run, checking every {Seconds} s")]
    private partial void LogWaitingAfterFailedRestart(string side, double seconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "the {Side} side's distribution is running again; starting it")]
    private partial void LogDistributionRunning(string side);

    [LoggerMessage(Level = LogLevel.Information, Message = "the {Side} side ({Reason}): {Outcome}")]
    private partial void LogBroughtUp(string side, string reason, string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side was not brought up ({Reason}): {Why}")]
    private partial void LogNotBroughtUp(string side, string reason, string why);
}
