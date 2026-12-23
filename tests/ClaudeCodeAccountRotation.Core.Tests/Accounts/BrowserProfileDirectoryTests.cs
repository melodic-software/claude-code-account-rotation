using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.Core.Tests.Accounts;

public sealed class BrowserProfileDirectoryTests
{
    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("Profile 3.")]
    public void ParseRefusesDotSegmentsAndTrailingDots(string value) =>
        BrowserProfileDirectory.Parse(value).Error.ShouldEndWith("is a dot-segment or ends in a dot");

    [Theory]
    [InlineData("con")]
    [InlineData("COM1.txt")]
    [InlineData("LPT\u00b2")]
    public void ParseRefusesReservedDeviceNames(string value) =>
        BrowserProfileDirectory.Parse(value).Error.ShouldEndWith("is a reserved device name");
}
