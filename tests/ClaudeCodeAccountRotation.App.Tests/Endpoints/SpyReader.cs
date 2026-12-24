using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

internal sealed class SpyReader : IGhApiReader
{
    public List<string> Paths { get; } = [];

    public Dictionary<string, Result<JsonNode, GhApiFailure>> ByPath { get; } = new(StringComparer.Ordinal);

    public Queue<Result<JsonNode, GhApiFailure>> Answers { get; } = new();

    public bool FallbackToNotFound { get; set; }

    /// <summary>A page in the documented shape of "List organization secrets": https://docs.github.com/en/rest/actions/secrets#list-organization-secrets.</summary>
    public static JsonObject SecretsPage(int total, params (string Name, string UpdatedAt)[] secrets) => new()
    {
        ["total_count"] = total,
        ["secrets"] = new JsonArray([.. secrets.Select(static secret => (JsonNode)new JsonObject
        {
            ["name"] = secret.Name,
            ["created_at"] = "2026-01-01T00:00:00Z",
            ["updated_at"] = secret.UpdatedAt,
            ["visibility"] = "all",
        })]),
    };

    /// <summary>A file as "Get repository content" answers: https://docs.github.com/en/rest/repos/contents#get-repository-content.</summary>
    public static Result<JsonNode, GhApiFailure> RepositoryFile(string text) => Result<JsonNode, GhApiFailure>.Success(new JsonObject
    {
        ["type"] = "file",
        ["encoding"] = "base64",
        ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
    });

    public static Result<JsonNode, GhApiFailure> NotFound() =>
        Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 404", RateLimited: false, 404));

    public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
    {
        Paths.Add(path);
        if (ByPath.TryGetValue(path, out Result<JsonNode, GhApiFailure> mapped))
        {
            return Task.FromResult(mapped);
        }

        if (Answers.TryDequeue(out Result<JsonNode, GhApiFailure> answer))
        {
            return Task.FromResult(answer);
        }

        return Task.FromResult(FallbackToNotFound
            ? NotFound()
            : Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("no answer scripted", RateLimited: false)));
    }
}
