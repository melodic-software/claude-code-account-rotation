using System.Globalization;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed class NoActiveClaudeSessionDetector : IActiveClaudeSessionDetector
{
    public Task<ActiveClaudeSessionsSnapshot> DetectAsync(CancellationToken cancellationToken) =>
        Task.FromResult(ActiveClaudeSessionsSnapshot.Empty);
}

internal sealed partial class ProcessActiveClaudeSessionDetector(
    ProcessLister listProcesses,
    Func<int> currentProcessId,
    ILogger<ProcessActiveClaudeSessionDetector> logger) : IActiveClaudeSessionDetector
{
    private readonly ProcessLister _listProcesses = listProcesses ?? throw new ArgumentNullException(nameof(listProcesses));
    private readonly Func<int> _currentProcessId = currentProcessId ?? throw new ArgumentNullException(nameof(currentProcessId));
    private readonly ILogger<ProcessActiveClaudeSessionDetector> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<ActiveClaudeSessionsSnapshot> DetectAsync(CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<ProcessEntry>, string> listed = await _listProcesses(cancellationToken);
        if (listed.IsFailure)
        {
            LogProbeFailure(_logger, listed.Error);
            return new ActiveClaudeSessionsSnapshot([], listed.Error);
        }

        List<ProcessDescriptor> descriptors = new(listed.Value.Count);
        foreach (ProcessEntry entry in listed.Value)
        {
            descriptors.Add(new ProcessDescriptor(entry.Id, entry.ParentId, entry.Name, entry.CommandLine));
        }

        IReadOnlyList<ActiveClaudeSession> sessions =
            ActiveClaudeSessionClassifier.FindActiveSessions(descriptors, _currentProcessId());
        return new ActiveClaudeSessionsSnapshot(sessions);
    }

    public static ProcessLister LinuxProcProcessLister(string procRoot = "/proc") =>
        cancellationToken =>
        {
            try
            {
                if (!Directory.Exists(procRoot))
                {
                    return Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Failure(
                        "process filesystem directory does not exist: " + procRoot));
                }

                List<ProcessEntry> entries = [];
                foreach (string directory in Directory.EnumerateDirectories(procRoot))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string leaf = Path.GetFileName(directory);
                    if (!int.TryParse(leaf, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
                    {
                        continue;
                    }

                    ProcessEntry? entry = TryReadLinuxProcess(directory, pid);
                    if (entry is not null)
                    {
                        entries.Add(entry);
                    }
                }

                return Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Success(entries));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Failure(exception.Message));
            }
        };

    private static ProcessEntry? TryReadLinuxProcess(string pidDirectory, int pid)
    {
        try
        {
            string commPath = Path.Combine(pidDirectory, "comm");
            if (!File.Exists(commPath))
            {
                return null;
            }

            string name = File.ReadAllText(commPath).Trim();
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            string? commandLine = TryReadLinuxCmdline(Path.Combine(pidDirectory, "cmdline"));
            int parentId = TryReadLinuxParentPid(Path.Combine(pidDirectory, "status"));
            return new ProcessEntry(pid, parentId, name, commandLine);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int TryReadLinuxParentPid(string statusPath)
    {
        if (!File.Exists(statusPath))
        {
            return 0;
        }

        string? line = File.ReadLines(statusPath)
            .FirstOrDefault(static entry => entry.StartsWith("PPid:", StringComparison.Ordinal));
        if (line is null)
        {
            return 0;
        }

        string raw = line["PPid:".Length..].Trim();
        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int ppid) ? ppid : 0;
    }

    private static string? TryReadLinuxCmdline(string cmdlinePath)
    {
        if (!File.Exists(cmdlinePath))
        {
            return null;
        }

        string raw = File.ReadAllText(cmdlinePath);
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        string[] parts = raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : string.Join(' ', parts);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not inspect running Claude Code sessions before switch: {Error}")]
    private static partial void LogProbeFailure(ILogger logger, string error);
}
