using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class AutomationEndpoints
{
    private static void MapSettingsRoutes(IEndpointRouteBuilder routes, RouteGroupBuilder mutations)
    {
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

        routes.MapGet("/api/settings/automation", static (FleetRuntimeConfig runtimeConfig) =>
            Results.Ok(AutomationView(runtimeConfig.CiAutomation)));

        mutations.MapPut("/settings/automation", static async (
            JsonObject body,
            FleetRuntimeConfig runtimeConfig,
            AppEventBus eventBus,
            CancellationToken cancellationToken) =>
        {
            Result<CiAutomationOptions, string> parsed = ParseAutomationPatch(runtimeConfig.CiAutomation, body);
            if (parsed.IsFailure)
            {
                return Results.BadRequest(new { error = parsed.Error });
            }

            bool updateLegacyApiKey = body.ContainsKey("apiKeyAutoRotationEnabled");
            Result<CiAutomationOptions, string> saved = await runtimeConfig.UpdateCiAutomationAsync(
                parsed.Value,
                cancellationToken,
                updateLegacyApiKeyAutoRotation: updateLegacyApiKey);
            if (saved.IsFailure)
            {
                return Results.Json(new { error = saved.Error }, statusCode: StatusCodes.Status500InternalServerError);
            }

            _ = eventBus.Publish(AppEventTypes.SettingsChanged, new JsonObject { ["section"] = "automation" });
            return Results.Ok(AutomationView(saved.Value));
        });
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

    private static object AutomationView(CiAutomationOptions ci) => new
    {
        apiKeyAutoRotationEnabled = ci.ApiKeyAutoRotationEnabled,
        oauthCiAutoRotationEnabled = ci.OAuthCiAutoRotationEnabled,
        rotateThresholdPercent = ci.RotateThresholdPercent,
        requeueLimitFailedRuns = ci.RequeueLimitFailedRuns,
        avoidLocalLiveHolders = ci.AvoidLocalLiveHolders,
        staleThresholdMinutes = ci.StaleThresholdMinutes,
        burnNowWindowHours = ci.BurnNowWindowHours,
        webhookUrl = ci.WebhookEndpoint,
        allowMcpSmartRotate = ci.AllowMcpSmartRotate,
    };

    private static Result<UiPreferencesOptions, string> ParseUiPatch(UiPreferencesOptions current, JsonObject body)
    {
        string preset = (JsonText.ReadString(body, "preset") ?? current.Preset).Trim().ToLowerInvariant();
        string mode = (JsonText.ReadString(body, "mode") ?? JsonText.ReadString(body, "theme") ?? current.Mode).Trim().ToLowerInvariant();
        int accentHue = JsonText.ReadInt(body, "accentHue") ?? current.AccentHue;
        string shell = (JsonText.ReadString(body, "shell") ?? current.Shell).Trim().ToLowerInvariant();
        string density = (JsonText.ReadString(body, "density") ?? current.Density).Trim().ToLowerInvariant();
        string typography = (JsonText.ReadString(body, "typography") ?? current.Typography).Trim().ToLowerInvariant();
        int radiusLg = JsonText.ReadInt(body, "radiusLg") ?? current.RadiusLg;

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

    private static Result<CiAutomationOptions, string> ParseAutomationPatch(CiAutomationOptions current, JsonObject body)
    {
        bool apiKeyAuto = JsonText.ReadBool(body, "apiKeyAutoRotationEnabled") ?? current.ApiKeyAutoRotationEnabled;
        bool oauthAuto = JsonText.ReadBool(body, "oauthCiAutoRotationEnabled") ?? current.OAuthCiAutoRotationEnabled;
        int rotateThreshold = JsonText.ReadInt(body, "rotateThresholdPercent") ?? current.RotateThresholdPercent;
        bool requeue = JsonText.ReadBool(body, "requeueLimitFailedRuns") ?? current.RequeueLimitFailedRuns;
        bool avoidLocal = JsonText.ReadBool(body, "avoidLocalLiveHolders") ?? current.AvoidLocalLiveHolders;
        int staleMinutes = JsonText.ReadInt(body, "staleThresholdMinutes") ?? current.StaleThresholdMinutes;
        int burnNowHours = JsonText.ReadInt(body, "burnNowWindowHours") ?? current.BurnNowWindowHours;
        bool allowMcpSmartRotate = JsonText.ReadBool(body, "allowMcpSmartRotate") ?? current.AllowMcpSmartRotate;
        string? webhookUrl = current.WebhookEndpoint;
        if (body.ContainsKey("webhookUrl"))
        {
            string? rawWebhook = JsonText.ReadString(body, "webhookUrl");
            webhookUrl = string.IsNullOrWhiteSpace(rawWebhook) ? null : rawWebhook.Trim();
        }

        if (rotateThreshold is < CiAutomationOptions.MinRotateThresholdPercent or > CiAutomationOptions.MaxRotateThresholdPercent)
        {
            return Result<CiAutomationOptions, string>.Failure($"rotateThresholdPercent must be between {CiAutomationOptions.MinRotateThresholdPercent} and {CiAutomationOptions.MaxRotateThresholdPercent}");
        }

        if (staleMinutes is < CiAutomationOptions.MinStaleThresholdMinutes or > CiAutomationOptions.MaxStaleThresholdMinutes)
        {
            return Result<CiAutomationOptions, string>.Failure($"staleThresholdMinutes must be between {CiAutomationOptions.MinStaleThresholdMinutes} and {CiAutomationOptions.MaxStaleThresholdMinutes}");
        }

        if (burnNowHours is < CiAutomationOptions.MinBurnNowWindowHours or > CiAutomationOptions.MaxBurnNowWindowHours)
        {
            return Result<CiAutomationOptions, string>.Failure($"burnNowWindowHours must be between {CiAutomationOptions.MinBurnNowWindowHours} and {CiAutomationOptions.MaxBurnNowWindowHours}");
        }

        if (!string.IsNullOrWhiteSpace(webhookUrl)
            && !CiAutomationOptions.TryParseWebhookUrl(webhookUrl, out _))
        {
            return Result<CiAutomationOptions, string>.Failure("webhookUrl must be an https URL (or http on loopback) without embedded credentials");
        }

        return Result<CiAutomationOptions, string>.Success(new CiAutomationOptions(
            apiKeyAuto,
            oauthAuto,
            rotateThreshold,
            requeue,
            avoidLocal,
            staleMinutes,
            burnNowHours,
            webhookUrl,
            allowMcpSmartRotate));
    }
}
