using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed class ClaudeCliUsageReader : ILiveUsageReader
{
    internal static readonly TimeSpan FreshnessTolerance = TimeSpan.FromSeconds(60);

    internal static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan _exitGrace = TimeSpan.FromSeconds(5);

    internal static readonly string[] Arguments =
    [
        "-p",
        "--safe-mode",
        "--no-session-persistence",
        "--input-format", "stream-json",
        "--output-format", "stream-json",
        "--verbose",
    ];

    private readonly ClaudeExecutable _executable;
    private readonly Result<string?, string> _configDirectory;
    private readonly string _workingDirectory;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _timeProvider;

    public ClaudeCliUsageReader(
        ClaudeExecutable executable,
        string liveConfigDirectory,
        string stateFilePath,
        string homeDirectory,
        string workingDirectory,
        TimeSpan timeout,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        _executable = executable;
        _configDirectory = ConfigDirectoryFor(liveConfigDirectory, stateFilePath, homeDirectory);
        _workingDirectory = workingDirectory;
        _timeout = timeout;
        _timeProvider = timeProvider;
    }

    internal static Result<string?, string> ConfigDirectoryFor(string liveConfigDirectory, string stateFilePath, string homeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveConfigDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);
        string live = Path.TrimEndingDirectorySeparator(Path.GetFullPath(liveConfigDirectory));
        string state = Path.GetFullPath(stateFilePath);
        string home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(homeDirectory));
        if (SamePath(state, Path.Combine(live, ".claude.json")))
        {
            return Result<string?, string>.Success(live);
        }

        // CLAUDE_CONFIG_DIR moves .claude.json into the folder it names, so the CLI's default layout must leave it unset:
        // https://code.claude.com/docs/en/claude-directory
        return SamePath(live, Path.Combine(home, ".claude")) && SamePath(state, Path.Combine(home, ".claude.json"))
            ? Result<string?, string>.Success(null)
            : Result<string?, string>.Failure("the state file is neither inside the live directory nor at the CLI's default place beside it, so the CLI cannot be pointed at this layout");
    }

    internal static bool SamePath(string left, string right) =>
        string.Equals(left, right, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal ProcessStartInfo StartInfo(string? configDirectory)
    {
        ProcessStartInfo startInfo = _executable.StartInfo(Arguments, configDirectory);
        startInfo.RedirectStandardInput = true;
        startInfo.WorkingDirectory = _workingDirectory;
        // With this set, the CLI's usage request fails and it answers with its last saved snapshot as if that were current:
        // https://github.com/melodic-software/claude-code-account-rotation/issues/220
        startInfo.Environment.Remove("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC");
        return startInfo;
    }

    public async Task<Result<LiveUsageAnswer, string>> ReadAsync(CancellationToken cancellationToken)
    {
        if (_configDirectory.IsFailure)
        {
            return Failure(_configDirectory.Error);
        }

        try
        {
            Directory.CreateDirectory(_workingDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failure("the CLI's working directory could not be created (" + exception.GetType().Name + ")");
        }

        string requestId = "usage-" + Guid.NewGuid().ToString("N");
        using System.Diagnostics.Process process = new() { StartInfo = StartInfo(_configDirectory.Value) };
        DateTimeOffset startedAt = _timeProvider.GetUtcNow();
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Failure("the CLI could not be started");
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_timeout);
        // Never looked at, but read to the end so a full pipe cannot block the child:
        // https://learn.microsoft.com/en-us/dotnet/api/system.diagnostics.process.standardoutput
        Task<string> standardError = process.StandardError.ReadToEndAsync(budget.Token);
        try
        {
            string? answer;
            try
            {
                await process.StandardInput.WriteLineAsync(Request(requestId).AsMemory(), budget.Token);
                await process.StandardInput.FlushAsync(budget.Token);
                answer = await AnswerLineAsync(process.StandardOutput, requestId, budget.Token);
            }
            catch (IOException)
            {
                answer = null;
            }

            try
            {
                process.StandardInput.Close();
            }
            catch (IOException exception)
            {
                _ = exception;
            }

            if (answer is null)
            {
                await process.WaitForExitAsync(budget.Token);
                return Failure("the CLI exited with code " + process.ExitCode.ToString(CultureInfo.InvariantCulture) + " without answering the usage request; it may be too old for get_usage or --safe-mode");
            }

            using var grace = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            grace.CancelAfter(_exitGrace);
            try
            {
                await process.WaitForExitAsync(grace.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await KillAndReapAsync(process);
            }

            return Parse(answer, requestId, startedAt, _timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await KillAndReapAsync(process);
            return Failure("the CLI did not answer within " + _timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s and was killed");
        }
        catch (OperationCanceledException)
        {
            await KillAndReapAsync(process);
            throw;
        }
        finally
        {
            ChildProcess.ObserveLaterFault(standardError);
        }
    }

    private static async Task KillAndReapAsync(System.Diagnostics.Process process)
    {
        ChildProcess.TryKill(process);
        using CancellationTokenSource bound = new(_exitGrace);
        try
        {
            await process.WaitForExitAsync(bound.Token);
        }
        catch (OperationCanceledException exception)
        {
            _ = exception;
        }
    }

    private static string Request(string requestId) =>
        new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = requestId,
            ["request"] = new JsonObject { ["subtype"] = "get_usage", ["skip_behaviors"] = true },
        }.ToJsonString();

    private static async Task<string?> AnswerLineAsync(StreamReader output, string requestId, CancellationToken cancellationToken)
    {
        while (await output.ReadLineAsync(cancellationToken) is string line)
        {
            if (IsAnswer(line, requestId))
            {
                return line;
            }
        }

        return null;
    }

    private static bool IsAnswer(string line, string requestId)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && Text(root, "type") == "control_response"
                && root.TryGetProperty("response", out JsonElement response)
                && Text(response, "request_id") == requestId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static Result<LiveUsageAnswer, string> Parse(string line, string requestId, DateTimeOffset startedAt, DateTimeOffset now)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return Failure("the CLI's answer did not parse");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("response", out JsonElement envelope)
                || envelope.ValueKind != JsonValueKind.Object
                || Text(envelope, "request_id") != requestId)
            {
                return Failure("the CLI's answer is not the response to the usage request");
            }

            if (Text(envelope, "subtype") != "success"
                || !envelope.TryGetProperty("response", out JsonElement usage)
                || usage.ValueKind != JsonValueKind.Object)
            {
                return Failure("the CLI refused the usage request");
            }

            if (!usage.TryGetProperty("rate_limits_available", out JsonElement available) || available.ValueKind != JsonValueKind.True)
            {
                return Failure("the CLI reports no usage figures for this login");
            }

            if (!usage.TryGetProperty("rate_limits", out JsonElement limits) || limits.ValueKind != JsonValueKind.Object)
            {
                return Failure("the CLI's usage request failed inside the CLI and it had no figures to answer with");
            }

            DateTimeOffset? asOf = limits.TryGetProperty("seven_day_breakdown", out JsonElement breakdown)
                ? JsonInstant.Read(breakdown, "as_of")
                : null;
            if (asOf is not DateTimeOffset captured)
            {
                return Failure("the CLI's answer carries no capture time, so it may be a saved snapshot rather than a read");
            }

            if (captured < startedAt - FreshnessTolerance)
            {
                return Failure(
                    "the CLI answered with a snapshot captured at " + captured.ToString("u", CultureInfo.InvariantCulture)
                    + ", before this read started; CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC set in a settings file's env block is the likely cause");
            }

            Result<JsonObject, string> body = UsageBody(limits);
            if (body.IsFailure)
            {
                return Failure(body.Error);
            }

            return Result<LiveUsageAnswer, string>.Success(new LiveUsageAnswer(body.Value, captured < now ? captured : now));
        }
    }

    private static Result<JsonObject, string> UsageBody(JsonElement limits)
    {
        JsonObject body = new();
        if (limits.TryGetProperty("limits", out JsonElement generic) && generic.ValueKind == JsonValueKind.Array)
        {
            body["limits"] = JsonNode.Parse(generic.GetRawText());
        }
        else if (limits.TryGetProperty("five_hour", out JsonElement fiveHour)
            && fiveHour.ValueKind != JsonValueKind.Null
            && Window("session", "session", fiveHour, scope: null) is null)
        {
            return Result<JsonObject, string>.Failure("the CLI's answer carries a 5-hour window whose figure this build cannot read");
        }
        else
        {
            JsonArray windows = Windows(limits);
            if (windows.Count == 0)
            {
                return Result<JsonObject, string>.Failure("the CLI's answer carries no usage window this build reads");
            }

            body["limits"] = windows;
        }

        if (limits.TryGetProperty("extra_usage", out JsonElement extra) && extra.ValueKind == JsonValueKind.Object)
        {
            body["extra_usage"] = JsonNode.Parse(extra.GetRawText());
        }

        return Result<JsonObject, string>.Success(body);
    }

    private static JsonArray Windows(JsonElement limits)
    {
        JsonArray windows = [];
        if (limits.TryGetProperty("five_hour", out JsonElement fiveHour) && Window("session", "session", fiveHour, scope: null) is JsonObject session)
        {
            windows.Add(session);
        }

        if (limits.TryGetProperty("seven_day", out JsonElement sevenDay) && Window("weekly_all", "weekly", sevenDay, scope: null) is JsonObject weekly)
        {
            windows.Add(weekly);
        }

        if (limits.TryGetProperty("model_scoped", out JsonElement scoped) && scoped.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement model in scoped.EnumerateArray())
            {
                if (Window("weekly_scoped", "weekly", model, Text(model, "display_name")) is JsonObject window)
                {
                    windows.Add(window);
                }
            }
        }

        return windows;
    }

    private static JsonObject? Window(string kind, string group, JsonElement window, string? scope)
    {
        if (window.ValueKind != JsonValueKind.Object
            || !window.TryGetProperty("utilization", out JsonElement utilization)
            || utilization.ValueKind != JsonValueKind.Number
            || !utilization.TryGetDouble(out double percent)
            || percent is < 0 or > 100)
        {
            return null;
        }

        JsonObject entry = new()
        {
            ["kind"] = kind,
            ["group"] = group,
            ["percent"] = percent,
            ["is_active"] = true,
        };
        if (JsonInstant.Read(window, "resets_at") is DateTimeOffset resetsAt)
        {
            entry["resets_at"] = resetsAt.ToString("O", CultureInfo.InvariantCulture);
        }

        if (scope is not null)
        {
            entry["scope"] = new JsonObject { ["model"] = new JsonObject { ["display_name"] = scope } };
        }

        return entry;
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static Result<LiveUsageAnswer, string> Failure(string reason) => Result<LiveUsageAnswer, string>.Failure(reason);
}
