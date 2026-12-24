using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal interface IGhActionsRerunClient
{
    Task<Result<Unit, GhApiFailure>> RerunFailedJobsAsync(string repository, long runId, CancellationToken cancellationToken);
}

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

            (int status, string[] head, string body) = GhApiReader.Split(run.Value.StandardOutput);
            if (status is 403 or 429 && GhApiReader.RateLimited(status, head, body))
            {
                return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, status));
            }

            if (run.Value.ExitCode != 0 || status is < 200 or >= 300)
            {
                string answered = status == 0
                    ? "gh api exited with code " + run.Value.ExitCode.ToString(CultureInfo.InvariantCulture)
                    : "GitHub answered HTTP " + status.ToString(CultureInfo.InvariantCulture);
                return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(
                    answered + " while requeuing run " + runId.ToString(CultureInfo.InvariantCulture) + " in " + repository,
                    RateLimited: false,
                    status == 0 ? null : status));
            }

            return Result<Unit, GhApiFailure>.Success(Unit.Value);
        }, cancellationToken);
    }
}

internal sealed record RequeueSummary(
    int ScannedRepositories,
    int CandidateRuns,
    IReadOnlyList<RequeuedRunInfo> RequeuedRuns,
    bool RateLimited,
    IReadOnlyList<string> Errors);

internal sealed record RequeuedRunInfo(string Repository, long RunId, string? WorkflowName, string MatchedReason);

