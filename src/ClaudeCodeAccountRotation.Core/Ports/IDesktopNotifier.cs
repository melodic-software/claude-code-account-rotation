namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IDesktopNotifier
{
    Task<Result<Unit, string>> ShowAsync(string title, string body, CancellationToken cancellationToken);
}
