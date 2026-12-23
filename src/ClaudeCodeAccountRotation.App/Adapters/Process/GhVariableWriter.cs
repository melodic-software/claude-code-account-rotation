using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed record VariableVisibility(string Kind, IReadOnlyList<long> SelectedRepositoryIds);

internal interface IGhVariableWriter
{
    Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken);
}

internal static class GhVariableWriterExtensions
{
    public static Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(this IGhVariableWriter writer, string organization, string name, bool value, VariableVisibility visibility, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.SetOrganizationVariableAsync(organization, name, GhVariableWriter.Flag(value), visibility, cancellationToken);
    }
}

internal sealed class UnavailableGhVariableWriter(string reason) : IGhVariableWriter
{
    public Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, GhApiFailure>.Failure(new GhApiFailure(reason, RateLimited: false)));

    public Task<Result<Unit, GhApiFailure>> SetVariableAsync(GitHubScopeTarget target, string name, string value, VariableVisibility? visibility, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Task.FromResult(Result<Unit, GhApiFailure>.Failure(new GhApiFailure(
            target.Scope == GitHubScopeKind.Enterprise ? GhVariableWriter.EnterpriseVariableRefusal : reason,
            RateLimited: false)));
    }
}

internal sealed partial class GhVariableWriter(string executable, TimeSpan timeout, GhWriteGate gate) : IGhVariableWriter
{
    internal GhWriteGate Gate => gate;

    public const string EnterpriseVariableRefusal = ActionsScopePath.EnterpriseVariablesRefusal;

    public static IReadOnlyList<string> Arguments(string organization, string name, bool value, VariableVisibility visibility) =>
        Arguments(GitHubScopeTarget.Organization(organization), name, Flag(value), visibility);

    public static IReadOnlyList<string> Arguments(string organization, string name, string value, VariableVisibility visibility) =>
        Arguments(GitHubScopeTarget.Organization(organization), name, value, visibility);

    public static IReadOnlyList<string> Arguments(GitHubScopeTarget target, string name, bool value, VariableVisibility? visibility = null) =>
        Arguments(target, name, Flag(value), visibility);

    public static IReadOnlyList<string> Arguments(GitHubScopeTarget target, string name, string value, VariableVisibility? visibility = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ActionsScopePath.ValidateName(name);
        if (target.Scope == GitHubScopeKind.Enterprise)
        {
            throw new NotSupportedException(EnterpriseVariableRefusal);
        }

        string path = ActionsScopePath.Variable(target, name);
        List<string> arguments = ["api", "--method", "PATCH", path, "-f", "value=" + value];
        if (target.Scope == GitHubScopeKind.Organization)
        {
            ArgumentNullException.ThrowIfNull(visibility);
            AppendVisibility(arguments, visibility);
        }

        return arguments;
    }

    public static string Flag(bool value) => value ? "true" : "false";

    public Task<Result<Unit, GhApiFailure>> SetOrganizationVariableAsync(string organization, string name, string value, VariableVisibility visibility, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(visibility);
        return SetVariableAsync(GitHubScopeTarget.Organization(organization), name, value, visibility, cancellationToken);
    }

    public async Task<Result<Unit, GhApiFailure>> SetVariableAsync(GitHubScopeTarget target, string name, string value, VariableVisibility? visibility, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ActionsScopePath.ValidateName(name);
        if (target.Scope == GitHubScopeKind.Enterprise)
        {
            return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(EnterpriseVariableRefusal, RateLimited: false));
        }

        string path = ActionsScopePath.Variable(target, name);
        IReadOnlyList<string> arguments = Arguments(target, name, value, visibility);
        Result<GhExit, string> run = await gate.RunAsync(() => GhProcess.RunAsync(executable, arguments, input: null, timeout, cancellationToken), cancellationToken);
        return run.IsFailure
            ? Result<Unit, GhApiFailure>.Failure(new GhApiFailure(run.Error, RateLimited: false))
            : Read(path, run.Value);
    }

    public static Result<Unit, GhApiFailure> Read(string path, GhExit exit)
    {
        ArgumentNullException.ThrowIfNull(exit);
        if (exit.ExitCode == 0)
        {
            return Result<Unit, GhApiFailure>.Success(Unit.Value);
        }

        int status = Status(exit);
        if (status is 403 or 429 && GhApiReader.RateLimited(status, [], exit.StandardOutput))
        {
            return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(GhApiReader.RateLimitMessage, RateLimited: true, status));
        }

        if (status == 404)
        {
            return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(
                "GitHub answered HTTP 404 for " + path + ": the variable is not set or not visible to this sign-in. The tool never creates it.",
                RateLimited: false,
                404));
        }

        return Result<Unit, GhApiFailure>.Failure(new GhApiFailure(
            (status == 0 ? "gh api exited with code " + exit.ExitCode.ToString(CultureInfo.InvariantCulture) : "GitHub answered HTTP " + status.ToString(CultureInfo.InvariantCulture))
                + " for " + path + "; check `gh auth status` and that the sign-in may write it (admin:org)",
            RateLimited: false,
            status == 0 ? null : status));
    }

    private static void AppendVisibility(List<string> arguments, VariableVisibility visibility)
    {
        // GitHub makes visibility optional but does not say that it keeps an omitted one, so the current one is sent back:
        // https://docs.github.com/en/rest/actions/variables#update-an-organization-variable
        arguments.AddRange(["-f", "visibility=" + visibility.Kind]);
        if (visibility.Kind != "selected")
        {
            return;
        }

        if (visibility.SelectedRepositoryIds.Count == 0)
        {
            // gh sends a key[] without a value as an empty array:
            // https://cli.github.com/manual/gh_api
            arguments.AddRange(["-F", "selected_repository_ids[]"]);
            return;
        }

        foreach (long id in visibility.SelectedRepositoryIds)
        {
            arguments.AddRange(["-F", "selected_repository_ids[]=" + id.ToString(CultureInfo.InvariantCulture)]);
        }
    }

    private static int Status(GhExit exit)
    {
        Match named = HttpStatusPattern().Match(exit.StandardError);
        if (named.Success)
        {
            return int.Parse(named.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        try
        {
            return JsonNode.Parse(exit.StandardOutput) is JsonObject body
                && body["status"] is JsonValue value
                && value.TryGetValue(out string? text)
                && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
                    ? parsed
                    : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    [GeneratedRegex(@"\(HTTP (\d{3})\)", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HttpStatusPattern();
}
