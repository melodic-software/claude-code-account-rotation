namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IGhActionsRerunClient
{
    Task<Result<Unit, GhApiFailure>> RerunFailedJobsAsync(string repository, long runId, CancellationToken cancellationToken);
}
