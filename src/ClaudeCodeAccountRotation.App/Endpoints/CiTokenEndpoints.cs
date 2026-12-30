using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class CiTokenEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        mutations.MapPost("/accounts/{email}/ci-token", StartAsync);

        mutations.MapPost("/ci-token-sessions/{id}/cancel", static (
            string id,
            ICiTokenSessionRunner runner) =>
            runner.Cancel(new LoginSessionId(id)) is LoginSession session
                ? Results.Ok(LoginEndpoints.View(session, browserError: null))
                : Results.NotFound(new { error = "no CI token session with that id is running" }));

        mutations.MapPost("/ci-token-sessions/{id}/code", static async (
            string id,
            JsonObject body,
            ICiTokenSessionRunner runner,
            CancellationToken cancellationToken) =>
        {
            ArgumentNullException.ThrowIfNull(body);
            LoginSessionId session = new(id);
            if (runner.Status(session) is null)
            {
                return Results.NotFound(new { error = "no CI token session with that id is running" });
            }

            string code = body["code"] is JsonValue value && value.TryGetValue(out string? text) ? text : string.Empty;
            Result<LoginSession, string> submitted = await runner.SubmitCodeAsync(session, code, cancellationToken);
            return submitted.IsFailure
                ? Refused("CodeRefused", submitted.Error)
                : Results.Ok(LoginEndpoints.View(submitted.Value, browserError: null));
        });

        routes.MapGet("/api/ci-token-sessions/{id}", static (string id, ICiTokenSessionRunner runner) =>
            runner.Status(new LoginSessionId(id)) is LoginSession session
                ? Results.Ok(LoginEndpoints.View(session, browserError: null))
                : Results.NotFound(new { error = "no CI token session with that id is running" }));
    }

    private sealed record StartQuery(bool? Replace, string? BrowserTarget);

    internal sealed record StartServices(
        RosterFile RosterFile,
        ICiTokenSessionRunner Runner,
        IGhApiReader Github,
        ISecretStore Store,
        IBrowserLauncher Browsers,
        LaneCatalogStore LaneCatalog,
        QuotaState Quota,
        TimeProvider Clock);

    private sealed record NamedSecret(CiTokenSecret Secret, OrgSecretVisibility? Visibility, IReadOnlyList<string> Repositories);

    private static async Task<IResult> StartAsync(
        string email,
        [AsParameters] StartQuery query,
        JsonObject body,
        [AsParameters] StartServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(services);
        Result<BrowserTarget, string> targetBrowser = ParseBrowserTarget(body, query.BrowserTarget);
        if (targetBrowser.IsFailure)
        {
            return Results.BadRequest(new { error = targetBrowser.Error });
        }

        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        Result<IReadOnlyList<CiRole>?, string> roles = ParseRoles(body);
        if (roles.IsFailure)
        {
            return Results.BadRequest(new { error = roles.Error });
        }

        Result<NamedSecret?, string> secret = roles.Value is null ? ParseSecret(body) : Result<NamedSecret?, string>.Success(null);
        if (secret.IsFailure)
        {
            return Results.BadRequest(new { error = secret.Error });
        }

        RosterEntry? entry = (await services.RosterFile.ReadForUpdateAsync(cancellationToken)).Find(parsed.Value);
        if (entry is null)
        {
            return NotOnRosterForBrowser(parsed.Value);
        }

        Result<CiTokenRequest, IResult> request = roles.Value is IReadOnlyList<CiRole> named
            ? await RequestForRolesAsync(entry, named, ApiKeyEndpoints.CostAnswer(body), services, cancellationToken)
            : await RequestForSecretAsync(entry.Email, secret.Value!, services.Github, cancellationToken);
        if (request.IsFailure)
        {
            return request.Error;
        }

        Result<LoginSession, string> started = await services.Runner.StartAsync(request.Value, query.Replace == true, cancellationToken);
        if (started.IsFailure)
        {
            string refusalCode = ClaudeCliSetupTokenRunner.IsAlreadyRunningError(started.Error)
                ? "LoginInProgress"
                : "CiTokenCouldNotStart";
            return Refused(refusalCode, started.Error);
        }

        string? browserError = targetBrowser.Value == BrowserTarget.Caller ? null : OpenSignIn(services.Browsers, entry, started.Value);
        return Results.Ok(LoginEndpoints.View(started.Value, browserError));
    }

    private static string? OpenSignIn(IBrowserLauncher browsers, RosterEntry entry, LoginSession session) =>
        entry.Browser is BrowserFamily browser
            ? browsers.Launch(browser, entry.BrowserProfileDirectory, session.SignInUrl!).Match<string?>(static _ => null, static error => error)
            : "no browser is mapped to this account; open the sign-in URL yourself in a browser signed in as it, or map one with Edit.";

    private static Result<NamedSecret?, string> ParseSecret(JsonObject body)
    {
        Result<CiTokenSecret, string> secret = CiTokenSecret.Parse(Text(body, "secretName"), Text(body, "repository"), Text(body, "organization"));
        if (secret.IsFailure)
        {
            return Result<NamedSecret?, string>.Failure(secret.Error);
        }

        if (secret.Value.Scope == CiSecretScope.Repository)
        {
            return Result<NamedSecret?, string>.Failure(CiTokenSecret.RepositorySecretRefusal);
        }

        Result<(OrgSecretVisibility?, IReadOnlyList<string>), string> access = ParseAccess(body);
        if (access.IsFailure)
        {
            return Result<NamedSecret?, string>.Failure(access.Error);
        }

        (OrgSecretVisibility? visibility, IReadOnlyList<string> repositories) = access.Value;
        return Result<NamedSecret?, string>.Success(new NamedSecret(secret.Value, visibility, repositories));
    }

    private static async Task<Result<CiTokenRequest, IResult>> RequestForSecretAsync(
        AccountEmail email,
        NamedSecret named,
        IGhApiReader github,
        CancellationToken cancellationToken)
    {
        if (named.Visibility is not null)
        {
            return Result<CiTokenRequest, IResult>.Success(new CiTokenRequest(email, named.Secret, named.Visibility, named.Repositories));
        }

        // An organization secret named with no visibility keeps its own: gh would make it private.
        // https://cli.github.com/manual/gh_secret_set
        Result<SecretTarget, GhApiFailure> read = await github.ReadAccessAsync(
            named.Secret,
            cancellationToken,
            whenNew: CiRole.FromTokenSecret(named.Secret).TokenSecretOverride is null ? OrgSecretVisibility.All : OrgSecretVisibility.Private);
        return read.IsFailure
            ? Result<CiTokenRequest, IResult>.Failure(Refused("SecretUnreadable", Describe(read.Error)))
            : Result<CiTokenRequest, IResult>.Success(new CiTokenRequest(email, named.Secret, read.Value.Visibility, read.Value.Repositories));
    }

    private static async Task<Result<CiTokenRequest, IResult>> RequestForRolesAsync(
        RosterEntry entry,
        IReadOnlyList<CiRole> roles,
        CostSettingsAnswer costAnswer,
        StartServices services,
        CancellationToken cancellationToken)
    {
        Result<WriteKeying, string> keying = await services.LaneCatalog.KeyingForWriteAsync(cancellationToken);
        if (keying.IsFailure)
        {
            return Result<CiTokenRequest, IResult>.Failure(Refused("CatalogUnreadable", keying.Error));
        }

        if (roles.FirstOrDefault(keying.Value.IsKeyed) is CiRole keyed)
        {
            IResult? refusal = keying.Value.KeyHalfRefusal is string unreadable
                ? Refused("CatalogUnreadable", unreadable)
                : await KeyHalfRefusalAsync(entry, keyed, costAnswer, services, cancellationToken);
            if (refusal is not null)
            {
                return Result<CiTokenRequest, IResult>.Failure(refusal);
            }
        }

        Result<CiTokenRequest, string> resolved = await ResolveAsync(entry.Email, roles, keying.Value.IsKeyed, services.Github, cancellationToken);
        return resolved.IsFailure
            ? Result<CiTokenRequest, IResult>.Failure(Refused("SecretUnreadable", resolved.Error))
            : Result<CiTokenRequest, IResult>.Success(resolved.Value);
    }

    private static async Task<IResult?> KeyHalfRefusalAsync(
        RosterEntry entry,
        CiRole keyed,
        CostSettingsAnswer costAnswer,
        StartServices services,
        CancellationToken cancellationToken)
    {
        Result<string?, string> stored = await services.Store.ReadRecordedAsync(entry, SecretKind.ConsoleApiKey, cancellationToken);
        if (stored.IsFailure)
        {
            return Refused("KeyStoreUnavailable", stored.Error);
        }

        return stored.Value is null
            ? Refused("NoConsoleKey", "paste this account's Console key first (Set API key): " + keyed + " has a key half.")
            : await ApiKeyEndpoints.CostGateAsync(entry.Email, costAnswer, new(services.RosterFile, services.Quota, services.Clock), cancellationToken);
    }

    internal static Result<IReadOnlyList<CiRole>?, string> ParseRoles(JsonObject body)
    {
        if (!body.TryGetPropertyValue("roles", out JsonNode? node))
        {
            return Result<IReadOnlyList<CiRole>?, string>.Success(null);
        }

        if (node is not JsonArray items || items.Count == 0)
        {
            return Result<IReadOnlyList<CiRole>?, string>.Failure("roles is a list of at least one role");
        }

        List<CiRole> roles = [];
        foreach (JsonNode? item in items)
        {
            if (item is not JsonObject role)
            {
                return Result<IReadOnlyList<CiRole>?, string>.Failure("each role is an object with prefix and repository or organization");
            }

            Result<CiRole, string> parsed = CiRole.Parse(Text(role, "prefix"), Text(role, "tokenSecret"), Text(role, "repository"), Text(role, "organization"));
            if (parsed.IsFailure)
            {
                return Result<IReadOnlyList<CiRole>?, string>.Failure("roles: " + parsed.Error);
            }

            if (parsed.Value.Scope == CiSecretScope.Repository)
            {
                return Result<IReadOnlyList<CiRole>?, string>.Failure("roles: " + CiTokenSecret.RepositorySecretRefusal);
            }

            if (roles.Contains(parsed.Value))
            {
                return Result<IReadOnlyList<CiRole>?, string>.Failure("roles: " + parsed.Value + " is named twice");
            }

            roles.Add(parsed.Value);
        }

        return Result<IReadOnlyList<CiRole>?, string>.Success(roles);
    }

    private static async Task<Result<CiTokenRequest, string>> ResolveAsync(
        AccountEmail email,
        IReadOnlyList<CiRole> roles,
        Func<CiRole, bool> keyed,
        IGhApiReader github,
        CancellationToken cancellationToken)
    {
        List<RoleTarget> targets = [];
        foreach (CiRole role in roles)
        {
            Result<SecretTarget, GhApiFailure> token = await github.ReadAccessAsync(role.TokenSecret, cancellationToken);
            if (token.IsFailure)
            {
                return Result<CiTokenRequest, string>.Failure(Describe(token.Error));
            }

            SecretTarget? key = null;
            if (keyed(role) && role.KeySecret is CiTokenSecret keySecret)
            {
                Result<SecretTarget, GhApiFailure> read = await github.ReadAccessAsync(keySecret, cancellationToken);
                if (read.IsFailure)
                {
                    return Result<CiTokenRequest, string>.Failure(Describe(read.Error));
                }

                key = read.Value;
            }

            targets.Add(new RoleTarget(role, token.Value, key));
        }

        return Result<CiTokenRequest, string>.Success(new CiTokenRequest(email, targets));
    }

    internal static string Describe(GhApiFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return failure.RateLimited
            ? "GitHub's API rate limit was reached while reading who may see the role secrets, so nothing was set and nothing retried it. Wait for the limit to reset, then try again."
            : failure.Message;
    }

    private static Result<(OrgSecretVisibility?, IReadOnlyList<string>), string> ParseAccess(JsonObject body)
    {
        string? visibility = Text(body, "visibility");
        IReadOnlyList<string> repositories = body["repositories"] is JsonArray array
            ? [.. array.Select(static node => node is JsonValue value && value.TryGetValue(out string? text) ? text.Trim() : string.Empty)]
            : [];

        if (visibility is null)
        {
            return repositories.Count == 0
                ? Result<(OrgSecretVisibility?, IReadOnlyList<string>), string>.Success((null, []))
                : Result<(OrgSecretVisibility?, IReadOnlyList<string>), string>.Failure("repositories apply only to selected visibility");
        }

        OrgSecretVisibility? parsed = visibility switch
        {
            "private" => OrgSecretVisibility.Private,
            "all" => OrgSecretVisibility.All,
            "selected" => OrgSecretVisibility.Selected,
            _ => null,
        };
        if (parsed is null)
        {
            return Result<(OrgSecretVisibility?, IReadOnlyList<string>), string>.Failure("visibility is private, all, or selected");
        }

        if (parsed == OrgSecretVisibility.Selected)
        {
            if (repositories.Count == 0 || !repositories.All(static name => RepositoryNamePattern().IsMatch(name)))
            {
                return Result<(OrgSecretVisibility?, IReadOnlyList<string>), string>.Failure(
                    "selected visibility needs at least one repository name (letters, digits, '.', '_' or '-')");
            }
        }
        else if (repositories.Count > 0)
        {
            return Result<(OrgSecretVisibility?, IReadOnlyList<string>), string>.Failure("repositories apply only to selected visibility");
        }

        return Result<(OrgSecretVisibility?, IReadOnlyList<string>), string>.Success((parsed, repositories));
    }

    private static Result<BrowserTarget, string> ParseBrowserTarget(JsonObject body, string? queryValue)
    {
        if (queryValue is not null)
        {
            return BrowserTargetParser.Parse(queryValue);
        }

        if (!body.TryGetPropertyValue("browserTarget", out JsonNode? node) || node is null)
        {
            return Result<BrowserTarget, string>.Success(BrowserTarget.Local);
        }

        if (node is not JsonValue value || !value.TryGetValue(out string? text))
        {
            return Result<BrowserTarget, string>.Failure("browser target must be \"local\" or \"caller\"");
        }

        return BrowserTargetParser.Parse(text);
    }

    private static string? Text(JsonObject body, string key) =>
        body[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex RepositoryNamePattern();
}
