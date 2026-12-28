using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.Core;

public static class JsonText
{
    public static string? Read(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    public static IEnumerable<JsonObject> Objects(JsonNode? node) =>
        node is JsonArray array ? array.OfType<JsonObject>() : [];

    public static string? NonBlank(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    public static string? ReadString(JsonObject node, string key)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }

    public static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static bool? Bool(JsonObject obj, string key)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return obj[key] is JsonValue value && value.TryGetValue(out bool parsed) ? parsed : null;
    }

    public static int? ReadInt32(JsonObject obj, string key)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return obj[key] is JsonValue value && value.TryGetValue(out int parsed) ? parsed : null;
    }

    public static double? Number(JsonObject obj, string key)
    {
        ArgumentNullException.ThrowIfNull(obj);
        return obj[key] is JsonValue value && value.TryGetValue(out double parsed) ? parsed : null;
    }

    public static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)
            ? number
            : null;

    public static DateTimeOffset? Instant(JsonObject obj, string key) =>
        NonBlank(obj, key) is string text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
            ? parsed
            : null;

    public static DateOnly? Date(JsonObject obj, string key) =>
        NonBlank(obj, key) is string text
        && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed)
            ? parsed
            : null;
}
