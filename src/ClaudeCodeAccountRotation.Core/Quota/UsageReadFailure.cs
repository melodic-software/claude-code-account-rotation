namespace ClaudeCodeAccountRotation.Core.Quota;

public enum UsageReadFailureKind
{
    Transport,

    Unauthorized,

    RateLimited,

    MalformedBody,

    LoginRejected,

    RefreshBadRequest,
}

public sealed record UsageReadFailure(UsageReadFailureKind Kind, string Detail, TimeSpan? RetryAfter = null);
