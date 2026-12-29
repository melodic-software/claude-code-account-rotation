using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.Core.Tests.Configuration;

public sealed class UsageStateDirectoryResolverTests
{
    private const string UnixHome = "/srv/profile";
    private const string UnixLocalAppData = "/srv/profile/.local/share";
    private const string WindowsHome = @"D:\profile\home";
    private const string WindowsLocalAppData = @"D:\profile\local";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConfiguredDirectoryTakesHighestPrecedence(bool isWindows)
    {
        string resolved = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: isWindows ? @"D:\custom\statusline" : "/srv/custom/statusline",
            environment: _ => isWindows ? @"D:\xdg-state" : "/xdg-state",
            homeDirectory: isWindows ? WindowsHome : UnixHome,
            localAppDataDirectory: isWindows ? WindowsLocalAppData : UnixLocalAppData,
            isWindows: isWindows);

        Assert.Equal(isWindows ? @"D:\custom\statusline" : "/srv/custom/statusline", resolved);
    }

    [Fact]
    public void AbsoluteXdgStateHomeTakesPrecedenceOnLinux()
    {
        string resolved = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: key => key == "XDG_STATE_HOME" ? "/var/lib/state/" : null,
            homeDirectory: UnixHome,
            localAppDataDirectory: UnixLocalAppData,
            isWindows: false);

        Assert.Equal("/var/lib/state/claude-statusline", resolved);
    }

    [Fact]
    public void AbsoluteXdgStateHomeTakesPrecedenceOnWindows()
    {
        string resolved = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: key => key == "XDG_STATE_HOME" ? @"D:\state-root\" : null,
            homeDirectory: WindowsHome,
            localAppDataDirectory: WindowsLocalAppData,
            isWindows: true);

        Assert.Equal(@"D:\state-root\claude-statusline", resolved);
    }

    [Theory]
    [InlineData(false, "relative/state", UnixHome + "/.local/state/claude-statusline")]
    [InlineData(false, "./state", UnixHome + "/.local/state/claude-statusline")]
    [InlineData(true, @"relative\state", WindowsLocalAppData + @"\claude-statusline\state")]
    [InlineData(true, "/root-relative", WindowsLocalAppData + @"\claude-statusline\state")]
    public void RelativeXdgStateHomeIsIgnoredAndFallsBackToPlatformDefault(
        bool isWindows,
        string relativeXdg,
        string expected)
    {
        string resolved = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: key => key == "XDG_STATE_HOME" ? relativeXdg : null,
            homeDirectory: isWindows ? WindowsHome : UnixHome,
            localAppDataDirectory: isWindows ? WindowsLocalAppData : UnixLocalAppData,
            isWindows: isWindows);

        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void PlatformDefaultsUseLocalAppDataOnWindowsAndDotLocalStateOnUnix()
    {
        string windows = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: static _ => null,
            homeDirectory: WindowsHome,
            localAppDataDirectory: WindowsLocalAppData,
            isWindows: true);
        string linux = UsageStateDirectoryResolver.Resolve(
            configuredDirectory: null,
            environment: static _ => null,
            homeDirectory: UnixHome,
            localAppDataDirectory: UnixLocalAppData,
            isWindows: false);

        Assert.Equal(WindowsLocalAppData + @"\claude-statusline\state", windows);
        Assert.Equal(UnixHome + "/.local/state/claude-statusline", linux);
    }
}
