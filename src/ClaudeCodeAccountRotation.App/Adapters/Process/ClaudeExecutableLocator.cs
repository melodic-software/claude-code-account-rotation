using System.Diagnostics;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

/// <summary>
/// How to start the CLI: the file to execute and the arguments that precede
/// the CLI's own. A native binary runs directly with an argument list. An npm
/// <c>.cmd</c> shim can only run through the command interpreter, and
/// <c>cmd.exe</c> does not parse its command line by the argument-list rules,
/// so <see cref="Shim"/> names the script and the process adapter builds the
/// one quoted command line the interpreter needs; the interpreter itself is
/// the system directory's, never one found on PATH.
/// </summary>
internal sealed record ClaudeExecutable(string FileName, IReadOnlyList<string> ArgumentPrefix, string? Shim = null)
{
    /// <summary>
    /// Removed from the environment of every child. The credential, profile and
    /// provider variables outrank the saved login of the folder a command runs
    /// under (https://code.claude.com/docs/en/authentication#authentication-precedence),
    /// or stand in for the browser in <c>claude auth login</c>
    /// (https://code.claude.com/docs/en/env-vars), so the CLI would answer for
    /// them instead of the folder's account. One of the two federation
    /// variables is enough: both must be set. The session variables belong to a Claude Code session the tool
    /// may have been started from, and the child is not part of it.
    /// </summary>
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

    /// <summary>
    /// How every invocation of the CLI is started: never a shell, never a
    /// joined command line except the one the interpreter forces for an npm
    /// shim, without the tool's own credential and session variables, and
    /// under <paramref name="configDirectory"/>, or the CLI's default folder when
    /// it is null and never one the tool inherited, so a command
    /// can only ever see one account's config root. Standard output
    /// and error are redirected; a caller that also writes to the child
    /// redirects standard input itself.
    /// </summary>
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

    /// <summary>
    /// One argument as a single operand of the interpreter's command line, with
    /// the leading space that separates it from the one before.
    /// <para>
    /// Quotes neutralize every separator <c>cmd.exe</c> reads: <c>&amp;</c>,
    /// <c>|</c>, <c>&lt;</c>, <c>&gt;</c>, <c>^</c>, and the parentheses. The two
    /// characters quoting cannot neutralize are refused instead. A quote would
    /// end the operand, and <c>%name%</c> is expanded before quoting is
    /// considered, with no escape for it on a command line (<c>%%</c> is a batch
    /// file's escape, not the interpreter's). Nothing this tool passes holds
    /// either: the arguments are compile-time constants plus an account e-mail,
    /// whose allowlist admits neither. The refusal is the backstop for the day
    /// that stops being true.
    /// </para>
    /// </summary>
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

/// <summary>
/// Resolves the <c>claude</c> executable: the <c>claudeExecutable</c> configuration
/// key when set (an absent file there is refused, not skipped), else the first
/// PATH entry holding a native binary, else the first holding an npm shim.
/// </summary>
internal static class ClaudeExecutableLocator
{
    /// <param name="systemDirectory">Where the command interpreter lives (<see cref="Environment.SystemDirectory"/> on a real Windows machine); only consulted for an npm shim.</param>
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

    /// <summary>The first <paramref name="fileName"/> in the directories of <paramref name="pathVariable"/>, or null.</summary>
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

    /// <summary>The interpreter from the system directory, by full path, never a bare name resolved through PATH or the current directory.</summary>
    private static string SystemCommandInterpreter(string? systemDirectory)
    {
        string directory = string.IsNullOrWhiteSpace(systemDirectory) ? Environment.SystemDirectory : systemDirectory;
        return Path.Combine(directory, "cmd.exe");
    }
}
