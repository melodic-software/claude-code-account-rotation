using System.Diagnostics.CodeAnalysis;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

internal enum PeerClientTimeoutProfile
{
    SyncProbe,

    Standard,

    LongMutation,
}

internal sealed class RemotePeerHttpClientPool : IDisposable
{
    public static readonly TimeSpan SyncProbeTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultOperationTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan LongMutationTimeout = TimeSpan.FromSeconds(90);

    private readonly RemotePeerRegistry _registry;
    private readonly Lock _lock = new();
    private readonly Dictionary<MachineId, PeerClientBundle> _clients = [];
    private bool _disposed;

    public RemotePeerHttpClientPool(RemotePeerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        _registry.Changed += OnRegistryChanged;
    }

    public Result<HttpClient, string> TryGetClient(MachineId machine, bool useSyncProbeTimeout) =>
        TryGetClient(machine, useSyncProbeTimeout ? PeerClientTimeoutProfile.SyncProbe : PeerClientTimeoutProfile.Standard);

    public Result<HttpClient, string> TryGetClient(MachineId machine, PeerClientTimeoutProfile profile)
    {
        RemotePeerConfiguration? peer = _registry.ForMachine(machine);
        if (peer is null)
        {
            return Result<HttpClient, string>.Failure("no remote peer configured for " + machine.Value);
        }

        return TryGetClient(peer, profile);
    }

    public Result<HttpClient, string> TryGetClient(RemotePeerConfiguration peer, bool useSyncProbeTimeout) =>
        TryGetClient(peer, useSyncProbeTimeout ? PeerClientTimeoutProfile.SyncProbe : PeerClientTimeoutProfile.Standard);

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "PeerClientBundle takes ownership of all HttpClients and their SocketsHttpHandlers and disposes them on eviction or pool disposal.")]
    public Result<HttpClient, string> TryGetClient(RemotePeerConfiguration peer, PeerClientTimeoutProfile profile)
    {
        ArgumentNullException.ThrowIfNull(peer);

        string pinned = peer.Endpoint.PinnedPublicKey;
        PeerClientBundle? displaced = null;
        PeerClientBundle active;
        lock (_lock)
        {
            if (_disposed)
            {
                return Result<HttpClient, string>.Failure("remote peer HTTP client pool has been disposed");
            }

            RemotePeerConfiguration? current = _registry.ForMachine(peer.Machine);
            if (current is not null
                && string.Equals(current.Endpoint.PinnedPublicKey, pinned, StringComparison.Ordinal)
                && _clients.TryGetValue(peer.Machine, out PeerClientBundle? existing)
                && string.Equals(existing.PinnedPublicKey, pinned, StringComparison.Ordinal))
            {
                return Result<HttpClient, string>.Success(existing.For(profile));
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
            active = new PeerClientBundle(
                pinned,
                CreateClient(DirectMeshHttpsTransport.CreatePrimaryHandler(expectedSigningSpki), DefaultOperationTimeout),
                CreateClient(DirectMeshHttpsTransport.CreatePrimaryHandler(expectedSigningSpki), Timeout.InfiniteTimeSpan),
                CreateClient(DirectMeshHttpsTransport.CreatePrimaryHandler(expectedSigningSpki), LongMutationTimeout));
            _clients[peer.Machine] = active;
        }

        displaced?.Dispose();
        return Result<HttpClient, string>.Success(active.For(profile));
    }

    public void Dispose()
    {
        List<PeerClientBundle> toDispose = [];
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

        foreach (PeerClientBundle pair in toDispose)
        {
            pair.Dispose();
        }
    }

    private void OnRegistryChanged(MachineId? machine)
    {
        List<PeerClientBundle> toDispose = [];
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            foreach ((MachineId id, PeerClientBundle existing) in _clients)
            {
                if ((machine is null || id == machine)
                    && !string.Equals(existing.PinnedPublicKey, _registry.ForMachine(id)?.Endpoint.PinnedPublicKey, StringComparison.Ordinal))
                {
                    _clients.Remove(id);
                    toDispose.Add(existing);
                }
            }
        }

        foreach (PeerClientBundle pair in toDispose)
        {
            pair.Dispose();
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "HttpClient takes ownership of the SocketsHttpHandler via disposeHandler: true.")]
    private static HttpClient CreateClient(SocketsHttpHandler handler, TimeSpan timeout) =>
        new(handler, disposeHandler: true) { Timeout = timeout };

    private sealed class PeerClientBundle(
        string pinnedPublicKey,
        HttpClient defaultClient,
        HttpClient probeClient,
        HttpClient mutationClient) : IDisposable
    {
        public string PinnedPublicKey { get; } = pinnedPublicKey;

        public HttpClient For(PeerClientTimeoutProfile profile) => profile switch
        {
            PeerClientTimeoutProfile.SyncProbe => probeClient,
            PeerClientTimeoutProfile.LongMutation => mutationClient,
            _ => defaultClient,
        };

        public void Dispose()
        {
            defaultClient.Dispose();
            probeClient.Dispose();
            mutationClient.Dispose();
        }
    }
}
