using System.Diagnostics;
using System.Globalization;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

/// <summary>
/// The follower as the leader's child: <c>wsl.exe -d &lt;distribution&gt; -u
/// &lt;user&gt; --exec &lt;wrapper&gt; --follower &lt;executablePath&gt; --port &lt;port&gt; [--config &lt;path&gt;]</c>.
/// The wrapper is <c>claude-code-account-rotation-follower-log</c> beside the
/// configured binary. <c>--exec</c> is that wrapper; <c>--follower</c> is the
/// binary <see cref="PeerLaunch.ExecutablePath"/> names, so a renamed build is
/// the process that actually starts. The wrapper keeps the follower's stdout.
/// <para>
/// Design decision 3 makes the follower leader-spawned, so nothing is
/// installed in the distro that a running leader does not start. This class is
/// deliberately thin: it starts the child, reports whether it is alive, and
/// reports whether its distribution is running.
/// Whether the side is <i>usable</i> is a different question, answered by
/// <see cref="IPeerRotationInstance.ReadDashboardAsync"/>, because a
/// <c>wsl.exe</c> that exited says nothing about a follower the operator
/// started themselves.
/// </para>
/// </summary>
internal sealed partial class WslDistributionPeerHost : IPeerProcessHost, IDisposable
{
    private readonly PeerLaunch _launch;
    private readonly Func<ProcessStartInfo> _startInfo;
    private readonly ILogger<WslDistributionPeerHost> _logger;
    private readonly Lock _mutex = new();
    private System.Diagnostics.Process? _child;
    private bool _disposed;

    public WslDistributionPeerHost(SideName side, PeerLaunch launch, string leaderVersion, ILogger<WslDistributionPeerHost> logger)
        : this(side, launch, () => StartInfo(launch, leaderVersion, Environment.GetEnvironmentVariable("WSLENV")), logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaderVersion);
    }

    /// <summary>Starts what <paramref name="startInfo"/> describes in place of <c>wsl.exe</c>, so a test can run a real child.</summary>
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

    /// <summary>
    /// Asks <c>wsl.exe --list --running --quiet</c>, which only enumerates
    /// distributions and so never boots one: a distribution kept off for
    /// maintenance stays off. A <c>wsl.exe</c> that cannot be started, fails,
    /// or does not answer within <see cref="_runningListBound"/> says false.
    /// </summary>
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

    /// <summary><c>wsl.exe</c> by full path, never resolved through the working directory or PATH.</summary>
    internal static string WslExecutable { get; } = Path.Combine(Environment.SystemDirectory, "wsl.exe");

    /// <summary>
    /// The list command, separated so a test can assert it without spawning
    /// anything. <c>wsl.exe</c> writes UTF-16 unless <c>WSL_UTF8=1</c>.
    /// </summary>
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
        start.Environment["WSL_UTF8"] = "1";
        return start;
    }

    /// <summary>
    /// Whether <paramref name="distribution"/> is one of the names <paramref name="output"/>
    /// lists, one per line. NULs are dropped first, so a <c>wsl.exe</c> too old to
    /// honor <c>WSL_UTF8</c> still matches.
    /// </summary>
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

    /// <summary>
    /// Starts the child under <see cref="_mutex"/>, so two starts cannot both
    /// spawn one. Nothing here touches the child once it is started: its exit
    /// handler runs under the child's own lock and takes <see cref="_mutex"/>.
    /// </summary>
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
        LogStarted(Side.Value, _launch.Distribution);
        return Result<Unit, string>.Success(Unit.Value);
    }

    /// <summary>
    /// Whether <paramref name="child"/> is still running. Never called under
    /// <see cref="_mutex"/>: <see cref="System.Diagnostics.Process.HasExited"/>
    /// can raise <see cref="System.Diagnostics.Process.Exited"/> under the
    /// child's own lock, and that handler takes <see cref="_mutex"/>. A child
    /// disposed meanwhile is not running.
    /// </summary>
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

    /// <summary>
    /// The <c>wsl.exe</c> start, separated so a test can assert it without
    /// spawning anything. The leader's version crosses into the distribution in
    /// <see cref="FollowerUpgrade.LeaderVersionVariable"/>, which
    /// <c>WSLENV</c> must list for <c>wsl.exe</c> to pass it. Any list the
    /// leader inherited is kept. A follower that predates the variable ignores it.
    /// </summary>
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

        const string shared = FollowerUpgrade.LeaderVersionVariable + "/u";
        start.Environment[FollowerUpgrade.LeaderVersionVariable] = leaderVersion;
        start.Environment["WSLENV"] = string.IsNullOrEmpty(inheritedWslEnv) ? shared : inheritedWslEnv + ":" + shared;
        return start;
    }

    /// <summary>
    /// The command line, separated so a test can assert it without spawning anything.
    /// <para>
    /// <c>--exec</c> is the wrapper beside <see cref="PeerLaunch.ExecutablePath"/>.
    /// <c>--follower</c> is that path, so the wrapper runs the configured binary
    /// rather than a hard-coded sibling name. The configured path is a Linux path
    /// spelled on Windows, so the sibling wrapper is built by splitting on
    /// <c>/</c> and rejoining with <c>/</c>.
    /// <see cref="Path.GetDirectoryName(string)"/> would emit backslashes.
    /// </para>
    /// </summary>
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

    /// <summary>The follower-log wrapper in the same directory as <paramref name="executablePath"/>.</summary>
    private static string WrapperPath(string executablePath)
    {
        string[] segments = executablePath.Split('/');
        segments[^1] = "claude-code-account-rotation-follower-log";
        return string.Join('/', segments);
    }

    /// <summary>
    /// The leader going away takes the side with it, which is what design 11's
    /// "the follower is its child, so down too" says. A <c>wsl.exe</c> child is
    /// not in a job object, so this is a request rather than a guarantee: the
    /// in-distro process can outlive a killed leader, and the crash table is
    /// written for exactly that.
    /// </summary>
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

    /// <summary>
    /// Reports the exit of the child this host still tracks. An exit after
    /// <see cref="Dispose"/>, or of a child a later start has replaced, is not reported.
    /// </summary>
    private void OnChildExited(object? sender, EventArgs e)
    {
        int exitCode;
        lock (_mutex)
        {
            if (_disposed || sender is not System.Diagnostics.Process exited || !ReferenceEquals(exited, _child))
            {
                return;
            }

            try
            {
                exitCode = exited.ExitCode;
            }
            catch (InvalidOperationException)
            {
                return;
            }
        }

        LogExited(Side.Value, exitCode);
        Exited?.Invoke(this, new PeerExitedEventArgs(exitCode));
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
