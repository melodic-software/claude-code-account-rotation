using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed record RefreshRequest(
    AccountEmail? Account,
    bool CiRoles = false,
    IReadOnlySet<AccountEmail>? ActiveAccounts = null,
    bool LiveOnly = false)
{
    public static RefreshRequest All { get; } = new(Account: null);

    public static RefreshRequest CiRoleAccounts { get; } = new(Account: null, CiRoles: true);

    public bool IsAll => Account is null && !CiRoles && ActiveAccounts is null;

    public bool AllowParked(bool backsCiRole) => !LiveOnly && (ActiveAccounts is null || backsCiRole);

    public static RefreshRequest One(AccountEmail account, bool liveOnly = false) => new(account, LiveOnly: liveOnly);
}
