namespace ClaudeCodeAccountRotation.Core.Quota;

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

public static class RefreshFailureReasons
{
    public static bool DisqualifiesRotation(RefreshFailureReason reason) => reason is
        RefreshFailureReason.ReadFailed
        or RefreshFailureReason.LoginDead
        or RefreshFailureReason.LoginPresumedDead
        or RefreshFailureReason.Stranded
        or RefreshFailureReason.Lost
        or RefreshFailureReason.TokenRefreshFailed
        or RefreshFailureReason.NeedsLogin;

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
