using System.Collections.Immutable;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public sealed record ListedSecret(string Name, DateTimeOffset? UpdatedAt);

public sealed record OrganizationSecrets(string Organization, IReadOnlyList<ListedSecret> Secrets);

public sealed record RoleSecrets(CiRole Role, ListedSecret? Token, ListedSecret? Key)
{
    public bool HasToken => Token is not null;

    public bool HasKey => Key is not null;
}

public sealed class RoleCatalog
{
    private readonly ImmutableDictionary<string, ImmutableDictionary<string, ListedSecret>> _secrets;

    private RoleCatalog(
        ImmutableDictionary<CiRole, RoleSecrets> roles,
        ImmutableDictionary<string, ImmutableDictionary<string, ListedSecret>> secrets)
    {
        Roles = roles;
        _secrets = secrets;
    }

    public ImmutableDictionary<CiRole, RoleSecrets> Roles { get; }

    public IEnumerable<string> Organizations => _secrets.Keys;

    public static RoleCatalog From(IEnumerable<OrganizationSecrets> organizations)
    {
        ArgumentNullException.ThrowIfNull(organizations);
        Dictionary<CiRole, RoleSecrets> roles = [];
        ImmutableDictionary<string, ImmutableDictionary<string, ListedSecret>>.Builder secrets =
            ImmutableDictionary.CreateBuilder<string, ImmutableDictionary<string, ListedSecret>>(StringComparer.OrdinalIgnoreCase);
        foreach (OrganizationSecrets organization in organizations)
        {
            ImmutableDictionary<string, ListedSecret>.Builder byName = ImmutableDictionary.CreateBuilder<string, ListedSecret>(StringComparer.OrdinalIgnoreCase);
            foreach (ListedSecret secret in organization.Secrets)
            {
                byName[secret.Name] = secret;
                if (Half(secret.Name) is not (string prefix, bool isKey))
                {
                    continue;
                }

                CiRole role = new(prefix, CiSecretScope.Organization, organization.Organization);
                RoleSecrets held = roles.GetValueOrDefault(role) ?? new RoleSecrets(role, null, null);
                roles[role] = isKey ? held with { Key = secret } : held with { Token = secret };
            }

            secrets[organization.Organization] = byName.ToImmutable();
        }

        return new RoleCatalog(roles.ToImmutableDictionary(), secrets.ToImmutable());
    }

    public bool Covers(CiRole role)
    {
        ArgumentNullException.ThrowIfNull(role);
        return role.Scope == CiSecretScope.Organization && _secrets.ContainsKey(role.Owner);
    }

    public ListedSecret? Find(string organization, string name) =>
        _secrets.TryGetValue(organization, out ImmutableDictionary<string, ListedSecret>? byName)
            ? byName.GetValueOrDefault(name)
            : null;

    private static (string Prefix, bool IsKey)? Half(string name)
    {
        if (string.Equals(name, CiRole.TokenSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return (string.Empty, false);
        }

        foreach ((string suffix, bool isKey) in new[] { ("_" + CiRole.TokenSuffix, false), ("_" + CiRole.KeySuffix, true) })
        {
            if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return (name[..^suffix.Length], isKey);
            }
        }

        return null;
    }
}
