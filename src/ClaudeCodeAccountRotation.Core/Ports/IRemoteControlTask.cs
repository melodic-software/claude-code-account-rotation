namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IRemoteControlTask
{
    string? Name { get; }

    Task<Result<bool, string>> IsRunningAsync(CancellationToken cancellationToken);

    Task<Result<Unit, string>> RestartAsync(bool startIfStopped, CancellationToken cancellationToken);
}
