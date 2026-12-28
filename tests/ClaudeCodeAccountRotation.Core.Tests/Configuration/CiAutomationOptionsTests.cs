using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.Core.Tests.Configuration;

public sealed class CiAutomationOptionsTests
{
    [Fact]
    public void UnsetWindowThresholdsInheritTheCiThreshold()
    {
        typeof(CiAutomationOptions).GetFields()
            .Where(field => field.IsLiteral && field.Name.StartsWith("Default", StringComparison.Ordinal)
                && field.Name.EndsWith("ThresholdPercent", StringComparison.Ordinal))
            .Select(field => field.Name).ShouldBe([nameof(CiAutomationOptions.DefaultRotateThresholdPercent)]);
        CiAutomationOptions options = CiAutomationOptions.Default;
        options.FiveHourThresholdPercent.ShouldBeNull();
        options.SevenDayThresholdPercent.ShouldBeNull();
        options.EffectiveFiveHourThresholdPercent.ShouldBe(95);
        options.EffectiveSevenDayThresholdPercent.ShouldBe(95);
        CiAutomationOptions tuned = options with { RotateThresholdPercent = 84 };
        tuned.EffectiveFiveHourThresholdPercent.ShouldBe(84);
        tuned.EffectiveSevenDayThresholdPercent.ShouldBe(84);
    }

    [Theory]
    [InlineData("https://hooks.example.com/path", "https://hooks.example.com/path")]
    [InlineData("http://127.0.0.1:49999/hook", "http://127.0.0.1:49999/hook")]
    [InlineData(" http://localhost/hook ", "http://localhost/hook")]
    public void WebhookUrlAcceptsHttpsAndLoopbackHttp(string raw, string expected)
    {
        CiAutomationOptions.TryParseWebhookUrl(raw, out Uri? uri).ShouldBeTrue();
        uri.ShouldBe(new Uri(expected));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("hooks.example.com")]
    [InlineData("http://hooks.example.com/path")]
    [InlineData("ftp://127.0.0.1/hook")]
    [InlineData("https://user:pass@hooks.example.com/path")]
    public void WebhookUrlRejectsEverythingElse(string? raw)
    {
        CiAutomationOptions.TryParseWebhookUrl(raw, out Uri? uri).ShouldBeFalse();
        uri.ShouldBeNull();
    }
}
