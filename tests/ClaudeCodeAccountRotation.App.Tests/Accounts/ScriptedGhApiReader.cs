using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

internal sealed class ScriptedGhApiReader : IGhApiReader
{
    private readonly Dictionary<string, Result<JsonNode, GhApiFailure>> _responses = [with(StringComparer.Ordinal)];

    public void Respond(string path, JsonNode body) =>
        _responses[path] = Result<JsonNode, GhApiFailure>.Success(body);

    public void Fail(string path, GhApiFailure failure) =>
        _responses[path] = Result<JsonNode, GhApiFailure>.Failure(failure);

    public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
    {
        if (_responses.TryGetValue(path, out Result<JsonNode, GhApiFailure> result))
        {
            return Task.FromResult(result.IsSuccess
                ? Result<JsonNode, GhApiFailure>.Success(result.Value.DeepClone())
                : result);
        }

        return Task.FromResult(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("Not Found: " + path, RateLimited: false, 404)));
    }
}
