using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.Core;

internal static class JsonText
{
    public static string? Read(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
