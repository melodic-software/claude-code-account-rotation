using System.Text.Json;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed class RateLimitsTeeFileReader(string teeFilePath, string? alternative = null)
{
    public IReadOnlyList<string> Paths { get; } = alternative is null
        ? [Path.GetFullPath(teeFilePath)]
        : [Path.GetFullPath(teeFilePath), Path.GetFullPath(alternative)];

    public async Task<StatuslineSnapshot?> ReadAsync(CancellationToken cancellationToken)
    {
        StatuslineSnapshot? latest = null;
        foreach (string path in Paths)
        {
            if (File.Exists(path) && await ReadFileAsync(path, cancellationToken) is StatuslineSnapshot snapshot
                && (latest is null || snapshot.CapturedAt > latest.CapturedAt))
            {
                latest = snapshot;
            }
        }

        return latest;
    }

    private static async Task<StatuslineSnapshot?> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(bytes);
            return Snapshot(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static StatuslineSnapshot? Snapshot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || JsonInstant.Read(root, "captured_at") is not DateTimeOffset capturedAt
            || !root.TryGetProperty("rate_limits", out JsonElement windows)
            || windows.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        (double? fiveHourPercent, DateTimeOffset? fiveHourResetsAt) = Window(windows, "five_hour");
        (double? sevenDayPercent, DateTimeOffset? sevenDayResetsAt) = Window(windows, "seven_day");
        return new StatuslineSnapshot(
            capturedAt,
            Text(root, "session_id"),
            AccountEmailOf(root),
            fiveHourPercent,
            fiveHourResetsAt,
            sevenDayPercent,
            sevenDayResetsAt);
    }

    private static AccountEmail? AccountEmailOf(JsonElement root)
    {
        if (!root.TryGetProperty("account", out JsonElement account) || account.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? email = Text(account, "email");
        return email is null ? null : AccountEmail.Parse(email).Match(static parsed => (AccountEmail?)parsed, static _ => null);
    }

    private static (double? Percent, DateTimeOffset? ResetsAt) Window(JsonElement windows, string name)
    {
        if (!windows.TryGetProperty(name, out JsonElement window) || window.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        double? percent = window.TryGetProperty("used_percentage", out JsonElement used)
            && used.ValueKind == JsonValueKind.Number
            && used.TryGetDouble(out double value)
            && value is >= 0 and <= 100
                ? value
                : null;
        return (percent, JsonInstant.Read(window, "resets_at"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
