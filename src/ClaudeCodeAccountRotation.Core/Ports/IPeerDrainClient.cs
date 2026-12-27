using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IPeerDrainClient
{
    string Name { get; }

    Task<Result<PeerDrainPrepareResult, string>> PrepareAsync(CancellationToken cancellationToken);

    Task<Result<PeerDrainCommitResult, string>> CommitAsync(string token, CancellationToken cancellationToken);

    Task<Result<Unit, string>> CancelAsync(string token, CancellationToken cancellationToken);
}
