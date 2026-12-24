using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public enum RoleHalf
{
    Token,
    Key,
}

public enum RoleSecretVerdict
{
    Ok,

    ChangedOutsideTool,

    Unknown,

    Missing,
}

public enum UnknownReason
{
    NoInstant,

    OlderThanWrite,

    NoListedTime,
}

public sealed record ClaimedHalf(
    AccountEmail Holder,
    CiRole Role,
    RoleHalf Half,
    string SecretName,
    RoleSecretVerdict Verdict,
    UnknownReason? Reason = null);

public sealed record RoleSecretReport(DateTimeOffset CheckedAt, ImmutableArray<ClaimedHalf> Claimed, ImmutableArray<RoleSecrets> Unclaimed);

public static class RoleSecretCheck
{
    public static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);

    public static RoleSecretReport Evaluate(Roster roster, RoleCatalog secrets, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(zone);
        ImmutableArray<ClaimedHalf>.Builder claimed = ImmutableArray.CreateBuilder<ClaimedHalf>();
        HashSet<CiRole> held = [];
        foreach (RosterEntry entry in roster.Entries)
        {
            foreach (CiRoleAssignment assignment in entry.CiRoles)
            {
                held.Add(assignment.Role);
                if (!secrets.Covers(assignment.Role))
                {
                    continue;
                }

                if (assignment.TokenSetOn is DateOnly tokenSetOn)
                {
                    claimed.Add(Judge(new HalfClaim(entry.Email, assignment.Role, RoleHalf.Token, assignment.Role.TokenSecretName, tokenSetOn, assignment.TokenSetAt), secrets, zone));
                }

                if (assignment.KeySetOn is DateOnly keySetOn && assignment.Role.KeySecretName is string keySecret)
                {
                    claimed.Add(Judge(new HalfClaim(entry.Email, assignment.Role, RoleHalf.Key, keySecret, keySetOn, assignment.KeySetAt), secrets, zone));
                }
            }
        }

        ImmutableArray<RoleSecrets> unclaimed = [.. secrets.Roles.Values
            .Where(role => !held.Contains(role.Role))
            .OrderBy(static role => role.Role.Owner, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static role => role.Role.Prefix, StringComparer.OrdinalIgnoreCase)];
        return new RoleSecretReport(now, claimed.ToImmutable(), unclaimed);
    }

    private static ClaimedHalf Judge(HalfClaim claim, RoleCatalog secrets, TimeZoneInfo zone)
    {
        ListedSecret? listed = secrets.Find(claim.Role.Owner, claim.SecretName);
        (RoleSecretVerdict verdict, UnknownReason? reason) = listed switch
        {
            null => (RoleSecretVerdict.Missing, null),
            { UpdatedAt: not DateTimeOffset } => (RoleSecretVerdict.Unknown, UnknownReason.NoListedTime),
            { UpdatedAt: DateTimeOffset updated } when claim.SetAt is DateTimeOffset at =>
                CompareToWriteInstant(updated, at),
            { UpdatedAt: DateTimeOffset updated } =>
                DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(updated, zone).DateTime) > claim.SetOn
                    ? (RoleSecretVerdict.ChangedOutsideTool, null)
                    : (RoleSecretVerdict.Unknown, UnknownReason.NoInstant),
        };
        return new ClaimedHalf(claim.Holder, claim.Role, claim.Half, claim.SecretName, verdict, reason);
    }

    private static (RoleSecretVerdict Verdict, UnknownReason? Reason) CompareToWriteInstant(DateTimeOffset updated, DateTimeOffset written)
    {
        if (updated > written + ClockSkew)
        {
            return (RoleSecretVerdict.ChangedOutsideTool, null);
        }

        if (updated < written - ClockSkew)
        {
            return (RoleSecretVerdict.Unknown, UnknownReason.OlderThanWrite);
        }

        return (RoleSecretVerdict.Ok, null);
    }

    private sealed record HalfClaim(
        AccountEmail Holder,
        CiRole Role,
        RoleHalf Half,
        string SecretName,
        DateOnly SetOn,
        DateTimeOffset? SetAt);
}
