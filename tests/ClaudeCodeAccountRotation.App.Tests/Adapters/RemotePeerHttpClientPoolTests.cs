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
        RemotePeerConfiguration peerA = MakePeer(_peerId, "Peer A", keysA.PublicBundle.ToPinnedString(), paused: false);
        RemotePeerRegistry registry = new([peerA]);
        using RemotePeerHttpClientPool pool = new(registry);

        Result<HttpClient, string> firstDefault = pool.TryGetClient(peerA, useSyncProbeTimeout: false);
        Result<HttpClient, string> firstProbe = pool.TryGetClient(peerA, useSyncProbeTimeout: true);
        firstDefault.IsSuccess.ShouldBeTrue();
        firstProbe.IsSuccess.ShouldBeTrue();

        RemotePeerConfiguration peerB = MakePeer(_peerId, "Peer A", keysB.PublicBundle.ToPinnedString(), paused: false);
        registry.Upsert(peerB);

        await Should.ThrowAsync<ObjectDisposedException>(() => firstDefault.Value.GetAsync(new Uri("https://127.0.0.1:1/health"), Token));
        await Should.ThrowAsync<ObjectDisposedException>(() => firstProbe.Value.GetAsync(new Uri("https://127.0.0.1:1/health"), Token));

        pool.TryGetClient(peerA, useSyncProbeTimeout: false).IsFailure.ShouldBeTrue();

        Result<HttpClient, string> secondDefault = pool.TryGetClient(peerB, useSyncProbeTimeout: false);
        Result<HttpClient, string> secondProbe = pool.TryGetClient(peerB, useSyncProbeTimeout: true);
        secondDefault.IsSuccess.ShouldBeTrue();
        secondProbe.IsSuccess.ShouldBeTrue();
        ReferenceEquals(firstDefault.Value, secondDefault.Value).ShouldBeFalse();
        ReferenceEquals(firstProbe.Value, secondProbe.Value).ShouldBeFalse();
    }

    [Fact]
    public void UpsertWithOnlyLabelOrPausedChangePreservesCachedClients()
    {
        using var keys = PeerKeyMaterial.Generate();
        string pin = keys.PublicBundle.ToPinnedString();
        RemotePeerConfiguration original = MakePeer(_peerId, "Original", pin, paused: false);
        RemotePeerRegistry registry = new([original]);
        using RemotePeerHttpClientPool pool = new(registry);

        Result<HttpClient, string> defaultBefore = pool.TryGetClient(original, useSyncProbeTimeout: false);
        Result<HttpClient, string> probeBefore = pool.TryGetClient(original, useSyncProbeTimeout: true);
        defaultBefore.IsSuccess.ShouldBeTrue();
        probeBefore.IsSuccess.ShouldBeTrue();

        RemotePeerConfiguration updated = original with { Label = "Renamed", Paused = true };
        registry.Upsert(updated);

        Result<HttpClient, string> defaultAfter = pool.TryGetClient(updated, useSyncProbeTimeout: false);
        Result<HttpClient, string> probeAfter = pool.TryGetClient(updated, useSyncProbeTimeout: true);
        defaultAfter.IsSuccess.ShouldBeTrue();
        probeAfter.IsSuccess.ShouldBeTrue();
        ReferenceEquals(defaultBefore.Value, defaultAfter.Value).ShouldBeTrue();
        ReferenceEquals(probeBefore.Value, probeAfter.Value).ShouldBeTrue();
    }

    [Fact]
    public async Task RemoveDisposesCachedClientsAndFailsClosed()
    {
        using var keys = PeerKeyMaterial.Generate();
        RemotePeerConfiguration peer = MakePeer(_peerId, "Peer", keys.PublicBundle.ToPinnedString(), paused: false);
        RemotePeerRegistry registry = new([peer]);
        using RemotePeerHttpClientPool pool = new(registry);

        Result<HttpClient, string> defaultClient = pool.TryGetClient(peer, useSyncProbeTimeout: false);
        Result<HttpClient, string> probeClient = pool.TryGetClient(peer, useSyncProbeTimeout: true);
        defaultClient.IsSuccess.ShouldBeTrue();
        probeClient.IsSuccess.ShouldBeTrue();

        registry.Remove(_peerId).ShouldBeTrue();

        await Should.ThrowAsync<ObjectDisposedException>(() => defaultClient.Value.GetAsync(new Uri("https://127.0.0.1:1/health"), Token));
        await Should.ThrowAsync<ObjectDisposedException>(() => probeClient.Value.GetAsync(new Uri("https://127.0.0.1:1/health"), Token));

        pool.TryGetClient(_peerId, useSyncProbeTimeout: false).IsFailure.ShouldBeTrue();
        pool.TryGetClient(_peerId, useSyncProbeTimeout: true).IsFailure.ShouldBeTrue();
        pool.TryGetClient(peer, useSyncProbeTimeout: false).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task UnparsablePinFailsClosedAndTransportReturnsFailureWithoutUnpinnedFallback()
    {
        using var localKeys = PeerKeyMaterial.Generate();
        RemotePeerConfiguration invalidPinPeer = MakePeer(_peerId, "CorruptPin", "not-a-valid-pinned-spki", paused: false);
        RemotePeerRegistry registry = new([invalidPinPeer]);
        using RemotePeerHttpClientPool pool = new(registry);

        Result<HttpClient, string> poolResult = pool.TryGetClient(invalidPinPeer, useSyncProbeTimeout: false);
        poolResult.IsFailure.ShouldBeTrue();
        poolResult.Error.ShouldContain("invalid pinned public key", Case.Insensitive);

        var crypto = new EcdsaEcdhPeerCrypto(localKeys, registry);
        var transport = new DirectMeshHttpsTransport(
            crypto,
            (peer, useSyncProbeTimeout) => pool.TryGetClient(peer, useSyncProbeTimeout),
            registry,
            TimeProvider.System);

        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(_peerId, SideName.Windows), "GET /api/peer/v2/dashboard", ReadOnlyMemory<byte>.Empty, TimeProvider.System.GetUtcNow()),
            Token);
        response.IsFailure.ShouldBeTrue();
        response.Error.ShouldContain("no remote peer configured", Case.Insensitive);
    }

    [Fact]
    public async Task DisposedPoolFailsClosedForDirectAndTransportCalls()
    {
        using var localKeys = PeerKeyMaterial.Generate();
        using var peerKeys = PeerKeyMaterial.Generate();
        RemotePeerConfiguration peer = MakePeer(_peerId, "Peer", peerKeys.PublicBundle.ToPinnedString(), paused: false);
        RemotePeerRegistry registry = new([peer]);
        RemotePeerHttpClientPool pool = new(registry);
        var crypto = new EcdsaEcdhPeerCrypto(localKeys, registry);
        var transport = new DirectMeshHttpsTransport(
            crypto,
            (snapshot, useSyncProbeTimeout) => pool.TryGetClient(snapshot, useSyncProbeTimeout),
            registry,
            TimeProvider.System);

        pool.Dispose();

        Result<HttpClient, string> poolResult = pool.TryGetClient(peer, useSyncProbeTimeout: false);
        poolResult.IsFailure.ShouldBeTrue();
        poolResult.Error.ShouldContain("disposed", Case.Insensitive);

        Result<PeerTransportResponse, string> response = await transport.SendAsync(
            new PeerTransportRequest(new TargetId(_peerId, SideName.Windows), "GET /api/peer/v2/dashboard", ReadOnlyMemory<byte>.Empty, TimeProvider.System.GetUtcNow()),
            Token);
        response.IsFailure.ShouldBeTrue();
        response.Error.ShouldContain("disposed", Case.Insensitive);
    }

    private static RemotePeerConfiguration MakePeer(MachineId id, string label, string pinnedPublicKey, bool paused) =>
        new(
            id,
            label,
            new RemotePeerEndpoint(PeerTransportKind.DirectMesh, new Uri("https://100.64.0.10:48215"), pinnedPublicKey),
            new RemotePeerPolicy(PeerScope.FullOperator, [SideName.Windows], RemotePeerPolicy.DefaultCommitBudget),
            paused);
}
