using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public sealed record LaneCatalogLane(string Id, string Workflow, string Launcher, IReadOnlyList<string> CurrentSecrets)
{
    public string WorkflowFile => LaneCatalog.WorkflowFileName(Workflow);

    public bool IsCanonicalCapability => LaneCatalog.IsCanonicalCapabilityWorkflow(Workflow);
}

public sealed record LaneCatalogRole(string Id, string Prefix, bool Keyed, string Category, IReadOnlyList<LaneCatalogLane> Lanes);

public sealed record LaneCatalog(string Organization, IReadOnlyList<LaneCatalogRole> Roles)
{
    public const int Version = 1;

    public static IReadOnlySet<string> CanonicalCapabilityWorkflows { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "implement-work-item.yml",
        "review-pull-request.yml",
        "run-checks.yml",
        "triage-work-item.yml",
        "unblock-pull-request.yml",
        "merge-pull-request.yml",
        "explore.yml",
        "research.yml",
        "admit-work-items.yml",
        "analyze-telemetry.yml",
        "simplify-code.yml",
        "tidy-code.yml",
        "scan-architecture.yml",
        "run-mutation-tests.yml",
        "verify-trigger.yml",
        "run-agent-stage.yml",
    };

    public static string WorkflowFileName(string? workflow)
    {
        if (string.IsNullOrWhiteSpace(workflow))
        {
            return string.Empty;
        }

        string withoutRef = workflow.Trim();
        int atIndex = withoutRef.IndexOf('@', StringComparison.Ordinal);
        if (atIndex >= 0)
        {
            withoutRef = withoutRef[..atIndex];
        }

        int slashIndex = withoutRef.LastIndexOf('/');
        return slashIndex >= 0 ? withoutRef[(slashIndex + 1)..] : withoutRef;
    }

    public static bool IsCanonicalCapabilityWorkflow(string? workflow) =>
        CanonicalCapabilityWorkflows.Contains(WorkflowFileName(workflow));

    public bool? IsKeyed(CiRole role)
    {
        ArgumentNullException.ThrowIfNull(role);
        if (!Covers(role))
        {
            return null;
        }

        if (role.KeySecretName is not string key)
        {
            return false;
        }

        return Roles.Any(named => named.Keyed && string.Equals(named.Prefix, role.Prefix, StringComparison.OrdinalIgnoreCase))
            || Roles.SelectMany(static named => named.Lanes).Any(lane => lane.CurrentSecrets.Contains(key, StringComparer.OrdinalIgnoreCase));
    }

    internal bool Covers(CiRole role) =>
        role.Scope == CiSecretScope.Organization
        && string.Equals(role.Owner, Organization, StringComparison.OrdinalIgnoreCase);

