using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Ports;

/// <summary>Categorizes why a secondary session-family login could not be started.</summary>
public enum SessionFamilyLoginErrorKind
{
    /// <summary>Another login is already running for that account or target slot.</summary>
    LoginInProgress,

    /// <summary>The account has already reached the maximum number of session families.</summary>
    LimitReached,

    /// <summary>The CLI process could not be started or the target slot is unavailable.</summary>
    CouldNotStart,
}

/// <summary>Structured failure returned when starting a secondary session-family login.</summary>
public sealed record SessionFamilyLoginError(SessionFamilyLoginErrorKind Kind, string Message);

/// <summary>
/// Starts an independent <c>claude auth login</c> into an isolated staging
/// directory to mint an additional single-holder OAuth session family without
/// disturbing any already-live session family on Windows or WSL.
/// </summary>
public interface ISessionFamilyLoginRunner
{
    /// <summary>
    /// Starts a login for <paramref name="email"/> targeting a new secondary
    /// session family. When <paramref name="familyId"/> is null, the next free
    /// family id is allocated atomically under the credential mutation gate.
    /// The returned <see cref="LoginSession"/> shares code submission and
    /// status polling via <see cref="ILoginSessionRunner"/>.
    /// </summary>
    Task<Result<LoginSession, SessionFamilyLoginError>> StartSessionFamilyAsync(
        AccountEmail email,
        SessionFamilyId? familyId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether a secondary session-family login is currently running for
    /// <paramref name="email"/>.
    /// </summary>
    bool IsSessionFamilyLoginRunning(AccountEmail email);
}
