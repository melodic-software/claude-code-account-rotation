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
        body ??= [];
        bool? clearRequested = TryReadBool(body, "clearSideEffects");
        bool clearOnReload = body["clearSideEffects"] is null || clearRequested == true;
        if (body["scenario"] is JsonObject scenarioObj)
        {
            Result<SandboxScenario, string> parsed = SandboxScenario.ParseObject(scenarioObj);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            await ReloadAsync(parsed.Value, clearOnReload, services, runtime, cancellationToken);
            return ScenarioOk(runtime, "reloaded");
        }

        if (body.Count == 0 || TryReadBool(body, "reset") == true)
        {
            await ReloadAsync(SandboxScenario.CreateDefault(runtime.Clock.GetUtcNow()), clearOnReload, services, runtime, cancellationToken);
            return ScenarioOk(runtime, "reset");
        }

        bool appliedMutation = clearRequested == true;
        if (appliedMutation)
        {
            runtime.ClearSideEffects();
        }

        if ((TryReadBool(body, "injectRateLimit") ?? TryReadBool(body, "inject429")) is bool enabled)
        {
            InjectRateLimit(runtime, JsonText.NonBlank(body, "rateLimitTarget") ?? "usage", enabled);
            appliedMutation = true;
        }

        if (body["injectUsageAlert"] is JsonObject alertObj)
        {
            if (InjectUsageAlert(runtime, alertObj) is IResult refusal)
            {
                return refusal;
            }

            await SandboxComposition.HydrateLiveStateAsync(services, runtime, cancellationToken);
            appliedMutation = true;
        }

        if (body["toggleKillSwitch"] is JsonObject switchObj)
        {
            return ToggleKillSwitch(runtime, switchObj) ?? ScenarioOk(runtime, "updated");
        }

        return appliedMutation
            ? ScenarioOk(runtime, "updated")
            : Results.BadRequest(new { error = "no recognized scenario action provided" });
    }

    private static async Task ReloadAsync(
        SandboxScenario scenario,
        bool clearSideEffects,
        IServiceProvider services,
        SandboxRuntime runtime,
        CancellationToken cancellationToken)
    {
        runtime.ReloadScenario(scenario, clearSideEffects);
        await SandboxComposition.SeedSandboxFilesAsync(runtime.Configuration, runtime.Scenario, runtime.Options.RealConfigPath, cancellationToken);
        await SandboxComposition.HydrateLiveStateAsync(services, runtime, cancellationToken);
    }

    private static void InjectRateLimit(SandboxRuntime runtime, string target, bool enabled)
    {
        SandboxFaultState current = runtime.Faults;
        runtime.SetFaults(target.ToLowerInvariant() switch
        {
            "github" or "gh" => current with { GhRateLimited = enabled },
            "all" or "both" => current with { UsageRateLimited = enabled, GhRateLimited = enabled },
            _ => current with { UsageRateLimited = enabled },
        });
    }

    private static IResult? InjectUsageAlert(SandboxRuntime runtime, JsonObject alert)
    {
        string window = JsonText.NonBlank(alert, "window") ?? "weekly_all";
        if (JsonText.NonBlank(alert, "email") is not string email
            || alert["percent"] is not JsonValue percentValue
            || !percentValue.TryGetValue(out double percent)
            || percent is < 0 or > 100)
        {
            return Results.BadRequest(new { error = "injectUsageAlert requires email and percent between 0 and 100" });
        }

        DateTimeOffset? resetsAt = JsonText.NonBlank(alert, "resetsAt") is string resetsText
            && DateTimeOffset.TryParse(resetsText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedReset)
                ? parsedReset
                : null;
        return runtime.UpdateAccountUsageWindow(email, window, percent, resetsAt)
            ? null
            : Results.NotFound(new { error = "sandbox account not found: " + email });
    }

    private static IResult? ToggleKillSwitch(SandboxRuntime runtime, JsonObject toggle)
    {
        string org = JsonText.NonBlank(toggle, "org") ?? runtime.Scenario.Organization;
        if (JsonText.NonBlank(toggle, "name") is not string name || ReadSwitchValue(toggle["value"]) is not string value)
        {
            return Results.BadRequest(new { error = "toggleKillSwitch requires name and boolean/string value" });
        }

        return runtime.TrySetOrgVariable(org, name, value)
            ? null
            : Results.NotFound(new { error = "sandbox kill switch not found: " + org + "/" + name });
    }

    private static IResult ScenarioOk(SandboxRuntime runtime, string action) => Results.Ok(new
    {
        ok = true,
        action,
        accounts = runtime.Scenario.Accounts.Count,
        faults = runtime.Faults,
        sideEffectCount = runtime.GetSideEffects().Count,
    });

    private static bool? TryReadBool(JsonObject obj, string key) =>
        obj[key] is JsonValue value && value.TryGetValue(out bool parsed) ? parsed : null;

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
