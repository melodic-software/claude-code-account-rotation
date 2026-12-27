using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Peers;

public interface IPeerProcessHost
{
    SideName Side { get; }

    bool IsRunning { get; }

    int Generation { get; }

    Task<Result<Unit, string>> StartAsync(CancellationToken cancellationToken);

    Task<bool> IsDistributionRunningAsync(CancellationToken cancellationToken);

    event EventHandler<PeerExitedEventArgs>? Exited;
}
