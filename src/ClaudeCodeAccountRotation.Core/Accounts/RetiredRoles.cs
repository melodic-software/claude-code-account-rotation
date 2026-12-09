namespace ClaudeCodeAccountRotation.Core.Accounts;

/// <summary>
/// Roster roles no lane can read any more. Two independent sources must agree
/// before a role counts as retired: the lane catalog no longer lists it (and it
/// is not an extra token secret), and its organization's secret listing has
/// neither its token secret nor its key secret. A catalog read alone never
/// releases a role.
/// </summary>
public static class RetiredRoles
{
    public static IReadOnlyList<CiRole> Find(
        Roster roster,
        LaneCatalog catalog,
        Func<CiRole, bool> isExtra,
        IReadOnlyList<OrganizationSecrets> listed)
    {
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(isExtra);
        ArgumentNullException.ThrowIfNull(listed);

        OrganizationSecrets? secrets = listed.FirstOrDefault(read => string.Equals(read.Organization, catalog.Organization, StringComparison.OrdinalIgnoreCase));
        if (secrets is null)
        {
            return [];
        }

        HashSet<string> present = new(secrets.Secrets.Select(static secret => secret.Name), StringComparer.OrdinalIgnoreCase);
        return [.. roster.Entries
            .SelectMany(static entry => entry.CiRoles)
            .Select(static held => held.Role)
            .Distinct()
            .Where(role => IsRetired(role, catalog, isExtra, present))];
    }

    public static Roster Release(Roster roster, IReadOnlyCollection<CiRole> retired)
    {
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(retired);
        return new Roster(roster.Entries.Select(entry => entry.CiRoles.Any(held => retired.Contains(held.Role))
            ? entry.WithCiRoles(entry.CiRoles.Where(held => !retired.Contains(held.Role)))
            : entry));
    }

    private static bool IsRetired(CiRole role, LaneCatalog catalog, Func<CiRole, bool> isExtra, HashSet<string> present)
    {
        bool inCatalogOrganization = role.Scope == CiSecretScope.Organization
            && string.Equals(role.Owner, catalog.Organization, StringComparison.OrdinalIgnoreCase);
        bool namedByLiteralSecret = role.TokenSecretOverride is not null;
        if (!inCatalogOrganization || namedByLiteralSecret || role.Prefix.Length == 0 || isExtra(role))
        {
            return false;
        }

        bool listedByCatalog = catalog.Roles.Any(listedRole => string.Equals(listedRole.Prefix, role.Prefix, StringComparison.OrdinalIgnoreCase));
        bool tokenSecretRemains = present.Contains(role.TokenSecretName);
        bool keySecretRemains = present.Contains(role.Prefix + "_" + CiRole.KeySuffix);
        return !listedByCatalog && !tokenSecretRemains && !keySecretRemains;
    }
}
