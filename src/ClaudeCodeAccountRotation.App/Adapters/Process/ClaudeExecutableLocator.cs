using System.Diagnostics;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed record ClaudeExecutable(string FileName, IReadOnlyList<string> ArgumentPrefix, string? Shim = null)
{
    // Each outranks or replaces the saved login of the folder a command runs under, or belongs to a calling Claude Code session:
    // https://code.claude.com/docs/en/authentication#authentication-precedence
    private static readonly string[] _clearedVariables =
    [
        "CLAUDE_CODE_OAUTH_TOKEN",
        "ANTHROPIC_API_KEY",
        "ANTHROPIC_AUTH_TOKEN",
        "CLAUDE_CODE_OAUTH_REFRESH_TOKEN",
        "ANTHROPIC_PROFILE",
        "ANTHROPIC_CONFIG_DIR",
        "ANTHROPIC_FEDERATION_RULE_ID",
        "CLAUDE_CODE_USE_BEDROCK",
        "CLAUDE_CODE_USE_VERTEX",
        "CLAUDE_CODE_USE_FOUNDRY",
        "CLAUDE_CODE_USE_MANTLE",
        "CLAUDE_CODE_USE_ANTHROPIC_AWS",
        "CLAUDE_CODE_USE_ANTHROPIC_GOOGLE_CLOUD",
        "CLAUDECODE",
        "CLAUDE_CODE_ENTRYPOINT",
        "CLAUDE_CODE_SESSION_ID",
        "CLAUDE_CODE_CHILD_SESSION",
        "CLAUDE_CODE_SESSION_ATTENDED",
        "CLAUDE_CODE_MESSAGING_SOCKET",
        "CLAUDE_CODE_MESSAGING_TOKEN",
    ];

    public ProcessStartInfo StartInfo(IReadOnlyList<string> arguments, string? configDirectory)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ProcessStartInfo startInfo = new(FileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (Shim is string shim)
        {
            // /s strips only the outer quotes, so the inner pair keeps the shim one operand: https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/cmd
            // A Windows path never holds a quote: https://learn.microsoft.com/en-us/windows/win32/fileio/naming-a-file
            startInfo.Arguments = "/d /s /c \"\"" + shim + "\"" + string.Concat(arguments.Select(OneInterpreterOperand)) + "\"";
        }
        else
        {
            foreach (string argument in ArgumentPrefix.Concat(arguments))
            {
                startInfo.ArgumentList.Add(argument);
            }
        }

        foreach (string variable in _clearedVariables)
        {
            startInfo.Environment.Remove(variable);
        }

        startInfo.Environment.Remove("CLAUDE_CONFIG_DIR");
        if (configDirectory is not null)
        {
            startInfo.Environment["CLAUDE_CONFIG_DIR"] = configDirectory;
        }

        startInfo.Environment["BROWSER"] = "true";

        startInfo.Environment["CLAUDE_CODE_FULL_SIGN_IN_LINK"] = "1";

        return startInfo;
    }

    private static string OneInterpreterOperand(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);
        if (argument.Any(static character => character is '"' or '%' || char.IsControl(character)))
        {
            throw new ArgumentException(
                "An argument passed through the command interpreter holds a quote, a percent sign, or a control character, none of which can be quoted safely.",
                nameof(argument));
        }

        return " \"" + argument + "\"";
    }
}

internal static class ClaudeExecutableLocator
{
    public static Result<ClaudeExecutable, string> Locate(string? configuredExecutable, string? pathVariable, bool isWindows, string? systemDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredExecutable))
        {
            string configured = Path.GetFullPath(configuredExecutable);
            return File.Exists(configured)
                ? Result<ClaudeExecutable, string>.Success(Describe(configured, isWindows, systemDirectory))
                : Result<ClaudeExecutable, string>.Failure("the configured claudeExecutable does not exist: " + configured);
        }

        string[] names = isWindows ? ["claude.exe", "claude.cmd"] : ["claude"];
        foreach (string name in names)
        {
            if (FindOnPath(pathVariable, name) is string path)
            {
                return Result<ClaudeExecutable, string>.Success(Describe(path, isWindows, systemDirectory));
            }
        }

        return Result<ClaudeExecutable, string>.Failure(
            "no claude executable was found on PATH; set the claudeExecutable configuration key to its full path");
    }

    internal static string? FindOnPath(string? pathVariable, string fileName)
    {
        foreach (string directory in (pathVariable ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string path = Path.Combine(directory, fileName);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static ClaudeExecutable Describe(string path, bool isWindows, string? systemDirectory)
    {
        bool isShim = isWindows && Path.GetExtension(path).Equals(".cmd", StringComparison.OrdinalIgnoreCase);
        return isShim
            ? new ClaudeExecutable(SystemCommandInterpreter(systemDirectory), [], Shim: path)
            : new ClaudeExecutable(path, []);
    }

    private static string SystemCommandInterpreter(string? systemDirectory)
    {
        string directory = string.IsNullOrWhiteSpace(systemDirectory) ? Environment.SystemDirectory : systemDirectory;
        return Path.Combine(directory, "cmd.exe");
    }
}
