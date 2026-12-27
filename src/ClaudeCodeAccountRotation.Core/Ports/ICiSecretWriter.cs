using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.Core.Ports;

public enum OrgSecretVisibility
{
    Private,
    All,
    Selected,
}

public sealed record SecretTarget(CiTokenSecret Secret, OrgSecretVisibility? Visibility, IReadOnlyList<string> Repositories);

public sealed record SecretScopeOptions(OrgSecretVisibility? Visibility = null, IReadOnlyList<string>? Repositories = null)
{
    public static SecretScopeOptions None { get; } = new();
}

public interface ICiSecretWriter
{
    const string RateLimitMessage =
        "GitHub's API rate limit was reached, so this write and every one after it was stopped and nothing retried them. Wait for the limit to reset, then try again.";

    bool IsAvailable => true;

    Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken);

    Task<Result<Unit, string>> SetAsync(
        CiTokenSecret secret,
        OrgSecretVisibility? visibility,
        IReadOnlyList<string> repositories,
        string value,
        CancellationToken cancellationToken);
}
