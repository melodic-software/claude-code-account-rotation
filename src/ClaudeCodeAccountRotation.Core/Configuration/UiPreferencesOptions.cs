namespace ClaudeCodeAccountRotation.Core.Configuration;

/// <summary>
/// Configurable design-system and cockpit UI preferences persisted in
/// <c>config.json</c>, preserving the warm Anthropic OKLCH charcoal/terracotta
/// preset as the default.
/// </summary>
public sealed record UiPreferencesOptions(
    string Preset = UiPreferencesOptions.DefaultPreset,
    string Mode = UiPreferencesOptions.DefaultMode,
    int AccentHue = UiPreferencesOptions.DefaultAccentHue,
    string Shell = UiPreferencesOptions.DefaultShell,
    string Density = UiPreferencesOptions.DefaultDensity,
    string Typography = UiPreferencesOptions.DefaultTypography,
    int RadiusLg = UiPreferencesOptions.DefaultRadiusLg)
{
    public const string DefaultPreset = "anthropic";

    public const string DefaultMode = "system";

    public const int DefaultAccentHue = 38;

    public const int MinAccentHue = 0;

    public const int MaxAccentHue = 360;

    public const string DefaultShell = "sidebar";

    public const string DefaultDensity = "comfortable";

    public const string DefaultTypography = "serif";

    public const int DefaultRadiusLg = 12;

    public const int MinRadiusLg = 0;

    public const int MaxRadiusLg = 32;

    public static IReadOnlyList<string> AllowedPresets { get; } = ["anthropic", "obsidian", "forest", "high-contrast"];

    public static IReadOnlyList<string> AllowedModes { get; } = ["dark", "light", "system"];

    public static IReadOnlyList<string> AllowedShells { get; } = ["sidebar", "topbar"];

    public static IReadOnlyList<string> AllowedDensities { get; } = ["comfortable", "compact"];

    public static IReadOnlyList<string> AllowedTypographies { get; } = ["serif", "sans"];

    public static UiPreferencesOptions Default { get; } = new();
}
