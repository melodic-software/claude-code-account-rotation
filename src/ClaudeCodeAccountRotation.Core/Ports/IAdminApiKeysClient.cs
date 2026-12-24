namespace ClaudeCodeAccountRotation.Core.Ports;

public sealed record ListedApiKey(string Id, string Name, string Status, string? PartialKeyHint, DateTimeOffset? ExpiresAt);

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
