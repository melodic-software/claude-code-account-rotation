namespace ClaudeCodeAccountRotation.Core.Switching;

public sealed record ManagedLoginPolicy(string? ForceLoginOrgUuid, string Source, bool Unreadable = false)
{
    public static ManagedLoginPolicy None { get; } = new(null, "no managed settings found");

    public bool BlocksSwitching => !string.IsNullOrEmpty(ForceLoginOrgUuid) || Unreadable;

    public SwitchRefusal? RefusalOrNull()
    {
        if (Unreadable)
        {
            return SwitchRefusal.ManagedPolicyUnreadable;
        }

        return BlocksSwitching ? SwitchRefusal.SwitchingBlockedByManagedPolicy : null;
    }
}
