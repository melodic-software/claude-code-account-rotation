using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Quota;

public sealed record RefreshCandidate(AccountEmail Email, DateTimeOffset? LastReadAt);

public static class RefreshOrder
{
    public static IReadOnlyList<RefreshCandidate> Order(IReadOnlyList<RefreshCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return [.. candidates
            .OrderBy(candidate => candidate.LastReadAt)
            .ThenBy(candidate => candidate.Email.Value, StringComparer.Ordinal)];
    }
}
