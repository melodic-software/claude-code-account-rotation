using Microsoft.AspNetCore.Http;

namespace ClaudeCodeAccountRotation.App;

internal static class AppHeaders
{
    public const string McpClientHeaderName = "X-CCAR-Client";

    public const string McpClientHeaderValue = "mcp";

    public static bool IsMcp(HttpRequest request) =>
        request.Headers[McpClientHeaderName].Any(static value =>
            string.Equals(value?.Trim(), McpClientHeaderValue, StringComparison.OrdinalIgnoreCase));
}
