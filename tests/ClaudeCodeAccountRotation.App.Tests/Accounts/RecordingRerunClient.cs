using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Accounts;

internal sealed class RecordingRerunClient : IGhActionsRerunClient
{
    public List<(string Repo, long RunId)> Requeued { get; } = [];

    public Task<Result<Unit, GhApiFailure>> RerunFailedJobsAsync(string repository, long runId, CancellationToken cancellationToken)
    {
        Requeued.Add((repository, runId));
        return Task.FromResult(Result<Unit, GhApiFailure>.Success(Unit.Value));
    }
}
