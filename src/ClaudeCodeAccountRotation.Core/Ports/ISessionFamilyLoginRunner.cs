using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Ports;

public enum SessionFamilyLoginErrorKind
{
    LoginInProgress,

    LimitReached,

    CouldNotStart,
}

public sealed record SessionFamilyLoginError(SessionFamilyLoginErrorKind Kind, string Message);

public interface ISessionFamilyLoginRunner
{
    Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        CancellationToken cancellationToken);

    Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        bool replace,
        CancellationToken cancellationToken) =>
        StartSessionFamilyAsync(email, familyId, cancellationToken);

    bool IsSessionFamilyLoginRunning(AccountEmail email);
}
