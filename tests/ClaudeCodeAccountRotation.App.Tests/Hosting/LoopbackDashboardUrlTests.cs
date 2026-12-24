using ClaudeCodeAccountRotation.App.Hosting;

namespace ClaudeCodeAccountRotation.App.Tests.Hosting;

public sealed class LoopbackDashboardUrlTests
{
    [Theory]
    [InlineData("http://localhost:48211", "http://127.0.0.1:48211")]
    [InlineData("http://127.0.0.1:50123", "http://127.0.0.1:50123")]
    public void TheBoundLoopbackAddressIsTheDashboardUrl(string bound, string expected) =>
        AppComposition.LoopbackDashboardUrl([bound]).ShouldBe(expected);

    [Fact]
    public void NoLoopbackAddressIsNoUrl() =>
        AppComposition.LoopbackDashboardUrl(["http://[::1]:48211"]).ShouldBeNull();
}
