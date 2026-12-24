namespace ClaudeCodeAccountRotation.Core.Quota;

/// <summary>
/// Structured diagnostic reason explaining why an account's usage could not be
/// refreshed during a pass. Serialized in canonical <c>snake_case</c> on JSON
/// APIs and OTel telemetry; UI layers map it to plain-English copy.
/// </summary>
public enum RefreshFailureReason
{
    None,
    SessionWillRefresh,
    HeldElsewhere,
    LoginDead,
    LoginPresumedDead,
    RateLimited,
    Paused,
    NeedsLogin,
    BudgetRefused,
    Stranded,
    Lost,
    TokenRefreshFailed,
    ReadFailed,
    Skipped,
}

/// <summary>Canonical wire helpers for <see cref="RefreshFailureReason"/>.</summary>
public static class RefreshFailureReasons
{
    public static string? ToWireCode(RefreshFailureReason reason) => reason switch
    {
        RefreshFailureReason.None => null,
        RefreshFailureReason.SessionWillRefresh => "session_will_refresh",
        RefreshFailureReason.HeldElsewhere => "held_elsewhere",
        RefreshFailureReason.LoginDead => "login_dead",
        RefreshFailureReason.LoginPresumedDead => "login_presumed_dead",
        RefreshFailureReason.RateLimited => "rate_limited",
        RefreshFailureReason.Paused => "paused",
        RefreshFailureReason.NeedsLogin => "needs_login",
        RefreshFailureReason.BudgetRefused => "budget_refused",
        RefreshFailureReason.Stranded => "stranded",
        RefreshFailureReason.Lost => "lost",
        RefreshFailureReason.TokenRefreshFailed => "token_refresh_failed",
        RefreshFailureReason.ReadFailed => "read_failed",
        RefreshFailureReason.Skipped => "skipped",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };
}
