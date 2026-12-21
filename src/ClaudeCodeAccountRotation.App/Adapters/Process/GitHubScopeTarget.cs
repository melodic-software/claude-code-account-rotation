using System.Globalization;
using System.Text.RegularExpressions;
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
internal sealed partial record GitHubScopeTarget
{
    public GitHubScopeTarget(GitHubScopeKind scope, string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (!Enum.IsDefined(scope))
        {
            throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown GitHub scope.");
        }

        ValidateOwner(scope, owner);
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

    private static void ValidateOwner(GitHubScopeKind scope, string owner)
    {
        if (scope == GitHubScopeKind.Repository)
        {
            if (!RepositoryPattern().IsMatch(owner) || owner.Split('/')[1] is "." or "..")
            {
                throw new ArgumentException("A repository target must be in valid owner/name form.", nameof(owner));
            }

            return;
        }

        if (!OwnerPattern().IsMatch(owner))
        {
            throw new ArgumentException("An organization or enterprise target must be a valid GitHub login or slug.", nameof(owner));
        }
    }

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OwnerPattern();

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}/[A-Za-z0-9._-]{1,100}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RepositoryPattern();
}

/// <summary>
/// Single source of truth for GitHub Actions REST API paths across
/// organization, enterprise, and repository scopes.
/// </summary>
internal static partial class ActionsScopePath
{
    public const string EnterpriseVariablesRefusal =
        "GitHub's REST API does not expose enterprise-scoped Actions variables; target an organization or repository instead";

    public const string EnterpriseSecretsRefusal =
        "GitHub's REST API does not expose enterprise-scoped Actions secrets; target an organization or repository instead";

    public static string ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!IdentifierPattern().IsMatch(name))
        {
            throw new ArgumentException("A variable or secret name must contain only letters, digits, and underscores and must not start with a digit.", nameof(name));
        }

        return name;
    }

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

    public static string Variable(GitHubScopeTarget target, string name) =>
        Prefix(target) + "/actions/variables/" + ValidateName(name);

    public static string Secrets(GitHubScopeTarget target) =>
        Prefix(target) + "/actions/secrets";

    public static string SecretsPage(GitHubScopeTarget target, int pageSize, int page) =>
        Secrets(target)
            + "?per_page=" + pageSize.ToString(CultureInfo.InvariantCulture)
            + "&page=" + page.ToString(CultureInfo.InvariantCulture);

    public static string Secret(GitHubScopeTarget target, string name) =>
        Secrets(target) + "/" + ValidateName(name);

    public static string SelectedRepositoriesPage(string resourcePath, int pageSize, int page)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourcePath);
        return resourcePath
            + "/repositories?per_page=" + pageSize.ToString(CultureInfo.InvariantCulture)
            + "&page=" + page.ToString(CultureInfo.InvariantCulture);
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,99}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex IdentifierPattern();
}
