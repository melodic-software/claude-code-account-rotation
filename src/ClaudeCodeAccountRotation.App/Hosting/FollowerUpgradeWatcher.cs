using System.ComponentModel;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Peers;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal sealed partial class FollowerUpgradeWatcher(
    string? leaderVersion,
    string? executablePath,
    string ownVersion,
    Func<string, CancellationToken, Task<Result<string, string>>> installedVersion,
    Func<CancellationToken, Task<bool>> tryExit,
    TimeSpan interval,
    ILogger<FollowerUpgradeWatcher> logger) : BackgroundService
{
    private BinaryStamp? _baseline;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(leaderVersion) || string.IsNullOrWhiteSpace(executablePath))
        {
            return;
        }

        using PeriodicTimer timer = new(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (await CheckOnceAsync(stoppingToken))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException exception) when (stoppingToken.IsCancellationRequested)
        {
            _ = exception;
        }
    }

    internal async Task<bool> CheckOnceAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(leaderVersion) || string.IsNullOrWhiteSpace(executablePath))
        {
            return false;
        }

        if (Stamp(executablePath) is not BinaryStamp current || current == _baseline)
        {
            return false;
        }

        Result<string, string> installed = await installedVersion(executablePath, cancellationToken);
        if (installed.IsFailure)
        {
            LogProbeFailed(installed.Error);
            return false;
        }

        if (string.Equals(installed.Value, ownVersion, StringComparison.Ordinal))
        {
            _baseline = current;
            return false;
        }

        if (!string.Equals(installed.Value, leaderVersion, StringComparison.Ordinal))
        {
            LogWaitingForLeader(installed.Value, leaderVersion, ownVersion);
            _baseline = current;
            return false;
        }

        if (!await tryExit(cancellationToken))
        {
            LogDeferred(installed.Value);
            return false;
        }

        LogExiting(ownVersion, installed.Value);
        return true;
    }

    internal static async Task<bool> TryExitAsync(
        CredentialMutationGate gate,
        ImportJournal journal,
        IHostApplicationLifetime lifetime,
        CancellationToken cancellationToken)
    {
        IDisposable? permit = null;
        try
        {
            permit = await gate.TryAcquireAsync(TimeSpan.Zero, cancellationToken);
            if (permit is null)
            {
                return false;
            }

            if (await journal.ReadOpenAsync(cancellationToken) is not null)
            {
                return false;
            }

            Environment.ExitCode = FollowerUpgrade.ExitCode;
            IDisposable held = permit;
            permit = null;
            _ = lifetime.ApplicationStopped.Register(static state => ((IDisposable)state!).Dispose(), held);
            lifetime.StopApplication();
            return true;
        }
        finally
        {
            permit?.Dispose();
        }
    }

    internal static async Task<Result<string, string>> ReadInstalledVersionAsync(string path, CancellationToken cancellationToken)
    {
        using System.Diagnostics.Process process = new();
        process.StartInfo = new System.Diagnostics.ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        process.StartInfo.ArgumentList.Add("--version");
        try
        {
            if (!process.Start())
            {
                return Result<string, string>.Failure("the installed build did not start");
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return Result<string, string>.Failure("the installed build did not start: " + exception.Message);
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(bounded.Token);
            Task<string> stderr = process.StandardError.ReadToEndAsync(bounded.Token);
            await process.WaitForExitAsync(bounded.Token);
            string output = await stdout;
            _ = await stderr;
            string version = output.Split('\n')[0].Trim();
            return process.ExitCode == 0 && version.Length > 0
                ? Result<string, string>.Success(version)
                : Result<string, string>.Failure("the installed build did not print a version");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ChildProcess.TryKill(process);
            return Result<string, string>.Failure("the installed build did not print a version within 10 s");
        }
    }

    private static BinaryStamp? Stamp(string path)
    {
        try
        {
            FileInfo file = new(path);
            return file.Exists ? new BinaryStamp(file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private readonly record struct BinaryStamp(long Length, DateTime LastWriteUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the installed follower build could not be read: {Reason}")]
    private partial void LogProbeFailed(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Installed} is installed and the leader runs {Leader}; this follower stays on {Own} until the leader starts it again")]
    private partial void LogWaitingForLeader(string installed, string leader, string own);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Installed} is installed but a credential change is in progress; stopping for it once that finishes")]
    private partial void LogDeferred(string installed);

    [LoggerMessage(Level = LogLevel.Information, Message = "stopping {Own} so the leader starts the installed {Installed}")]
    private partial void LogExiting(string own, string installed);
}
