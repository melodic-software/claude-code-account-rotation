namespace ClaudeCodeAccountRotation.Core.Ports;

/// <summary>Where a node stands relative to its target release version.</summary>
public enum ConvergenceState
{
    Converged,
    UpdateAvailable,
    Draining,
    BlockedByInFlightWork,
    VersionDrift,
}

/// <summary>Current convergence snapshot for a rotation node.</summary>
public sealed record ConvergenceStatus(
    ConvergenceState State,
    string CurrentVersion,
    string? TargetVersion,
    string? Detail = null);

/// <summary>
/// Convergence and graceful drain seam for coordinating version alignment
/// without aborting switches, imports, or role assignments in flight.
/// </summary>
public interface IUpdateConverger
{
    Task<Result<ConvergenceStatus, string>> CheckStatusAsync(CancellationToken cancellationToken);

    Task<Result<ConvergenceStatus, string>> RequestDrainAsync(
        string targetVersion,
        CancellationToken cancellationToken);
}
