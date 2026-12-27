using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed class UnavailableGhApiReader(string reason) : IGhApiReader
{
    public bool IsAvailable => false;

    public Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(reason, RateLimited: false)));
}

internal sealed class GhApiReader(string executable, TimeSpan timeout) : IGhApiReader
{
    public const string RateLimitMessage = IGhApiReader.RateLimitMessage;

    public static IReadOnlyList<string> Arguments(string path) => ["api", "--include", "--method", "GET", path];

    public async Task<Result<JsonNode, GhApiFailure>> GetAsync(string path, CancellationToken cancellationToken)
    {
        Result<GhExit, string> run = await GhProcess.RunAsync(executable, Arguments(path), input: null, timeout, cancellationToken);
        return run.IsFailure
            ? Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(run.Error, RateLimited: false))
            : Read(path, run.Value);
    }

    public static Result<JsonNode, GhApiFailure> Read(string path, GhExit exit)
    {
        ArgumentNullException.ThrowIfNull(exit);
        (int status, string[] head, string body) = Split(exit.StandardOutput);

        if (status is 403 or 429 && RateLimited(status, head, body))
        {
            return Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(RateLimitMessage, RateLimited: true));
        }

        if (exit.ExitCode != 0 || status is < 200 or >= 300)
        {
            return Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure(
                Answered(status, exit.ExitCode) + " for " + path + "; check `gh auth status`, the name, and that the sign-in may read it (admin:org for organization secrets)",
                RateLimited: false,
                status == 0 ? null : status));
        }

        try
        {
            return JsonNode.Parse(body) is JsonNode node
                ? Result<JsonNode, GhApiFailure>.Success(node)
                : Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("gh api returned no body for " + path, RateLimited: false));
        }
        catch (JsonException)
        {
            return Result<JsonNode, GhApiFailure>.Failure(new GhApiFailure("gh api returned something other than JSON for " + path, RateLimited: false));
        }
    }

    internal static string Answered(int status, int exitCode) =>
        status == 0
            ? "gh api exited with code " + exitCode.ToString(CultureInfo.InvariantCulture)
            : "GitHub answered HTTP " + status.ToString(CultureInfo.InvariantCulture);

    internal static (int Status, string[] Head, string Body) Split(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        string text = output.Replace("\r\n", "\n", StringComparison.Ordinal);
        int split = text.IndexOf("\n\n", StringComparison.Ordinal);
        string[] head = (split < 0 ? text : text[..split]).Split('\n');
        string body = split < 0 ? string.Empty : text[(split + 2)..];
        string[] statusLine = head[0].Split(' ', 3);
        int status = statusLine.Length >= 2 && statusLine[0].StartsWith("HTTP/", StringComparison.Ordinal)
            && int.TryParse(statusLine[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : 0;
        return (status, head, body);
    }

    internal static bool RateLimited(int status, string[] head, string body)
    {
        // GitHub answers a rate limit with 403 or 429 and names a secondary one only in a header or the message:
        // https://docs.github.com/en/rest/using-the-rest-api/rate-limits-for-the-rest-api
        if (status == 429 || Header(head, "x-ratelimit-remaining") == "0" || Header(head, "retry-after") is not null)
        {
            return true;
        }

        try
        {
            return JsonNode.Parse(body) is JsonObject answer
                && answer["message"] is JsonValue message
                && message.TryGetValue(out string? text)
                && text.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Header(string[] head, string name)
    {
        foreach (string line in head.Skip(1))
        {
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && string.Equals(line[..colon].Trim(), name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }
}

