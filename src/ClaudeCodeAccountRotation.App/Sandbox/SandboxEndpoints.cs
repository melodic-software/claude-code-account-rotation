using System.Globalization;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Sandbox;

internal static class SandboxEndpoints
{
    public static void Map(RouteGroupBuilder api, SandboxRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(runtime);

        api.MapGet("/__sandbox/side-effects", (string? kind) =>
        {
            IReadOnlyList<SandboxSideEffect> effects = runtime.GetSideEffects(kind);
            return Results.Ok(new
            {
                provider = runtime.Options.Provider.ToString().ToLowerInvariant(),
                count = effects.Count,
                faults = runtime.Faults,
                sideEffects = effects.Select(static e => new
                {
                    seq = e.Sequence,
                    at = e.At,
                    kind = e.Kind,
                    target = e.Target,
                    details = e.Details,
                }).ToList(),
            });
        });

        api.MapPost("/__sandbox/scenario", async (
            JsonObject? body,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            return await HandleScenarioUpdateAsync(body, services, runtime, cancellationToken);
        }).AddEndpointFilter<SameOriginMutationFilter>();
    }

    public static void Map(IEndpointRouteBuilder routes, SandboxRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(routes);
        Map(routes.MapGroup("/api"), runtime);
    }

    private static async Task<IResult> HandleScenarioUpdateAsync(
        JsonObject? body,
        IServiceProvider services,
        SandboxRuntime runtime,
        CancellationToken cancellationToken)
    {
        bool reset = body is null
            || body.Count == 0
            || (body["reset"] is JsonValue resetVal && resetVal.TryGetValue(out bool doReset) && doReset);
        bool clearSideEffects = body?["clearSideEffects"] is JsonValue clearVal && clearVal.TryGetValue(out bool doClear) && doClear;

        if (body?["scenario"] is JsonObject scenarioObj)
        {
            Result<SandboxScenario, string> parsed = SandboxScenario.ParseObject(scenarioObj);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            runtime.ReloadScenario(parsed.Value, clearSideEffects: body["clearSideEffects"] is null || clearSideEffects);
            await SandboxComposition.SeedSandboxFilesAsync(runtime.Configuration, runtime.Scenario, runtime.Options.RealConfigPath, cancellationToken);
            await SandboxComposition.HydrateLiveStateAsync(services, runtime, cancellationToken);
            return ScenarioOk(runtime, "reloaded");
        }

        if (reset)
        {
            var defaults = SandboxScenario.CreateDefault(runtime.Clock.GetUtcNow());
            runtime.ReloadScenario(defaults, clearSideEffects: body?["clearSideEffects"] is null || clearSideEffects);
            await SandboxComposition.SeedSandboxFilesAsync(runtime.Configuration, runtime.Scenario, runtime.Options.RealConfigPath, cancellationToken);
            await SandboxComposition.HydrateLiveStateAsync(services, runtime, cancellationToken);
            return ScenarioOk(runtime, "reset");
        }

        if (clearSideEffects)
        {
            runtime.ClearSideEffects();
        }

        bool appliedMutation = clearSideEffects;

        if ((TryReadBool(body, "injectRateLimit") ?? TryReadBool(body, "inject429")) is bool enabled)
        {
            string target = JsonText.NonBlank(body!, "rateLimitTarget") ?? "usage";
            SandboxFaultState current = runtime.Faults;
            SandboxFaultState next = target.ToLowerInvariant() switch
            {
                "github" or "gh" => current with { GhRateLimited = enabled },
                "all" or "both" => current with { UsageRateLimited = enabled, GhRateLimited = enabled },
                _ => current with { UsageRateLimited = enabled },
            };
            runtime.SetFaults(next);
            appliedMutation = true;
        }

        if (body?["injectUsageAlert"] is JsonObject alertObj)
        {
            string? email = JsonText.NonBlank(alertObj, "email");
            string window = JsonText.NonBlank(alertObj, "window") ?? "weekly_all";
            double? percent = alertObj["percent"] is JsonValue pctVal && pctVal.TryGetValue(out double parsedPct) ? parsedPct : null;
            if (email is null || percent is null || percent is < 0 or > 100)
            {
                return Results.BadRequest(new { error = "injectUsageAlert requires email and percent between 0 and 100" });
            }

            DateTimeOffset? resetsAt = JsonText.NonBlank(alertObj, "resetsAt") is string resetsText
                && DateTimeOffset.TryParse(resetsText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedReset)
                    ? parsedReset
                    : null;

            if (!runtime.UpdateAccountUsageWindow(email, window, percent.Value, resetsAt))
            {
                return Results.NotFound(new { error = "sandbox account not found: " + email });
            }

            await SandboxComposition.HydrateLiveStateAsync(services, runtime, cancellationToken);
            appliedMutation = true;
        }

        if (body?["toggleKillSwitch"] is JsonObject switchObj)
        {
            string org = JsonText.NonBlank(switchObj, "org") ?? runtime.Scenario.Organization;
            string? name = JsonText.NonBlank(switchObj, "name");
            string? value = ReadSwitchValue(switchObj["value"]);
            if (name is null || value is null)
            {
                return Results.BadRequest(new { error = "toggleKillSwitch requires name and boolean/string value" });
            }

            if (!runtime.TrySetOrgVariable(org, name, value))
            {
                return Results.NotFound(new { error = "sandbox kill switch not found: " + org + "/" + name });
            }

            appliedMutation = true;
        }

        if (!appliedMutation)
        {
            return Results.BadRequest(new { error = "no recognized scenario action provided" });
        }

        return ScenarioOk(runtime, "updated");
    }

    private static IResult ScenarioOk(SandboxRuntime runtime, string action) => Results.Ok(new
    {
        ok = true,
        action,
        accounts = runtime.Scenario.Accounts.Count,
        faults = runtime.Faults,
        sideEffectCount = runtime.GetSideEffects().Count,
    });

    private static bool? TryReadBool(JsonObject? obj, string key) =>
        obj is not null && obj[key] is JsonValue value && value.TryGetValue(out bool parsed) ? parsed : null;

    private static string? ReadSwitchValue(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue(out bool flag))
        {
            return flag ? "true" : "false";
        }

        return value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
    }
}
