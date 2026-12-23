using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.Core.Switching;

/// <summary>One process table row inspected by <see cref="ActiveClaudeSessionClassifier"/>.</summary>
public sealed record ProcessDescriptor(int Id, int ParentId, string Name, string? CommandLine);

/// <summary>
/// Pure classifier identifying active Claude Code sessions from a process list.
/// Excludes this tool, its own read-only auth/login helper invocations, and the
/// Remote Control server (which <see cref="IRemoteControlTask"/> restarts separately).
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

    public static IReadOnlyList<ActiveClaudeSession> FindActiveSessions(
        IReadOnlyList<ProcessDescriptor> processes,
        int currentProcessId)
    {
        ArgumentNullException.ThrowIfNull(processes);

        List<ActiveClaudeSession> active = [];
        foreach (ProcessDescriptor process in processes)
        {
            if (process.Id == currentProcessId || !IsActiveClaudeSession(process))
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

        if (name.Contains("claude-code-account-rotation", StringComparison.OrdinalIgnoreCase)
            || commandLine.Contains("claude-code-account-rotation", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool isClaudeBinary = IsClaudeBinaryName(name);
        bool isClaudeJsEntrypoint = IsRuntimeHost(name) && HasClaudeCodeEntrypoint(commandLine);
        if (!isClaudeBinary && !isClaudeJsEntrypoint)
        {
            return false;
        }

        return !IsExcludedHelperCommand(commandLine);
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

    private static bool IsExcludedHelperCommand(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        string[] tokens = Tokenize(commandLine);
        int startIndex = FindFirstArgumentIndex(tokens);
        if (startIndex >= tokens.Length)
        {
            return false;
        }

        string firstArg = tokens[startIndex];
        return _excludedSubcommands.Any(excluded => string.Equals(firstArg, excluded, StringComparison.OrdinalIgnoreCase));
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
