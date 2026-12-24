using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Cli;

internal static class CliCommands
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    public static bool IsSubcommand(string arg) => arg is
        "status" or "refresh" or "plan" or "rotate-ci" or "diagnostics" or "mcp" or CliSnapshotCommand.SubcommandName;

    public static async Task<int> ExecuteAsync(
        string command,
        IReadOnlyList<string> args,
        HttpClient client,
        (string Url, string Token)? running,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        if (string.Equals(command, CliSnapshotCommand.SubcommandName, StringComparison.Ordinal))
        {
            return await CliSnapshotCommand.RunSnapshotRedactedAsync(args, client, running, stdout, stderr, cancellationToken);
        }

        Result<CliRequest, string> built = BuildRequest(command, args);
        if (built.IsFailure)
        {
            await stderr.WriteLineAsync(built.Error.AsMemory(), cancellationToken);
            return 2;
        }

        if (running is not var (url, token))
        {
            await stderr.WriteLineAsync("No running leader instance found (instance.url missing or stale). Start the service first.".AsMemory(), cancellationToken);
            return 1;
        }

        Result<CliResponse, string> response = await SendAsync(client, url, token, built.Value, cancellationToken);
        if (response.IsFailure)
        {
            await stderr.WriteLineAsync(response.Error.AsMemory(), cancellationToken);
            return 1;
        }

        TextWriter target = response.Value.IsSuccess ? stdout : stderr;
        await target.WriteLineAsync(response.Value.Body.AsMemory(), cancellationToken);
        return response.Value.IsSuccess ? 0 : 1;
    }

    internal static Result<CliRequest, string> BuildRequest(string command, IReadOnlyList<string> args) =>
        command switch
        {
            "status" => BuildStatusRequest(args),
            "plan" => BuildPlanRequest(args),
            "diagnostics" => BuildDiagnosticsRequest(args),
            "refresh" => BuildRefreshRequest(args),
            "rotate-ci" => BuildRotateCiRequest(args),
            _ => Result<CliRequest, string>.Failure("unknown CLI subcommand: " + command),
        };

    internal static async Task<Result<CliResponse, string>> SendAsync(
        HttpClient client,
        string baseUrl,
        string token,
        CliRequest spec,
        CancellationToken cancellationToken)
    {
        string targetUrl = baseUrl.TrimEnd('/') + spec.PathAndQuery;
        using HttpRequestMessage request = new(spec.Method, new Uri(targetUrl, UriKind.Absolute));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (spec.Method != HttpMethod.Get)
        {
            request.Headers.Add(SameOriginMutationFilter.HeaderName, "1");
            if (spec.Body is not null)
            {
                request.Content = new StringContent(spec.Body.ToJsonString(), Encoding.UTF8, "application/json");
            }
        }

        string actor = "cli";
        if (!string.IsNullOrWhiteSpace(spec.Actor))
        {
            actor = spec.Actor;
        }
        else if (!string.IsNullOrWhiteSpace(spec.ClientSource))
        {
            actor = spec.ClientSource;
        }

        request.Headers.TryAddWithoutValidation(Observability.RequestTelemetryMiddleware.ActorHeaderName, actor);

        if (!string.IsNullOrWhiteSpace(spec.IfNoneMatch))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", spec.IfNoneMatch);
        }

        if (!string.IsNullOrWhiteSpace(spec.ClientSource))
        {
            request.Headers.TryAddWithoutValidation(Endpoints.AssignEndpoints.McpClientHeaderName, spec.ClientSource);
        }

        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            string? etag = response.Headers.ETag?.ToString();
            bool ok = (int)response.StatusCode is >= 200 and < 300 || (int)response.StatusCode == 304;
            return Result<CliResponse, string>.Success(new CliResponse((int)response.StatusCode, ok, body, etag));
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return Result<CliResponse, string>.Failure("request to leader failed (" + exception.GetType().Name + "): " + exception.Message);
        }
    }

    private static Result<CliRequest, string> BuildStatusRequest(IReadOnlyList<string> args)
    {
        string? machine = null;
        int index = 0;
        while (index < args.Count)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--machine" when OptionValue(args, index) is string parsedMachine:
                    machine = parsedMachine;
                    index++;
                    break;
                case "--machine":
                    return Result<CliRequest, string>.Failure("--machine requires a machine id");
                case "--json":
                    break;
                default:
                    return Result<CliRequest, string>.Failure("unknown status option: " + arg);
            }

            index++;
        }

        return Result<CliRequest, string>.Success(new CliRequest(HttpMethod.Get, BuildStatusPath(machine), null));
    }

    private static Result<CliRequest, string> BuildPlanRequest(IReadOnlyList<string> args)
    {
        string? unknown = args.FirstOrDefault(static arg => !string.Equals(arg, "--json", StringComparison.Ordinal));
        return unknown is not null
            ? Result<CliRequest, string>.Failure("unknown plan option: " + unknown)
            : Result<CliRequest, string>.Success(new CliRequest(HttpMethod.Get, "/api/recommendations", null));
    }

    internal static string BuildStatusPath(string? machine) =>
        string.IsNullOrWhiteSpace(machine)
            ? "/api/status"
            : "/api/status?machine=" + Uri.EscapeDataString(machine.Trim());

    internal static string BuildDiagnosticsPath(string? machine, int? limit) =>
        BuildDiagnosticsPathRaw(
            machine,
            limit is int lim && lim > 0 ? lim.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);

    private static string BuildDiagnosticsPathRaw(string? machine, string? limit)
    {
        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(limit))
        {
            parts.Add("limit=" + Uri.EscapeDataString(limit));
        }

        if (!string.IsNullOrWhiteSpace(machine))
        {
            parts.Add("machine=" + Uri.EscapeDataString(machine.Trim()));
        }

        return parts.Count == 0 ? "/api/diagnostics" : "/api/diagnostics?" + string.Join('&', parts);
    }

    private static Result<CliRequest, string> BuildDiagnosticsRequest(IReadOnlyList<string> args)
    {
        string? limit = null;
        string? machine = null;
        int index = 0;
        while (index < args.Count)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--limit" when OptionValue(args, index) is string parsedLimit
                    && int.TryParse(parsedLimit, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int numericLimit)
                    && numericLimit > 0:
                    limit = numericLimit.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    index++;
                    break;
                case "--limit":
                    return Result<CliRequest, string>.Failure("--limit requires a positive integer");
                case "--machine" when OptionValue(args, index) is string parsedMachine:
                    machine = parsedMachine;
                    index++;
                    break;
                case "--machine":
                    return Result<CliRequest, string>.Failure("--machine requires a machine id");
                case "--json":
                    break;
                default:
                    return Result<CliRequest, string>.Failure("unknown diagnostics option: " + arg);
            }

            index++;
        }

        return Result<CliRequest, string>.Success(new CliRequest(HttpMethod.Get, BuildDiagnosticsPathRaw(machine, limit), null));
    }

    private static Result<CliRequest, string> BuildRefreshRequest(IReadOnlyList<string> args)
    {
        string? account = null;
        string? machine = null;
        bool wait = false;

        int index = 0;
        while (index < args.Count)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--account" when OptionValue(args, index) is string parsedAccount:
                    account = parsedAccount;
                    index++;
                    break;
                case "--account":
                    return Result<CliRequest, string>.Failure("--account requires an email address");
                case "--machine" when OptionValue(args, index) is string parsedMachine:
                    machine = parsedMachine;
                    index++;
                    break;
                case "--machine":
                    return Result<CliRequest, string>.Failure("--machine requires a machine id");
                case "--wait":
                    wait = true;
                    break;
                default:
                    return Result<CliRequest, string>.Failure("unknown refresh option: " + arg);
            }

            index++;
        }

        string path = BuildRefreshPath(machine, account, wait);
        return Result<CliRequest, string>.Success(new CliRequest(HttpMethod.Post, path, null));
    }

    internal static string BuildRefreshPath(string? machine, string? account, bool wait)
    {
        string query = wait ? "?wait=true" : string.Empty;
        if (!string.IsNullOrWhiteSpace(machine))
        {
            string path = "/api/machines/" + Uri.EscapeDataString(machine) + "/refresh" + query;
            if (!string.IsNullOrWhiteSpace(account))
            {
                path += (wait ? "&" : "?") + "email=" + Uri.EscapeDataString(account);
            }

            return path;
        }

        if (!string.IsNullOrWhiteSpace(account))
        {
            return "/api/accounts/" + Uri.EscapeDataString(account) + "/refresh" + query;
        }

        return "/api/refresh" + query;
    }

    private static Result<CliRequest, string> BuildRotateCiRequest(IReadOnlyList<string> args)
    {
        bool dryRun = false;
        bool allowOverlap = false;
        bool? requeue = null;
        bool force = false;
        string? sourceAccount = null;
        List<string> roles = [];

        int index = 0;
        while (index < args.Count)
        {
            string arg = args[index];
            switch (arg)
            {
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--allow-overlap":
                    allowOverlap = true;
                    break;
                case "--no-requeue":
                    requeue = false;
                    break;
                case "--requeue":
                    requeue = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--account" when OptionValue(args, index) is string account:
                    sourceAccount = account;
                    index++;
                    break;
                case "--account":
                    return Result<CliRequest, string>.Failure("--account requires an email address");
                case "--role" when OptionValue(args, index) is string role:
                    roles.Add(role);
                    index++;
                    break;
                case "--role":
                    return Result<CliRequest, string>.Failure("--role requires a role name");
                case "--roles" when OptionValue(args, index) is string list:
                    string[] parts = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length == 0)
                    {
                        return Result<CliRequest, string>.Failure("--roles requires at least one non-empty role name");
                    }

                    roles.AddRange(parts);
                    index++;
                    break;
                case "--roles":
                    return Result<CliRequest, string>.Failure("--roles requires a comma-separated list of role names");
                default:
                    return Result<CliRequest, string>.Failure("unknown rotate-ci option: " + arg);
            }

            index++;
        }

        JsonObject body = new()
        {
            ["dryRun"] = dryRun,
            ["allowLiveOverlap"] = allowOverlap,
            ["avoidLiveHolders"] = !allowOverlap,
            ["force"] = force,
        };
        if (requeue is bool requeueFlag)
        {
            body["requeueFailedRuns"] = requeueFlag;
        }

        if (!string.IsNullOrWhiteSpace(sourceAccount))
        {
            body["sourceAccount"] = sourceAccount;
        }

        if (roles.Count > 0)
        {
            body["roles"] = new JsonArray([.. roles.Select(static r => (JsonNode)r)]);
        }

        return Result<CliRequest, string>.Success(new CliRequest(HttpMethod.Post, "/api/ci/smart-rotate", body));
    }

    private static string? OptionValue(IReadOnlyList<string> args, int optionIndex)
    {
        string? next = optionIndex + 1 < args.Count ? args[optionIndex + 1] : null;
        return string.IsNullOrWhiteSpace(next) || next.StartsWith('-') ? null : next.Trim();
    }

    internal sealed record CliRequest(
        HttpMethod Method,
        string PathAndQuery,
        JsonObject? Body,
        string? IfNoneMatch = null,
        string? ClientSource = null,
        string? Actor = null);

    internal sealed record CliResponse(int StatusCode, bool IsSuccess, string Body, string? ETag);
}
