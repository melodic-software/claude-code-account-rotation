using System.Threading.Channels;

namespace ClaudeCodeAccountRotation.App.Fleet.Sync;

/// <summary>
/// Non-blocking mutation signal consumed by <see cref="PeerSyncWorker"/> to
/// coalesce bursts of local roster, usage, or switch changes into an immediate
/// debounced peer sync without introducing circular or forbidden dependencies.
/// </summary>
internal sealed class PeerSyncTrigger
{
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void NotifyLocalMutation() => _signals.Writer.TryWrite(true);

    public ValueTask WaitForSignalAsync(CancellationToken cancellationToken) =>
        WaitAsync(cancellationToken);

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

    private async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        if (await _signals.Reader.WaitToReadAsync(cancellationToken))
        {
            _ = DrainPending();
        }
    }
}
