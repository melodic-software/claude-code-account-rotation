using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Ports;

public interface ILoginSessionRunner
{
    Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, CancellationToken cancellationToken);

    Task<Result<LoginSession, string>> StartAsync(AccountEmail email, string folderPath, bool replace, CancellationToken cancellationToken) =>
        StartAsync(email, folderPath, cancellationToken);

    Task<Result<LoginSession, string>> SubmitCodeAsync(LoginSessionId id, string code, CancellationToken cancellationToken);

    LoginSession? Cancel(LoginSessionId id);

    LoginSession? Status(LoginSessionId id);

    bool IsRunningAgainst(string folderPath);
}
