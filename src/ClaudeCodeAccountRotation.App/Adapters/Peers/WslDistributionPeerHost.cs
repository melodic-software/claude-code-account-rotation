using System.Diagnostics;
using System.Globalization;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

internal sealed partial class WslDistributionPeerHost : IPeerProcessHost, IDisposable
{
    private readonly PeerLaunch _launch;
    private readonly Func<ProcessStartInfo> _startInfo;
    private readonly ILogger<WslDistributionPeerHost> _logger;
    private readonly Lock _mutex = new();
    private System.Diagnostics.Process? _child;
    private int _generation;
    private bool _disposed;

    public WslDistributionPeerHost(SideName side, PeerLaunch launch, string leaderVersion, ILogger<WslDistributionPeerHost> logger)
        : this(side, launch, () => StartInfo(launch, leaderVersion, Environment.GetEnvironmentVariable("WSLENV")), logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaderVersion);
    }

    internal WslDistributionPeerHost(SideName side, PeerLaunch launch, Func<ProcessStartInfo> startInfo, ILogger<WslDistributionPeerHost> logger)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(logger);
        Side = side;
        _launch = launch;
        _startInfo = startInfo;
        _logger = logger;
    }

    public SideName Side { get; }

    public event EventHandler<PeerExitedEventArgs>? Exited;

    public bool IsRunning
    {
        get
        {
            System.Diagnostics.Process? child;
            lock (_mutex)
            {
                child = _child;
            }

            return IsAlive(child);
        }
    }

    public int Generation
    {
        get
        {
            lock (_mutex)
            {
                return _generation;
            }
        }
    }

    public Task<Result<Unit, string>> StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            System.Diagnostics.Process? seen;
            lock (_mutex)
            {
                seen = _child;
            }

            if (IsAlive(seen))
            {
                return Task.FromResult(Result<Unit, string>.Success(Unit.Value));
            }

            System.Diagnostics.Process? stale;
            Result<Unit, string> result;
            lock (_mutex)
            {
                if (_disposed)
                {
                    return Task.FromResult(Result<Unit, string>.Failure("the leader is stopping"));
                }

                if (!ReferenceEquals(_child, seen))
                {
                    continue;
                }

                stale = _child;
                _child = null;
                result = StartChild();
            }

            stale?.Dispose();
            return Task.FromResult(result);
        }
    }

    public async Task<bool> IsDistributionRunningAsync(CancellationToken cancellationToken)
    {
        using System.Diagnostics.Process list = new() { StartInfo = RunningListStartInfo() };
        try
        {
            if (!list.Start())
            {
                return false;
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            LogRunningListFailed(Side.Value, exception.Message);
            return false;
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(_runningListBound);
        Task<string> output = list.StandardOutput.ReadToEndAsync(bounded.Token);
        Task<string> error = list.StandardError.ReadToEndAsync(bounded.Token);
        try
        {
            await list.WaitForExitAsync(bounded.Token);
            string listed = await output;
            _ = await error;
            return list.ExitCode == 0 && IsListed(listed, _launch.Distribution);
        }
        catch (OperationCanceledException)
        {
            TryKill(list);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            LogRunningListTimedOut(Side.Value, _runningListBound.TotalSeconds);
            return false;
        }
    }

    private static readonly TimeSpan _runningListBound = TimeSpan.FromSeconds(10);

    internal static string WslExecutable { get; } = Path.Combine(Environment.SystemDirectory, "wsl.exe");

    public static ProcessStartInfo RunningListStartInfo()
    {
        ProcessStartInfo start = new(WslExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        start.ArgumentList.Add("--list");
        start.ArgumentList.Add("--running");
        start.ArgumentList.Add("--quiet");
        // Makes wsl.exe write UTF-8:
        // https://github.com/microsoft/WSL/releases/tag/0.64.0
        start.Environment["WSL_UTF8"] = "1";
        return start;
    }

    public static bool IsListed(string output, string distribution)
    {
        ArgumentNullException.ThrowIfNull(output);
        return output.Replace("\0", string.Empty, StringComparison.Ordinal)
            .Split('\n')
            .Any(line => string.Equals(line.Trim('\r', ' ', '\t', '\uFEFF'), distribution, StringComparison.OrdinalIgnoreCase));
    }

    private static void TryKill(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            _ = exception;
        }
    }

    private Result<Unit, string> StartChild()
    {
        System.Diagnostics.Process child = new()
        {
            StartInfo = _startInfo(),
            EnableRaisingEvents = true,
        };
        child.Exited += OnChildExited;
        try
        {
            if (!child.Start())
            {
                child.Dispose();
                return Result<Unit, string>.Failure("the " + Side.Value + " side could not be started: wsl.exe did not start");
            }
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            child.Dispose();
            LogStartFailed(Side.Value, exception.Message);
            return Result<Unit, string>.Failure("the " + Side.Value + " side could not be started: " + exception.Message);
        }

        _child = child;
        _generation++;
        LogStarted(Side.Value, _launch.Distribution);
        return Result<Unit, string>.Success(Unit.Value);
    }

    // Never call this under _mutex: HasExited can raise Exited under the process's own lock, and that handler takes _mutex:
    // https://github.com/dotnet/runtime/blob/main/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.cs
    private static bool IsAlive(System.Diagnostics.Process? child)
    {
        try
        {
            return child is { HasExited: false };
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static ProcessStartInfo StartInfo(PeerLaunch launch, string leaderVersion, string? inheritedWslEnv)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ProcessStartInfo start = new(WslExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in Arguments(launch))
        {
            start.ArgumentList.Add(argument);
        }

        // wsl.exe passes a Windows variable into the distribution only when WSLENV lists it:
        // https://learn.microsoft.com/en-us/windows/wsl/filesystems#share-environment-variables-between-windows-and-wsl-with-wslenv
        const string shared = FollowerUpgrade.LeaderVersionVariable + "/u";
        start.Environment[FollowerUpgrade.LeaderVersionVariable] = leaderVersion;
        start.Environment["WSLENV"] = string.IsNullOrEmpty(inheritedWslEnv) ? shared : inheritedWslEnv + ":" + shared;
        return start;
    }

    public static IReadOnlyList<string> Arguments(PeerLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        List<string> arguments =
        [
            "-d", launch.Distribution,
            "-u", launch.User,
            "--exec", WrapperPath(launch.ExecutablePath),
            "--follower", launch.ExecutablePath,
            "--port", launch.Port.ToString(CultureInfo.InvariantCulture),
        ];
        if (!string.IsNullOrWhiteSpace(launch.ConfigPath))
        {
            arguments.Add("--config");
            arguments.Add(launch.ConfigPath);
        }

        return arguments;
    }

    private static string WrapperPath(string executablePath)
    {
        // A Linux path handled on Windows, where System.IO.Path would write backslashes:
        // https://learn.microsoft.com/en-us/dotnet/api/system.io.path.directoryseparatorchar
        string[] segments = executablePath.Split('/');
        segments[^1] = "claude-code-account-rotation-follower-log";
        return string.Join('/', segments);
    }

    public void Dispose()
    {
        System.Diagnostics.Process? child;
        lock (_mutex)
        {
            _disposed = true;
            child = _child;
            _child = null;
        }

        if (child is null)
        {
            return;
        }

        TryKill(child);
        child.Dispose();
    }

    private void OnChildExited(object? sender, EventArgs e)
    {
        int exitCode;
        int generation;
        lock (_mutex)
        {
            if (_disposed || sender is not System.Diagnostics.Process exited || !ReferenceEquals(exited, _child))
            {
                return;
            }

            try
            {
                exitCode = exited.ExitCode;
                generation = _generation;
            }
            catch (InvalidOperationException)
            {
                return;
            }
        }

        LogExited(Side.Value, exitCode);
        Exited?.Invoke(this, new PeerExitedEventArgs(exitCode, generation));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "the {Side} side exited with code {ExitCode}")]
    private partial void LogExited(string side, int exitCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "started the {Side} side in {Distribution}")]
    private partial void LogStarted(string side, string distribution);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the {Side} side could not be started: {Reason}")]
    private partial void LogStartFailed(string side, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "could not list running distributions for the {Side} side: {Reason}")]
    private partial void LogRunningListFailed(string side, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "listing running distributions for the {Side} side did not answer within {Seconds} s")]
    private partial void LogRunningListTimedOut(string side, double seconds);
}