    public bool Lists(CiRole role)
    {
        ArgumentNullException.ThrowIfNull(role);
        return Covers(role) && Roles.Any(named => string.Equals(named.Prefix, role.Prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static Result<LaneCatalog, string> Parse(string json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException exception)
        {
            return Failure("is not JSON: " + exception.Message);
        }

        if (root is null)
        {
            return Failure("is not a JSON object");
        }

        if (root["version"] is not JsonValue versionValue || !versionValue.TryGetValue(out int version))
        {
            return Failure("has no version");
        }

        if (version != Version)
        {
            return Failure("is version " + version + "; this release reads version " + Version);
        }

        string? organization = Text(root, "org");
        if (organization is null || CiTokenSecret.Parse(CiTokenSecret.DefaultName, null, organization).IsFailure)
        {
            return Failure("has an org that is not a GitHub login");
        }

        if (root["roles"] is not JsonArray items)
        {
            return Failure("has no roles list");
        }

        List<LaneCatalogRole> roles = [];
        foreach (JsonNode? item in items)
        {
            Result<LaneCatalogRole, string> role = ParseRole(item, organization);
            if (role.IsFailure)
            {
                return Failure(role.Error);
            }

            if (roles.Any(seen => string.Equals(seen.Prefix, role.Value.Prefix, StringComparison.OrdinalIgnoreCase)))
            {
                return Failure("names the prefix " + role.Value.Prefix + " twice");
            }

            roles.Add(role.Value);
        }

        return Result<LaneCatalog, string>.Success(new LaneCatalog(organization, roles));
    }

    private static Result<LaneCatalogRole, string> ParseRole(JsonNode? node, string organization)
    {
        if (node is not JsonObject item)
        {
            return RoleFailure("has a role that is not an object");
        }

        string? prefix = Text(item, "secretPrefix");
        if (prefix is null || prefix.Length == 0)
        {
            return RoleFailure("has a role with no secretPrefix");
        }

        Result<CiRole, string> parsed = CiRole.Parse(prefix, null, null, organization);
        if (parsed.IsFailure)
        {
            return RoleFailure("has the prefix " + prefix + ": " + parsed.Error);
        }

        CiRole role = parsed.Value;
        if (!string.Equals(Text(item, "tokenSecret"), role.TokenSecretName, StringComparison.OrdinalIgnoreCase))
        {
            return RoleFailure("gives " + prefix + " a tokenSecret other than " + role.TokenSecretName);
        }

        if (!string.Equals(Text(item, "keySecret"), role.KeySecretName, StringComparison.OrdinalIgnoreCase))
        {
            return RoleFailure("gives " + prefix + " a keySecret other than " + role.KeySecretName);
        }

        if (item["keyed"] is not JsonValue keyedValue || !keyedValue.TryGetValue(out bool keyed))
        {
            return RoleFailure("gives " + prefix + " a keyed that is not true or false");
        }

        Result<IReadOnlyList<LaneCatalogLane>, string> lanes = ParseLanes(item["lanes"], prefix, organization);
        if (lanes.IsFailure)
        {
            return RoleFailure(lanes.Error);
        }

        return Result<LaneCatalogRole, string>.Success(new LaneCatalogRole(Text(item, "id") ?? prefix.ToLowerInvariant(), role.Prefix, keyed, Text(item, "category") ?? string.Empty, lanes.Value));
    }

    private static Result<IReadOnlyList<LaneCatalogLane>, string> ParseLanes(JsonNode? node, string prefix, string organization)
    {
        if (node is not null and not JsonArray)
        {
            return Result<IReadOnlyList<LaneCatalogLane>, string>.Failure("gives " + prefix + " lanes that are not a list");
        }

        List<LaneCatalogLane> lanes = [];
        foreach (JsonNode? laneNode in node as JsonArray ?? [])
        {
            if (laneNode is not JsonObject lane)
            {
                return Result<IReadOnlyList<LaneCatalogLane>, string>.Failure("gives " + prefix + " a lane that is not an object");
            }

            Result<IReadOnlyList<string>, string> secrets = ParseCurrentSecrets(lane["currentSecrets"], prefix, organization);
            if (secrets.IsFailure)
            {
                return Result<IReadOnlyList<LaneCatalogLane>, string>.Failure(secrets.Error);
            }

            lanes.Add(new LaneCatalogLane(Text(lane, "id") ?? string.Empty, Text(lane, "workflow") ?? string.Empty, Text(lane, "launcher") ?? string.Empty, secrets.Value));
        }

        return Result<IReadOnlyList<LaneCatalogLane>, string>.Success(lanes);
    }

    private static Result<IReadOnlyList<string>, string> ParseCurrentSecrets(JsonNode? node, string prefix, string organization)
    {
        if (node is not null and not JsonArray)
        {
            return Result<IReadOnlyList<string>, string>.Failure("gives a lane of " + prefix + " currentSecrets that are not a list");
        }

        List<string> secrets = [];
        foreach (JsonNode? secret in node as JsonArray ?? [])
        {
            string? name = JsonText.Read(secret);
            if (name is null || CiTokenSecret.Parse(name, null, organization).IsFailure)
            {
                return Result<IReadOnlyList<string>, string>.Failure("gives a lane of " + prefix + " a current secret that is not a secret name");
            }

            secrets.Add(name);
        }

        return Result<IReadOnlyList<string>, string>.Success(secrets);
    }

    private static string? Text(JsonObject node, string key) => JsonText.Read(node[key])?.Trim();

    private static Result<LaneCatalogRole, string> RoleFailure(string why) => Result<LaneCatalogRole, string>.Failure(why);

    private static Result<LaneCatalog, string> Failure(string why) => Result<LaneCatalog, string>.Failure("the lane catalog " + why);
}
