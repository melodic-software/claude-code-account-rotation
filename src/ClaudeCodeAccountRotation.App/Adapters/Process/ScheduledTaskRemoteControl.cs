using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal delegate Task<Result<(int ExitCode, string Output), string>> CommandRunner(IReadOnlyList<string> arguments, CancellationToken cancellationToken);

internal delegate Task<Result<IReadOnlyList<ProcessEntry>, string>> ProcessLister(CancellationToken cancellationToken);

internal delegate Task<Result<Unit, string>> ProcessKiller(ProcessEntry process, CancellationToken cancellationToken);

internal sealed record ProcessEntry(int Id, int ParentId, string Name, string? CommandLine, DateTimeOffset? Started = null);

internal sealed class NoRemoteControlTask : IRemoteControlTask
{
    public string? Name => null;

    public Task<Result<bool, string>> IsRunningAsync(CancellationToken cancellationToken) => Task.FromResult(Result<bool, string>.Success(false));

    public Task<Result<Unit, string>> RestartAsync(bool startIfStopped, CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, string>.Failure("no Remote Control task is configured"));
}

internal sealed record ScheduledTaskTools(
    CommandRunner Schtasks,
    CommandRunner PowerShell,
    ProcessLister ListProcesses,
    ProcessKiller Kill)
{
    public Func<string, string> ExpandEnvironment { get; init; } = Environment.ExpandEnvironmentVariables;
}

internal sealed record ScheduledTaskStopWait(TimeSpan Bound, TimeSpan PollInterval);

