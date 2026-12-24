using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record Peer(IPeerRotationInstance Instance, IPeerProcessHost? Host, string StorePathFromPeer)
{
    public SideName Side => Instance.Side;

    public string InPeerNamespace(string nativeMailboxPath) =>
        StorePathFromPeer.TrimEnd('/', '\\')
        + "/" + Adapters.FileSystem.FileSystemCredentialPairStore.TransitDirectoryName
        + "/" + Side.Value
        + "/" + Path.GetFileName(nativeMailboxPath);
}

internal sealed class PeerRegistry(IReadOnlyList<Peer> peers) : IDisposable
{
    public IReadOnlyList<Peer> All { get; } = peers;

    public Peer? For(SideName side) => All.FirstOrDefault(peer => peer.Side == side);

    public void Dispose()
    {
        foreach (Peer peer in All)
        {
            (peer.Host as IDisposable)?.Dispose();
        }
    }
}
