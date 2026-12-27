namespace ClaudeCodeAccountRotation.Core.Ports;

public interface ILeaderChild : IDisposable
{
    int? ExitCode { get; }

    int Id { get; }

    bool TryStop(TimeSpan wait);
}

public delegate Result<ILeaderChild, string> LeaderChildFactory(IReadOnlyList<string> arguments);
