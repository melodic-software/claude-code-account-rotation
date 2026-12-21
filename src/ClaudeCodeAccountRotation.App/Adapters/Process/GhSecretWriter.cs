using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

/// <summary>Who may read an organization secret, as <c>gh secret set --visibility</c> names it.</summary>
internal enum OrgSecretVisibility
{
    Private,
    All,
    Selected,
}

/// <summary>One secret to set and who may read it: <c>Visibility</c> and <c>Repositories</c> are as <see cref="ICiSecretWriter.SetAsync"/> takes them.</summary>
internal sealed record SecretTarget(CiTokenSecret Secret, OrgSecretVisibility? Visibility, IReadOnlyList<string> Repositories);

/// <summary>Visibility options when writing a scoped Actions secret.</summary>
internal sealed record SecretScopeOptions(OrgSecretVisibility? Visibility = null, IReadOnlyList<string>? Repositories = null)
{
    public static SecretScopeOptions None { get; } = new();
}

/// <summary>Writes one GitHub Actions secret. The value is handed over in memory and kept by nothing here.</summary>
internal interface ICiSecretWriter
{
    /// <summary>
    /// Whether a set could succeed at all, asked before a token is made: a
    /// token minted for a writer that then fails is a credential made for
    /// nothing.
    /// </summary>
    Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken);

    /// <param name="repositories">For <see cref="OrgSecretVisibility.Selected"/> only: the repositories, by name, that may read it.</param>
    Task<Result<Unit, string>> SetAsync(
        CiTokenSecret secret,
        OrgSecretVisibility? visibility,
        IReadOnlyList<string> repositories,
        string value,
        CancellationToken cancellationToken);

    /// <summary>Writes one Actions secret for <paramref name="target"/> without placing the value on the command line.</summary>
    Task<Result<Unit, string>> SetScopedAsync(
        GitHubScopeTarget target,
        string name,
        SecretScopeOptions options,
        string value,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        if (target.Scope == GitHubScopeKind.Enterprise)
        {
            return Task.FromResult(Result<Unit, string>.Failure(GhSecretWriter.EnterpriseSecretRefusal));
        }

        if (target.Scope == GitHubScopeKind.Repository)
        {
            return Task.FromResult(Result<Unit, string>.Failure(CiTokenSecret.RepositorySecretRefusal));
        }

        if (target.Scope == GitHubScopeKind.Organization)
        {
            Result<CiTokenSecret, string> parsed = CiTokenSecret.Parse(name, null, target.Owner);
            return parsed.IsSuccess
                ? SetAsync(parsed.Value, options.Visibility, options.Repositories ?? [], value, cancellationToken)
                : Task.FromResult(Result<Unit, string>.Failure(parsed.Error));
        }

        return Task.FromResult(Result<Unit, string>.Failure("this secret writer supports organization secrets only"));
    }
}

/// <summary>The writer when no <c>gh</c> could be found: every set fails with the reason, before any token is made.</summary>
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
        string refusal = target.Scope switch
        {
            GitHubScopeKind.Enterprise => GhSecretWriter.EnterpriseSecretRefusal,
            GitHubScopeKind.Repository => CiTokenSecret.RepositorySecretRefusal,
            _ => reason,
        };
        return Task.FromResult(Result<Unit, string>.Failure(refusal));
    }
}

/// <summary>
/// <c>gh secret set</c>, with the value written to its standard input rather
/// than passed with <c>--body</c>, so it is never part of a command line another
/// process can list. <c>gh</c> reads the value from standard input when
/// <c>--body</c> is absent and input is not a terminal.
/// <para>
/// Sets pass the shared <see cref="GhWriteGate"/>: one gh write at a time,
/// at least a second apart, whichever writer runs it.
/// </para>
/// <para>
/// Nothing <c>gh</c> prints is returned: a failure is reported by its exit code
/// alone, with the operator pointed at running the same command by hand, or as
/// <see cref="RateLimitMessage"/> when its error output names a rate limit.
/// </para>
/// </summary>
internal sealed class GhSecretWriter(string executable, TimeSpan timeout, GhWriteGate gate) : ICiSecretWriter
{
    /// <summary>The gate this writer's sets pass.</summary>
    internal GhWriteGate Gate => gate;

    public const string RateLimitMessage =
        "GitHub's API rate limit was reached, so this write and every one after it was stopped and nothing retried them. Wait for the limit to reset, then try again.";

    /// <summary>Why enterprise-scoped Actions secrets are refused before invoking <c>gh secret set</c>.</summary>
    public const string EnterpriseSecretRefusal =
        "gh secret set does not support enterprise-scoped Actions secrets; target an organization or repository instead";

    /// <summary>The <c>gh</c> on PATH, or the reason there is none.</summary>
    public static Result<string, string> Locate(string? pathVariable, bool isWindows)
    {
        string name = isWindows ? "gh.exe" : "gh";
        foreach (string directory in (pathVariable ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                return Result<string, string>.Success(path);
            }
        }

        return Result<string, string>.Failure("the GitHub CLI (gh) was not found on PATH; install it and run `gh auth login` first");
    }

    /// <summary>
    /// The argument list, never a command line, and never the value, for an
    /// organization secret: a repository secret is never written (see
    /// <see cref="CiTokenSecret.RepositorySecretRefusal"/>). An organization
    /// secret must name its visibility: gh would make it private.
    /// </summary>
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

    /// <summary>
    /// Builds native <c>gh secret set</c> arguments for <paramref name="target"/>
    /// without including the secret value. Organization targets require visibility;
    /// repository and enterprise targets are refused.
    /// </summary>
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

    /// <summary><c>gh auth status</c>: exit 0 when gh holds a working sign-in.</summary>
    public async Task<Result<Unit, string>> CheckAsync(CancellationToken cancellationToken)
    {
        Result<int, string> status = await RunAsync(["auth", "status"], input: null, cancellationToken);
        if (status.IsFailure)
        {
            return Result<Unit, string>.Failure(status.Error);
        }

        return status.Value == 0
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
        if (target.Scope == GitHubScopeKind.Enterprise)
        {
            return Result<Unit, string>.Failure(EnterpriseSecretRefusal);
        }

        if (target.Scope == GitHubScopeKind.Repository)
        {
            return Result<Unit, string>.Failure(CiTokenSecret.RepositorySecretRefusal);
        }

        ActionsScopePath.ValidateName(name);
        ArgumentException.ThrowIfNullOrEmpty(value);
        IReadOnlyList<string> arguments = Arguments(target, name, options.Visibility, options.Repositories);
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

    /// <summary>Runs gh with <paramref name="input"/>, if any, on its standard input, and returns its exit code alone.</summary>
    private async Task<Result<int, string>> RunAsync(IReadOnlyList<string> arguments, string? input, CancellationToken cancellationToken)
    {
        Result<GhExit, string> run = await GhProcess.RunAsync(executable, arguments, input, timeout, cancellationToken);
        return run.IsSuccess
            ? Result<int, string>.Success(run.Value.ExitCode)
            : Result<int, string>.Failure(run.Error);
    }
}
