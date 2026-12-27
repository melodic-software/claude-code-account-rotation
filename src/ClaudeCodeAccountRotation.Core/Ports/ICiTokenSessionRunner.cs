using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Ports;

public sealed record RoleTarget(CiRole Role, SecretTarget Token, SecretTarget? Key);

public sealed record CiTokenRequest(AccountEmail Email, IReadOnlyList<RoleTarget> Roles)
{
    public CiTokenRequest(AccountEmail email, CiTokenSecret secret, OrgSecretVisibility? visibility, IReadOnlyList<string> repositories)
        : this(email, [new RoleTarget(CiRole.FromTokenSecret(secret), new SecretTarget(secret, visibility, repositories), Key: null)])
    {
    }
}

public interface ICiTokenSessionRunner
{
    Task<Result<LoginSession, string>> StartAsync(CiTokenRequest request, CancellationToken cancellationToken);

    Task<Result<LoginSession, string>> StartAsync(CiTokenRequest request, bool replace, CancellationToken cancellationToken) =>
        StartAsync(request, cancellationToken);

    Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken);

    LoginSession? Cancel(LoginSessionId id);

    LoginSession? Status(LoginSessionId id);
}
