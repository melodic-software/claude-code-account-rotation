using System.Globalization;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed class UnavailableGhActionsRerunClient(string reason) : IGhActionsRerunClient
{
    public Task<Result<Unit, GhApiFailure>> RerunFailedJobsAsync(string repository, long runId, CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, GhApiFailure>.Failure(new GhApiFailure(reason, RateLimited: false)));
}

internal sealed class GhActionsRerunClient(string executable, TimeSpan timeout, GhWriteGate gate) : IGhActionsRerunClient
{
    public static IReadOnlyList<string> Arguments(string repository, long runId) =>
        ["api", "--include", "--method", "POST", $"repos/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}/rerun-failed-jobs"];

    public Task<Result<Unit, GhApiFailure>> RerunFailedJobsAsync(string repository, long runId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(runId);

        return gate.RunAsync(async () =>
        {
            Result<GhExit, string> run = await GhProcess.RunAsync(executable, Arguments(repository, runId), input: null, timeout, cancellationToken);
            if (run.IsFailure)
            {
                return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(run.Error, RateLimited: false));
            }

            return ReadAnswer(run.Value, repository, runId);
        }, cancellationToken);
    }

    private static Result<Unit, GhApiFailure> ReadAnswer(GhExit exit, string repository, long runId)
    {
        (int status, string[] head, string body) = GhApiReader.Split(exit.StandardOutput);
        if (status is 403 or 429 && GhApiReader.RateLimited(status, head, body))
        {
            return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(IGhApiReader.RateLimitMessage, RateLimited: true, status));
        }

        if (exit.ExitCode == 0 && status is >= 200 and < 300)
        {
            return Result<Unit, GhApiFailure>.Success(Unit.Value);
        }

        return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(
            GhApiReader.Answered(status, exit.ExitCode) + " while requeuing run " + runId.ToString(CultureInfo.InvariantCulture) + " in " + repository,
            RateLimited: false,
            status == 0 ? null : status));
    }
}
