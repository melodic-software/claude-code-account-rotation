using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Configuration;

public sealed record PeerLaunch(string Distribution, string User, string ExecutablePath, int Port, string? ConfigPath = null);

public sealed record PeerConfiguration(
    SideName Side,
    Uri BaseAddress,
    string StorePathFromPeer,
    PeerLaunch? Launch = null,
    string? Distribution = null,
    string? User = null,
    string? ConfigPath = null)
{
    public PeerFollowerIdentity? FollowerIdentity
    {
        get
        {
            if (Launch is PeerLaunch launch)
            {
                return new PeerFollowerIdentity(launch.Distribution, launch.User, launch.ConfigPath);
            }

            if (string.IsNullOrWhiteSpace(Distribution) || string.IsNullOrWhiteSpace(User))
            {
                return null;
            }

            return new PeerFollowerIdentity(Distribution, User, ConfigPath);
        }
    }
}

public readonly record struct PeerFollowerIdentity(string Distribution, string User, string? ConfigPath);
