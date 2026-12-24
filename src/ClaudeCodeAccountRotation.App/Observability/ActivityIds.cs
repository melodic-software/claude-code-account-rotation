using System.Diagnostics;

namespace ClaudeCodeAccountRotation.App.Observability;

internal static class ActivityIds
{
    public static string? TraceIdOf(Activity? activity) =>
        activity is not null && activity.TraceId != default ? activity.TraceId.ToString() : null;

    public static string? SpanIdOf(Activity? activity) =>
        activity is not null && activity.SpanId != default ? activity.SpanId.ToString() : null;

    public static string? ResolveTraceId(string? supplied, Activity? current) =>
        string.IsNullOrWhiteSpace(supplied) ? TraceIdOf(current) : supplied.Trim();
}
