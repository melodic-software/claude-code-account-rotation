namespace ClaudeCodeAccountRotation.Core.Quota;

public enum LimitKind
{
    Unknown,
    Session,
    WeeklyAll,
    WeeklyScoped,
}

public sealed record UsageLimit(
    string RawKind,
    LimitKind Kind,
    string? Group,
    double Percent,
    string? Severity,
    DateTimeOffset? ResetsAt,
    string? ScopeDisplayName,
    bool IsActive,
    DateTimeOffset? CapturedAt = null)
{
    public string Label => Kind switch
    {
        LimitKind.Session => "5-hour",
        LimitKind.WeeklyAll => "7-day",
        LimitKind.WeeklyScoped => ScopeDisplayName ?? "scoped",
        _ => RawKind,
    };

    public bool HasResetBy(DateTimeOffset now) => ResetsAt is DateTimeOffset resets && resets < now;
}

public sealed record ExtraUsageState(bool IsEnabled, string? DisabledReason, bool SpendLimitReached);
