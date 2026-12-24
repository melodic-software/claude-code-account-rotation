using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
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

        mutations.MapPost("/accounts/{email}/ci-token", static async (
            string email,
            string? browserTarget,
            JsonObject body,
            RosterFile rosterFile,
            ICiTokenSessionRunner runner,
            IGhApiReader github,
            ISecretStore store,
            IBrowserLauncher browsers,
            LaneCatalogStore laneCatalog,
            QuotaState quota,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            ArgumentNullException.ThrowIfNull(body);
            ArgumentNullException.ThrowIfNull(github);
            ArgumentNullException.ThrowIfNull(laneCatalog);
            Result<BrowserTarget, string> targetBrowser = ParseBrowserTarget(body, browserTarget);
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

            CiTokenRequest? request = null;
            CiTokenSecret? unnamed = null;
            if (roles.Value is null)
            {
                Result<CiTokenSecret, string> secret = CiTokenSecret.Parse(Text(body, "secretName"), Text(body, "repository"), Text(body, "organization"));
                if (secret.IsFailure)
                {
                    return Results.BadRequest(new { error = secret.Error });
                }

                if (secret.Value.Scope == CiSecretScope.Repository)
                {
                    return Results.BadRequest(new { error = CiTokenSecret.RepositorySecretRefusal });
                }

                Result<(OrgSecretVisibility?, IReadOnlyList<string>), string> access = ParseAccess(body);
                if (access.IsFailure)
                {
                    return Results.BadRequest(new { error = access.Error });
                }

                (OrgSecretVisibility? visibility, IReadOnlyList<string> repositories) = access.Value;
                request = new CiTokenRequest(parsed.Value, secret.Value, visibility, repositories);
                unnamed = visibility is null ? secret.Value : null;
            }

            RosterEntry? entry = (await rosterFile.ReadAsync(cancellationToken)).Find(parsed.Value);
            if (entry is null)
            {
                return NotOnRosterForBrowser(parsed.Value);
            }

            if (unnamed is not null)
            {
                // An organization secret named with no visibility keeps its own: gh would make it private.
                // https://cli.github.com/manual/gh_secret_set
                Result<SecretTarget, GhApiFailure> read = await github.ReadAccessAsync(
                    unnamed,
                    cancellationToken,
                    whenNew: CiRole.FromTokenSecret(unnamed).TokenSecretOverride is null ? OrgSecretVisibility.All : OrgSecretVisibility.Private);
                if (read.IsFailure)
                {
                    return Refused("SecretUnreadable", Describe(read.Error));
                }

                request = new CiTokenRequest(parsed.Value, unnamed, read.Value.Visibility, read.Value.Repositories);
            }

            if (roles.Value is IReadOnlyList<CiRole> named)
            {
                Result<WriteKeying, string> keying = await laneCatalog.KeyingForWriteAsync(cancellationToken);
                if (keying.IsFailure)
                {
                    return Refused("CatalogUnreadable", keying.Error);
                }

                if (named.FirstOrDefault(keying.Value.IsKeyed) is CiRole keyed)
                {
                    if (keying.Value.KeyHalfRefusal is string unreadable)
                    {
                        return Refused("CatalogUnreadable", unreadable);
                    }

                    Result<string?, string> stored = await store.ReadRecordedAsync(entry, SecretKind.ConsoleApiKey, cancellationToken);
                    if (stored.IsFailure)
                    {
                        return Refused("KeyStoreUnavailable", stored.Error);
                    }

                    if (stored.Value is null)
                    {
                        return Refused("NoConsoleKey", "paste this account's Console key first (Set API key): " + keyed + " has a key half.");
                    }

                    if (await ApiKeyEndpoints.CostGateAsync(parsed.Value, ApiKeyEndpoints.CostAnswer(body), rosterFile, quota, clock, cancellationToken) is IResult gated)
                    {
                        return gated;
                    }
                }

                Result<CiTokenRequest, string> resolved = await ResolveAsync(parsed.Value, named, keying.Value.IsKeyed, github, cancellationToken);
                if (resolved.IsFailure)
                {
                    return Refused("SecretUnreadable", resolved.Error);
                }

                request = resolved.Value;
            }

            Result<LoginSession, string> started = await runner.StartAsync(request!, cancellationToken);
            if (started.IsFailure)
            {
                return Refused("CiTokenCouldNotStart", started.Error);
            }

            LoginSession session = started.Value;
            string? browserError = null;
            if (targetBrowser.Value != BrowserTarget.Caller)
            {
                browserError = entry.Browser is BrowserFamily browser
                    ? browsers.Launch(browser, entry.BrowserProfileDirectory, session.SignInUrl!).Match<string?>(static _ => null, static error => error)
                    : "no browser is mapped to this account; open the sign-in URL yourself in a browser signed in as it, or map one with Edit.";
            }

            return Results.Ok(LoginEndpoints.View(session, browserError));
        });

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
