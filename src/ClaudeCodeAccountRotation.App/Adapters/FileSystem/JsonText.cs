using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

/// <summary>Reads string members of the JSON files this folder owns.</summary>
internal static class JsonText
{
    /// <summary>The untrimmed string at <paramref name="key"/>, or null when it is absent, not a string or blank.</summary>
    public static string? NonBlank(JsonObject? node, string key) =>
        node?[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
