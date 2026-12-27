namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IFollowerInstanceTokenReader
{
    Task<Result<string, string>> ReadAsync(CancellationToken cancellationToken);
}
