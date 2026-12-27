using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.Core.Ports;

public enum AdminApiFailureKind
{
    Unavailable,

    RateLimited,

    Failed,
}

public sealed record AdminApiFailure(AdminApiFailureKind Kind, string Message);

public interface IAdminApiKeysClient
{
    Task<Result<IReadOnlyList<ListedApiKey>, AdminApiFailure>> ListAsync(string adminKey, CancellationToken cancellationToken);
}
