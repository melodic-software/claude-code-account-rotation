using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class JsonText
{
    public static IEnumerable<JsonObject> Objects(JsonNode? node) =>
        node is JsonArray array ? array.OfType<JsonObject>() : [];

    public static string? NonBlank(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
