using System.Text.RegularExpressions;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public enum CiSecretScope
{
    Repository,
    Organization,
}

public sealed partial record CiTokenSecret(string Name, CiSecretScope Scope, string Owner)
{
    public const string DefaultName = "CLAUDE_CODE_OAUTH_TOKEN";

    public static Result<CiTokenSecret, string> Parse(string? name, string? repository, string? organization)
    {
        string trimmedName = (name ?? string.Empty).Trim();
        // Secret name rules: https://docs.github.com/en/actions/reference/security/secrets#naming-your-secrets
        if (!SecretNamePattern().IsMatch(trimmedName) || trimmedName.StartsWith("GITHUB_", StringComparison.OrdinalIgnoreCase))
        {
            return Result<CiTokenSecret, string>.Failure(
                "a secret name holds only letters, digits and underscores, starts with neither a digit nor GITHUB_, and is at most 100 characters");
        }

        string? repo = string.IsNullOrWhiteSpace(repository) ? null : repository.Trim();
        string? org = string.IsNullOrWhiteSpace(organization) ? null : organization.Trim();
        if ((repo is null) == (org is null))
        {
            return Result<CiTokenSecret, string>.Failure("name exactly one of a repository (owner/name) or an organization");
        }

        if (repo is not null)
        {
            return IsRepository(repo)
                ? Result<CiTokenSecret, string>.Success(new CiTokenSecret(trimmedName, CiSecretScope.Repository, repo))
                : Result<CiTokenSecret, string>.Failure("a repository is written owner/name");
        }

        return IsOwner(org!)
            ? Result<CiTokenSecret, string>.Success(new CiTokenSecret(trimmedName, CiSecretScope.Organization, org!))
            : Result<CiTokenSecret, string>.Failure("an organization is its GitHub login: letters, digits and single hyphens");
    }

    public static bool IsOwner(string value) => OwnerPattern().IsMatch(value);

    public static bool IsRepository(string value) => RepositoryPattern().IsMatch(value);

    public const string RepositorySecretRefusal =
        "a CI credential is set on an organization, never on one repository";

    public override string ToString() => Name + (Scope == CiSecretScope.Repository ? " in " : " in org ") + Owner;

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,99}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SecretNamePattern();

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}/[A-Za-z0-9._-]{1,100}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OwnerPattern();
}
