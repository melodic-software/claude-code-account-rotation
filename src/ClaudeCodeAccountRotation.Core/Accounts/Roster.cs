using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public sealed class Roster
{
    public static readonly Roster Empty = new([]);

    private readonly List<RosterEntry> _entries;

    public Roster(IEnumerable<RosterEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries = [.. entries];
        _entries.Sort(static (left, right) => string.CompareOrdinal(left.Email.Value, right.Email.Value));
    }

    public IReadOnlyList<RosterEntry> Entries => _entries;

    public RosterEntry? Find(AccountEmail email) => _entries.Find(entry => entry.Email == email);

    public RosterEntry? HolderOf(CiRole role, bool keyHalf) =>
        _entries.Find(entry => entry.CiRoles.Any(assignment =>
            assignment.Role.Equals(role) && (keyHalf ? assignment.HasKey : assignment.HasToken)));

    public IReadOnlyList<AccountEmail> SharedBrowserProfileWith(AccountEmail email)
    {
        if (Find(email) is not { Browser: BrowserFamily browser, BrowserProfileDirectory: string directory }
            || string.IsNullOrWhiteSpace(directory))
        {
            return [];
        }

        return [.. _entries
            .Where(other => other.Email != email
                && other.Browser == browser
                && !string.IsNullOrWhiteSpace(other.BrowserProfileDirectory)
                // Folder name case on Windows: https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file#naming-conventions
                && string.Equals(other.BrowserProfileDirectory, directory, StringComparison.OrdinalIgnoreCase))
            .Select(static other => other.Email)];
    }

    public Roster With(RosterEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        IEnumerable<RosterEntry> others = _entries.Where(existing => existing.Email != entry.Email);
        if (!entry.CiRoles.IsEmpty)
        {
            RosterEntry? before = Find(entry.Email);
            others = others.Select(existing => existing.WithCiRoles(
                existing.CiRoles.Select(held => Released(held, entry, before)).OfType<CiRoleAssignment>()));
        }
        else if (entry.CiTokenGeneratedOn is not null)
        {
            others = others.Select(static existing => existing.CiRoles.IsEmpty && existing.CiTokenGeneratedOn is not null
                ? existing with { CiTokenGeneratedOn = null }
                : existing);
        }

        return new Roster(others.Append(entry));
    }

    private static CiRoleAssignment? Released(CiRoleAssignment held, RosterEntry entry, RosterEntry? before)
    {
        CiRoleAssignment? claim = entry.CiRoles.FirstOrDefault(assignment => assignment.Role.Equals(held.Role));
        if (claim is null)
        {
            return held;
        }

        CiRoleAssignment? prior = before?.CiRoles.FirstOrDefault(assignment => assignment.Role.Equals(held.Role));
        bool tokenTaken = claim.HasToken && (claim.TokenSetOn, claim.TokenSetAt) != (prior?.TokenSetOn, prior?.TokenSetAt);
        bool keyTaken = claim.HasKey && (claim.KeySetOn, claim.KeySetAt) != (prior?.KeySetOn, prior?.KeySetAt);
        return held.WithoutHalves(tokenTaken, keyTaken);
    }

    public Roster Without(AccountEmail email) => new(_entries.Where(entry => entry.Email != email));
}
