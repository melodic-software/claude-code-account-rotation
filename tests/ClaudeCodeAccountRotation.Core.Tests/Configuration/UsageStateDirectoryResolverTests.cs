using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.Core.Tests.Configuration;

public sealed class UsageStateDirectoryResolverTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfiguredDirectoryTakesHighestPrecedence(bool isWindows)
    {
        string resolved = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: isWindows ? @"D:\custom\statusline" : "/srv/custom/statusline",
            environment: _ => isWindows ? @"C:\xdg-state" : "/xdg-state",
            homeDirectory: isWindows ? @"C:\Users\alice" : "/home/alice",
            localAppDataDirectory: isWindows ? @"C:\Users\alice\AppData\Local" : "/home/alice/.local/share",
            isWindows: isWindows);

        Assert.Equal(isWindows ? @"D:\custom\statusline" : "/srv/custom/statusline", resolved);
    }

    [Fact]
    public void AbsoluteXdgStateHomeTakesPrecedenceOnLinux()
    {
        string resolved = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: key => key == "XDG_STATE_HOME" ? "/var/lib/state/" : null,
            homeDirectory: "/home/alice",
            localAppDataDirectory: "/home/alice/.local/share",
            isWindows: false);

        Assert.Equal("/var/lib/state/claude-statusline", resolved);
    }

    [Fact]
    public void AbsoluteXdgStateHomeTakesPrecedenceOnWindows()
    {
        string resolved = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: key => key == "XDG_STATE_HOME" ? @"C:\state-root\" : null,
            homeDirectory: @"C:\Users\alice",
            localAppDataDirectory: @"C:\Users\alice\AppData\Local",
            isWindows: true);

        Assert.Equal(@"C:\state-root\claude-statusline", resolved);
    }

    [Theory]
    [InlineData(false, "relative/state", "/home/alice/.local/state/claude-statusline")]
    [InlineData(false, "./state", "/home/alice/.local/state/claude-statusline")]
    [InlineData(true, @"relative\state", @"C:\Users\alice\AppData\Local\claude-statusline\state")]
    [InlineData(true, "/root-relative", @"C:\Users\alice\AppData\Local\claude-statusline\state")]
    public void RelativeXdgStateHomeIsIgnoredAndFallsBackToPlatformDefault(
        bool isWindows,
        string relativeXdg,
        string expected)
    {
        string resolved = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: key => key == "XDG_STATE_HOME" ? relativeXdg : null,
            homeDirectory: isWindows ? @"C:\Users\alice" : "/home/alice",
            localAppDataDirectory: isWindows ? @"C:\Users\alice\AppData\Local" : "/home/alice/.local/share",
            isWindows: isWindows);

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void PlatformDefaultsUseLocalAppDataOnWindowsAndDotLocalStateOnUnix()
    {
        string windows = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: static _ => null,
            homeDirectory: @"C:\Users\alice",
            localAppDataDirectory: @"C:\Users\alice\AppData\Local",
            isWindows: true);
        string linux = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: static _ => null,
            homeDirectory: "/home/alice",
            localAppDataDirectory: "/home/alice/.local/share",
            isWindows: false);

        Assert.Equal(@"C:\Users\alice\AppData\Local\claude-statusline\state", windows);
        Assert.Equal("/home/alice/.local/state/claude-statusline", linux);
    }
}
