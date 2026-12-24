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

            return ReadAnswer(run.Value, repository, runId);
        }, cancellationToken);
    }

    private static Result<Unit, GhApiFailure> ReadAnswer(GhExit exit, string repository, long runId)
    {
        (int status, string[] head, string body) = GhApiReader.Split(exit.StandardOutput);
        if (status is 403 or 429 && GhApiReader.RateLimited(status, head, body))
        {
            return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, status));
        }

        if (exit.ExitCode == 0 && status is >= 200 and < 300)
        {
            return Result<Unit, GhApiFailure>.Success(Unit.Value);
        }

        string answered = status == 0
            ? "gh api exited with code " + exit.ExitCode.ToString(CultureInfo.InvariantCulture)
            : "GitHub answered HTTP " + status.ToString(CultureInfo.InvariantCulture);
        return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(
            answered + " while requeuing run " + runId.ToString(CultureInfo.InvariantCulture) + " in " + repository,
            RateLimited: false,
            status == 0 ? null : status));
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
    private const int MaxAnnotatedJobsPerRun = 5;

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

        RequeuePass pass = new(
            clock.GetUtcNow() - (failureWindow ?? DefaultFailureWindow),
            BuildAllowedLaneWorkflows(laneCatalog?.Snapshot.Catalog));
        foreach (string repository in targets)
        {
            if (pass.IsOver)
            {
                break;
            }

            await RequeueRepositoryAsync(pass, repository, cancellationToken);
        }

        activity?.SetTag("requeue.scanned_repos", pass.ScannedRepositories);
        activity?.SetTag("requeue.requeued_runs", pass.Requeued.Count);
        activity?.SetTag("requeue.rate_limited", pass.RateLimited);
        return new RequeueSummary(pass.ScannedRepositories, pass.CandidateRuns, pass.Requeued, pass.RateLimited, pass.Errors);
    }

    private async Task RequeueRepositoryAsync(RequeuePass pass, string repository, CancellationToken cancellationToken)
    {
        pass.ScannedRepositories++;
        string runsPath = $"repos/{repository}/actions/runs?status=failure&per_page={RunsPerRepo.ToString(CultureInfo.InvariantCulture)}";
        Result<JsonNode, GhApiFailure> runsRead = await reader.GetAsync(runsPath, cancellationToken);
        if (runsRead.IsFailure)
        {
            pass.Record(repository, runsRead.Error);
            return;
        }

        foreach (JsonObject run in (runsRead.Value["workflow_runs"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (pass.IsOver)
            {
                break;
            }

            if (TryReadRunCandidate(run, pass.Cutoff, pass.AllowedWorkflows, out long runId, out string? workflowName))
            {
                pass.CandidateRuns++;
                await RequeueRunAsync(pass, new CandidateRun(repository, runId, workflowName), cancellationToken);
            }
        }
    }

    private async Task RequeueRunAsync(RequeuePass pass, CandidateRun run, CancellationToken cancellationToken)
    {
        string? matchReason = await FindLimitFailureReasonAsync(pass, run, cancellationToken);
        if (matchReason is null)
        {
            return;
        }

        Result<Unit, GhApiFailure> rerun = await rerunClient.RerunFailedJobsAsync(run.Repository, run.RunId, cancellationToken);
        if (rerun.IsFailure)
        {
            pass.Record(run.Label, rerun.Error);
            return;
        }

        pass.Requeued.Add(new RequeuedRunInfo(run.Repository, run.RunId, run.WorkflowName, matchReason));
        telemetry.RecordGhRequeuedRuns(1, run.Repository);
        LogRequeued(run.Repository, run.RunId, matchReason);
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

    private async Task<string?> FindLimitFailureReasonAsync(RequeuePass pass, CandidateRun run, CancellationToken cancellationToken)
    {
        if (await HasKeyCreditStopAsync(pass, run, cancellationToken))
        {
            return "key-credit-stop";
        }

        if (pass.RateLimited || pass.AllowedWorkflows is not { Count: > 0 })
        {
            return null;
        }

        Result<JsonNode, GhApiFailure> jobsRead = await reader.GetAsync(run.Path + "/jobs?per_page=50", cancellationToken);
        if (jobsRead.IsFailure)
        {
            pass.Record(run.Label + " jobs", jobsRead.Error);
            return null;
        }

        List<JsonObject> failedJobs = [.. Objects(jobsRead.Value["jobs"]).Where(HasFailed)];
        foreach (JsonObject job in failedJobs)
        {
            if (MatchFailedJob(job) is string matched)
            {
                return matched;
            }
        }

        return await FindAnnotatedReasonAsync(pass, run.Repository, failedJobs, cancellationToken);
    }

    private async Task<bool> HasKeyCreditStopAsync(RequeuePass pass, CandidateRun run, CancellationToken cancellationToken)
    {
        Result<JsonNode, GhApiFailure> artifactsRead = await reader.GetAsync(run.Path + "/artifacts?per_page=30", cancellationToken);
        if (artifactsRead.IsFailure)
        {
            pass.RecordRateLimit(run.Label + " artifacts", artifactsRead.Error);
            return false;
        }

        return Objects(artifactsRead.Value["artifacts"]).Any(IsLiveKeyCreditStop);
    }

    private async Task<string?> FindAnnotatedReasonAsync(
        RequeuePass pass,
        string repository,
        IEnumerable<JsonObject> failedJobs,
        CancellationToken cancellationToken)
    {
        IEnumerable<long> jobIds = failedJobs
            .Select(static job => TryReadPositiveLong(job["id"], out long jobId) ? jobId : 0)
            .Where(static jobId => jobId > 0)
            .Take(MaxAnnotatedJobsPerRun);
        foreach (long jobId in jobIds)
        {
            string checkRun = jobId.ToString(CultureInfo.InvariantCulture);
            Result<JsonNode, GhApiFailure> annotationsRead = await reader.GetAsync(
                $"repos/{repository}/check-runs/{checkRun}/annotations?per_page=50",
                cancellationToken);
            if (annotationsRead.IsFailure)
            {
                pass.RecordRateLimit($"{repository} check-run {checkRun}", annotationsRead.Error);
                if (pass.RateLimited)
                {
                    return null;
                }

                continue;
            }

            string? matched = Objects(annotationsRead.Value).Select(MatchAnnotation).FirstOrDefault(static reason => reason is not null);
            if (matched is not null)
            {
                return matched;
            }
        }

        return null;
    }

    private static IEnumerable<JsonObject> Objects(JsonNode? node) => (node as JsonArray ?? []).OfType<JsonObject>();

    private static bool HasFailed(JsonObject item) =>
        string.Equals(item["conclusion"]?.GetValue<string>(), "failure", StringComparison.OrdinalIgnoreCase);

    private static string? MatchFailedJob(JsonObject job) =>
        MatchLimitIndicator(job["name"]?.GetValue<string>())
        ?? Objects(job["steps"])
            .Where(HasFailed)
            .Select(static step => MatchLimitIndicator(step["name"]?.GetValue<string>()))
            .FirstOrDefault(static reason => reason is not null);

    private static string? MatchAnnotation(JsonObject annotation) =>
        MatchLimitIndicator(annotation["message"]?.GetValue<string>())
        ?? MatchLimitIndicator(annotation["title"]?.GetValue<string>());

    private static bool IsLiveKeyCreditStop(JsonObject artifact)
    {
        bool expired = artifact["expired"] is JsonValue value && value.TryGetValue(out bool isExpired) && isExpired;
        string? name = artifact["name"]?.GetValue<string>();
        return !expired && name is not null && name.StartsWith("key-credit-stop-", StringComparison.Ordinal);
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

        if (!ComesFromItsOwnRepository(run))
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

        if (!WasUpdatedSince(run, cutoff))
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

    private static bool ComesFromItsOwnRepository(JsonObject run) =>
        TryReadPositiveLong(run["repository"]?["id"], out long repositoryId)
        && TryReadPositiveLong(run["head_repository"]?["id"], out long headRepositoryId)
        && headRepositoryId == repositoryId;

    private static bool WasUpdatedSince(JsonObject run, DateTimeOffset cutoff)
    {
        string? stamp = run["updated_at"]?.GetValue<string>() ?? run["created_at"]?.GetValue<string>();
        return DateTimeOffset.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset updatedAt)
            && updatedAt >= cutoff;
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

    private sealed class RequeuePass(DateTimeOffset cutoff, HashSet<string>? allowedWorkflows)
    {
        public DateTimeOffset Cutoff => cutoff;

        public HashSet<string>? AllowedWorkflows => allowedWorkflows;

        public List<RequeuedRunInfo> Requeued { get; } = [];

        public List<string> Errors { get; } = [];

        public int ScannedRepositories { get; set; }

        public int CandidateRuns { get; set; }

        public bool RateLimited { get; private set; }

        public bool IsOver => RateLimited || Requeued.Count >= MaxRunsRequeuedPerPass;

        public void Record(string subject, GhApiFailure failure)
        {
            Errors.Add(subject + ": " + failure.Message);
            RateLimited |= failure.RateLimited;
        }

        public void RecordRateLimit(string subject, GhApiFailure failure)
        {
            if (failure.RateLimited)
            {
                Record(subject, failure);
            }
        }
    }

    private sealed record CandidateRun(string Repository, long RunId, string? WorkflowName)
    {
        private string Number => RunId.ToString(CultureInfo.InvariantCulture);

        public string Path => $"repos/{Repository}/actions/runs/{Number}";

        public string Label => $"{Repository} run {Number}";
    }
}
