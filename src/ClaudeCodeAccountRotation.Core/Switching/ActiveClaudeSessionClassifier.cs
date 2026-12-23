using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.Core.Switching;

/// <summary>One process table row inspected by <see cref="ActiveClaudeSessionClassifier"/>.</summary>
public sealed record ProcessDescriptor(int Id, int ParentId, string Name, string? CommandLine);

/// <summary>
/// Pure classifier identifying active Claude Code CLI sessions from a process list.
/// Excludes this tool, its own child processes, read-only auth/usage helper invocations,
/// Remote Control server processes, and Windows Claude Desktop Electron processes.
/// </summary>
public static class ActiveClaudeSessionClassifier
{
    private static readonly string[] _excludedSubcommands =
    [
        "auth",
        "setup-token",
        "remote-control",
        "--version",
        "-v",
        "--help",
        "-h",
    ];

    private static readonly string[] _desktopPathMarkers =
    [
        "\\windowsapps\\",
        "/windowsapps/",
        "\\anthropicclaude\\",
        "/anthropicclaude/",
        "\\claude\\app-",
        "/claude/app-",
    ];

    public static IReadOnlyList<ActiveClaudeSession> FindActiveSessions(
        IReadOnlyList<ProcessDescriptor> processes,
        int currentProcessId)
    {
        ArgumentNullException.ThrowIfNull(processes);

        List<ActiveClaudeSession> active = [];
        foreach (ProcessDescriptor process in processes)
        {
            if (process.Id == currentProcessId
                || (currentProcessId > 0 && process.ParentId == currentProcessId)
                || !IsActiveClaudeSession(process))
            {
                continue;
            }

            active.Add(new ActiveClaudeSession(process.Id, process.Name));
        }

        return active;
    }

    internal static bool IsActiveClaudeSession(ProcessDescriptor process)
    {
        string name = process.Name?.Trim() ?? string.Empty;
        string commandLine = process.CommandLine ?? string.Empty;

        bool isClaudeBinary = IsClaudeBinaryName(name);
        bool isClaudeJsEntrypoint = IsRuntimeHost(name) && HasClaudeCodeEntrypoint(commandLine);
        if (!isClaudeBinary && !isClaudeJsEntrypoint)
        {
            return false;
        }

        string[] tokens = string.IsNullOrWhiteSpace(commandLine) ? [] : Tokenize(commandLine);
        if (IsClaudeDesktopProcess(tokens))
        {
            return false;
        }

        return !IsExcludedHelperCommand(tokens);
    }

    private static bool IsClaudeBinaryName(string name) =>
        string.Equals(name, "claude", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "claude.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsRuntimeHost(string name) =>
        string.Equals(name, "node", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "node.exe", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "bun", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "bun.exe", StringComparison.OrdinalIgnoreCase);

    private static bool HasClaudeCodeEntrypoint(string commandLine) =>
        commandLine.Contains("@anthropic-ai/claude-code", StringComparison.OrdinalIgnoreCase)
        || commandLine.Contains("claude-code/cli.js", StringComparison.OrdinalIgnoreCase)
        || commandLine.Contains("claude-code\\cli.js", StringComparison.OrdinalIgnoreCase);

    private static bool IsClaudeDesktopProcess(string[] tokens)
    {
        if (tokens.Length == 0)
        {
            return false;
        }

        string executable = tokens[0];
        if (_desktopPathMarkers.Any(marker => executable.Contains(marker, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return tokens.Skip(1).Any(static arg => arg.StartsWith("--type=", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsExcludedHelperCommand(string[] tokens)
    {
        int startIndex = FindFirstArgumentIndex(tokens);
        if (startIndex >= tokens.Length)
        {
            return false;
        }

        string firstArg = tokens[startIndex];
        if (_excludedSubcommands.Any(excluded => string.Equals(firstArg, excluded, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return IsSafeModeUsageRead(tokens, startIndex);
    }

    private static bool IsSafeModeUsageRead(string[] tokens, int startIndex)
    {
        bool hasSafeMode = false;
        bool hasNoPersistence = false;
        for (int i = startIndex; i < tokens.Length; i++)
        {
            if (string.Equals(tokens[i], "--safe-mode", StringComparison.OrdinalIgnoreCase))
            {
                hasSafeMode = true;
            }
            else if (string.Equals(tokens[i], "--no-session-persistence", StringComparison.OrdinalIgnoreCase))
            {
                hasNoPersistence = true;
            }
        }

        return hasSafeMode && hasNoPersistence;
    }

    private static int FindFirstArgumentIndex(string[] tokens)
    {
        if (tokens.Length == 0)
        {
            return 0;
        }

        if (tokens.Length >= 2 && HasClaudeCodeEntrypoint(tokens[1]))
        {
            return 2;
        }

        return 1;
    }

    private static string[] Tokenize(string commandLine)
    {
        List<string> tokens = [];
        int i = 0;
        while (i < commandLine.Length)
        {
            while (i < commandLine.Length && char.IsWhiteSpace(commandLine[i]))
            {
                i++;
            }

            if (i >= commandLine.Length)
            {
                break;
            }

            if (commandLine[i] is '"' or '\'')
            {
                char quote = commandLine[i++];
                int start = i;
                while (i < commandLine.Length && commandLine[i] != quote)
                {
                    i++;
                }

                tokens.Add(commandLine[start..i]);
                if (i < commandLine.Length)
                {
                    i++;
                }
            }
            else
            {
                int start = i;
                while (i < commandLine.Length && !char.IsWhiteSpace(commandLine[i]))
                {
                    i++;
                }

                tokens.Add(commandLine[start..i]);
            }
        }

        return [.. tokens];
    }
}
