using System.Security.Cryptography;
using System.Text;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>Client contract for one peer participating in a two-phase fleet drain.</summary>
internal interface IPeerDrainClient
{
    string Name { get; }

    Task<Result<PeerDrainPrepareResult, string>> PrepareAsync(CancellationToken cancellationToken);

    Task<Result<PeerDrainCommitResult, string>> CommitAsync(string token, CancellationToken cancellationToken);

    Task<Result<Unit, string>> CancelAsync(string token, CancellationToken cancellationToken);
}

/// <summary>
/// Two-phase prepare/commit/cancel drain coordinator for this host.
/// Phase 1 acquires <see cref="CredentialMutationGate"/>, verifies no journals
/// are open without mutating them, closes AssignJobs admission, and issues a
/// bounded drain lease token backed by an active expiry timer. Phase 2 commits
/// shutdown only on a matching active token.
/// </summary>
internal sealed class PeerDrainCoordinator : IDisposable
{
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(30);

    private readonly CredentialMutationGate _gate;
    private readonly Func<CancellationToken, Task<bool>> _isJournalOpen;
    private readonly AssignJobs? _assignJobs;
    private readonly TimeProvider _clock;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private readonly Lock _leaseLock = new();

    private ActiveLease? _lease;
    private bool _disposed;

    public PeerDrainCoordinator(
        CredentialMutationGate gate,
        Func<CancellationToken, Task<bool>> isJournalOpen,
        AssignJobs? assignJobs,
        TimeProvider clock,
        IHostApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(isJournalOpen);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(lifetime);
        _gate = gate;
        _isJournalOpen = isJournalOpen;
        _assignJobs = assignJobs;
        _clock = clock;
        _lifetime = lifetime;
    }

    public TimeSpan LeaseDuration { get; init; } = DefaultLeaseDuration;

    public async Task<PeerDrainPrepareResult> PrepareAsync(CancellationToken cancellationToken)
    {
        await _prepareGate.WaitAsync(cancellationToken);
        try
        {
            lock (_leaseLock)
            {
                ExpireStaleLeaseLocked();
                if (_lease is not null)
                {
                    return new PeerDrainPrepareResult(false, null, "another drain is already prepared");
                }
            }

            IDisposable? permit = null;
            try
            {
                try
                {
                    permit = await _gate.AcquireAsync(TimeSpan.Zero, cancellationToken);
                }
                catch (TimeoutException)
                {
                    return new PeerDrainPrepareResult(false, null, "another credential change is in progress");
                }

                if (await _isJournalOpen(cancellationToken))
                {
                    return new PeerDrainPrepareResult(false, null, "a switch or import is in flight");
                }

                AssignJobs? closed = null;
                if (_assignJobs is not null)
                {
                    if (!_assignJobs.TryCloseAdmission())
                    {
                        return new PeerDrainPrepareResult(false, null, "an assign job is running");
                    }

                    closed = _assignJobs;
                }

                string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
                DateTimeOffset expiresAt = _clock.GetUtcNow() + LeaseDuration;
                ITimer timer = _clock.CreateTimer(OnLeaseExpired, token, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                lock (_leaseLock)
                {
                    if (_disposed)
                    {
                        timer.Dispose();
                        closed?.ReopenAdmission();
                        return new PeerDrainPrepareResult(false, null, "drain coordinator is disposed");
                    }

                    _lease = new ActiveLease(token, permit, expiresAt, closed, timer);
                    permit = null;
                }

                _ = timer.Change(LeaseDuration, Timeout.InfiniteTimeSpan);
                return new PeerDrainPrepareResult(true, token, "prepared");
            }
            finally
            {
                permit?.Dispose();
            }
        }
        finally
        {
            _prepareGate.Release();
        }
    }

    public Task<PeerDrainCommitResult> CommitAsync(
        string token,
        Action<Action>? scheduleStop,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(token))
        {
            return Task.FromResult(new PeerDrainCommitResult(false, "drain token is required"));
        }

        ActiveLease? matched;
        lock (_leaseLock)
        {
            ExpireStaleLeaseLocked();
            if (_lease is not ActiveLease lease || !TokenEquals(lease.Token, token))
            {
                return Task.FromResult(new PeerDrainCommitResult(false, "no matching prepared drain lease"));
            }

            _lease = null;
            matched = lease;
        }

        matched.Timer.Dispose();
        Action stopAction = () =>
        {
            _lifetime.StopApplication();
            matched.Permit.Dispose();
        };

        if (scheduleStop is not null)
        {
            scheduleStop(stopAction);
        }
        else
        {
            stopAction();
        }

        return Task.FromResult(new PeerDrainCommitResult(true, "stopping"));
    }

