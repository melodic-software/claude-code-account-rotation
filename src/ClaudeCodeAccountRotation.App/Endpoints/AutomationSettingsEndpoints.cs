using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class AutomationSettingsEndpoints
{
    public static void Map(IEndpointRouteBuilder routes, RouteGroupBuilder mutations)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(mutations);

        routes.MapGet("/api/settings/ui", static (FleetRuntimeConfig runtimeConfig) =>
            Results.Ok(UiView(runtimeConfig.Ui, runtimeConfig.UiConfigured)));

        mutations.MapPut("/settings/ui", static async (
            JsonObject body,
            FleetRuntimeConfig runtimeConfig,
            AppEventBus eventBus,
            CancellationToken cancellationToken) =>
        {
            Result<UiPreferencesOptions, string> parsed = ParseUiPatch(runtimeConfig.Ui, body);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            Result<UiPreferencesOptions, string> saved = await runtimeConfig.UpdateUiAsync(parsed.Value, cancellationToken);
            if (saved.IsFailure)
            {
                return Results.Json(new { error = saved.Error }, statusCode: StatusCodes.Status500InternalServerError);
            }

            _ = eventBus.Publish(AppEventTypes.SettingsChanged, new JsonObject { ["section"] = "ui" });
            return Results.Ok(UiView(saved.Value, configured: true));
        });

        routes.MapGet("/api/settings/automation", static (FleetRuntimeConfig runtimeConfig, AppEventBus eventBus) =>
            Results.Ok(AutomationView(runtimeConfig.Automation, eventBus)));
        mutations.MapPut("/settings/automation", SaveAutomationAsync);
    }

    internal sealed record AutomationSettingsServices(FleetRuntimeConfig RuntimeConfig, AppEventBus EventBus, DiagnosticsRingBuffer Diagnostics);

    private static async Task<IResult> SaveAutomationAsync(
        HttpRequest request,
        JsonObject body,
        [AsParameters] AutomationSettingsServices services,
        CancellationToken cancellationToken)
    {
        bool isMcp = AppHeaders.IsMcp(request);
        const string key = "apiKeyAutoRotationEnabled";
        bool updateLegacy = body.ContainsKey(key) || (body["ciAutomation"] as JsonObject)?.ContainsKey(key) == true;
        Result<AutomationSettings, (int StatusCode, string Error)> saved = await services.RuntimeConfig.UpdateAutomationAsync(
            current => ParseAutomationPatch(current, body, isMcp),
            updateLegacy,
            cancellationToken);
        if (saved.IsFailure)
        {
            (int status, string message) = saved.Error;
            if (status == StatusCodes.Status403Forbidden)
            {
                const string refusal = "McpPolicyUpdatesDisabled";
                services.Diagnostics.RecordRefusal(nameof(AutomationEndpoints), refusal, message, status);
                return Results.Json(new SwitchRefusalView(refusal, message), statusCode: status);
            }

            return Results.Json(new { error = message }, statusCode: status);
        }

        _ = services.EventBus.Publish(AppEventTypes.SettingsChanged, new JsonObject { ["section"] = "automation" });
        return Results.Ok(AutomationView(saved.Value, services.EventBus));
    }

    private static object UiView(UiPreferencesOptions ui, bool configured) => new
    {
        configured,
        preset = ui.Preset,
        mode = ui.Mode,
        accentHue = ui.AccentHue,
        shell = ui.Shell,
        density = ui.Density,
        typography = ui.Typography,
        radiusLg = ui.RadiusLg,
    };

    private static JsonObject AutomationView(AutomationSettings settings, AppEventBus eventBus)
    {
        JsonObject ci = ConfigurationFile.ToJson(settings.Ci);
        ci.Remove("webhookUrl");
        ci["webhookConfigured"] = eventBus.ResolvedWebhookEndpoint is not null;
        JsonObject view = ci.DeepClone().AsObject();
        view["ciAutomation"] = ci;
        view["localAutomation"] = ConfigurationFile.ToJson(settings.Local);
        return view;
    }

    private static Result<UiPreferencesOptions, string> ParseUiPatch(UiPreferencesOptions current, JsonObject body)
    {
        string preset = (JsonText.ReadString(body, "preset") ?? current.Preset).Trim().ToLowerInvariant();
        string mode = (JsonText.ReadString(body, "mode") ?? JsonText.ReadString(body, "theme") ?? current.Mode).Trim().ToLowerInvariant();
        int accentHue = JsonText.ReadInt32(body, "accentHue") ?? current.AccentHue;
        string shell = (JsonText.ReadString(body, "shell") ?? current.Shell).Trim().ToLowerInvariant();
        string density = (JsonText.ReadString(body, "density") ?? current.Density).Trim().ToLowerInvariant();
        string typography = (JsonText.ReadString(body, "typography") ?? current.Typography).Trim().ToLowerInvariant();
        int radiusLg = JsonText.ReadInt32(body, "radiusLg") ?? current.RadiusLg;

        if (!UiPreferencesOptions.AllowedPresets.Contains(preset, StringComparer.OrdinalIgnoreCase))
        {
            return Result<UiPreferencesOptions, string>.Failure("preset must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedPresets));
        }

        if (!UiPreferencesOptions.AllowedModes.Contains(mode, StringComparer.OrdinalIgnoreCase))
        {
            return Result<UiPreferencesOptions, string>.Failure("mode must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedModes));
        }

        if (accentHue is < UiPreferencesOptions.MinAccentHue or > UiPreferencesOptions.MaxAccentHue)
        {
            return Result<UiPreferencesOptions, string>.Failure($"accentHue must be between {UiPreferencesOptions.MinAccentHue} and {UiPreferencesOptions.MaxAccentHue}");
        }

        if (!UiPreferencesOptions.AllowedShells.Contains(shell, StringComparer.OrdinalIgnoreCase))
        {
            return Result<UiPreferencesOptions, string>.Failure("shell must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedShells));
        }

        if (!UiPreferencesOptions.AllowedDensities.Contains(density, StringComparer.OrdinalIgnoreCase))
        {
            return Result<UiPreferencesOptions, string>.Failure("density must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedDensities));
        }

        if (!UiPreferencesOptions.AllowedTypographies.Contains(typography, StringComparer.OrdinalIgnoreCase))
        {
            return Result<UiPreferencesOptions, string>.Failure("typography must be one of: " + string.Join(", ", UiPreferencesOptions.AllowedTypographies));
        }

        if (radiusLg is < UiPreferencesOptions.MinRadiusLg or > UiPreferencesOptions.MaxRadiusLg)
        {
            return Result<UiPreferencesOptions, string>.Failure($"radiusLg must be between {UiPreferencesOptions.MinRadiusLg} and {UiPreferencesOptions.MaxRadiusLg}");
        }

        return Result<UiPreferencesOptions, string>.Success(new UiPreferencesOptions(preset, mode, accentHue, shell, density, typography, radiusLg));
    }

    private static Result<AutomationSettings, (int StatusCode, string Error)> ParseAutomationPatch(
        AutomationSettings current,
        JsonObject body,
        bool isMcp)
    {
        if (isMcp && (!current.Local.AllowMcpPolicyUpdates || !McpPolicyFields.Allows(body)))
        {
            return Result<AutomationSettings, (int, string)>.Failure((
                StatusCodes.Status403Forbidden,
                current.Local.AllowMcpPolicyUpdates
                    ? "MCP may tune only thresholds, intervals and cooldowns. Change permissions and automation flags in Studio or config.json."
                    : "MCP policy changes are disabled. Enable localAutomation.allowMcpPolicyUpdates first."));
        }

        if ((body.ContainsKey("ciAutomation") && body["ciAutomation"] is not JsonObject)
            || (body.ContainsKey("localAutomation") && body["localAutomation"] is not JsonObject))
        {
            return Invalid("ciAutomation and localAutomation must be JSON objects.");
        }

        JsonObject ci = ConfigurationFile.ToJson(current.Ci);
        JsonObject local = ConfigurationFile.ToJson(current.Local);
        string? fieldError = ApplyFields(ci, body, allowCiOverrides: true)
            ?? ApplyFields(ci, body["ciAutomation"] as JsonObject, allowCiOverrides: true)
            ?? ApplyFields(local, body["localAutomation"] as JsonObject, allowCiOverrides: false);
        if (fieldError is not null)
        {
            return Invalid(fieldError);
        }

        if (ConfigurationFile.ParseCiAutomation(ci) is not CiAutomationOptions nextCi
            || ConfigurationFile.ParseLocalAutomation(local) is not LocalAutomationOptions nextLocal)
        {
            return Invalid("Invalid automation field type. Use JSON booleans, integer thresholds and intervals, and a string webhook URL.");
        }

        string? error = ConfigurationValidator.ValidateCiAutomation(nextCi)
            ?? ConfigurationValidator.ValidateLocalAutomation(nextLocal);
        return error is null
            ? Result<AutomationSettings, (int, string)>.Success(new AutomationSettings(nextCi, nextLocal))
            : Invalid(error);

        static Result<AutomationSettings, (int, string)> Invalid(string message) =>
            Result<AutomationSettings, (int, string)>.Failure((StatusCodes.Status400BadRequest, message));
    }

    private static string? ApplyFields(JsonObject settings, JsonObject? patch, bool allowCiOverrides)
    {
        if (patch is null)
        {
            return null;
        }

        foreach ((string key, JsonNode? value) in patch)
        {
            if (!settings.ContainsKey(key))
            {
                continue;
            }

            bool nullable = allowCiOverrides
                ? key is "fiveHourThresholdPercent" or "sevenDayThresholdPercent" or "webhookUrl"
                : key is "admitFiveHourMaxPercent" or "admitSevenDayMaxPercent";
            if (value is null && !nullable)
            {
                return key + " cannot be null.";
            }

            settings[key] = value?.DeepClone();
        }

        return null;
    }
}
