using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Sandbox;

internal sealed class SandboxCiSecretWriter(SandboxRuntime runtime) : ICiSecretWriter
{
    public Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken) =>
        runtime.Faults.GhRateLimited
            ? Task.FromResult(Result<Unit, string>.Failure(GhSecretWriter.RateLimitMessage))
            : Task.FromResult(Result<Unit, string>.Success(Unit.Value));

    public Task<Result<Unit, string>> SetAsync(
        CiTokenSecret secret,
        OrgSecretVisibility? visibility,
        IReadOnlyList<string> repositories,
        string value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(repositories);
        if (secret.Scope == CiSecretScope.Repository)
        {
            return Task.FromResult(Result<Unit, string>.Failure(CiTokenSecret.RepositorySecretRefusal));
        }

        if (runtime.Faults.GhRateLimited)
        {
            return Task.FromResult(Result<Unit, string>.Failure(GhSecretWriter.RateLimitMessage));
        }

        string vis = (visibility ?? OrgSecretVisibility.All) switch
        {
            OrgSecretVisibility.Private => "private",
            OrgSecretVisibility.Selected => "selected",
            _ => "all",
        };
        runtime.UpsertOrgSecret(secret.Owner, secret.Name, vis, repositories);
        runtime.RecordSideEffect(
            "gh.secret.set",
            secret.Owner + "/" + secret.Name,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["organization"] = secret.Owner,
                ["name"] = secret.Name,
                ["visibility"] = vis,
                ["repositoryCount"] = repositories.Count.ToString(CultureInfo.InvariantCulture),
                ["valueLength"] = value.Length.ToString(CultureInfo.InvariantCulture),
            });
        return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
    }
}

internal sealed class SandboxGhVariableWriter(SandboxRuntime runtime) : IGhVariableWriter
{
    public Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(
        string organization,
        string name,
        string value,
        VariableVisibility visibility,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organization);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(visibility);
        if (runtime.Faults.GhRateLimited)
        {
            return Task.FromResult(Result<Unit, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, Status: 429)));
        }

        bool updated = runtime.TrySetOrgVariable(organization, name, value, visibility.Kind, visibility.SelectedRepositoryIds);
        if (!updated)
        {
            return Task.FromResult(Result<Unit, GhApiFailure>.Failure(new GhApiFailure(
                "GitHub answered HTTP 404 for orgs/" + organization + "/actions/variables/" + name,
                RateLimited: false,
                Status: 404)));
        }

        runtime.RecordSideEffect(
            "gh.variable.set",
            organization + "/" + name,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["organization"] = organization,
                ["name"] = name,
                ["value"] = value,
                ["visibility"] = visibility.Kind,
            });
        return Task.FromResult(Result<Unit, GhApiFailure>.Success(Unit.Value));
    }
}

