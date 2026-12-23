using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IBrowserProfileReader
{
    Task<IReadOnlyList<BrowserProfile>> ReadAsync(CancellationToken cancellationToken);
}
