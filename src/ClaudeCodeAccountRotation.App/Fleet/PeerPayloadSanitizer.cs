using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Fleet;

/// <summary>
/// Rejects or redacts credential-bearing keys and Anthropic secret prefixes
/// before any peer telemetry or fleet payload is persisted or rendered.
/// </summary>
internal static class PeerPayloadSanitizer
{
    private static readonly HashSet<string> _forbiddenKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "accessToken",
        "refreshToken",
        "claudeAiOauth",
        "signingPkcs8",
        "encryptionPkcs8",
        "apiKey",
        "consoleApiKey",
        "adminApiKey",
        "oauthToken",
        "tokenSecretValue",
    };

    private static readonly string[] _forbiddenValuePrefixes =
    [
        string.Concat("sk-ant-", "oat01-"),
        string.Concat("sk-ant-", "ort01-"),
        string.Concat("sk-ant-", "api03-"),
        string.Concat("sk-ant-", "admin"),
        string.Concat("-----BEGIN ", "PRIVATE KEY"),
        string.Concat("-----BEGIN EC ", "PRIVATE KEY"),
    ];

    /// <summary>
    /// Returns true if <paramref name="node"/> contains any forbidden credential
    /// property name or any string value carrying an Anthropic secret prefix.
    /// </summary>
    public static bool ContainsForbiddenSecretKey(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? child) in obj)
            {
                if (_forbiddenKeys.Contains(key) || ContainsForbiddenSecretKey(child))
                {
                    return true;
                }
            }

            return false;
        }

        if (node is JsonArray array)
        {
            return array.Any(ContainsForbiddenSecretKey);
        }

        return node is JsonValue value
            && value.TryGetValue(out string? text)
            && ContainsForbiddenSecretText(text);
    }

    /// <summary>Returns true if <paramref name="text"/> carries any Anthropic secret token prefix.</summary>
    public static bool ContainsForbiddenSecretText(string? text) =>
        !string.IsNullOrEmpty(text)
        && _forbiddenValuePrefixes.Any(prefix => text.Contains(prefix, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Replaces any error text that accidentally contains a secret prefix with
    /// a fixed redacted message so sync errors never persist credentials.
    /// </summary>
    public static string? SanitizeErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        return ContainsForbiddenSecretText(message)
            ? "[redacted error message]"
            : message.Trim();
    }
}
