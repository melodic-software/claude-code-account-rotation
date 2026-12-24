using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public sealed class RemotePeerHttpClientPoolTests
{
    private static readonly MachineId _peerId = MachineId.Parse("peer-01").Value;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UpsertWithChangedPinnedPublicKeyDisposesOldClientsAndRebuildsNewOnes()
    {
        using var keysA = PeerKeyMaterial.Generate();
        using var keysB = PeerKeyMaterial.Generate();
        RemotePeerConfiguration peerA = MakePeer("Peer A", keysA.PublicBundle.ToPinnedString());
        RemotePeerRegistry registry = new([peerA]);
        using RemotePeerHttpClientPool pool = new(registry);

        (HttpClient firstDefault, HttpClient firstProbe) = ClientPair(pool, peerA);

        RemotePeerConfiguration peerB = MakePeer("Peer A", keysB.PublicBundle.ToPinnedString());
        registry.Upsert(peerB);

        await Should.ThrowAsync<ObjectDisposedException>(() => firstDefault.GetAsync(new Uri("https://127.0.0.1:1/health"), Token));
        await Should.ThrowAsync<ObjectDisposedException>(() => firstProbe.GetAsync(new Uri("https://127.0.0.1:1/health"), Token));

        pool.TryGetClient(peerA, useSyncProbeTimeout: false).IsFailure.ShouldBeTrue();

        (HttpClient secondDefault, HttpClient secondProbe) = ClientPair(pool, peerB);
        ReferenceEquals(firstDefault, secondDefault).ShouldBeFalse();
        ReferenceEquals(firstProbe, secondProbe).ShouldBeFalse();
    }

    [Fact]
    public void UpsertWithOnlyLabelOrPausedChangePreservesCachedClients()
    {
        using var keys = PeerKeyMaterial.Generate();
        string pin = keys.PublicBundle.ToPinnedString();
        RemotePeerConfiguration original = MakePeer("Original", pin);
        RemotePeerRegistry registry = new([original]);
        using RemotePeerHttpClientPool pool = new(registry);

        (HttpClient defaultBefore, HttpClient probeBefore) = ClientPair(pool, original);

        RemotePeerConfiguration updated = original with { Label = "Renamed", Paused = true };
        registry.Upsert(updated);

        (HttpClient defaultAfter, HttpClient probeAfter) = ClientPair(pool, updated);
        ReferenceEquals(defaultBefore, defaultAfter).ShouldBeTrue();
        ReferenceEquals(probeBefore, probeAfter).ShouldBeTrue();
    }

    [Fact]
    public async Task RemoveDisposesCachedClientsAndFailsClosed()
    {
        using var keys = PeerKeyMaterial.Generate();
        RemotePeerConfiguration peer = MakePeer("Peer", keys.PublicBundle.ToPinnedString());
        RemotePeerRegistry registry = new([peer]);
        using RemotePeerHttpClientPool pool = new(registry);

        (HttpClient defaultClient, HttpClient probeClient) = ClientPair(pool, peer);

        registry.Remove(_peerId).ShouldBeTrue();

        await Should.ThrowAsync<ObjectDisposedException>(() => defaultClient.GetAsync(new Uri("https://127.0.0.1:1/health"), Token));
        await Should.ThrowAsync<ObjectDisposedException>(() => probeClient.GetAsync(new Uri("https://127.0.0.1:1/health"), Token));

        pool.TryGetClient(_peerId, useSyncProbeTimeout: false).IsFailure.ShouldBeTrue();
        pool.TryGetClient(_peerId, useSyncProbeTimeout: true).IsFailure.ShouldBeTrue();
        pool.TryGetClient(peer, useSyncProbeTimeout: false).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task UnparsablePinFailsClosedAndTransportReturnsFailureWithoutUnpinnedFallback()
    {
        using var localKeys = PeerKeyMaterial.Generate();
        RemotePeerConfiguration invalidPinPeer = MakePeer("CorruptPin", "not-a-valid-pinned-spki");
        RemotePeerRegistry registry = new([invalidPinPeer]);
        using RemotePeerHttpClientPool pool = new(registry);

        Result<HttpClient, string> poolResult = pool.TryGetClient(invalidPinPeer, useSyncProbeTimeout: false);
        poolResult.IsFailure.ShouldBeTrue();
        poolResult.Error.ShouldContain("invalid pinned public key", Case.Insensitive);

        Result<PeerTransportResponse, string> response = await SendDashboardAsync(pool, registry, localKeys);
        response.IsFailure.ShouldBeTrue();
        response.Error.ShouldContain("no remote peer configured", Case.Insensitive);
    }

    [Fact]
    public async Task DisposedPoolFailsClosedForDirectAndTransportCalls()
    {
        using var localKeys = PeerKeyMaterial.Generate();
        using var peerKeys = PeerKeyMaterial.Generate();
        RemotePeerConfiguration peer = MakePeer("Peer", peerKeys.PublicBundle.ToPinnedString());
        RemotePeerRegistry registry = new([peer]);
        RemotePeerHttpClientPool pool = new(registry);
        pool.Dispose();

        Result<HttpClient, string> poolResult = pool.TryGetClient(peer, useSyncProbeTimeout: false);
        poolResult.IsFailure.ShouldBeTrue();
        poolResult.Error.ShouldContain("disposed", Case.Insensitive);

        Result<PeerTransportResponse, string> response = await SendDashboardAsync(pool, registry, localKeys);
        response.IsFailure.ShouldBeTrue();
        response.Error.ShouldContain("disposed", Case.Insensitive);
    }

    private static (HttpClient Default, HttpClient Probe) ClientPair(RemotePeerHttpClientPool pool, RemotePeerConfiguration peer)
    {
        Result<HttpClient, string> defaultClient = pool.TryGetClient(peer, useSyncProbeTimeout: false);
        Result<HttpClient, string> probeClient = pool.TryGetClient(peer, useSyncProbeTimeout: true);
        defaultClient.IsSuccess.ShouldBeTrue();
        probeClient.IsSuccess.ShouldBeTrue();
        return (defaultClient.Value, probeClient.Value);
    }

    private static async Task<Result<PeerTransportResponse, string>> SendDashboardAsync(RemotePeerHttpClientPool pool, RemotePeerRegistry registry, PeerKeyMaterial localKeys)
    {
        var crypto = new EcdsaEcdhPeerCrypto(localKeys, registry);
        var transport = new DirectMeshHttpsTransport(crypto, (peer, useSyncProbeTimeout) => pool.TryGetClient(peer, useSyncProbeTimeout), registry, TimeProvider.System);
        return await transport.SendAsync(
            new PeerTransportRequest(new TargetId(_peerId, SideName.Windows), "GET /api/peer/dashboard", ReadOnlyMemory<byte>.Empty, TimeProvider.System.GetUtcNow()),
            Token);
    }

    private static RemotePeerConfiguration MakePeer(string label, string pinnedPublicKey) =>
        new(
            _peerId,
            label,
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://100.64.0.10:48215"), pinnedPublicKey),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget),
            Paused: false);
}
