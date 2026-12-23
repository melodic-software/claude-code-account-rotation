namespace ClaudeCodeAccountRotation.Core.Accounts;

/// <summary>
/// One role an account backs, and when each of its two secrets was set from
/// that account. A half is set when its date is; the instant beside it is null
/// for a half set by hand or recorded by an earlier release. Nothing here is
/// read back from GitHub.
/// </summary>
public sealed record CiRoleAssignment(
    CiRole Role,
    DateOnly? TokenSetOn = null,
    DateTimeOffset? TokenSetAt = null,
    DateOnly? KeySetOn = null,
    DateTimeOffset? KeySetAt = null)
{
    public bool HasToken => TokenSetOn is not null;

    public bool HasKey => KeySetOn is not null;

    /// <summary>This assignment with the named halves cleared, or null when neither half is left.</summary>
    internal CiRoleAssignment? WithoutHalves(bool token, bool key)
    {
        CiRoleAssignment kept = this with
        {
            TokenSetOn = token ? null : TokenSetOn,
            TokenSetAt = token ? null : TokenSetAt,
            KeySetOn = key ? null : KeySetOn,
            KeySetAt = key ? null : KeySetAt,
        };
        return kept.HasToken || kept.HasKey ? kept : null;
    }
}
