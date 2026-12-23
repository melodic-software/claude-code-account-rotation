using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.Core;

/// <summary>Reads a JSON node as text exactly as written, or null when it is not a string.</summary>
internal static class JsonText
{
    public static string? Read(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
