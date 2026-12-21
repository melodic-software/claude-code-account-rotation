using System.Globalization;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

/// <summary>GitHub Actions API scope for a secret or variable target.</summary>
internal enum GitHubScopeKind
{
    Organization,
    Enterprise,
    Repository,
}

/// <summary>
/// A validated GitHub scope and owner pair targeting an organization login,
/// an enterprise slug, or a repository (<c>owner/name</c>).
/// </summary>
internal sealed record GitHubScopeTarget
{
    public GitHubScopeTarget(GitHubScopeKind scope, string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (!Enum.IsDefined(scope))
        {
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown GitHub scope.");
        }

        Scope = scope;
        Owner = owner;
    }

    public GitHubScopeKind Scope { get; }

    public string Owner { get; }

    public static GitHubScopeTarget Organization(string organization) =>
        new(GitHubScopeKind.Organization, organization);

    public static GitHubScopeTarget Enterprise(string enterprise) =>
        new(GitHubScopeKind.Enterprise, enterprise);

    public static GitHubScopeTarget Repository(string repository) =>
        new(GitHubScopeKind.Repository, repository);

    public static GitHubScopeTarget FromSecret(CiTokenSecret secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return secret.Scope switch
        {
            CiSecretScope.Organization => Organization(secret.Owner),
            CiSecretScope.Repository => Repository(secret.Owner),
            _ => throw new ArgumentOutOfRangeException(nameof(secret), secret.Scope, "Unknown secret scope."),
        };
    }
}

/// <summary>
/// Single source of truth for GitHub Actions REST API paths across
/// organization, enterprise, and repository scopes.
/// </summary>
internal static class ActionsScopePath
{
    public const string EnterpriseVariablesRefusal =
        "GitHub's REST API does not expose enterprise-scoped Actions variables; target an organization or repository instead";

    public const string EnterpriseSecretsRefusal =
        "GitHub's REST API does not expose enterprise-scoped Actions secrets; target an organization or repository instead";

    public static string Prefix(GitHubScopeTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return target.Scope switch
        {
            GitHubScopeKind.Organization => "orgs/" + target.Owner,
            GitHubScopeKind.Enterprise => "enterprises/" + target.Owner,
            GitHubScopeKind.Repository => "repos/" + target.Owner,
            _ => throw new ArgumentOutOfRangeException(nameof(target), target.Scope, "Unknown GitHub scope."),
        };
    }

    public static string Variable(GitHubScopeTarget target, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Prefix(target) + "/actions/variables/" + name;
    }

    public static string Secrets(GitHubScopeTarget target) =>
        Prefix(target) + "/actions/secrets";

    public static string SecretsPage(GitHubScopeTarget target, int pageSize, int page) =>
        Secrets(target)
            + "?per_page=" + pageSize.ToString(CultureInfo.InvariantCulture)
            + "&page=" + page.ToString(CultureInfo.InvariantCulture);

    public static string Secret(GitHubScopeTarget target, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Secrets(target) + "/" + name;
    }

    public static string SelectedRepositoriesPage(string resourcePath, int pageSize, int page)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourcePath);
        return resourcePath
            + "/repositories?per_page=" + pageSize.ToString(CultureInfo.InvariantCulture)
            + "&page=" + page.ToString(CultureInfo.InvariantCulture);
    }
}