    public Task<bool> CancelAsync(string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(token))
        {
            return Task.FromResult(false);
        }

        ActiveLease? released = null;
        lock (_leaseLock)
        {
            ExpireStaleLeaseLocked();
            if (_lease is ActiveLease lease && TokenEquals(lease.Token, token))
            {
                _lease = null;
                released = lease;
            }
        }

        if (released is null)
        {
            return Task.FromResult(false);
        }

        ReleaseLeaseResources(released);
        return Task.FromResult(true);
    }

    /// <summary>
    /// Orchestrates two-phase drain across multiple peers: prepares every peer
    /// first, cancelling all prepared leases if any peer refuses, and commits
    /// shutdown only once all peers are ready.
    /// </summary>
    public static async Task<Result<IReadOnlyList<string>, string>> DrainPeersAsync(
        IReadOnlyList<IPeerDrainClient> peers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peers);
        List<(IPeerDrainClient Peer, string Token)> prepared = [];
        List<string> results = [];

        foreach (IPeerDrainClient peer in peers)
        {
            Result<PeerDrainPrepareResult, string> answer = await peer.PrepareAsync(cancellationToken);
            if (answer.IsFailure)
            {
                await CancelPreparedAsync(prepared, CancellationToken.None);
                return Result<IReadOnlyList<string>, string>.Failure("peer " + peer.Name + " could not prepare drain: " + answer.Error);
            }

            if (!answer.Value.Ready || string.IsNullOrWhiteSpace(answer.Value.Token))
            {
                await CancelPreparedAsync(prepared, CancellationToken.None);
                return Result<IReadOnlyList<string>, string>.Failure("peer " + peer.Name + " refused drain: " + answer.Value.Detail);
            }

            prepared.Add((peer, answer.Value.Token));
        }

        foreach ((IPeerDrainClient peer, string token) in prepared)
        {
            Result<PeerDrainCommitResult, string> committed = await peer.CommitAsync(token, CancellationToken.None);
            if (committed.IsFailure || !committed.Value.Stopped)
            {
                string detail = committed.IsFailure ? committed.Error : committed.Value.Detail;
                results.Add(peer.Name + ": " + detail);
            }
            else
            {
                results.Add(peer.Name + ": stopped");
            }
        }

        return Result<IReadOnlyList<string>, string>.Success(results);
    }

    public void Dispose()
    {
        ActiveLease? active;
        lock (_leaseLock)
        {
            _disposed = true;
            active = _lease;
            _lease = null;
        }

        if (active is not null)
        {
            ReleaseLeaseResources(active);
        }

        _prepareGate.Dispose();
    }

    private void OnLeaseExpired(object? state)
    {
        if (state is not string token)
        {
            return;
        }

        ActiveLease? expired = null;
        lock (_leaseLock)
        {
            if (!_disposed && _lease is ActiveLease lease && TokenEquals(lease.Token, token))
            {
                _lease = null;
                expired = lease;
            }
        }

        if (expired is not null)
        {
            ReleaseLeaseResources(expired);
        }
    }

    private void ExpireStaleLeaseLocked()
    {
        if (_lease is ActiveLease lease && _clock.GetUtcNow() >= lease.ExpiresAt)
        {
            _lease = null;
            ReleaseLeaseResources(lease);
        }
    }

    private static void ReleaseLeaseResources(ActiveLease lease)
    {
        lease.Timer.Dispose();
        lease.ClosedAdmission?.ReopenAdmission();
        lease.Permit.Dispose();
    }

    private static async Task CancelPreparedAsync(List<(IPeerDrainClient Peer, string Token)> prepared, CancellationToken cancellationToken)
    {
        foreach ((IPeerDrainClient peer, string token) in prepared)
        {
            _ = await peer.CancelAsync(token, cancellationToken);
        }
    }

    private static bool TokenEquals(string expected, string actual)
    {
        byte[] left = Encoding.UTF8.GetBytes(expected);
        byte[] right = Encoding.UTF8.GetBytes(actual);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private sealed record ActiveLease(
        string Token,
        IDisposable Permit,
        DateTimeOffset ExpiresAt,
        AssignJobs? ClosedAdmission,
        ITimer Timer);
}
