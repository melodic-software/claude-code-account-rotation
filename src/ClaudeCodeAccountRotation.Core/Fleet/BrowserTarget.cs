namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>Which host opens an interactive sign-in or Console URL.</summary>
public enum BrowserTarget
{
    Local,
    Caller,
}

/// <summary>Wire parsing and formatting for <see cref="BrowserTarget"/>.</summary>
public static class BrowserTargetParser
{
    public static Result<BrowserTarget, string> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Result<BrowserTarget, string>.Success(BrowserTarget.Local);
        }

        return value.Trim().ToUpperInvariant() switch
        {
            "LOCAL" => Result<BrowserTarget, string>.Success(BrowserTarget.Local),
            "CALLER" => Result<BrowserTarget, string>.Success(BrowserTarget.Caller),
            _ => Result<BrowserTarget, string>.Failure("browser target must be \"local\" or \"caller\""),
        };
    }

    public static string ToWireValue(BrowserTarget target) => target switch
    {
        BrowserTarget.Local => "local",
        BrowserTarget.Caller => "caller",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, null),
    };
}
