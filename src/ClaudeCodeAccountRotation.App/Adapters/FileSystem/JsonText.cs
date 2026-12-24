using System.Globalization;
using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class JsonText
{
    public static IEnumerable<JsonObject> Objects(JsonNode? node) =>
        node is JsonArray array ? array.OfType<JsonObject>() : [];

    public static string? NonBlank(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    public static string? ReadString(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    public static bool? Bool(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out bool parsed) ? parsed : null;

    public static int? Int(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out int parsed) ? parsed : null;

    public static double? Number(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out double parsed) ? parsed : null;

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
