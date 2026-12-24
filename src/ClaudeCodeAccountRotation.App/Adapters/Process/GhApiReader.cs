using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

/// <summary>
/// Why a <c>gh api</c> call gave no answer. A rate limit ends whatever asked;
/// nothing retries it. <paramref name="Status"/> is the HTTP status GitHub
/// answered with, or null when none was seen.
/// </summary>
internal sealed record GhApiFailure(string Message, bool RateLimited, int? Status = null);

/// <summary>Reads the GitHub REST API through <c>gh api</c>, one GET per call, so the request carries gh's own User-Agent and sign-in.</summary>
internal interface IGhApiReader
{
    /// <param name="path">A REST path with its query, such as <c>orgs/octo/actions/secrets?per_page=100</c>.</param>
    Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken);
}

/// <summary>The reader when no <c>gh</c> could be found: every read fails with the reason.</summary>
internal sealed class UnavailableGhApiReader(string reason) : IGhApiReader
{
    public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(reason, RateLimited: false)));
}

/// <summary>
/// <c>gh api --include --method GET &lt;path&gt;</c>. The status line and headers
/// tell a rate limit from any other refusal; the body is returned only on
/// success. Nothing gh prints on its error stream is relayed.
/// </summary>
internal sealed class GhApiReader(string executable, TimeSpan timeout) : IGhApiReader
{
    public const string RateLimitMessage =
        "GitHub's API rate limit was reached, so the check stopped there and nothing retried it. Wait for the limit to reset, then check again.";

    /// <summary>
    /// <c>--method GET</c> is explicit, and no field is ever passed: gh turns a
    /// request with fields into a POST.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string path) => ["api", "--include", "--method", "GET", path];

