using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

internal static class CiFailoverArrangement
{
    public const string ReviewsCatalogJson =
        """
        { "version": 1, "org": "octo", "roles": [
          { "id": "reviews", "secretPrefix": "REVIEWS", "tokenSecret": "REVIEWS_CLAUDE_CODE_OAUTH_TOKEN", "keySecret": "REVIEWS_CLAUDE_API_KEY",
            "keyed": false, "category": "review", "lanes": [ { "id": "pr", "workflow": "claude-review.yml", "launcher": "claude-code-action", "currentSecrets": [] } ] }
        ] }
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static void InstallCiFakes(AppFactory factory, IGhApiReader reader, ISecretStore store, IGhActionsRerunClient? rerunClient = null) =>
        factory.Overrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton(reader));
            services.Replace(ServiceDescriptor.Singleton(store));
            if (rerunClient is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(rerunClient));
            }
        };

    public static async Task AddAndStoreTokenAsync(HttpClient client, string email, string token)
    {
        using HttpResponseMessage add = await client.PostAsJsonAsync(
            new Uri("/api/accounts", UriKind.Relative),
            new { email },
            Token);
        add.StatusCode.ShouldBe(HttpStatusCode.OK);

        using HttpResponseMessage put = await client.PutAsJsonAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString(email) + "/ci-token-value", UriKind.Relative),
            new { token },
            Token);
        put.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    public static Task<HttpResponseMessage> SmartRotateAsync<TBody>(HttpClient client, TBody body) =>
        client.PostAsJsonAsync(new Uri("/api/ci/smart-rotate", UriKind.Relative), body, Token);

    public static async Task ShouldRefuseAsync(HttpResponseMessage response, string refusal)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!["refusal"]!.GetValue<string>().ShouldBe(refusal);
    }

    public static JsonObject FailedRun(int id, string name, string @event, string updatedAt) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["event"] = @event,
        ["run_attempt"] = 1,
        ["repository"] = new JsonObject { ["id"] = 500 },
        ["head_repository"] = new JsonObject { ["id"] = 500 },
        ["updated_at"] = updatedAt,
    };
}
