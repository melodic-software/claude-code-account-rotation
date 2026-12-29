using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Routing;

public sealed record CiAccountSearch(Roster Roster, DateTimeOffset Now)
{
    public IReadOnlyList<FleetHolder> ActiveHolders { get; init; } = [];

    public IReadOnlySet<AccountEmail>? Excluded { get; init; }

    public ConflictPolicy ConflictPolicy { get; init; } = ConflictPolicy.AvoidLiveHolders;

    public bool RequireKey { get; init; }

    public bool RequireToken { get; init; } = true;
}