    public async Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
    {
        Result<GhExit, string> run = await GhProcess.RunAsync(executable, Arguments(path), input: null, timeout, cancellationToken);
        return run.IsFailure
            ? Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(run.Error, RateLimited: false))
            : Read(path, run.Value);
    }

    /// <summary>
    /// The answer in <c>--include</c> output: a status line, headers, a blank
    /// line, and the body. GitHub answers an exceeded limit with 403 or 429: a
    /// primary limit with <c>x-ratelimit-remaining: 0</c>, a secondary one
    /// with <c>retry-after</c> or a message naming a secondary rate limit.
    /// Basis: https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api.
    /// </summary>
    public static Result<JsonNode, GhApiFailure> Read(string path, GhExit exit)
    {
        ArgumentNullException.ThrowIfNull(exit);
        (int status, string[] head, string body) = Split(exit.StandardOutput);

        if (status is 403 or 429 && RateLimited(status, head, body))
        {
            return Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(RateLimitMessage, RateLimited: true));
        }

        if (exit.ExitCode != 0 || status is < 200 or >= 300)
        {
            string answered = status == 0 ? "gh api exited with code " + exit.ExitCode : "GitHub answered HTTP " + status;
            return Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(
                answered + " for " + path + "; check `gh auth status`, the name, and that the sign-in may read it (admin:org for organization secrets)",
                RateLimited: false,
                status == 0 ? null : status));
        }

        try
        {
            return JsonNode.Parse(body) is JsonNode node
                ? Result<JsonNode, GhApiFailure>.Success(node)
                : Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("gh api returned no body for " + path, RateLimited: false));
        }
        catch (JsonException)
        {
            return Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("gh api returned something other than JSON for " + path, RateLimited: false));
        }
    }

    /// <summary>
    /// The status (0 when no status line was seen), the status line and
    /// headers, and the body of <c>--include</c> output.
    /// </summary>
    internal static (int Status, string[] Head, string Body) Split(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        string text = output.Replace("\r\n", "\n", StringComparison.Ordinal);
        int split = text.IndexOf("\n\n", StringComparison.Ordinal);
        string[] head = (split < 0 ? text : text[..split]).Split('\n');
        string body = split < 0 ? string.Empty : text[(split + 2)..];
        string[] statusLine = head[0].Split(' ', 3);
        int status = statusLine.Length >= 2 && statusLine[0].StartsWith("HTTP/", StringComparison.Ordinal)
            && int.TryParse(statusLine[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : 0;
        return (status, head, body);
    }

    /// <summary>Whether a 403 or 429 answer is a rate limit, by its headers (the status line first) and its body's message.</summary>
    internal static bool RateLimited(int status, string[] head, string body)
    {
        if (status == 429 || Header(head, "x-ratelimit-remaining") == "0" || Header(head, "retry-after") is not null)
        {
            return true;
        }

        try
        {
            return JsonNode.Parse(body) is JsonObject answer
                && answer["message"] is JsonValue message
                && message.TryGetValue(out string? text)
                && text.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Header(string[] head, string name)
    {
        foreach (string line in head.Skip(1))
        {
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && string.Equals(line[..colon].Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }
}

/// <summary>The reads the role check makes through <see cref="IGhApiReader"/>.</summary>
internal static class GhApiReads
{
    /// <summary>The most a page of the listing holds. Basis: https://docs.github.com/en/rest/actions/secrets#list-organization-secrets.</summary>
    public const int PageSize = 100;

    /// <summary>The most pages one listing reads: 5,000 secrets. Basis: judgment, far above what an organization holds.</summary>
    public const int MaxPages = 50;

    /// <summary>
    /// The lane catalog at <paramref name="source"/>, through the contents API:
    /// one call, the file's base64 content decoded and parsed. The source must
    /// already be held to the configuration validator's rules: its parts are
    /// the path. A failure, a rate limit included, is returned as read.
    /// Basis: https://docs.github.com/en/rest/repos/contents#get-repository-content.
    /// </summary>
    public static async Task<Result<LaneCatalog, GhApiFailure>> ReadLaneCatalogAsync(
        this IGhApiReader reader,
        LaneCatalogSource source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(source);
        string where = source.Path + " in " + source.Repository + (source.Ref is string named ? " at " + named : string.Empty);
        string path = "repos/" + source.Repository + "/contents/" + source.Path
            + (source.Ref is string reference ? "?ref=" + Uri.EscapeDataString(reference) : string.Empty);
        Result<JsonNode, GhApiFailure> read = await reader.GetAsync(path, cancellationToken);
        if (read.IsFailure)
        {
            return Result<LaneCatalog, GhApiFailure>.Failure(read.Error.Status == 404 && !read.Error.RateLimited
                ? read.Error with { Message = "no lane catalog at " + where + " (" + read.Error.Message + ")" }
                : read.Error);
        }

        if (read.Value is not JsonObject file
            || file["type"]?.GetValueKind() != JsonValueKind.String || file["type"]!.GetValue<string>() != "file"
            || file["encoding"]?.GetValueKind() != JsonValueKind.String || file["encoding"]!.GetValue<string>() != "base64"
            || file["content"]?.GetValueKind() != JsonValueKind.String)
        {
            return CatalogFailure("the lane catalog at " + where + " is not a file GitHub sent as base64");
        }

        string json;
        try
        {
            json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(file["content"]!.GetValue<string>().Replace("\n", string.Empty, StringComparison.Ordinal)));
        }
        catch (FormatException)
        {
            return CatalogFailure("the lane catalog at " + where + " is not base64");
        }

        Result<LaneCatalog, string> parsed = LaneCatalog.Parse(json);
        return parsed.IsSuccess
            ? Result<LaneCatalog, GhApiFailure>.Success(parsed.Value)
            : CatalogFailure(parsed.Error + " (" + where + ")");

        static Result<LaneCatalog, GhApiFailure> CatalogFailure(string message) =>
            Result<LaneCatalog, GhApiFailure>.Failure(new GhApiFailure(message, RateLimited: false));
    }

    /// <summary>
    /// Every Actions secret of <paramref name="organization"/>, a page per call
    /// until a page comes back short of <see cref="PageSize"/>. That, not
    /// <c>total_count</c>, ends the listing, so a count that is too low cannot
    /// cut it off. The first failure ends it, and so does reaching
    /// <see cref="MaxPages"/>, as a failure: a cut-off listing would make a
    /// secret past the cut read as missing. The organization must already be
    /// held to GitHub's login rules: it is part of the path. A secret whose
    /// <c>updated_at</c> cannot be read is kept with no time.
    /// </summary>
    public static Task<Result<OrganizationSecrets, GhApiFailure>> ListOrganizationSecretsAsync(
        this IGhApiReader reader,
        string organization,
        CancellationToken cancellationToken) =>
        reader.ListSecretsAsync(GitHubScopeTarget.Organization(organization), cancellationToken);

    /// <summary>
    /// Every Actions secret of <paramref name="target"/>, a page per call until a
    /// page comes back short of <see cref="PageSize"/>.
    /// </summary>
    public static async Task<Result<OrganizationSecrets, GhApiFailure>> ListSecretsAsync(
        this IGhApiReader reader,
        GitHubScopeTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(target);
        if (target.Scope == GitHubScopeKind.Enterprise)
        {
            return Result<OrganizationSecrets, GhApiFailure>.Failure(
                new GhApiFailure(ActionsScopePath.EnterpriseSecretsRefusal, RateLimited: false));
        }

        List<ListedSecret> secrets = [];
        for (int page = 1; page <= MaxPages; page++)
        {
            string path = ActionsScopePath.SecretsPage(target, PageSize, page);
            Result<JsonNode, GhApiFailure> read = await reader.GetAsync(path, cancellationToken);
            if (read.IsFailure)
            {
                return Result<OrganizationSecrets, GhApiFailure>.Failure(read.Error);
            }

            if (read.Value["secrets"] is not JsonArray listed)
            {
                return Result<OrganizationSecrets, GhApiFailure>.Failure(
                    new GhApiFailure("GitHub's secret list for " + target.Owner + " was not in the shape its documentation gives", RateLimited: false));
            }

            foreach (JsonNode? item in listed)
            {
                if (item?["name"] is JsonValue name && name.TryGetValue(out string? secretName))
                {
                    DateTimeOffset? updatedAt = item["updated_at"] is JsonValue updated && updated.TryGetValue(out string? stamp)
                        && DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
                            ? parsed
                            : null;
                    secrets.Add(new ListedSecret(secretName, updatedAt));
                }
            }

            if (listed.Count < PageSize)
            {
                return Result<OrganizationSecrets, GhApiFailure>.Success(new OrganizationSecrets(target.Owner, secrets));
            }
        }

        return Result<OrganizationSecrets, GhApiFailure>.Failure(new GhApiFailure(
            "the secret list for " + target.Owner + " ran past " + MaxPages.ToString(CultureInfo.InvariantCulture)
            + " pages, so the check read none of it rather than part",
            RateLimited: false));
    }

    /// <summary>
    /// Who may read <paramref name="secret"/> now, so that setting it again
    /// passes that back: <c>gh secret set</c> makes an organization secret
    /// private when told nothing. A repository secret has no visibility. A
    /// secret GitHub answers 404 for does not exist yet and is created as
    /// <paramref name="whenNew"/> says: visible to all repositories, as the
    /// organization's role secrets are, unless the caller says otherwise. Any other
    /// failure is returned, never guessed past, and so is a selected secret
    /// with no repositories, which no <c>--repos</c> list can express.
    /// Basis: https://docs.github.com/en/rest/actions/secrets#get-an-organization-secret and
    /// https://docs.github.com/en/rest/actions/secrets#list-selected-repositories-for-an-organization-secret.
    /// </summary>
    public static async Task<Result<SecretTarget, GhApiFailure>> ReadAccessAsync(
        this IGhApiReader reader,
        CiTokenSecret secret,
        CancellationToken cancellationToken,
        OrgSecretVisibility whenNew = OrgSecretVisibility.All,
        bool allowCreateOrgSecret = true)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Scope == CiSecretScope.Repository)
        {
            return Result<SecretTarget, GhApiFailure>.Success(new SecretTarget(secret, null, []));
        }

        string path = ActionsScopePath.Secret(GitHubScopeTarget.FromSecret(secret), secret.Name);
        Result<JsonNode, GhApiFailure> read = await reader.GetAsync(path, cancellationToken);
        if (read.IsFailure)
        {
            if (read.Error.Status == 404 && !read.Error.RateLimited)
            {
                return allowCreateOrgSecret
                    ? Result<SecretTarget, GhApiFailure>.Success(new SecretTarget(secret, whenNew, []))
                    : Result<SecretTarget, GhApiFailure>.Failure(new GhApiFailure(
                        secret + " does not exist in GitHub organization " + secret.Owner + "; automated rotation refuses to create a new organization secret.",
                        RateLimited: false,
                        Status: 404));
            }

            return Result<SecretTarget, GhApiFailure>.Failure(read.Error);
        }

        string? visibility = read.Value["visibility"] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
        switch (visibility)
        {
            case "all":
                return Result<SecretTarget, GhApiFailure>.Success(new SecretTarget(secret, OrgSecretVisibility.All, []));
            case "private":
                return Result<SecretTarget, GhApiFailure>.Success(new SecretTarget(secret, OrgSecretVisibility.Private, []));
            case "selected":
                break;
            default:
                return Result<SecretTarget, GhApiFailure>.Failure(
                    new GhApiFailure("GitHub gave " + secret + " no visibility this tool knows, so it was not set", RateLimited: false));
        }

        List<string> repositories = [];
        for (int page = 1; page <= MaxPages; page++)
        {
            Result<JsonNode, GhApiFailure> listed = await reader.GetAsync(
                ActionsScopePath.SelectedRepositoriesPage(path, PageSize, page),
                cancellationToken);
            if (listed.IsFailure)
            {
                return Result<SecretTarget, GhApiFailure>.Failure(listed.Error);
            }

            if (listed.Value["repositories"] is not JsonArray items)
            {
                return Result<SecretTarget, GhApiFailure>.Failure(
                    new GhApiFailure("GitHub's repository list for " + secret + " was not in the shape its documentation gives", RateLimited: false));
            }

            repositories.AddRange(items.Select(static item => item?["name"] is JsonValue name && name.TryGetValue(out string? repository) ? repository : null).OfType<string>());
            if (items.Count < PageSize)
            {
                return repositories.Count == 0
                    ? Result<SecretTarget, GhApiFailure>.Failure(new GhApiFailure(
                        secret + " is visible to selected repositories but lists none; set it by hand so its visibility is kept",
                        RateLimited: false))
                    : Result<SecretTarget, GhApiFailure>.Success(new SecretTarget(secret, OrgSecretVisibility.Selected, repositories));
            }
        }

        return Result<SecretTarget, GhApiFailure>.Failure(new GhApiFailure(
            "the repository list for " + secret + " ran past " + MaxPages.ToString(CultureInfo.InvariantCulture) + " pages, so it was not set",
            RateLimited: false));
    }

    /// <summary>
    /// The value of one Actions variable at <paramref name="path"/>
    /// (<c>orgs/{org}/actions/variables/{name}</c> or
    /// <c>repos/{owner}/{repo}/actions/variables/{name}</c>), or null when
    /// GitHub answers 404: the variable does not exist. Every name in the path
    /// must already be held to GitHub's rules.
    /// Basis: https://docs.github.com/en/rest/actions/variables#get-an-organization-variable.
    /// </summary>
    public static async Task<Result<string?, GhApiFailure>> GetVariableAsync(
        this IGhApiReader reader,
        string path,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        Result<JsonNode, GhApiFailure> read = await reader.GetAsync(path, cancellationToken);
        if (read.IsFailure)
        {
            return read.Error.Status == 404 && !read.Error.RateLimited
                ? Result<string?, GhApiFailure>.Success(null)
                : Result<string?, GhApiFailure>.Failure(read.Error);
        }

        return read.Value["value"] is JsonValue value && value.TryGetValue(out string? text)
            ? Result<string?, GhApiFailure>.Success(text)
            : Result<string?, GhApiFailure>.Failure(new GhApiFailure("GitHub's answer for " + path + " was not in the shape its documentation gives", RateLimited: false));
    }

    /// <summary>
    /// The value of one Actions variable at <paramref name="target"/>, or null
    /// when GitHub answers 404. Enterprise targets fail closed without issuing
    /// an API call.
    /// </summary>
    public static Task<Result<string?, GhApiFailure>> GetVariableAsync(
        this IGhApiReader reader,
        GitHubScopeTarget target,
        string name,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(target);
        ActionsScopePath.ValidateName(name);
        if (target.Scope == GitHubScopeKind.Enterprise)
        {
            return Task.FromResult(Result<string?, GhApiFailure>.Failure(
                new GhApiFailure(ActionsScopePath.EnterpriseVariablesRefusal, RateLimited: false)));
        }

        return reader.GetVariableAsync(ActionsScopePath.Variable(target, name), cancellationToken);
    }

    /// <summary>
    /// The current visibility of an organization variable: <c>all</c>,
    /// <c>private</c>, or <c>selected</c> with every selected repository's id,
    /// a page per call until a page comes back short. Any failure, a 404
    /// included, is returned as it came, so the caller writes nothing.
    /// Basis: https://docs.github.com/en/rest/actions/variables#get-an-organization-variable and
    /// https://docs.github.com/en/rest/actions/variables#list-selected-repositories-for-an-organization-variable.
    /// </summary>
    public static Task<Result<VariableVisibility, GhApiFailure>> GetOrganizationVariableVisibilityAsync(
        this IGhApiReader reader,
        string organization,
        string name,
        CancellationToken cancellationToken) =>
        reader.GetVariableVisibilityAsync(GitHubScopeTarget.Organization(organization), name, cancellationToken);

    /// <summary>
    /// The current visibility of a scoped Actions variable at <paramref name="target"/>.
    /// Repository variables do not carry visibility and fail without issuing an API call.
    /// </summary>
    public static async Task<Result<VariableVisibility, GhApiFailure>> GetVariableVisibilityAsync(
        this IGhApiReader reader,
        GitHubScopeTarget target,
        string name,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(target);
        string path = ActionsScopePath.Variable(target, name);
        if (target.Scope == GitHubScopeKind.Enterprise)
        {
            return Result<VariableVisibility, GhApiFailure>.Failure(
                new GhApiFailure(ActionsScopePath.EnterpriseVariablesRefusal, RateLimited: false));
        }

        if (target.Scope == GitHubScopeKind.Repository)
        {
            return Result<VariableVisibility, GhApiFailure>.Failure(
                new GhApiFailure("repository variables do not carry visibility: " + path, RateLimited: false));
        }

        Result<JsonNode, GhApiFailure> read = await reader.GetAsync(path, cancellationToken);
        if (read.IsFailure)
        {
            return Result<VariableVisibility, GhApiFailure>.Failure(read.Error);
        }

        string? kind = read.Value["visibility"] is JsonValue visibility && visibility.TryGetValue(out string? text) ? text : null;
        if (kind is not ("all" or "private" or "selected"))
        {
            return Result<VariableVisibility, GhApiFailure>.Failure(new GhApiFailure("GitHub gave no visibility GitHub documents for " + path, RateLimited: false));
        }

        if (kind != "selected")
        {
            return Result<VariableVisibility, GhApiFailure>.Success(new VariableVisibility(kind, []));
        }

        List<long> ids = [];
        for (int page = 1; page <= MaxPages; page++)
        {
            string listing = ActionsScopePath.SelectedRepositoriesPage(path, PageSize, page);
            Result<JsonNode, GhApiFailure> listed = await reader.GetAsync(listing, cancellationToken);
            if (listed.IsFailure)
            {
                return Result<VariableVisibility, GhApiFailure>.Failure(listed.Error);
            }

            if (listed.Value["repositories"] is not JsonArray repositories)
            {
                return Result<VariableVisibility, GhApiFailure>.Failure(new GhApiFailure("GitHub's repository list for " + path + " was not in the shape its documentation gives", RateLimited: false));
            }

            foreach (JsonNode? repository in repositories)
            {
                if (repository?["id"] is not JsonValue id
                    || id.GetValueKind() != JsonValueKind.Number
                    || !long.TryParse(id.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out long number))
                {
                    return Result<VariableVisibility, GhApiFailure>.Failure(new GhApiFailure("GitHub listed a repository with no id for " + path, RateLimited: false));
                }

                ids.Add(number);
            }

            if (repositories.Count < PageSize)
            {
                return Result<VariableVisibility, GhApiFailure>.Success(new VariableVisibility(kind, ids));
            }
        }

        return Result<VariableVisibility, GhApiFailure>.Failure(new GhApiFailure(
            "the repository list for " + path + " ran past " + MaxPages.ToString(CultureInfo.InvariantCulture) + " pages, so nothing was written",
            RateLimited: false));
    }

    /// <summary>
    /// Lists non-expired, non-fork <c>key-credit-stop-&lt;secretName&gt;</c> artifacts
    /// in <paramref name="repository"/>, matching <c>ci-workflows</c>'s <c>check-key-credit</c>
    /// contract. Sorted oldest first.
    /// Basis: https://docs.github.com/en/rest/actions/artifacts#list-artifacts-for-a-repository.
    /// </summary>
    public static async Task<Result<IReadOnlyList<CreditStopArtifact>, GhApiFailure>> ListRepositoryCreditStopArtifactsAsync(
        this IGhApiReader reader,
        string repository,
        string secretName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(secretName);
        string markerName = "key-credit-stop-" + secretName;
        string path = "repos/" + repository + "/actions/artifacts?name=" + Uri.EscapeDataString(markerName) + "&per_page=" + PageSize.ToString(CultureInfo.InvariantCulture);
        Result<JsonNode, GhApiFailure> read = await reader.GetAsync(path, cancellationToken);
        if (read.IsFailure)
        {
            return Result<IReadOnlyList<CreditStopArtifact>, GhApiFailure>.Failure(read.Error);
        }

        if (read.Value["artifacts"] is not JsonArray items)
        {
            return Result<IReadOnlyList<CreditStopArtifact>, GhApiFailure>.Failure(
                new GhApiFailure("GitHub's artifact list for " + repository + " was not in the shape its documentation gives", RateLimited: false));
        }

        List<CreditStopArtifact> found = [];
        foreach (JsonNode? item in items)
        {
            if (item is not JsonObject artifact
                || artifact["name"] is not JsonValue nameNode || !nameNode.TryGetValue(out string? name) || !string.Equals(name, markerName, StringComparison.Ordinal)
                || artifact["expired"] is not JsonValue expiredNode || !expiredNode.TryGetValue(out bool expired) || expired
                || artifact["created_at"] is not JsonValue createdNode || !createdNode.TryGetValue(out string? createdText)
                || !DateTimeOffset.TryParse(createdText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset createdAt)
                || artifact["workflow_run"] is not JsonObject run
                || !TryReadPositiveLong(run["id"], out long runId)
                || !TryReadPositiveLong(run["repository_id"], out long repositoryId)
                || !TryReadPositiveLong(run["head_repository_id"], out long headRepositoryId)
                || headRepositoryId != repositoryId)
            {
                continue;
            }

            found.Add(new CreditStopArtifact(createdAt, runId, repository));
        }

        found.Sort(static (left, right) => left.CreatedAt.CompareTo(right.CreatedAt));
        return Result<IReadOnlyList<CreditStopArtifact>, GhApiFailure>.Success(found);
    }

    private static bool TryReadPositiveLong(JsonNode? node, out long value)
    {
        if (node is JsonValue number && number.GetValueKind() == JsonValueKind.Number
            && long.TryParse(number.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value > 0)
        {
            return true;
        }

        value = 0;
        return false;
    }
}

/// <summary>One non-fork <c>key-credit-stop-*</c> artifact observed in a lane repository.</summary>
internal sealed record CreditStopArtifact(DateTimeOffset CreatedAt, long RunId, string Repository);
