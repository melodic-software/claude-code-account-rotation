namespace ClaudeCodeAccountRotation.Core.Accounts;

public sealed record CiRoleAssignment(
    CiRole Role,
    DateOnly? TokenSetOn = null,
    DateTimeOffset? TokenSetAt = null,
    DateOnly? KeySetOn = null,
    DateTimeOffset? KeySetAt = null)
{
    public bool HasToken => TokenSetOn is not null;

    public bool HasKey => KeySetOn is not null;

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
