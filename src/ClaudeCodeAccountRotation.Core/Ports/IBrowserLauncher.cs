using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.Core.Ports;

public interface IBrowserLauncher
{
    Result<Unit, string> Launch(BrowserFamily browser, string? profileDirectory, Uri signInUrl);
}