internal sealed partial class GhActionsRequeueService(
    ClaudeCodeAccountRotationConfiguration configuration,
    IGhApiReader reader,
    IGhActionsRerunClient rerunClient,
    TimeProvider clock,
    AppTelemetry telemetry,
    ILogger<GhActionsRequeueService> logger,
    LaneCatalogStore? laneCatalog = null)
{
    public static readonly TimeSpan DefaultFailureWindow = TimeSpan.FromHours(2);

    internal const int MaxRunAttempt = 3;

    private const int RunsPerRepo = 30;
    private const int MaxRunsRequeuedPerPass = 10;

    private static readonly HashSet<string> _trustedEvents = new(StringComparer.OrdinalIgnoreCase)
    {
        "push",
        "schedule",
        "workflow_dispatch",
        "workflow_run",
        "merge_group",
        "pull_request",
    };

    private static readonly string[] _limitIndicators =
    [
        "rate_limit",
        "rate limit",
        "usage limit",
        "spend_limit",
        "spend limit",
        "key-credit-stop",
        "credit balance",
        "quota exceeded",
        "overloaded_error",
        "hit your limit",
    ];

    public async Task<RequeueSummary> RequeueLimitFailedRunsAsync(
        IReadOnlyList<string>? repositories,
        TimeSpan? failureWindow,
        CancellationToken cancellationToken)
    {
        using System.Diagnostics.Activity? activity = telemetry.StartActivity("ci.gh_requeue");
        IReadOnlyList<string> targets = repositories is { Count: > 0 }
            ? repositories
            : configuration.LaneRepositories ?? [];
        if (targets.Count == 0)
        {
            return new RequeueSummary(0, 0, [], RateLimited: false, []);
        }

        DateTimeOffset cutoff = clock.GetUtcNow() - (failureWindow ?? DefaultFailureWindow);
        HashSet<string>? allowedWorkflows = BuildAllowedLaneWorkflows(laneCatalog?.Snapshot.Catalog);
        bool allowTextMatching = allowedWorkflows is { Count: > 0 };
        List<RequeuedRunInfo> requeued = [];
        List<string> errors = [];
        int scanned = 0;
        int candidates = 0;
        bool rateLimited = false;

        foreach (string repository in targets)
        {
            if (rateLimited || requeued.Count >= MaxRunsRequeuedPerPass)
            {
                break;
            }

            scanned++;
            string runsPath = $"repos/{repository}/actions/runs?status=failure&per_page={RunsPerRepo.ToString(CultureInfo.InvariantCulture)}";
            Result<JsonNode, GhApiFailure> runsRead = await reader.GetAsync(runsPath, cancellationToken);
            if (runsRead.IsFailure)
            {
                errors.Add($"{repository}: {runsRead.Error.Message}");
                if (runsRead.Error.RateLimited)
                {
                    rateLimited = true;
                    break;
                }

                continue;
            }

            if (runsRead.Value["workflow_runs"] is not JsonArray runs)
            {
                continue;
            }

            foreach (JsonObject run in runs.OfType<JsonObject>())
            {
                if (rateLimited || requeued.Count >= MaxRunsRequeuedPerPass)
                {
                    break;
                }

                if (!TryReadRunCandidate(run, cutoff, allowedWorkflows, out long runId, out string? workflowName))
                {
                    continue;
                }

                candidates++;
                (string? matchReason, bool inspectRateLimited) = await FindLimitFailureReasonAsync(
                    repository,
                    runId,
                    allowTextMatching,
                    errors,
                    cancellationToken);
                if (inspectRateLimited)
                {
                    rateLimited = true;
                    break;
                }

                if (matchReason is null)
                {
                    continue;
                }

                Result<Unit, GhApiFailure> rerun = await rerunClient.RerunFailedJobsAsync(repository, runId, cancellationToken);
                if (rerun.IsFailure)
                {
                    errors.Add($"{repository} run {runId.ToString(CultureInfo.InvariantCulture)}: {rerun.Error.Message}");
                    if (rerun.Error.RateLimited)
                    {
                        rateLimited = true;
                        break;
                    }

                    continue;
                }

                requeued.Add(new RequeuedRunInfo(repository, runId, workflowName, matchReason));
                telemetry.RecordGhRequeuedRuns(1, repository);
                LogRequeued(repository, runId, matchReason);
            }
        }

        activity?.SetTag("requeue.scanned_repos", scanned);
        activity?.SetTag("requeue.requeued_runs", requeued.Count);
        activity?.SetTag("requeue.rate_limited", rateLimited);
        return new RequeueSummary(scanned, candidates, requeued, rateLimited, errors);
    }

    internal static string? MatchLimitIndicator(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string? phrase = _limitIndicators.FirstOrDefault(indicator => text.Contains(indicator, StringComparison.OrdinalIgnoreCase));
        if (phrase is not null)
        {
            return phrase;
        }

        return Http429ContextPattern().IsMatch(text) ? "http_429" : null;
    }

    private async Task<(string? Reason, bool RateLimited)> FindLimitFailureReasonAsync(
        string repository,
        long runId,
        bool allowTextMatching,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        string artifactsPath = $"repos/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}/artifacts?per_page=30";
        Result<JsonNode, GhApiFailure> artifactsRead = await reader.GetAsync(artifactsPath, cancellationToken);
        if (artifactsRead.IsFailure)
        {
            if (artifactsRead.Error.RateLimited)
            {
                errors.Add($"{repository} run {runId.ToString(CultureInfo.InvariantCulture)} artifacts: {artifactsRead.Error.Message}");
                return (null, true);
            }
        }
        else if (artifactsRead.Value["artifacts"] is JsonArray artifacts)
        {
            foreach (JsonObject artifact in artifacts.OfType<JsonObject>())
            {
                bool expired = artifact["expired"] is JsonValue expVal && expVal.TryGetValue(out bool isExp) && isExp;
                string? name = artifact["name"]?.GetValue<string>();
                if (!expired && !string.IsNullOrWhiteSpace(name) && name.StartsWith("key-credit-stop-", StringComparison.Ordinal))
                {
                    return ("key-credit-stop", false);
                }
            }
        }

        if (!allowTextMatching)
        {
            return (null, false);
        }
        string jobsPath = $"repos/{repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}/jobs?per_page=50";
        Result<JsonNode, GhApiFailure> jobsRead = await reader.GetAsync(jobsPath, cancellationToken);
        if (jobsRead.IsFailure)
        {
            errors.Add($"{repository} run {runId.ToString(CultureInfo.InvariantCulture)} jobs: {jobsRead.Error.Message}");
            return (null, jobsRead.Error.RateLimited);
        }

        if (jobsRead.Value["jobs"] is not JsonArray jobs)
        {
            return (null, false);
        }

        List<long> failedJobIds = [];
        foreach (JsonObject job in jobs.OfType<JsonObject>())
        {
            string? conclusion = job["conclusion"]?.GetValue<string>();
            if (!string.Equals(conclusion, "failure", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (MatchLimitIndicator(job["name"]?.GetValue<string>()) is string jobNameMatch)
            {
                return (jobNameMatch, false);
            }

            if (job["steps"] is JsonArray steps)
            {
                foreach (JsonObject step in steps.OfType<JsonObject>())
                {
                    if (string.Equals(step["conclusion"]?.GetValue<string>(), "failure", StringComparison.OrdinalIgnoreCase)
                        && MatchLimitIndicator(step["name"]?.GetValue<string>()) is string stepMatch)
                    {
                        return (stepMatch, false);
                    }
                }
            }

            if (TryReadPositiveLong(job["id"], out long jobId))
            {
                failedJobIds.Add(jobId);
            }
        }

        foreach (long jobId in failedJobIds.Take(5))
        {
            string annotationsPath = $"repos/{repository}/check-runs/{jobId.ToString(CultureInfo.InvariantCulture)}/annotations?per_page=50";
            Result<JsonNode, GhApiFailure> annotationsRead = await reader.GetAsync(annotationsPath, cancellationToken);
            if (annotationsRead.IsFailure)
            {
                if (annotationsRead.Error.RateLimited)
                {
                    errors.Add($"{repository} check-run {jobId.ToString(CultureInfo.InvariantCulture)}: {annotationsRead.Error.Message}");
                    return (null, true);
                }

                continue;
            }

            if (annotationsRead.Value is not JsonArray annotations)
            {
                continue;
            }

            foreach (JsonObject annotation in annotations.OfType<JsonObject>())
            {
                string? matched = MatchLimitIndicator(annotation["message"]?.GetValue<string>())
                    ?? MatchLimitIndicator(annotation["title"]?.GetValue<string>());
                if (matched is not null)
                {
                    return (matched, false);
                }
            }
        }

        return (null, false);
    }

    private static bool TryReadRunCandidate(
        JsonObject run,
        DateTimeOffset cutoff,
        HashSet<string>? allowedWorkflows,
        out long runId,
        out string? workflowName)
    {
        runId = 0;
        workflowName = null;
        if (!TryReadPositiveLong(run["id"], out runId))
        {
            return false;
        }

        if (!TryReadPositiveLong(run["repository"]?["id"], out long repositoryId)
            || !TryReadPositiveLong(run["head_repository"]?["id"], out long headRepositoryId)
            || headRepositoryId != repositoryId)
        {
            return false;
        }

        string? eventName = run["event"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(eventName) || !_trustedEvents.Contains(eventName))
        {
            return false;
        }

        if (run["run_attempt"] is not null
            && (!TryReadPositiveLong(run["run_attempt"], out long attempt) || attempt >= MaxRunAttempt))
        {
            return false;
        }

        string? stamp = run["updated_at"]?.GetValue<string>() ?? run["created_at"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(stamp)
            || !DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset updatedAt)
            || updatedAt < cutoff)
        {
            return false;
        }

        workflowName = run["name"]?.GetValue<string>();
        if (allowedWorkflows is { Count: > 0 })
        {
            string? workflowPath = run["path"]?.GetValue<string>();
            string? workflowFile = string.IsNullOrWhiteSpace(workflowPath) ? null : Path.GetFileName(workflowPath.Trim());
            if (workflowFile is null || !allowedWorkflows.Contains(workflowFile))
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<string>? BuildAllowedLaneWorkflows(LaneCatalog? catalog)
    {
        if (catalog is null)
        {
            return null;
        }

        HashSet<string> workflows = new(
            catalog.Roles
                .SelectMany(static role => role.Lanes)
                .Where(static lane => !string.IsNullOrWhiteSpace(lane.Workflow))
                .Select(static lane => Path.GetFileName(lane.Workflow.Trim())),
            StringComparer.OrdinalIgnoreCase);

        return workflows.Count > 0 ? workflows : null;
    }

    [GeneratedRegex(@"\b(?:http(?:\s*/?\s*\d(?:\.\d)?)?\s+|status(?:\s+code)?\s*[:=]?\s*|error\s+)429\b|\b429\s+(?:too\s+many\s+requests|rate[\s_-]*limit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Http429ContextPattern();

    private static bool TryReadPositiveLong(JsonNode? node, out long value)
    {
        if (node is JsonValue number && number.GetValueKind() == JsonValueKind.Number
            && long.TryParse(number.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value > 0)
        {
            return true;
        }

        value = 0;
        return false;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Requeued failed GitHub Actions run {RunId} in {Repository} (matched {Reason})")]
    private partial void LogRequeued(string repository, long runId, string reason);
}
