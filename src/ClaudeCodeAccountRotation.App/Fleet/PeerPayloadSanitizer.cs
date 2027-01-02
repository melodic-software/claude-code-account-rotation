using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Fleet;

internal static class PeerPayloadSanitizer
{
    private static readonly HashSet<string> _forbiddenKeys =
    [
        with(StringComparer.OrdinalIgnoreCase),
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
    ];

    private static readonly string[] _forbiddenValuePrefixes =
    [
        string.Concat("sk-ant-", "oat01-"),
        string.Concat("sk-ant-", "ort01-"),
        string.Concat("sk-ant-", "api03-"),
        string.Concat("sk-ant-", "admin"),
        string.Concat("-----BEGIN ", "PRIVATE KEY"),
        string.Concat("-----BEGIN EC ", "PRIVATE KEY"),
    ];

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

    public static bool ContainsForbiddenSecretText(string? text) =>
        !string.IsNullOrEmpty(text)
        && _forbiddenValuePrefixes.Any(prefix => text.Contains(prefix, StringComparison.OrdinalIgnoreCase));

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
