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
        "status" or "refresh" or "plan" or "rotate-ci" or "diagnostics" or "mcp";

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

        if (running is not var (url, token))
        {
            await stderr.WriteLineAsync("No running leader instance found (instance.url missing or stale). Start the service first.".AsMemory(), cancellationToken);
            return 1;
        }

        Result<CliRequest, string> built = BuildRequest(command, args);
        if (built.IsFailure)
        {
            await stderr.WriteLineAsync(built.Error.AsMemory(), cancellationToken);
            return 2;
        }

        Result<CliResponse, string> response = await SendAsync(client, url, token, built.Value, cancellationToken);
        if (response.IsFailure)
        {
            await stderr.WriteLineAsync(response.Error.AsMemory(), cancellationToken);
            return 1;
        }

        await stdout.WriteLineAsync(response.Value.Body.AsMemory(), cancellationToken);
        return response.Value.IsSuccess ? 0 : 1;
    }

    internal static Result<CliRequest, string> BuildRequest(string command, IReadOnlyList<string> args) =>
        command switch
        {
            "status" => BuildStatusRequest(args),
            "plan" => Result<CliRequest, string>.Success(new CliRequest(HttpMethod.Get, "/api/recommendations", null)),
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
            if (args[index] == "--machine" && index + 1 < args.Count)
            {
                machine = args[++index];
            }

            index++;
        }

        return Result<CliRequest, string>.Success(new CliRequest(HttpMethod.Get, BuildStatusPath(machine), null));
    }

    internal static string BuildStatusPath(string? machine) =>
        string.IsNullOrWhiteSpace(machine)
            ? "/api/status"
            : "/api/status?machine=" + Uri.EscapeDataString(machine.Trim());

    internal static string BuildDiagnosticsPath(string? machine, int? limit)
    {
        List<string> parts = [];
        if (limit is int lim && lim > 0)
        {
            parts.Add("limit=" + lim.ToString(System.Globalization.CultureInfo.InvariantCulture));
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
            if (args[index] == "--limit" && index + 1 < args.Count)
            {
                limit = args[++index];
            }
            else if (args[index] == "--machine" && index + 1 < args.Count)
            {
                machine = args[++index];
            }

            index++;
        }

        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(limit))
        {
            parts.Add("limit=" + Uri.EscapeDataString(limit));
        }

        if (!string.IsNullOrWhiteSpace(machine))
        {
            parts.Add("machine=" + Uri.EscapeDataString(machine.Trim()));
        }

        string path = parts.Count == 0 ? "/api/diagnostics" : "/api/diagnostics?" + string.Join('&', parts);
        return Result<CliRequest, string>.Success(new CliRequest(HttpMethod.Get, path, null));
    }

    private static Result<CliRequest, string> BuildRefreshRequest(IReadOnlyList<string> args)
    {
        string? account = null;
        string? machine = null;
        bool wait = false;

        int index = 0;
        while (index < args.Count)
        {
            switch (args[index])
            {
                case "--account" when index + 1 < args.Count:
                    account = args[++index];
                    break;
                case "--machine" when index + 1 < args.Count:
                    machine = args[++index];
                    break;
                case "--wait":
                    wait = true;
                    break;
                default:
                    break;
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
                case "--account":
                    if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith('-'))
                    {
                        return Result<CliRequest, string>.Failure("--account requires an email address");
                    }

                    sourceAccount = args[++index].Trim();
                    break;
                case "--role":
                    if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith('-'))
                    {
                        return Result<CliRequest, string>.Failure("--role requires a role name");
                    }

                    roles.Add(args[++index].Trim());
                    break;
                case "--roles":
                    if (index + 1 >= args.Count || string.IsNullOrWhiteSpace(args[index + 1]) || args[index + 1].StartsWith('-'))
                    {
                        return Result<CliRequest, string>.Failure("--roles requires a comma-separated list of role names");
                    }

                    string[] parts = args[++index].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length == 0)
                    {
                        return Result<CliRequest, string>.Failure("--roles requires at least one non-empty role name");
                    }

                    roles.AddRange(parts);
                    break;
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

    internal sealed record CliRequest(
        HttpMethod Method,
        string PathAndQuery,
        JsonObject? Body,
        string? IfNoneMatch = null,
        string? ClientSource = null);

    internal sealed record CliResponse(int StatusCode, bool IsSuccess, string Body, string? ETag);
}
