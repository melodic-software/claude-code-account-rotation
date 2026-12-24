using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Quota;

public sealed record StatuslineSnapshot(
    DateTimeOffset CapturedAt,
    string? SessionId,
    AccountEmail? Account,
    double? FiveHourPercent,
    DateTimeOffset? FiveHourResetsAt,
    double? SevenDayPercent,
    DateTimeOffset? SevenDayResetsAt);
