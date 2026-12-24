using System.Globalization;
using System.Text.Json;

namespace ClaudeCodeAccountRotation.Core.Quota;

public static class JsonInstant
{
    private static readonly long _earliest = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long _latest = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    public static DateTimeOffset? Read(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetInt64(out long epochSeconds) && epochSeconds >= _earliest && epochSeconds <= _latest
                ? DateTimeOffset.FromUnixTimeSeconds(epochSeconds)
                : null;
        }

        return value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTimeOffset instant)
                ? instant
                : null;
    }
}
