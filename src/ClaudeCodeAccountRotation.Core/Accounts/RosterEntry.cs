using System.Collections.Immutable;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public enum BrowserFamily
{
    Chrome,
    Edge,
    Brave,
}

public sealed record RosterEntry(
    AccountEmail Email,
    string? Alias = null,
    BrowserFamily? Browser = null,
    string? BrowserProfileDirectory = null,
    bool Paused = false,
    string? Notes = null,
    DateOnly? CiTokenGeneratedOn = null,
    bool AcknowledgeSharedBrowserProfile = false)
{
    public ImmutableArray<CiRoleAssignment> CiRoles { get; init; } = [];

    public DateOnly? ConsoleApiKeySetOn { get; init; }

    public DateOnly? AdminKeySetOn { get; init; }

    public DateOnly? CiTokenStoredOn { get; init; }

    public DateOnly? CostSettingsConfirmedOn { get; init; }

    public int? ApiCreditResetDay { get; init; }

    public DateTimeOffset? ApiCreditExhaustedAt { get; init; }

    public SubscriptionStatus SubscriptionStatus { get; init; } = SubscriptionStatus.Active;

    public bool IsSubscriptionActive => SubscriptionStatus == SubscriptionStatus.Active;

    public bool IsRotationExcluded => Paused || !IsSubscriptionActive;

    public CiTokenSecret? CiTokenSecret => CiRoles
        .Where(static assignment => assignment.HasToken)
        .OrderBy(static assignment => assignment.TokenSetOn)
        .ThenBy(static assignment => assignment.TokenSetAt)
        .LastOrDefault()?.Role.TokenSecret;

    public bool HasTokenHalf => CiRoles.Any(static assignment => assignment.HasToken);

    public bool BacksCiRole => !CiRoles.IsEmpty;

    public RosterEntry ClaimingToken(CiRole role, DateOnly setOn, DateTimeOffset? setAt) =>
        Claiming(role, held => held with { TokenSetOn = setOn, TokenSetAt = setAt });

    public RosterEntry ClaimingKey(CiRole role, DateOnly setOn, DateTimeOffset? setAt) =>
        Claiming(role, held => held with { KeySetOn = setOn, KeySetAt = setAt });

    private RosterEntry Claiming(CiRole role, Func<CiRoleAssignment, CiRoleAssignment> set)
    {
        ArgumentNullException.ThrowIfNull(role);
        CiRoleAssignment held = CiRoles.FirstOrDefault(assignment => assignment.Role.Equals(role)) ?? new CiRoleAssignment(role);
        CiRoleAssignment claimed = set(held with { Role = role });
        return WithCiRoles(CiRoles.Any(assignment => assignment.Role.Equals(role))
            ? CiRoles.Select(assignment => assignment.Role.Equals(role) ? claimed : assignment)
            : CiRoles.Add(claimed));
    }

    public RosterEntry WithCiRoles(IEnumerable<CiRoleAssignment> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        RosterEntry updated = this with { CiRoles = [.. roles] };
        return updated with
        {
            CiTokenGeneratedOn = updated.CiRoles.Max(static assignment => assignment.TokenSetOn)
                ?? (HasTokenHalf ? null : CiTokenGeneratedOn),
        };
    }

    public bool Equals(RosterEntry? other) =>
        ReferenceEquals(this, other)
        || (other is not null
            && Email == other.Email
            && Alias == other.Alias
            && Browser == other.Browser
            && BrowserProfileDirectory == other.BrowserProfileDirectory
            && Paused == other.Paused
            && Notes == other.Notes
            && CiTokenGeneratedOn == other.CiTokenGeneratedOn
            && AcknowledgeSharedBrowserProfile == other.AcknowledgeSharedBrowserProfile
            && ConsoleApiKeySetOn == other.ConsoleApiKeySetOn
            && AdminKeySetOn == other.AdminKeySetOn
            && CiTokenStoredOn == other.CiTokenStoredOn
            && CostSettingsConfirmedOn == other.CostSettingsConfirmedOn
            && ApiCreditResetDay == other.ApiCreditResetDay
            && ApiCreditExhaustedAt == other.ApiCreditExhaustedAt
            && SubscriptionStatus == other.SubscriptionStatus
            && CiRoles.SequenceEqual(other.CiRoles));

    public override int GetHashCode() =>
        HashCode.Combine(
            HashCode.Combine(Email, Alias, Browser, BrowserProfileDirectory, Paused, Notes, CiTokenGeneratedOn, ConsoleApiKeySetOn),
            AcknowledgeSharedBrowserProfile,
            SubscriptionStatus);
}
