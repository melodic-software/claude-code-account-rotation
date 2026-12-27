using System.Threading.Channels;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;

namespace ClaudeCodeAccountRotation.App.Fleet;

internal sealed class PeerSyncTrigger : IPeerSyncNotifier
{
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void NotifyLocalMutation() => _signals.Writer.TryWrite(true);

    public async ValueTask WaitForSignalAsync(CancellationToken cancellationToken)
    {
        if (await _signals.Reader.WaitToReadAsync(cancellationToken))
        {
            _ = DrainPending();
        }
    }

    public bool TryConsume() => _signals.Reader.TryRead(out _);

    public int DrainPending()
    {
        int drained = 0;
        while (_signals.Reader.TryRead(out _))
        {
            drained++;
        }

        return drained;
    }
}
