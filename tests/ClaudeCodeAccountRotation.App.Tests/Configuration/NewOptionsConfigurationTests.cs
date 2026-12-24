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

    private readonly ConfigurationWorkspace _workspace = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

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
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(RoundTripConfigJson);
        loaded.IsSuccess.ShouldBeTrue(loaded.IsFailure ? loaded.Error : string.Empty);

        loaded.Value.EffectiveObservability.ShouldBe(new ObservabilityOptions(2097152, 5, 500, "http://127.0.0.1:4318", HashAccountEmailsInMetrics: false));
        loaded.Value.EffectiveCiAutomation.ShouldBe(new CiAutomationOptions(true, true, 88, false, false, 45, 24));
        loaded.Value.EffectiveUi.ShouldBe(new UiPreferencesOptions("forest", "light", 145, "topbar", "compact", "sans", 8));

        _workspace.Validate(loaded.Value).IsSuccess.ShouldBeTrue();

        string writtenPath = Path.Combine(_workspace.Root, "written", "config.json");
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
        Result<ClaudeCodeAccountRotationConfiguration, string> loaded = await _workspace.LoadAsync(json);
        loaded.IsFailure.ShouldBeTrue();
        loaded.Error.ShouldContain(expectedField);
    }

    [Fact]
    public void ValidatorRefusesOutOfRangeObservabilityCiAutomationAndUiOptions()
    {
        _workspace.Validate(_workspace.Defaults() with { Observability = new ObservabilityOptions(LogMaxFileBytes: 1024) }).IsFailure.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { Observability = new ObservabilityOptions(LogMaxFiles: 0) }).IsFailure.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { Observability = new ObservabilityOptions(OtlpEndpoint: "ftp://bad-host:4318") }).IsFailure.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { Observability = new ObservabilityOptions(OtlpEndpoint: "https://user:pass@otel.example.com") }).IsFailure.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { CiAutomation = new CiAutomationOptions(RotateThresholdPercent: 50) }).IsFailure.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { CiAutomation = new CiAutomationOptions(BurnNowWindowHours: 200) }).IsFailure.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { Ui = new UiPreferencesOptions(Preset: "neon") }).IsFailure.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { Ui = new UiPreferencesOptions(AccentHue: 400) }).IsFailure.ShouldBeTrue();

        _workspace.Validate(_workspace.Defaults() with { Ui = new UiPreferencesOptions(RadiusLg: 64) }).IsFailure.ShouldBeTrue();
    }

    public void Dispose() => _workspace.Dispose();
}
