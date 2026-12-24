using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal enum OrgSecretVisibility
{
    Private,
    All,
    Selected,
}

internal sealed record SecretTarget(CiTokenSecret Secret, OrgSecretVisibility? Visibility, IReadOnlyList<string> Repositories);

internal sealed record SecretScopeOptions(OrgSecretVisibility? Visibility = null, IReadOnlyList<string>? Repositories = null)
{
    public static SecretScopeOptions None { get; } = new();
}

internal interface ICiSecretWriter
{
    Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken);

    Task<Result<Unit, string>> SetAsync(
        CiTokenSecret secret,
        OrgSecretVisibility? visibility,
        IReadOnlyList<string> repositories,
        string value,
        CancellationToken cancellationToken);
}

internal sealed class UnavailableCiSecretWriter(string reason) : ICiSecretWriter
{
    public Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, string>.Failure(reason));

    public Task<Result<Unit, string>> SetAsync(
        CiTokenSecret secret,
        OrgSecretVisibility? visibility,
        IReadOnlyList<string> repositories,
        string value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return Task.FromResult(Result<Unit, string>.Failure(secret.Scope == CiSecretScope.Repository ? CiTokenSecret.RepositorySecretRefusal : reason));
    }

    public Task<Result<Unit, string>> SetScopedAsync(
        GitHubScopeTarget target,
        string name,
        SecretScopeOptions options,
        string value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Task.FromResult(Result<Unit, string>.Failure(GhSecretWriter.ScopeRefusal(target) ?? reason));
    }
}

internal sealed class GhSecretWriter(string executable, TimeSpan timeout, GhWriteGate gate) : ICiSecretWriter
{
    internal GhWriteGate Gate => gate;

    public const string RateLimitMessage =
        "GitHub's API rate limit was reached, so this write and every one after it was stopped and nothing retried them. Wait for the limit to reset, then try again.";

    public const string EnterpriseSecretRefusal =
        "gh secret set does not support enterprise-scoped Actions secrets; target an organization or repository instead";

    internal static string? ScopeRefusal(GitHubScopeTarget target) => target.Scope switch
    {
        GitHubScopeKind.Enterprise => EnterpriseSecretRefusal,
        GitHubScopeKind.Repository => CiTokenSecret.RepositorySecretRefusal,
        _ => null,
    };

    public static Result<string, string> Locate(string? pathVariable, bool isWindows)
    {
        if (ClaudeExecutableLocator.FindOnPath(pathVariable, isWindows ? "gh.exe" : "gh") is string path)
        {
            return Result<string, string>.Success(path);
        }

        return Result<string, string>.Failure("the GitHub CLI (gh) was not found on PATH; install it and run `gh auth login` first");
    }

    public static IReadOnlyList<string> Arguments(CiTokenSecret secret, OrgSecretVisibility? visibility, IReadOnlyList<string> repositories)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(repositories);
        if (secret.Scope == CiSecretScope.Repository)
        {
            throw new ArgumentException(CiTokenSecret.RepositorySecretRefusal, nameof(secret));
        }

        return Arguments(GitHubScopeTarget.Organization(secret.Owner), secret.Name, visibility, repositories);
    }

    public static IReadOnlyList<string> Arguments(
        GitHubScopeTarget target,
        string name,
        OrgSecretVisibility? visibility = null,
        IReadOnlyList<string>? repositories = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ActionsScopePath.ValidateName(name);
        return target.Scope switch
        {
            GitHubScopeKind.Organization => OrganizationArguments(target.Owner, name, visibility, repositories),
            GitHubScopeKind.Repository => throw new ArgumentException(CiTokenSecret.RepositorySecretRefusal, nameof(target)),
            GitHubScopeKind.Enterprise => throw new NotSupportedException(EnterpriseSecretRefusal),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target.Scope, "Unknown GitHub scope."),
        };
    }

    private static List<string> OrganizationArguments(
        string organization,
        string name,
        OrgSecretVisibility? visibility,
        IReadOnlyList<string>? repositories)
    {
        if (visibility is null)
        {
            throw new ArgumentException("an organization secret needs its visibility, or gh makes it private", nameof(visibility));
        }

        List<string> arguments = ["secret", "set", name, "--app", "actions", "--org", organization];
        if (visibility == OrgSecretVisibility.Selected)
        {
            arguments.AddRange(["--repos", string.Join(',', repositories ?? [])]);
        }
        else
        {
            arguments.AddRange(["--visibility", visibility == OrgSecretVisibility.All ? "all" : "private"]);
        }

        return arguments;
    }

    public async Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken)
    {
        Result<GhExit, string> status = await GhProcess.RunAsync(executable, ["auth", "status"], input: null, timeout, cancellationToken);
        if (status.IsFailure)
        {
            return Result<Unit, string>.Failure(status.Error);
        }

        return status.Value.ExitCode == 0
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure("the GitHub CLI is not signed in; run `gh auth login` first");
    }

    public Task<Result<Unit, string>> SetAsync(
        CiTokenSecret secret,
        OrgSecretVisibility? visibility,
        IReadOnlyList<string> repositories,
        string value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Scope == CiSecretScope.Repository)
        {
            return Task.FromResult(Result<Unit, string>.Failure(CiTokenSecret.RepositorySecretRefusal));
        }

        ArgumentNullException.ThrowIfNull(repositories);
        return SetScopedAsync(
            GitHubScopeTarget.Organization(secret.Owner),
            secret.Name,
            new SecretScopeOptions(visibility, repositories),
            value,
            cancellationToken);
    }

    public async Task<Result<Unit, string>> SetScopedAsync(
        GitHubScopeTarget target,
        string name,
        SecretScopeOptions options,
        string value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        if (ScopeRefusal(target) is string refusal)
        {
            return Result<Unit, string>.Failure(refusal);
        }

        ActionsScopePath.ValidateName(name);
        ArgumentException.ThrowIfNullOrEmpty(value);
        IReadOnlyList<string> arguments = Arguments(target, name, options.Visibility, options.Repositories);
        // Other processes can read a command line, so the value goes to standard input, which gh reads when --body is absent:
        // https://cli.github.com/manual/gh_secret_set
        Result<GhExit, string> set = await gate.RunAsync(() => GhProcess.RunAsync(executable, arguments, value, timeout, cancellationToken), cancellationToken);

        if (set.IsFailure)
        {
            return Result<Unit, string>.Failure(set.Error);
        }

        if (set.Value.ExitCode == 0)
        {
            return Result<Unit, string>.Success(Unit.Value);
        }

        return set.Value.StandardError.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            ? Result<Unit, string>.Failure(RateLimitMessage)
            : Result<Unit, string>.Failure(
                "gh secret set exited with code " + set.Value.ExitCode
                + "; check `gh auth status` and that you may write secrets for " + target.Owner);
    }
}
