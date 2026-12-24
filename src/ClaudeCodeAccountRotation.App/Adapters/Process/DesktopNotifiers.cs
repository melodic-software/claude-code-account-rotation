using System.Text;
using System.Xml.Linq;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed class WindowsToastNotifier(CommandRunner powershell) : IDesktopNotifier
{
    public async Task<Result<Unit, string>> ShowAsync(string title, string body, CancellationToken cancellationToken)
    {
        Result<(int ExitCode, string Output), string> ran = await powershell(
            ["-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script(title, body)))],
            cancellationToken);
        if (ran.IsFailure)
        {
            return Result<Unit, string>.Failure(ran.Error);
        }

        return ran.Value.ExitCode == 0
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure("powershell.exe exited with code " + ran.Value.ExitCode + ": " + ran.Value.Output.Trim());
    }

    internal static string ToastXml(string title, string body) =>
        new XElement(
            "toast",
            new XElement(
                "visual",
                new XElement("binding", new XAttribute("template", "ToastGeneric"), new XElement("text", title), new XElement("text", body))))
        .ToString(SaveOptions.DisableFormatting);

    // A desktop toast needs the AppUserModelID of a Start shortcut. This tool installs none, so it uses Windows PowerShell's:
    // https://learn.microsoft.com/en-us/uwp/api/windows.ui.notifications.toastnotificationmanager.createtoastnotifier
    internal static string Script(string title, string body) =>
        "$ErrorActionPreference = 'Stop'\n"
        + "[void][Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]\n"
        + "[void][Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]\n"
        + "$xml = New-Object Windows.Data.Xml.Dom.XmlDocument\n"
        + "$xml.LoadXml([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + Convert.ToBase64String(Encoding.UTF8.GetBytes(ToastXml(title, body))) + "')))\n"
        + "$app = (Get-StartApps | Where-Object { $_.Name -eq 'Windows PowerShell' } | Select-Object -First 1).AppID\n"
        + "if (-not $app) { throw 'no Start entry to show a toast under' }\n"
        + "[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($app).Show([Windows.UI.Notifications.ToastNotification]::new($xml))\n";
}

internal sealed class NotifySendNotifier(CommandRunner notifySend) : IDesktopNotifier
{
    public async Task<Result<Unit, string>> ShowAsync(string title, string body, CancellationToken cancellationToken)
    {
        Result<(int ExitCode, string Output), string> ran = await notifySend(["--app-name=claude-code-account-rotation", "--", title, body], cancellationToken);
        if (ran.IsFailure)
        {
            return Result<Unit, string>.Failure(ran.Error);
        }

        return ran.Value.ExitCode == 0
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure("notify-send exited with code " + ran.Value.ExitCode);
    }

    public static string? Locate(string? path) =>
        (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(static directory => Path.Combine(directory, "notify-send"))
            .FirstOrDefault(File.Exists);
}

internal sealed class UnavailableDesktopNotifier(string reason) : IDesktopNotifier
{
    public Task<Result<Unit, string>> ShowAsync(string title, string body, CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, string>.Failure(reason));
}
