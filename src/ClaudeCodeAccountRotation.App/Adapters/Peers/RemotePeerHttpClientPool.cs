using System.Diagnostics.CodeAnalysis;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

/// <summary>
/// Hot-reloadable cache of pinned-SPKI <see cref="HttpClient"/> instances per
/// configured remote peer, keeping separate clients for sync/telemetry probes
/// (whose timeout is governed by <see cref="DirectMeshHttpsTransport"/>'s
/// linked CTS) and longer control-plane / hand-off operations.
/// Fails closed if a peer is missing, removed, or has an unparsable SPKI pin.
/// </summary>
internal sealed class RemotePeerHttpClientPool : IDisposable
{
    public static readonly TimeSpan SyncProbeTimeout = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromSeconds(30);

    private readonly RemotePeerRegistry _registry;
    private readonly Lock _lock = new();
    private readonly Dictionary<MachineId, PeerClientPair> _clients = [];
    private bool _disposed;

    public RemotePeerHttpClientPool(RemotePeerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        _registry.Changed += OnRegistryChanged;
    }

    public Result<HttpClient, string> TryGetClient(MachineId machine, bool useSyncProbeTimeout)
    {
        RemotePeerConfiguration? peer = _registry.ForMachine(machine);
        if (peer is null)
        {
            return Result<HttpClient, string>.Failure("no remote peer configured for " + machine.Value);
        }

        return TryGetClient(peer, useSyncProbeTimeout);
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "PeerClientPair takes ownership of both HttpClients and their SocketsHttpHandlers and disposes them on eviction or pool disposal.")]
    public Result<HttpClient, string> TryGetClient(RemotePeerConfiguration peer, bool useSyncProbeTimeout)
    {
        ArgumentNullException.ThrowIfNull(peer);

        string pinned = peer.Endpoint.PinnedPublicKey;
        PeerClientPair? displaced = null;
        PeerClientPair active;
        lock (_lock)
        {
            if (_disposed)
            {
                return Result<HttpClient, string>.Failure("remote peer HTTP client pool has been disposed");
            }

            RemotePeerConfiguration? current = _registry.ForMachine(peer.Machine);
            if (current is not null
                && string.Equals(current.Endpoint.PinnedPublicKey, pinned, StringComparison.Ordinal)
                && _clients.TryGetValue(peer.Machine, out PeerClientPair? existing)
                && string.Equals(existing.PinnedPublicKey, pinned, StringComparison.Ordinal))
            {
                return Result<HttpClient, string>.Success(useSyncProbeTimeout ? existing.ProbeClient : existing.DefaultClient);
            }

            Result<PeerPublicKeyBundle, string> parsed = PeerPublicKeyBundle.ParsePinned(pinned);
            if (parsed.IsFailure)
            {
                return Result<HttpClient, string>.Failure("invalid pinned public key for peer " + peer.Machine.Value + ": " + parsed.Error);
            }

            byte[] expectedSigningSpki;
            try
            {
                expectedSigningSpki = Convert.FromBase64String(parsed.Value.SigningSpkiBase64);
            }
            catch (FormatException)
            {
                return Result<HttpClient, string>.Failure("invalid pinned signing SPKI encoding for peer " + peer.Machine.Value);
            }

            if (expectedSigningSpki.Length == 0)
            {
                return Result<HttpClient, string>.Failure("pinned signing SPKI for peer " + peer.Machine.Value + " is empty");
            }

            if (current is null)
            {
                return Result<HttpClient, string>.Failure("no remote peer configured for " + peer.Machine.Value);
            }

            if (!string.Equals(current.Endpoint.PinnedPublicKey, pinned, StringComparison.Ordinal))
            {
                return Result<HttpClient, string>.Failure("pinned public key for peer " + peer.Machine.Value + " changed concurrently; retry request");
            }

            _clients.TryGetValue(peer.Machine, out displaced);
            active = new PeerClientPair(
                pinned,
                CreateClient(DirectMeshHttpsTransport.CreatePrimaryHandler(expectedSigningSpki), DefaultOperationTimeout),
                CreateClient(DirectMeshHttpsTransport.CreatePrimaryHandler(expectedSigningSpki), Timeout.InfiniteTimeSpan));
            _clients[peer.Machine] = active;
        }

        displaced?.Dispose();
        return Result<HttpClient, string>.Success(useSyncProbeTimeout ? active.ProbeClient : active.DefaultClient);
    }

    public void Invalidate(MachineId? machine = null)
    {
        List<PeerClientPair> toDispose = [];
        lock (_lock)
        {
            if (machine is MachineId specific)
            {
                if (_clients.Remove(specific, out PeerClientPair? pair))
                {
                    toDispose.Add(pair);
                }
            }
            else
            {
                toDispose.AddRange(_clients.Values);
                _clients.Clear();
            }
        }

        foreach (PeerClientPair pair in toDispose)
        {
            pair.Dispose();
        }
    }

    public void Dispose()
    {
        List<PeerClientPair> toDispose = [];
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _registry.Changed -= OnRegistryChanged;
            toDispose.AddRange(_clients.Values);
            _clients.Clear();
        }

        foreach (PeerClientPair pair in toDispose)
        {
            pair.Dispose();
        }
    }

    private void OnRegistryChanged(MachineId? machine)
    {
        List<PeerClientPair> toDispose = [];
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            if (machine is MachineId specific)
            {
                RemotePeerConfiguration? current = _registry.ForMachine(specific);
                if (_clients.TryGetValue(specific, out PeerClientPair? existing)
                    && (current is null
                        || !string.Equals(existing.PinnedPublicKey, current.Endpoint.PinnedPublicKey, StringComparison.Ordinal)))
                {
                    _clients.Remove(specific);
                    toDispose.Add(existing);
                }
            }
            else
            {
                List<MachineId> stale = [];
                foreach ((MachineId id, PeerClientPair existing) in _clients)
                {
                    RemotePeerConfiguration? current = _registry.ForMachine(id);
                    if (current is null
                        || !string.Equals(existing.PinnedPublicKey, current.Endpoint.PinnedPublicKey, StringComparison.Ordinal))
                    {
                        stale.Add(id);
                        toDispose.Add(existing);
                    }
                }

                foreach (MachineId id in stale)
                {
                    _clients.Remove(id);
                }
            }
        }

        foreach (PeerClientPair pair in toDispose)
        {
            pair.Dispose();
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "HttpClient takes ownership of the SocketsHttpHandler via disposeHandler: true.")]
    private static HttpClient CreateClient(SocketsHttpHandler handler, TimeSpan timeout) =>
        new(handler, disposeHandler: true) { Timeout = timeout };

    private sealed class PeerClientPair(string pinnedPublicKey, HttpClient defaultClient, HttpClient probeClient) : IDisposable
    {
        public string PinnedPublicKey { get; } = pinnedPublicKey;

        public HttpClient DefaultClient { get; } = defaultClient;

        public HttpClient ProbeClient { get; } = probeClient;

        public void Dispose()
        {
            DefaultClient.Dispose();
            ProbeClient.Dispose();
        }
    }
}
