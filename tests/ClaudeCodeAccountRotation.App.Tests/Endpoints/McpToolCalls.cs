using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Mcp;
using ClaudeCodeAccountRotation.App.Switching;
using Microsoft.Extensions.DependencyInjection;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

internal static class McpToolCalls
{
    public static McpStdioServer ServerFor(AppFactory factory, HttpClient client)
    {
        string token = factory.Services.GetRequiredService<InstanceLock>().Token;
        string baseUrl = client.BaseAddress!.ToString().TrimEnd('/');
        return new McpStdioServer(client, () => (baseUrl, token));
    }

    public static JsonNode ToolBody(JsonNode? response, bool isError = false)
    {
        JsonNode result = response.ShouldNotBeNull()["result"]!;
        result["isError"]!.GetValue<bool>().ShouldBe(isError);
        return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!;
    }
}
