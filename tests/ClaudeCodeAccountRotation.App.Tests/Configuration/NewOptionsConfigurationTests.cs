using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Tests.Configuration;

public sealed class NewOptionsConfigurationTests : IDisposable
{
    private const string RoundTripConfigJson =
        """
        {
          "observability": {
            "logMaxFileBytes": 2097152,
            "logMaxFiles": 5,
            "diagnosticsRingCapacity": 500,
            "otlpEndpoint": "http://127.0.0.1:4318",
            "hashAccountEmailsInMetrics": false
          },
          "ciAutomation": {
            "apiKeyAutoRotationEnabled": true,
            "oauthCiAutoRotationEnabled": true,
            "rotateThresholdPercent": 88,
            "requeueLimitFailedRuns": false,
            "avoidLocalLiveHolders": false,
            "staleThresholdMinutes": 45,
            "burnNowWindowHours": 24
          },
          "ui": {
            "preset": "forest",
            "mode": "light",
            "accentHue": 145,
            "shell": "topbar",
            "density": "compact",
            "typography": "sans",
            "radiusLg": 8
          }
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));
    private readonly string _home;

    public NewOptionsConfigurationTests()
    {
        _home = Path.Combine(_root, "home");
        Directory.CreateDirectory(_home);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ClaudeCodeAccountRotationConfiguration Defaults() =>
        ConfigurationDefaults.ForUser(_home, Path.Combine(_home, "AppData", "Local"), claudeConfigDirectory: null);

    [Fact]
    public void OptionDefaultsMatchConservativeSpecification()
    {
        ObservabilityOptions obs = ObservabilityOptions.Default;
        obs.LogMaxFileBytes.ShouldBe(5 * 1024 * 1024);
        obs.LogMaxFiles.ShouldBe(7);
        obs.DiagnosticsRingCapacity.ShouldBe(250);
        obs.OtlpEndpoint.ShouldBeNull();
        obs.HashAccountEmailsInMetrics.ShouldBeTrue();

        CiAutomationOptions ci = CiAutomationOptions.Default;
        ci.ApiKeyAutoRotationEnabled.ShouldBeFalse();
        ci.OAuthCiAutoRotationEnabled.ShouldBeFalse();
        ci.RotateThresholdPercent.ShouldBe(95);
        ci.RequeueLimitFailedRuns.ShouldBeTrue();
        ci.AvoidLocalLiveHolders.ShouldBeTrue();
        ci.StaleThresholdMinutes.ShouldBe(30);
        ci.BurnNowWindowHours.ShouldBe(36);

        UiPreferencesOptions ui = UiPreferencesOptions.Default;
        ui.Preset.ShouldBe("anthropic");
        ui.Mode.ShouldBe("system");
        ui.AccentHue.ShouldBe(38);
        ui.Shell.ShouldBe("sidebar");
        ui.Density.ShouldBe("comfortable");
        ui.Typography.ShouldBe("serif");
        ui.RadiusLg.ShouldBe(12);
    }

    [Fact]
    public async Task ObservabilityCiAutomationAndUiRoundTripThroughConfigJson()
    {
        string path = Path.Combine(_root, "appdata", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, RoundTripConfigJson, Token);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), Token);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : string.Empty);

        loaded.Value.EffectiveObservability.ShouldBe(new ObservabilityOptions(2097152, 5, 500, "http://127.0.0.1:4318", HashAccountEmailsInMetrics: false));
        loaded.Value.EffectiveCiAutomation.ShouldBe(new CiAutomationOptions(true, true, 88, false, false, 45, 24));
        loaded.Value.EffectiveUi.ShouldBe(new UiPreferencesOptions("forest", "light", 145, "topbar", "compact", "sans", 8));

        ConfigurationValidator.Validate(loaded.Value, _home, static _ => "C:", static _ => null).IsSuccess.ShouldBeTrue();

        string writtenPath = Path.Combine(_root, "written", "config.json");
        Result<ClaudeCodeAccountRotationConfiguration, string> written = await ConfigurationFile.LoadOrCreateAsync(writtenPath, loaded.Value, Token);
        written.IsSuccess.ShouldBeTrue(written.IsFailure ? written.Error : string.Empty);

        JsonObject json = JsonNode.Parse(await File.ReadAllTextAsync(writtenPath, Token))!.AsObject();
        json["observability"]!["logMaxFiles"]!.GetValue<int>().ShouldBe(5);
        json["ciAutomation"]!["rotateThresholdPercent"]!.GetValue<int>().ShouldBe(88);
        json["ui"]!["preset"]!.GetValue<string>().ShouldBe("forest");
    }

    [Theory]
    [InlineData("""{"observability": "bad"}""", "observability")]
    [InlineData("""{"ciAutomation": 123}""", "ciAutomation")]
    [InlineData("""{"ui": []}""", "ui")]
    [InlineData("""{"observability": {"logMaxFiles": "seven"}}""", "observability")]
    [InlineData("""{"ciAutomation": {"rotateThresholdPercent": "95"}}""", "ciAutomation")]
    [InlineData("""{"ui": {"accentHue": "warm"}}""", "ui")]
    public async Task MalformedOptionSectionsAreRefusedAtLoad(string json, string expectedField)
    {
        string path = Path.Combine(_root, "bad-" + Guid.NewGuid().ToString("N"), "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, json, Token);

        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await ConfigurationFile.LoadOrCreateAsync(path, Defaults(), Token);
        loaded.IsFailure.ShouldBeTrue();
        loaded.Error.ShouldContain(expectedField);
    }

    [Fact]
    public void ValidatorRefusesOutOfRangeObservabilityCiAutomationAndUiOptions()
    {
        ConfigurationValidator.Validate(
            Defaults() with { Observability = new ObservabilityOptions(LogMaxFileBytes: 1024) },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();

        ConfigurationValidator.Validate(
            Defaults() with { Observability = new ObservabilityOptions(LogMaxFiles: 0) },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();

        ConfigurationValidator.Validate(
            Defaults() with { Observability = new ObservabilityOptions(OtlpEndpoint: "ftp://bad-host:4318") },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();

        ConfigurationValidator.Validate(
            Defaults() with { Observability = new ObservabilityOptions(OtlpEndpoint: "https://user:pass@otel.example.com") },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();

        ConfigurationValidator.Validate(
            Defaults() with { CiAutomation = new CiAutomationOptions(RotateThresholdPercent: 50) },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();

        ConfigurationValidator.Validate(
            Defaults() with { CiAutomation = new CiAutomationOptions(BurnNowWindowHours: 200) },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();

        ConfigurationValidator.Validate(
            Defaults() with { Ui = new UiPreferencesOptions(Preset: "neon") },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();

        ConfigurationValidator.Validate(
            Defaults() with { Ui = new UiPreferencesOptions(AccentHue: 400) },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();

        ConfigurationValidator.Validate(
            Defaults() with { Ui = new UiPreferencesOptions(RadiusLg: 64) },
            _home, static _ => "C:", static _ => null).IsFailure.ShouldBeTrue();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