internal sealed class SandboxGhApiReader(SandboxRuntime runtime) : IGhApiReader
{
    public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (runtime.Faults.GhRateLimited)
        {
            return Task.FromResult(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, Status: 429)));
        }

        (string route, Dictionary<string, string> query) = SplitPathAndQuery(path);
        string[] segments = route.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length >= 5
            && string.Equals(segments[0], "repos", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "contents", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(ReadLaneCatalogResponse());
        }

        if (segments.Length == 4
            && string.Equals(segments[0], "orgs", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "actions", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "secrets", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(ListOrgSecretsResponse(segments[1], query));
        }

        if (segments.Length == 5
            && string.Equals(segments[0], "orgs", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "actions", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "secrets", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(GetOrgSecretResponse(segments[1], segments[4], path));
        }

        if (segments.Length == 6
            && string.Equals(segments[0], "orgs", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "actions", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "secrets", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[5], "repositories", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(ListSecretSelectedReposResponse(segments[1], segments[4]));
        }

        if (segments.Length == 5
            && string.Equals(segments[0], "orgs", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "actions", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "variables", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(GetOrgVariableResponse(segments[1], segments[4], path));
        }

        if (segments.Length == 6
            && string.Equals(segments[0], "orgs", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "actions", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "variables", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[5], "repositories", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(ListVariableSelectedReposResponse(segments[1], segments[4]));
        }

        if (segments.Length == 6
            && string.Equals(segments[0], "repos", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "actions", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[4], "variables", StringComparison.OrdinalIgnoreCase))
        {
            string repo = segments[1] + "/" + segments[2];
            return Task.FromResult(GetRepoVariableResponse(repo, segments[5], path));
        }

        if (segments.Length >= 5
            && string.Equals(segments[0], "repos", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "actions", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(HandleRepoActionsRead(segments));
        }

        if (segments.Length >= 6
            && string.Equals(segments[0], "repos", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[3], "check-runs", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[5], "annotations", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(Result<JsonNode, GhApiFailure>.Success(new JsonArray()));
        }

        return Task.FromResult(NotFound(path));
    }

    private Result<JsonNode, GhApiFailure> ReadLaneCatalogResponse()
    {
        string catalogJson = runtime.Scenario.LaneCatalog.ToJsonString();
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(catalogJson));
        return Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["type"] = "file",
            ["encoding"] = "base64",
            ["content"] = encoded,
        });
    }

    private Result<JsonNode, GhApiFailure> ListOrgSecretsResponse(string org, Dictionary<string, string> query)
    {
        int page = ParsePositiveInt(query.GetValueOrDefault("page"), 1);
        int perPage = ParsePositiveInt(query.GetValueOrDefault("per_page"), GhApiReads.PageSize);
        IReadOnlyList<SandboxMutableSecret> all = runtime.ListOrgSecrets(org);
        IEnumerable<SandboxMutableSecret> slice = all.Skip((page - 1) * perPage).Take(perPage);
        JsonArray items = [];
        foreach (SandboxMutableSecret secret in slice)
        {
            items.Add(new JsonObject
            {
                ["name"] = secret.Name,
                ["visibility"] = secret.Visibility,
                ["updated_at"] = secret.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            });
        }

        return Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["total_count"] = all.Count,
            ["secrets"] = items,
        });
    }

    private Result<JsonNode, GhApiFailure> GetOrgSecretResponse(string org, string name, string path)
    {
        if (runtime.FindOrgSecret(org, name) is not SandboxMutableSecret secret)
        {
            return NotFound(path);
        }

        return Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["name"] = secret.Name,
            ["visibility"] = secret.Visibility,
            ["updated_at"] = secret.UpdatedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        });
    }

    private Result<JsonNode, GhApiFailure> ListSecretSelectedReposResponse(string org, string name)
    {
        JsonArray repos = [];
        if (runtime.FindOrgSecret(org, name) is SandboxMutableSecret secret)
        {
            foreach (string repoName in secret.SelectedRepositories)
            {
                repos.Add(new JsonObject { ["name"] = repoName });
            }
        }

        return Result<JsonNode, GhApiFailure>.Success(new JsonObject { ["repositories"] = repos });
    }

    private Result<JsonNode, GhApiFailure> GetOrgVariableResponse(string org, string name, string path)
    {
        if (runtime.FindOrgVariable(org, name) is not SandboxMutableOrgVariable variable)
        {
            return NotFound(path);
        }

        return Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["name"] = variable.Name,
            ["value"] = variable.Value,
            ["visibility"] = variable.Visibility,
        });
    }

    private Result<JsonNode, GhApiFailure> ListVariableSelectedReposResponse(string org, string name)
    {
        JsonArray repos = [];
        if (runtime.FindOrgVariable(org, name) is SandboxMutableOrgVariable variable)
        {
            foreach (long id in variable.SelectedRepositoryIds)
            {
                repos.Add(new JsonObject { ["id"] = id });
            }
        }

        return Result<JsonNode, GhApiFailure>.Success(new JsonObject { ["repositories"] = repos });
    }

    private Result<JsonNode, GhApiFailure> GetRepoVariableResponse(string repo, string name, string path)
    {
        if (runtime.FindRepoVariable(repo, name) is not string value)
        {
            return NotFound(path);
        }

        return Result<JsonNode, GhApiFailure>.Success(new JsonObject
        {
            ["name"] = name,
            ["value"] = value,
        });
    }

    private static Result<JsonNode, GhApiFailure> HandleRepoActionsRead(string[] segments)
    {
        string tail = segments[^1];
        if (string.Equals(tail, "artifacts", StringComparison.OrdinalIgnoreCase))
        {
            return Result<JsonNode, GhApiFailure>.Success(new JsonObject { ["artifacts"] = new JsonArray() });
        }

        if (string.Equals(tail, "runs", StringComparison.OrdinalIgnoreCase))
        {
            return Result<JsonNode, GhApiFailure>.Success(new JsonObject { ["workflow_runs"] = new JsonArray() });
        }

        if (string.Equals(tail, "jobs", StringComparison.OrdinalIgnoreCase))
        {
            return Result<JsonNode, GhApiFailure>.Success(new JsonObject { ["jobs"] = new JsonArray() });
        }

        return Result<JsonNode, GhApiFailure>.Success(new JsonObject());
    }

    private static Result<JsonNode, GhApiFailure> NotFound(string path) =>
        Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("GitHub answered HTTP 404 for " + path, RateLimited: false, Status: 404));

    private static (string Route, Dictionary<string, string> Query) SplitPathAndQuery(string path)
    {
        int queryStart = path.IndexOf('?', StringComparison.Ordinal);
        if (queryStart < 0)
        {
            return (path, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        string route = path[..queryStart];
        Dictionary<string, string> query = new(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in path[(queryStart + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                query[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
        }

        return (route, query);
    }

    private static int ParsePositiveInt(string? text, int fallback) =>
        text is not null && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : fallback;
}

internal sealed class SandboxGhActionsRerunClient(SandboxRuntime runtime) : IGhActionsRerunClient
{
    public Task<Result<Unit, GhApiFailure>> RerunFailedJobsAsync(string repository, long runId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runId);
        if (runtime.Faults.GhRateLimited)
        {
            return Task.FromResult(Result<Unit, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, Status: 429)));
        }

        runtime.RecordSideEffect(
            "gh.actions.rerun",
            repository + "#" + runId.ToString(CultureInfo.InvariantCulture),
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["repository"] = repository,
                ["runId"] = runId.ToString(CultureInfo.InvariantCulture),
            });
        return Task.FromResult(Result<Unit, GhApiFailure>.Success(Unit.Value));
    }
}
