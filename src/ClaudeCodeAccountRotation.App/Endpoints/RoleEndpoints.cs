using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// "Check roles": lists the Actions secrets of every organization the roster's
/// roles name, and of the one typed on the page, then derives the roles from
/// the secret names, names each role's holder from the roster, and says
/// whether each half the roster records is still the secret the tool set.
/// The same click reads the kill switches in <see cref="KillSwitches"/>.
/// <para>
/// A POST behind the mutation filter, though it writes nothing: each click
/// spends GitHub API calls, so no other site may start one. Nothing calls it
/// but that click. Organizations are read one at a time, a page per call, and
/// the first rate-limit answer ends the check.
/// </para>
/// </summary>
internal static partial class RoleEndpoints
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder mutations = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();

        routes.MapGet("/api/lane-catalog", static (LaneCatalogStore laneCatalog) => Results.Ok(LaneCatalogView.Of(laneCatalog)));

        mutations.MapPost("/lane-catalog/refresh", static async (LaneCatalogStore laneCatalog, CancellationToken cancellationToken) =>
        {
            ArgumentNullException.ThrowIfNull(laneCatalog);
            Result<LaneCatalog, string> read = await laneCatalog.RefreshAsync(cancellationToken);
            return read.IsSuccess
                ? Results.Ok(LaneCatalogView.Of(laneCatalog))
                : Results.Json(new { refusal = "CatalogUnreadable", error = read.Error }, statusCode: StatusCodes.Status409Conflict);
        });

        mutations.MapPost("/roles/check", static async (
            JsonObject? body,
            [AsParameters] RoleCheckServices services,
            FleetCiDelegationService delegation,
            CancellationToken cancellationToken) =>
        {
            IResult? delegated = await delegation.TryDelegateRoleCheckAsync(body, services.RosterFile, services.Reader, cancellationToken);
            return delegated ?? await CheckRolesAsync(body, services, cancellationToken);
        });

        mutations.MapPost("/kill-switches", static async (
            JsonObject? body,
            [AsParameters] KillSwitchServices services,
            RosterFile rosterFile,
            FleetCiDelegationService delegation,
            CancellationToken cancellationToken) =>
        {
            IResult? delegated = await delegation.TryDelegateKillSwitchAsync(body, rosterFile, services.Reader, services.Writer, cancellationToken);
            return delegated ?? await SetKillSwitchAsync(body, services, cancellationToken);
        });
    }

    internal static async Task<IResult> CheckRolesAsync(
        JsonObject? body,
        RoleCheckServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(services.LaneCatalog);
        Roster roster = await services.RosterFile.ReadAsync(cancellationToken);
        List<string> organizations = [.. roster.Entries
            .SelectMany(static entry => entry.CiRoles)
            .Where(static assignment => assignment.Role.Scope == CiSecretScope.Organization)
            .Select(static assignment => assignment.Role.Owner)];
        string? typed = body?["organization"] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;
        if (typed is not null)
        {
            Result<CiTokenSecret, string> valid = CiTokenSecret.Parse(CiTokenSecret.DefaultName, null, typed);
            if (valid.IsFailure)
            {
                return Results.BadRequest(new { error = valid.Error });
            }

            organizations.Add(valid.Value.Owner);
        }

        organizations = [.. organizations.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        if (organizations.Count == 0)
        {
            return Results.BadRequest(new { error = "no role on the roster names an organization; type one to check" });
        }

        List<OrganizationSecrets> read = [];
        List<RoleCheckFailureView> failures = [];
        foreach (string organization in organizations)
        {
            Result<OrganizationSecrets, GhApiFailure> listed = await services.Reader.ListOrganizationSecretsAsync(organization, cancellationToken);
            if (listed.IsSuccess)
            {
                read.Add(listed.Value);
            }
            else if (listed.Error.RateLimited)
            {
                return RateLimited(listed.Error);
            }
            else
            {
                failures.Add(new RoleCheckFailureView(organization, listed.Error.Message));
            }
        }

        List<KillSwitchView> switches = [];
        IEnumerable<(KillSwitch Switch, string Owner)> targets = read
            .SelectMany(static listed => KillSwitches.ForScope(KillSwitchScope.Organization).Select(kill => (kill, listed.Organization)))
            .Concat((services.Configuration.LaneRepositories ?? []).SelectMany(static repository => KillSwitches.ForScope(KillSwitchScope.Repository).Select(kill => (kill, repository))));
        foreach ((KillSwitch kill, string owner) in targets)
        {
            Result<string?, GhApiFailure> answer = await services.Reader.GetVariableAsync(kill.PathIn(owner), cancellationToken);
            if (answer.IsFailure && answer.Error.RateLimited)
            {
                return RateLimited(answer.Error);
            }

            switches.Add(KillSwitchView.Of(kill, owner, answer));
        }

        IReadOnlyList<CiRole> retired = services.LaneCatalog.Snapshot is { Catalog: LaneCatalog laneRoles, Error: null }
            ? RetiredRoles.Find(roster, laneRoles, services.LaneCatalog.IsExtra, read)
            : [];
        if (retired.Count > 0)
        {
            roster = await services.RosterFile.UpdateAsync(current => RetiredRoles.Release(current, retired), cancellationToken);
        }

        var catalog = RoleCatalog.From(read);
        RoleCheckView view = View(roster, catalog, RoleSecretCheck.Evaluate(roster, catalog, services.Clock.GetUtcNow(), services.Clock.LocalTimeZone), failures, switches, services.LaneCatalog.IsKeyedNow);
        return Results.Ok(view with { Released = [.. retired.Select(static role => role.Name + " in org " + role.Owner)] });
    }

    internal static async Task<IResult> SetKillSwitchAsync(
        JsonObject? body,
        KillSwitchServices services,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        string? name = body?["name"] is JsonValue named && named.TryGetValue(out string? text) ? text : null;
        if (KillSwitches.Writable(name) is not KillSwitch kill)
        {
            return Results.BadRequest(new { error = "only " + string.Join(", ", KillSwitches.All.Where(static kill => kill.Writable).Select(static kill => kill.Name)) + " can be set here" });
        }

        if (Flag(body?["value"]) is not bool value)
        {
            return Results.BadRequest(new { error = "value is exactly true or false" });
        }

        string? typed = body?["org"] is JsonValue org && org.TryGetValue(out string? orgText) ? orgText : null;
        Result<CiTokenSecret, string> valid = CiTokenSecret.Parse(CiTokenSecret.DefaultName, null, typed);
        if (valid.IsFailure)
        {
            return Results.BadRequest(new { error = valid.Error });
        }

        string organization = valid.Value.Owner;
        ILogger log = services.Loggers.CreateLogger(typeof(RoleEndpoints));

        // The current visibility is sent back with the value: GitHub's docs do not say an omitted one is kept.
        // https://docs.github.com/en/rest/actions/variables#update-an-organization-variable
        Result<VariableVisibility, GhApiFailure> visibility = await services.Reader.GetOrganizationVariableVisibilityAsync(organization, kill.Name, cancellationToken);
        if (visibility.IsFailure)
        {
            LogKillSwitchNotSet(log, kill.Name, organization, value, visibility.Error.Message);
            if (visibility.Error.RateLimited)
            {
                return RateLimited(visibility.Error);
            }

            return visibility.Error.Status == 404
                ? Results.NotFound(new { error = kill.Name + " is not set in org " + organization + " or not visible to this sign-in. The tool never creates it." })
                : Results.Json(new { error = "nothing was written: " + visibility.Error.Message }, statusCode: StatusCodes.Status502BadGateway);
        }

        Result<Unit, GhApiFailure> set = await services.Writer.SetOrganizationVariableAsync(organization, kill.Name, value, visibility.Value, CancellationToken.None);
        if (set.IsFailure)
        {
            LogKillSwitchNotSet(log, kill.Name, organization, value, set.Error.Message);
            if (set.Error.RateLimited)
            {
                return RateLimited(set.Error);
            }

            return set.Error.Status == 404
                ? Results.NotFound(new { error = set.Error.Message })
                : Results.Json(new { error = set.Error.Message }, statusCode: StatusCodes.Status502BadGateway);
        }

        LogKillSwitchSet(log, kill.Name, organization, value);
        if (kill.IsCostGate && services.AutoRotationState.Snapshot.IsAutoDisabled(organization))
        {
            await services.AutoRotationState.UpdateAsync(
                snapshot => snapshot.WithoutAutoDisabled(organization),
                CancellationToken.None);
        }

        return Results.Ok(KillSwitchView.Of(kill, organization, await services.Reader.GetVariableAsync(kill.PathIn(organization), cancellationToken)));
    }

    internal sealed record RoleCheckServices(
        RosterFile RosterFile,
        IGhApiReader Reader,
        ClaudeCodeAccountRotationConfiguration Configuration,
        TimeProvider Clock,
        LaneCatalogStore LaneCatalog);

    internal sealed record KillSwitchServices(
        IGhVariableWriter Writer,
        IGhApiReader Reader,
        ApiKeyAutoRotationStateFile AutoRotationState,
        ILoggerFactory Loggers);

    [LoggerMessage(Level = LogLevel.Information, Message = "kill switch {Name} in org {Organization} set to {Value}")]
    private static partial void LogKillSwitchSet(ILogger logger, string name, string organization, bool value);

    [LoggerMessage(Level = LogLevel.Warning, Message = "kill switch {Name} in org {Organization} not set to {Value}: {Reason}")]
    private static partial void LogKillSwitchNotSet(ILogger logger, string name, string organization, bool value, string reason);

    private static IResult RateLimited(GhApiFailure failure) =>
        Results.Json(new SwitchRefusalView("RateLimited", failure.Message), statusCode: StatusCodes.Status409Conflict);

    /// <summary>A JSON <c>true</c> or <c>false</c>, or the exact string of one; anything else is null.</summary>
    private static bool? Flag(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue(out bool flag))
        {
            return flag;
        }

        if (value.TryGetValue(out string? text))
        {
            return text switch { "true" => true, "false" => false, _ => null };
        }

        return null;
    }

    /// <summary>
    /// One row per role: each found in a listing, and each the roster claims in
    /// an organization that was read, found or not. A claimed half carries its
    /// verdict; a role nobody claims carries "unclaimed" on each half it has.
    /// </summary>
    private static RoleCheckView View(Roster roster, RoleCatalog catalog, RoleSecretReport report, List<RoleCheckFailureView> failures, List<KillSwitchView> switches, Func<CiRole, bool> keyed)
    {
        Dictionary<CiRole, RoleCheckRowView> rows = [];
        foreach (RoleSecrets found in report.Unclaimed)
        {
            rows[found.Role] = Row(found.Role, null, catalog, keyed, found.HasToken ? "unclaimed" : null, found.HasKey && keyed(found.Role) ? "unclaimed" : null);
        }

        foreach (ClaimedHalf half in report.Claimed.Where(half => half.Half == RoleHalf.Token || keyed(half.Role)))
        {
            RoleCheckRowView row = rows.GetValueOrDefault(half.Role) ?? Row(half.Role, half.Holder.Value, catalog, keyed, null, null);
            rows[half.Role] = half.Half == RoleHalf.Token
                ? row with { Token = Verdict(half.Verdict), TokenReason = Reason(half.Reason) }
                : row with { Key = Verdict(half.Verdict), KeyReason = Reason(half.Reason) };
        }

        foreach (CiRole missing in catalog.Roles.Keys.Where(role => !rows.ContainsKey(role)))
        {
            string? holder = roster.Entries.FirstOrDefault(entry => entry.CiRoles.Any(held => held.Role.Equals(missing)))?.Email.Value;
            rows[missing] = Row(missing, holder, catalog, keyed, null, null);
        }

        return new RoleCheckView(
            report.CheckedAt,
            [.. rows.Values.OrderBy(static row => row.Organization, StringComparer.OrdinalIgnoreCase).ThenBy(static row => row.Prefix, StringComparer.OrdinalIgnoreCase)],
            failures,
            switches);
    }

    private static RoleCheckRowView Row(CiRole role, string? holder, RoleCatalog catalog, Func<CiRole, bool> keyed, string? token, string? key) => new(
        role.Name,
        role.Prefix,
        role.Owner,
        role.TokenSecretName,
        keyed(role) ? role.KeySecretName : null,
        catalog.Find(role.Owner, role.TokenSecretName) is not null,
        keyed(role) && role.KeySecretName is string keySecret && catalog.Find(role.Owner, keySecret) is not null,
        holder,
        token,
        key);

    private static string? Reason(UnknownReason? reason) => reason switch
    {
        UnknownReason.NoInstant => "noInstant",
        UnknownReason.OlderThanWrite => "olderThanWrite",
        UnknownReason.NoListedTime => "noListedTime",
        _ => null,
    };

    private static string Verdict(RoleSecretVerdict verdict) => verdict switch
    {
        RoleSecretVerdict.Ok => "ok",
        RoleSecretVerdict.ChangedOutsideTool => "changed",
        RoleSecretVerdict.Unknown => "unknown",
        _ => "missing",
    };
}

/// <summary>
/// What Check roles found, and the retired roles it released from the roster
/// (<see cref="RetiredRoles"/>).
/// </summary>
internal sealed record RoleCheckView(
    DateTimeOffset CheckedAt,
    IReadOnlyList<RoleCheckRowView> Roles,
    IReadOnlyList<RoleCheckFailureView> Failures,
    IReadOnlyList<KillSwitchView> KillSwitches)
{
    public IReadOnlyList<string> Released { get; init; } = [];
}

/// <summary>
/// One role: whether each of its secrets exists, who backs it, and the verdict
/// on each half: ok, changed, unknown, missing, unclaimed, or null for a half
/// nobody's record speaks for. An unknown half's reason is noInstant,
/// olderThanWrite or noListedTime.
/// </summary>
internal sealed record RoleCheckRowView(
    string Name,
    string Prefix,
    string Organization,
    string TokenSecret,
    string? KeySecret,
    bool HasToken,
    bool HasKey,
    string? Holder,
    string? Token,
    string? Key,
    string? TokenReason = null,
    string? KeyReason = null);

/// <summary>An organization whose secrets could not be read, and why.</summary>
internal sealed record RoleCheckFailureView(string Organization, string Error);
