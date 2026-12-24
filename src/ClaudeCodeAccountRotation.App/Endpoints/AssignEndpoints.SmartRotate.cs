using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class AssignEndpoints
{
    internal const string McpClientHeaderName = "X-CCAR-Client";
    internal const string McpClientHeaderValue = "mcp";

    private static void MapSmartRotate(RouteGroupBuilder api)
    {
        api.MapPost("/ci/smart-rotate", static async (
            HttpContext http,
            CiFailoverCoordinator coordinator,
            FleetRuntimeConfig runtimeConfig,
            DiagnosticsRingBuffer diagnostics,
            CancellationToken cancellationToken) =>
        {
            Result<JsonObject, string> bodyResult = await ReadOptionalJsonObjectAsync(http.Request, cancellationToken);
            if (bodyResult.IsFailure)
            {
                return Results.BadRequest(new { error = bodyResult.Error });
            }

            Result<SmartRotateRequest, string> parsed = ParseSmartRotateRequest(http.Request, bodyResult.Value);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            bool isMcpCaller = http.Request.Headers.TryGetValue(McpClientHeaderName, out Microsoft.Extensions.Primitives.StringValues clientHeader)
                && string.Equals(clientHeader.ToString().Trim(), McpClientHeaderValue, StringComparison.OrdinalIgnoreCase);
            if (isMcpCaller && !parsed.Value.DryRun && !runtimeConfig.CiAutomation.AllowMcpSmartRotate)
            {
                const string msg = "Mutating MCP smart_rotate_ci calls are disabled by default. Set ciAutomation.allowMcpSmartRotate=true in config.json or pass dryRun=true.";
                diagnostics.RecordRefusal(nameof(AssignEndpoints), "McpSmartRotateDisabled", msg, StatusCodes.Status403Forbidden);
                return Results.Json(
                    new SwitchRefusalView("McpSmartRotateDisabled", msg),
                    statusCode: StatusCodes.Status403Forbidden);
            }

            SmartRotateResult result = await coordinator.SmartRotateAsync(
                parsed.Value,
                trigger: isMcpCaller ? "mcp_smart_rotate" : "smart_rotate",
                cancellationToken: cancellationToken);

            if (result.Refusal is string refusal)
            {
                return Results.Json(
                    new SwitchRefusalView(refusal, result.Message, ActiveHolders: result.ActiveHolders),
                    statusCode: StatusCodes.Status409Conflict);
            }

            return Results.Ok(new
            {
                dryRun = result.DryRun,
                targetAccount = result.TargetAccount,
                rotatedRoles = result.RotatedRoles,
                rotatedCount = result.RotatedCount,
                skippedRoles = result.SkippedRoles,
                requeuedRuns = result.RequeuedRuns,
                requeueErrors = result.RequeueErrors,
                failed = result.Failed,
                rateLimited = result.RateLimited,
                message = result.Message,
            });
        });
    }

    internal static Result<AssignGuardOptions, string> ReadGuardOptions(HttpRequest request, JsonObject body)
    {
        if (!TryReadStrictQueryBool(request, "allowLiveOverlap", out bool? queryAllowOverlap)
            || !TryReadStrictQueryBool(request, "dryRun", out bool? queryDryRun))
        {
            return Result<AssignGuardOptions, string>.Failure("boolean query parameters (allowLiveOverlap, dryRun) must be true or false");
        }

        if (!TryReadStrictBodyBool(body, "allowLiveOverlap", out bool? bodyAllowOverlap)
            || !TryReadStrictBodyBool(body, "dryRun", out bool? bodyDryRun))
        {
            return Result<AssignGuardOptions, string>.Failure("boolean fields (allowLiveOverlap, dryRun) must be JSON booleans");
        }

        if (!TryReadStrictBodyString(body, "conflictPolicy", out string? bodyConflictPolicy)
            || !TryReadStrictBodyString(body, "expectedCurrentAccount", out string? bodyExpectedCurrent))
        {
            return Result<AssignGuardOptions, string>.Failure("string fields (conflictPolicy, expectedCurrentAccount) must be JSON strings");
        }

        Result<bool, string> overlapPolicy = PolicyAllowsOverlap(QueryOrBody(request, "conflictPolicy", bodyConflictPolicy));
        if (overlapPolicy.IsFailure)
        {
            return Result<AssignGuardOptions, string>.Failure(overlapPolicy.Error);
        }

        bool allowOverlap = queryAllowOverlap == true || bodyAllowOverlap == true || overlapPolicy.Value;

        bool dryRun = queryDryRun == true || bodyDryRun == true;

        bool hasExpectedCurrent = request.Query.ContainsKey("expectedCurrentAccount")
            || body.ContainsKey("expectedCurrentAccount");
        string? expectedCurrent = QueryOrBody(request, "expectedCurrentAccount", bodyExpectedCurrent);

        return Result<AssignGuardOptions, string>.Success(new AssignGuardOptions(
            allowOverlap ? ConflictPolicy.AllowOverlap : ConflictPolicy.AvoidLiveHolders,
            dryRun,
            hasExpectedCurrent,
            expectedCurrent));
    }

    internal static JsonObject WithGuardOptions(JsonObject body, AssignGuardOptions guards)
    {
        JsonObject forwarded = body.DeepClone().AsObject();
        bool allowOverlap = guards.ConflictPolicy == ConflictPolicy.AllowOverlap;
        forwarded["allowLiveOverlap"] = allowOverlap;
        forwarded["conflictPolicy"] = allowOverlap ? "allowOverlap" : "avoidLive";
        if (guards.DryRun)
        {
            forwarded["dryRun"] = true;
        }

        if (guards.HasExpectedCurrent)
        {
            forwarded["expectedCurrentAccount"] = guards.ExpectedCurrentAccount ?? string.Empty;
        }

        return forwarded;
    }

    private static async Task<IResult?> CheckGuardsAsync(
        IReadOnlyList<AssignRow> rows,
        Roster roster,
        AssignGuardOptions guards,
        Services services,
        CancellationToken cancellationToken)
    {
        if (guards.ConflictPolicy == ConflictPolicy.AvoidLiveHolders && services.Holders is not null)
        {
            IReadOnlyList<FleetHolder> activeHolders = await services.Holders.ReadActiveHoldersAsync(cancellationToken);
            AssignRow? conflicting = rows.FirstOrDefault(r => BurnOrderPlanner.IsHeldByOnlineHolder(r.Account, activeHolders));
            if (conflicting is not null)
            {
                AccountEmail liveHeld = conflicting.Account;
                IReadOnlyList<string> heldOn = FleetHolderReader.DescribeHoldersFor(liveHeld, activeHolders);
                string msg = liveHeld.Value + " is currently held live on " + string.Join(", ", heldOn)
                    + ". Switch that side off it first, or retry with ?allowLiveOverlap=true.";
                services.Diagnostics?.RecordRefusal(nameof(AssignEndpoints), "LiveHolderConflict", msg);
                return Results.Json(
                    new SwitchRefusalView("LiveHolderConflict", msg, ActiveHolders: heldOn),
                    statusCode: StatusCodes.Status409Conflict);
            }
        }

        foreach (AssignRow row in rows)
        {
            bool checkCas = row.HasExpectedCurrent || guards.HasExpectedCurrent;
            if (!checkCas)
            {
                continue;
            }

            string? expected = row.HasExpectedCurrent ? row.ExpectedCurrentAccount : guards.ExpectedCurrentAccount;
            if (CheckExpectedCurrentHolder(row, roster, expected, services) is IResult casRefusal)
            {
                return casRefusal;
            }
        }

        return null;
    }

    private static IResult? CheckExpectedCurrentHolder(AssignRow row, Roster roster, string? expected, Services services)
    {
        string? normalizedExpected = string.IsNullOrWhiteSpace(expected) ? null : expected.Trim();
        if (row.Token)
        {
            string? tokenHolder = CurrentHalfHolder(roster, row.Role, keyHalf: false);
            if (!HolderMatches(tokenHolder, normalizedExpected))
            {
                return CasMismatch(row.Role, "token", tokenHolder, normalizedExpected, services);
            }
        }

        if (row.Key)
        {
            string? keyHolder = CurrentHalfHolder(roster, row.Role, keyHalf: true);
            if (!HolderMatches(keyHolder, normalizedExpected))
            {
                return CasMismatch(row.Role, "key", keyHolder, normalizedExpected, services);
            }
        }

        return null;
    }

    private static string? CurrentHalfHolder(Roster roster, CiRole role, bool keyHalf) =>
        roster.Entries
            .FirstOrDefault(entry => entry.CiRoles.Any(assignment =>
                assignment.Role.Equals(role) && (keyHalf ? assignment.HasKey : assignment.HasToken)))
            ?.Email.Value;

    private static bool HolderMatches(string? actual, string? expected) =>
        expected is null
            ? actual is null
            : string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static IResult CasMismatch(CiRole role, string half, string? actual, string? expected, Services services)
    {
        string expectedText = expected ?? "none";
        string actualText = actual ?? "none";
        string msg = $"Role {role.Prefix} ({half}) is currently held by {actualText}, not expected {expectedText}.";
        services.Diagnostics?.RecordRefusal(nameof(AssignEndpoints), "CurrentAccountMismatch", msg);
        return Refused("CurrentAccountMismatch", msg);
    }

    private static IResult DryRunResponse(IReadOnlyList<PreparedRow> prepared, AssignGuardOptions guards) =>
        Results.Ok(new
        {
            dryRun = true,
            checksPassed = true,
            conflictPolicy = guards.ConflictPolicy == ConflictPolicy.AllowOverlap ? "allowOverlap" : "avoidLive",
            rows = prepared.Select(static row => new
            {
                account = row.Account.Value,
                role = row.Role.Prefix,
                organization = row.Role.Owner,
                secrets = row.Writes.Select(static w => w.Secret.Secret.Name).ToList(),
            }).ToList(),
        });

    private static async Task<Result<JsonObject, string>> ReadOptionalJsonObjectAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength == 0)
        {
            return Result<JsonObject, string>.Success([]);
        }

        string raw;
        using (var reader = new StreamReader(request.Body, leaveOpen: true))
        {
            raw = await reader.ReadToEndAsync(cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return Result<JsonObject, string>.Success([]);
        }

        try
        {
            return JsonNode.Parse(raw) is JsonObject obj
                ? Result<JsonObject, string>.Success(obj)
                : Result<JsonObject, string>.Failure("request body must be a JSON object");
        }
        catch (System.Text.Json.JsonException)
        {
            return Result<JsonObject, string>.Failure("request body must be valid JSON");
        }
    }

    private static Result<SmartRotateRequest, string> ParseSmartRotateRequest(HttpRequest request, JsonObject body)
    {
        static Result<SmartRotateRequest, string> Fail(string error) => Result<SmartRotateRequest, string>.Failure(error);

        Result<List<string>?, string> rolePrefixes = ParseRolePrefixes(body);
        if (rolePrefixes.IsFailure)
        {
            return Fail(rolePrefixes.Error);
        }

        Result<SmartRotateFlags, string> flags = ReadSmartRotateFlags(request, body);
        if (flags.IsFailure)
        {
            return Fail(flags.Error);
        }

        if (!TryReadStrictBodyString(body, "conflictPolicy", out string? bodyConflictPolicy)
            || !TryReadStrictBodyString(body, "targetAccount", out string? targetText)
            || !TryReadStrictBodyString(body, "expectedCurrentAccount", out string? bodyExpectedText)
            || !TryReadStrictBodyString(body, "sourceAccount", out string? bodySourceText))
        {
            return Fail("string fields (conflictPolicy, targetAccount, expectedCurrentAccount, sourceAccount) must be JSON strings");
        }

        Result<bool, string> overlapPolicy = PolicyAllowsOverlap(QueryOrBody(request, "conflictPolicy", bodyConflictPolicy));
        if (overlapPolicy.IsFailure)
        {
            return Fail(overlapPolicy.Error);
        }

        Result<AccountEmail?, string> explicitTarget = ParseOptionalAccount("targetAccount", targetText);
        if (explicitTarget.IsFailure)
        {
            return Fail(explicitTarget.Error);
        }

        Result<AccountEmail?, string> expectedCurrent = ParseOptionalAccount(
            "expectedCurrentAccount", QueryOrBody(request, "expectedCurrentAccount", bodyExpectedText));
        if (expectedCurrent.IsFailure)
        {
            return Fail(expectedCurrent.Error);
        }

        Result<AccountEmail?, string> sourceAccount = ParseOptionalAccount(
            "sourceAccount", QueryOrBody(request, "sourceAccount", bodySourceText));
        if (sourceAccount.IsFailure)
        {
            return Fail(sourceAccount.Error);
        }

        return Result<SmartRotateRequest, string>.Success(new SmartRotateRequest(
            RolePrefixes: rolePrefixes.Value,
            AvoidLiveHolders: flags.Value.AvoidLiveHolders,
            AllowLiveOverlap: flags.Value.AllowLiveOverlap || overlapPolicy.Value,
            RequeueFailedRuns: flags.Value.RequeueFailedRuns,
            DryRun: flags.Value.DryRun,
            ExplicitTargetAccount: explicitTarget.Value,
            ExpectedCurrentAccount: expectedCurrent.Value,
            Force: flags.Value.Force,
            SourceAccount: sourceAccount.Value));
    }

    private static Result<List<string>?, string> ParseRolePrefixes(JsonObject body)
    {
        if (!body.TryGetPropertyValue("roles", out JsonNode? rolesNode) || rolesNode is null)
        {
            return Result<List<string>?, string>.Success(null);
        }

        if (rolesNode is not JsonArray rolesArray)
        {
            return Result<List<string>?, string>.Failure("roles must be an array of non-empty strings");
        }

        List<string> rolePrefixes = [];
        foreach (JsonNode? item in rolesArray)
        {
            if (item is not JsonValue val || !val.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text))
            {
                return Result<List<string>?, string>.Failure("roles must contain only non-empty strings");
            }

            rolePrefixes.Add(text.Trim());
        }

        return rolePrefixes.Count == 0
            ? Result<List<string>?, string>.Failure("roles must contain at least one role name")
            : Result<List<string>?, string>.Success(rolePrefixes);
    }

    private static Result<SmartRotateFlags, string> ReadSmartRotateFlags(HttpRequest request, JsonObject body)
    {
        if (!TryReadStrictBodyBool(body, "avoidLiveHolders", out bool? avoidLiveHolders)
            || !TryReadStrictBodyBool(body, "allowLiveOverlap", out bool? bodyAllowOverlap)
            || !TryReadStrictBodyBool(body, "requeueFailedRuns", out bool? bodyRequeue)
            || !TryReadStrictBodyBool(body, "dryRun", out bool? bodyDryRun)
            || !TryReadStrictBodyBool(body, "force", out bool? bodyForce))
        {
            return Result<SmartRotateFlags, string>.Failure("boolean fields (avoidLiveHolders, allowLiveOverlap, requeueFailedRuns, dryRun, force) must be JSON booleans");
        }

        if (!TryReadStrictQueryBool(request, "allowLiveOverlap", out bool? queryAllowOverlap)
            || !TryReadStrictQueryBool(request, "requeueFailedRuns", out bool? queryRequeue)
            || !TryReadStrictQueryBool(request, "dryRun", out bool? queryDryRun)
            || !TryReadStrictQueryBool(request, "force", out bool? queryForce))
        {
            return Result<SmartRotateFlags, string>.Failure("boolean query parameters must be true or false");
        }

        return Result<SmartRotateFlags, string>.Success(new SmartRotateFlags(
            avoidLiveHolders,
            AllowLiveOverlap: queryAllowOverlap == true || bodyAllowOverlap == true,
            RequeueFailedRuns: queryRequeue ?? bodyRequeue,
            DryRun: queryDryRun == true || bodyDryRun == true,
            Force: queryForce == true || bodyForce == true));
    }

    private static string? QueryOrBody(HttpRequest request, string key, string? bodyValue) =>
        request.Query.ContainsKey(key) ? request.Query[key].ToString() : bodyValue;

    private static Result<bool, string> PolicyAllowsOverlap(string? conflictPolicy)
    {
        if (string.Equals(conflictPolicy, "allowOverlap", StringComparison.OrdinalIgnoreCase))
        {
            return Result<bool, string>.Success(true);
        }

        return string.IsNullOrWhiteSpace(conflictPolicy) || string.Equals(conflictPolicy, "avoidLive", StringComparison.OrdinalIgnoreCase)
            ? Result<bool, string>.Success(false)
            : Result<bool, string>.Failure("conflictPolicy must be allowOverlap or avoidLive");
    }

    private static Result<AccountEmail?, string> ParseOptionalAccount(string field, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Result<AccountEmail?, string>.Success(null);
        }

        Result<AccountEmail, string> parsed = AccountEmail.Parse(text);
        return parsed.IsFailure
            ? Result<AccountEmail?, string>.Failure(field + ": " + parsed.Error)
            : Result<AccountEmail?, string>.Success(parsed.Value);
    }

    private static bool TryReadStrictQueryBool(HttpRequest request, string key, out bool? value)
    {
        value = null;
        if (!request.Query.TryGetValue(key, out Microsoft.Extensions.Primitives.StringValues values) || values.Count == 0)
        {
            return true;
        }

        if (bool.TryParse(values.ToString(), out bool parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static bool TryReadStrictBodyBool(JsonObject body, string key, out bool? value)
    {
        value = null;
        if (!body.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return true;
        }

        if (node is JsonValue val && val.TryGetValue(out bool parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private static bool TryReadStrictBodyString(JsonObject body, string key, out string? value)
    {
        value = null;
        if (!body.TryGetPropertyValue(key, out JsonNode? node) || node is null)
        {
            return true;
        }

        if (node is JsonValue val && val.TryGetValue(out string? parsed))
        {
            value = parsed;
            return true;
        }

        return false;
    }

    private sealed record SmartRotateFlags(
        bool? AvoidLiveHolders,
        bool AllowLiveOverlap,
        bool? RequeueFailedRuns,
        bool DryRun,
        bool Force);

    internal sealed record AssignGuardOptions(
        ConflictPolicy ConflictPolicy = ConflictPolicy.AvoidLiveHolders,
        bool DryRun = false,
        bool HasExpectedCurrent = false,
        string? ExpectedCurrentAccount = null)
    {
        public static AssignGuardOptions Default { get; } = new();
    }
}
