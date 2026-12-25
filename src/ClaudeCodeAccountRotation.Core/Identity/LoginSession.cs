namespace ClaudeCodeAccountRotation.Core.Identity;

public readonly record struct LoginSessionId(string Value)
{
    public static LoginSessionId New() => new(Guid.NewGuid().ToString("N"));

    public override string ToString() => Value;
}

public enum LoginSessionState
{
    Pending,
    Completed,
    Failed,
    Expired,
    Cancelled,
}

public sealed record LoginSession(
    LoginSessionId Id,
    AccountEmail Email,
    Uri? SignInUrl,
    LoginSessionState State,
    string? Message,
    DateTimeOffset ExpiresAt,
    SessionFamilyId? SessionFamily = null);