internal sealed partial class ScheduledTaskRemoteControl(
    string name,
    ScheduledTaskTools tools,
    TimeProvider timeProvider,
    ScheduledTaskStopWait stopWait,
    ILogger<ScheduledTaskRemoteControl> logger) : IRemoteControlTask
{
    public static readonly TimeSpan StopBound = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan _processTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _killWait = TimeSpan.FromSeconds(5);

    // CIM reports a start time in microseconds, and the process API in 100 ns ticks:
    // https://learn.microsoft.com/en-us/windows/win32/wmisdk/cim-datetime
    private static readonly TimeSpan _startTolerance = TimeSpan.FromSeconds(1);

    public string? Name => name;

    public async Task<Result<bool, string>> IsRunningAsync(CancellationToken cancellationToken)
    {
        Result<bool, string> status = await StatusAsync(cancellationToken);
        if (status.IsFailure || status.Value)
        {
            return status;
        }

        Result<(int ExitCode, string Output), string> definition = await tools.Schtasks(["/Query", "/TN", name, "/XML"], cancellationToken);
        if (definition.IsFailure)
        {
            return Result<bool, string>.Failure("the task is not running, but its action could not be read: " + definition.Error);
        }

        (string Command, string Arguments)? action = definition.Value.ExitCode == 0 ? Action(definition.Value.Output) : null;
        if (action is null)
        {
            return status;
        }

        Result<IReadOnlyList<ProcessEntry>, string> table = await tools.ListProcesses(cancellationToken);
        if (table.IsFailure)
        {
            return Result<bool, string>.Failure("the task is not running, but its processes could not be listed: " + table.Error);
        }

        return Result<bool, string>.Success(Orphans(table.Value, action.Value.Arguments, tools.ExpandEnvironment).Count > 0);
    }

    private async Task<Result<bool, string>> StatusAsync(CancellationToken cancellationToken)
    {
        Result<(int ExitCode, string Output), string> query = await tools.PowerShell(
            ["-NoProfile", "-NonInteractive", "-Command", StateScript(name)],
            cancellationToken);
        if (query.IsFailure)
        {
            return Result<bool, string>.Failure(query.Error);
        }

        if (query.Value.ExitCode != 0)
        {
            return Result<bool, string>.Failure("Get-ScheduledTask exited with code " + query.Value.ExitCode + ": " + query.Value.Output.Trim());
        }

        string state = query.Value.Output.Trim();
        if (state.Length == 0)
        {
            return Result<bool, string>.Success(false);
        }

        if (state.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > 1)
        {
            return Result<bool, string>.Failure("Get-ScheduledTask matched more than one task: " + state.ReplaceLineEndings(", "));
        }

        return int.TryParse(state, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int number)
            ? Result<bool, string>.Success(number == RunningState)
            : Result<bool, string>.Failure("Get-ScheduledTask printed an unexpected state: " + state);
    }

    // TASK_STATE_RUNNING:
    // https://learn.microsoft.com/en-us/windows/win32/taskschd/registeredtask-state
    internal const int RunningState = 4;

    internal static string StateScript(string taskName) =>
        "$task = Get-ScheduledTask -TaskPath '\\' -TaskName '" + taskName.Replace("'", "''", StringComparison.Ordinal)
        + "' -ErrorAction SilentlyContinue; foreach ($t in @($task)) { [int]$t.State }";

    public async Task<Result<Unit, string>> RestartAsync(bool startIfStopped, CancellationToken cancellationToken)
    {
        Result<Unit, string> restart = await RestartCoreAsync(startIfStopped, cancellationToken);
        if (restart.IsSuccess)
        {
            LogRestarted(name);
        }
        else
        {
            LogRestartFailed(name, restart.Error);
        }

        return restart;
    }

    private async Task<Result<Unit, string>> RestartCoreAsync(bool startIfStopped, CancellationToken cancellationToken)
    {
        Result<(int ExitCode, string Output), string> definition = await tools.Schtasks(["/Query", "/TN", name, "/XML"], cancellationToken);
        if (definition.IsFailure)
        {
            return Result<Unit, string>.Failure(definition.Error);
        }

        (string Command, string Arguments)? action = definition.Value.ExitCode == 0 ? Action(definition.Value.Output) : null;
        if (action is null)
        {
            return Result<Unit, string>.Failure("the task's action could not be read: " + definition.Value.Output.Trim());
        }

        Result<IReadOnlyList<ProcessEntry>, string> table = await tools.ListProcesses(cancellationToken);
        if (table.IsFailure)
        {
            return Result<Unit, string>.Failure("the task's processes could not be listed: " + table.Error);
        }

        IReadOnlyList<ProcessEntry> roots = Roots(table.Value, action.Value.Command, action.Value.Arguments, tools.ExpandEnvironment);
        IReadOnlyList<ProcessEntry> orphans = Orphans(table.Value, action.Value.Arguments, tools.ExpandEnvironment);
        foreach (ProcessEntry orphan in orphans)
        {
            LogOrphan(name, orphan.Name, orphan.Id, orphan.ParentId);
        }

        IReadOnlyList<ProcessEntry> tree = Walk(table.Value, [.. roots, .. orphans]);
        return roots.Count == 0
            ? await StartStoppedAsync(tree, startIfStopped, cancellationToken)
            : await EndAndRunAsync(tree, cancellationToken);
    }

    private async Task<Result<Unit, string>> StartStoppedAsync(IReadOnlyList<ProcessEntry> tree, bool startIfStopped, CancellationToken cancellationToken)
    {
        Result<bool, string> status = await StatusAsync(cancellationToken);
        if (status.IsFailure)
        {
            return Result<Unit, string>.Failure("the task's state could not be read: " + status.Error);
        }

        if (status.Value)
        {
            return Result<Unit, string>.Failure("the task is running but its processes could not be identified");
        }

        if (!startIfStopped)
        {
            return Result<Unit, string>.Failure("the task is not running and its state before the switch could not be read, so it was not started");
        }

        Result<Unit, string> cleared = await EndAllAsync(tree, "the task had stopped but could not end ", cancellationToken);
        return cleared.IsFailure ? cleared : await StepAsync("/Run", cancellationToken);
    }

    private async Task<Result<Unit, string>> EndAndRunAsync(IReadOnlyList<ProcessEntry> tree, CancellationToken cancellationToken)
    {
        Result<Unit, string> ended = await StepAsync("/End", cancellationToken);
        if (ended.IsFailure)
        {
            return ended;
        }

        Result<Unit, string> endedAll = await EndAllAsync(tree, "the task was ended but could not end ", cancellationToken);
        if (endedAll.IsFailure)
        {
            return endedAll;
        }

        // The task is registered with IgnoreNew, which drops a run while the old instance is still stopping:
        // https://learn.microsoft.com/en-us/windows/win32/taskschd/tasksettings-multipleinstances
        long started = timeProvider.GetTimestamp();
        while (true)
        {
            Result<bool, string> status = await StatusAsync(cancellationToken);
            if (status.IsSuccess && !status.Value)
            {
                return await StepAsync("/Run", cancellationToken);
            }

            if (timeProvider.GetElapsedTime(started) >= stopWait.Bound)
            {
                return Result<Unit, string>.Failure(status.IsFailure
                    ? "the task's state could not be read within " + stopWait.Bound.TotalSeconds + " s of ending it: " + status.Error
                    : "the task was still running " + stopWait.Bound.TotalSeconds + " s after it was ended");
            }

            await Task.Delay(stopWait.PollInterval, timeProvider, cancellationToken);
        }
    }

    private async Task<Result<Unit, string>> EndAllAsync(IReadOnlyList<ProcessEntry> tree, string failure, CancellationToken cancellationToken)
    {
        List<string> survivors = [];
        foreach (ProcessEntry process in tree.Reverse())
        {
            Result<Unit, string> killed = await tools.Kill(process, cancellationToken);
            if (killed.IsFailure)
            {
                survivors.Add(process.Name + " (process " + process.Id + "): " + killed.Error);
            }
        }

        return survivors.Count > 0
            ? Result<Unit, string>.Failure(failure + string.Join("; ", survivors))
            : Result<Unit, string>.Success(Unit.Value);
    }

    internal static (string Command, string Arguments)? Action(string xml)
    {
        Match command = CommandElement().Match(xml);
        if (!command.Success)
        {
            return null;
        }

        Match arguments = ArgumentsElement().Match(xml);
        return (WebUtility.HtmlDecode(command.Groups[1].Value.Trim()), arguments.Success ? WebUtility.HtmlDecode(arguments.Groups[1].Value.Trim()) : string.Empty);
    }

    internal static IReadOnlyList<ProcessEntry> TaskTree(IReadOnlyList<ProcessEntry> table, string command, string arguments, Func<string, string> expand) =>
        Walk(table, [.. Roots(table, command, arguments, expand), .. Orphans(table, arguments, expand)]);

    private static IReadOnlyList<ProcessEntry> Roots(IReadOnlyList<ProcessEntry> table, string command, string arguments, Func<string, string> expand)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return [];
        }

        string image = ImageName(expand(command));
        string expanded = expand(arguments);
        return [.. table.Where(process =>
            string.Equals(ImageName(process.Name), image, StringComparison.OrdinalIgnoreCase)
            && process.CommandLine is string line
            && (line.Contains(arguments, StringComparison.OrdinalIgnoreCase) || line.Contains(expanded, StringComparison.OrdinalIgnoreCase)))];
    }

    private static IReadOnlyList<ProcessEntry> Orphans(IReadOnlyList<ProcessEntry> table, string arguments, Func<string, string> expand)
    {
        Match server = ServerArguments().Match(expand(arguments));
        if (!server.Success)
        {
            return [];
        }

        string expected = Spaced(server.Groups[1].Value);
        var byId = table.GroupBy(static process => process.Id).ToDictionary(static group => group.Key, static group => group.First());
        return [.. table.Where(process =>
            string.Equals(ImageName(process.Name), "claude", StringComparison.OrdinalIgnoreCase)
            && process.CommandLine is string line
            && LeadingImage().Match(line) is { Success: true } image
            && string.Equals(Spaced(line[image.Length..]), expected, StringComparison.OrdinalIgnoreCase)
            && (!byId.TryGetValue(process.ParentId, out ProcessEntry? parent)
                || parent.Started > process.Started))];
    }

    private static List<ProcessEntry> Walk(IReadOnlyList<ProcessEntry> table, IReadOnlyList<ProcessEntry> roots)
    {
        HashSet<int> seen = [];
        List<ProcessEntry> tree = [.. roots.Where(process => seen.Add(process.Id))];
        for (int index = 0; index < tree.Count; index++)
        {
            int parent = tree[index].Id;
            foreach (ProcessEntry child in table.Where(process => process.ParentId == parent && seen.Add(process.Id)))
            {
                tree.Add(child);
            }
        }

        return tree;
    }

    private static string Spaced(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string ImageName(string path)
    {
        string file = Path.GetFileName(path.Trim().Trim('"').Replace('\\', '/'));
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : file;
    }

    private async Task<Result<Unit, string>> StepAsync(string verb, CancellationToken cancellationToken)
    {
        Result<(int ExitCode, string Output), string> step = await tools.Schtasks([verb, "/TN", name], cancellationToken);
        if (step.IsFailure)
        {
            return Result<Unit, string>.Failure(step.Error);
        }

        return step.Value.ExitCode == 0
            ? Result<Unit, string>.Success(Unit.Value)
            : Result<Unit, string>.Failure("schtasks " + verb + " exited with code " + step.Value.ExitCode + ": " + step.Value.Output.Trim());
    }

    public static CommandRunner WindowsRunner(string executable) => async (arguments, cancellationToken) =>
    {
        ProcessStartInfo startInfo = new(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using System.Diagnostics.Process process = new() { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            return Result<(int, string), string>.Failure(Path.GetFileName(executable) + " could not be started: " + exception.Message);
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_processTimeout);
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(budget.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(budget.Token);
            await process.WaitForExitAsync(budget.Token);
            return Result<(int, string), string>.Success((process.ExitCode, await output + await error));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ChildProcess.TryKill(process);
            return Result<(int, string), string>.Failure(Path.GetFileName(executable) + " did not finish within " + _processTimeout.TotalSeconds + " s");
        }
    };

    public static ProcessLister WindowsProcessLister(CommandRunner powershell) =>
        async cancellationToken =>
        {
            Result<(int ExitCode, string Output), string> listed = await powershell(
                [
                    "-NoProfile", "-NonInteractive", "-Command",
                    "[Console]::OutputEncoding = [Text.Encoding]::UTF8; "
                    + "ConvertTo-Json -Compress -InputObject @(Get-CimInstance Win32_Process | Select-Object ProcessId,ParentProcessId,Name,CommandLine,"
                    + "@{ Name = 'Started'; Expression = { if ($_.CreationDate) { $_.CreationDate.ToFileTime() } } })",
                ],
                cancellationToken);
            if (listed.IsFailure)
            {
                return Result<IReadOnlyList<ProcessEntry>, string>.Failure(listed.Error);
            }

            if (listed.Value.ExitCode != 0)
            {
                return Result<IReadOnlyList<ProcessEntry>, string>.Failure("powershell.exe exited with code " + listed.Value.ExitCode);
            }

            return ParseProcessTable(listed.Value.Output);
        };

    public static CommandRunner WindowsPowerShell(string systemDirectory) =>
        WindowsRunner(Path.Combine(systemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));

    internal static Result<IReadOnlyList<ProcessEntry>, string> ParseProcessTable(string json)
    {
        try
        {
            List<CimProcess?>? rows = JsonSerializer.Deserialize<List<CimProcess?>>(json);
            if (rows is null)
            {
                return Result<IReadOnlyList<ProcessEntry>, string>.Failure("the process table was empty");
            }

            return Result<IReadOnlyList<ProcessEntry>, string>.Success([.. rows
                .Where(static row => row?.Name is not null)
                .Select(static row => new ProcessEntry(
                    row!.ProcessId,
                    row.ParentProcessId,
                    row.Name!,
                    row.CommandLine,
                    row.Started is long started ? DateTimeOffset.FromFileTime(started).ToUniversalTime() : null))]);
        }
        catch (JsonException exception)
        {
            return Result<IReadOnlyList<ProcessEntry>, string>.Failure("the process table could not be read: " + exception.Message);
        }
    }

    public static async Task<Result<Unit, string>> KillRecordedAsync(ProcessEntry recorded, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        System.Diagnostics.Process process;
        try
        {
            process = System.Diagnostics.Process.GetProcessById(recorded.Id);
        }
        catch (ArgumentException)
        {
            return Result<Unit, string>.Success(Unit.Value);
        }

        using (process)
        {
            try
            {
                if (!string.Equals(process.ProcessName, Path.GetFileNameWithoutExtension(recorded.Name), StringComparison.OrdinalIgnoreCase))
                {
                    return Result<Unit, string>.Success(Unit.Value);
                }

                if (!IsRecorded(recorded, process.ProcessName, recorded.Started is null ? null : new DateTimeOffset(process.StartTime)))
                {
                    return Result<Unit, string>.Failure("its id is held by a process started at another time, which was left running");
                }

                process.Kill();
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget.CancelAfter(_killWait);
                await process.WaitForExitAsync(budget.Token);
                return Result<Unit, string>.Success(Unit.Value);
            }
            catch (InvalidOperationException)
            {
                return Result<Unit, string>.Success(Unit.Value);
            }
            catch (System.ComponentModel.Win32Exception exception)
            {
                return Result<Unit, string>.Failure(exception.Message);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Result<Unit, string>.Failure("did not exit within " + _killWait.TotalSeconds + " s");
            }
        }
    }

    internal static bool IsRecorded(ProcessEntry recorded, string liveName, DateTimeOffset? liveStarted) =>
        string.Equals(liveName, Path.GetFileNameWithoutExtension(recorded.Name), StringComparison.OrdinalIgnoreCase)
        && (recorded.Started is not DateTimeOffset started
            || (liveStarted is DateTimeOffset live && (live - started).Duration() <= _startTolerance));

    private sealed record CimProcess(int ProcessId, int ParentProcessId, string? Name, string? CommandLine, long? Started);

    [LoggerMessage(Level = LogLevel.Information, Message = "Remote Control task {Task} restarted")]
    private partial void LogRestarted(string task);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Remote Control task {Task} was not restarted: {Reason}")]
    private partial void LogRestartFailed(string task, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Remote Control task {Task} left its server {Image} (process {Process}) running after its parent {Parent} exited")]
    private partial void LogOrphan(string task, string image, int process, int parent);

    [GeneratedRegex("<Command>(.*?)</Command>", RegexOptions.Singleline)]
    private static partial Regex CommandElement();

    [GeneratedRegex("<Arguments>(.*?)</Arguments>", RegexOptions.Singleline)]
    private static partial Regex ArgumentsElement();

    [GeneratedRegex("""(?:^|[\s"'\\/])claude(?:\.exe)?"?\s+(remote-control(?:\s[^"']*)?)""", RegexOptions.IgnoreCase)]
    private static partial Regex ServerArguments();

    [GeneratedRegex("""^\s*(?:"[^"]*"|.*?claude(?:\.exe)?(?=\s|$))""", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingImage();
}
