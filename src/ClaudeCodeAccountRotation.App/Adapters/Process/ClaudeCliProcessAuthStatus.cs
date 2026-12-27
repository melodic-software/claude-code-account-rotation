using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed partial class ClaudeCliProcessAuthStatus : IClaudeCliAuthStatus, IClaudeCliLogout
{
    private static readonly string[] _statusArguments = ["auth", "status", "--json"];
    private static readonly string[] _logoutArguments = ["auth", "logout"];

    private const int LoggedOutputLimit = 400;

    private const string TruncationMarker = " (truncated)";

    private static readonly TimeSpan _pipeDrainAfterKill = TimeSpan.FromSeconds(2);

    private readonly ClaudeExecutable _executable;
    private readonly Result<string?, string> _liveConfigDirectory;
    private readonly TimeSpan _timeout;
    private readonly ILogger<ClaudeCliProcessAuthStatus> _logger;

    public ClaudeCliProcessAuthStatus(ClaudeExecutable executable, Result<string?, string> liveConfigDirectory, TimeSpan timeout, ILogger<ClaudeCliProcessAuthStatus> logger)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(logger);
        _executable = executable;
        _liveConfigDirectory = liveConfigDirectory;
        _timeout = timeout;
        _logger = logger;
    }

    public async Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken)
    {
        Result<string?, string> folder = configDirectory is null ? _liveConfigDirectory : Result<string?, string>.Success(configDirectory);
        if (folder.IsFailure)
        {
            LogNoLiveFolder("claude " + string.Join(' ', _statusArguments), folder.Error);
            return Result<ClaudeAuthStatus, string>.Failure(folder.Error);
        }

        Result<string, string> run = await RunAsync(_statusArguments, folder.Value, IsLoggedOutAnswer, cancellationToken);
        if (run.IsFailure)
        {
            return Result<ClaudeAuthStatus, string>.Failure(run.Error);
        }

        Result<ClaudeAuthStatus, string> parsed = Parse(run.Value);
        if (parsed.IsFailure)
        {
            LogNoJson("claude " + string.Join(' ', _statusArguments), BoundForLog(run.Value));
        }

        return parsed;
    }

    public async Task<Result<Unit, string>> LogoutAsync(string configDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        Result<string, string> run = await RunAsync(_logoutArguments, configDirectory, static (_, _) => false, cancellationToken);
        return run.IsFailure ? Result<Unit, string>.Failure(run.Error) : Result<Unit, string>.Success(Unit.Value);
    }

    private static bool IsLoggedOutAnswer(int exitCode, string output)
    {
        // `claude auth status` exits with 1 when nobody is logged in:
        // https://code.claude.com/docs/en/cli-reference
        if (exitCode != 1)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(output.Trim());
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("loggedIn", out JsonElement loggedIn)
                && loggedIn.ValueKind == JsonValueKind.False;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<Result<string, string>> RunAsync(string[] arguments, string? configDirectory, Func<int, string, bool> isAnswer, CancellationToken cancellationToken)
    {
        string command = "claude " + string.Join(' ', arguments);
        ProcessStartInfo startInfo = _executable.StartInfo(arguments, configDirectory);

        using System.Diagnostics.Process process = new() { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            return Result<string, string>.Failure("could not start " + _executable.FileName + ": " + exception.Message);
        }

        Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(_timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            ChildProcess.TryKill(process);
            LogTimedOut(command, BoundForLog(await PrintedAfterKillAsync(standardOutput, standardError)));
            return Result<string, string>.Failure(command + " timed out after " + _timeout.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " s and was killed");
        }
        catch (OperationCanceledException)
        {
            ChildProcess.TryKill(process);
            await PrintedAfterKillAsync(standardOutput, standardError);
            throw;
        }

        string output = await standardOutput;
        string error = await standardError;
        if (process.ExitCode == 0 || isAnswer(process.ExitCode, output))
        {
            return Result<string, string>.Success(output);
        }

        string exitCode = process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        LogNonZeroExit(command, exitCode, BoundForLog(error + output));
        return Result<string, string>.Failure(command + " exited with code " + exitCode + "; see the log for what it printed");
    }

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Drains child-process stdout/stderr read tasks started by the caller after killing the process; this host has no SynchronizationContext.")]
    private static async Task<string> PrintedAfterKillAsync(Task<string> standardOutput, Task<string> standardError)
    {
        using CancellationTokenSource bound = new(_pipeDrainAfterKill);
        string[] printed = await Task.WhenAll(
            DrainPipeAsync(standardError, bound.Token),
            DrainPipeAsync(standardOutput, bound.Token));
        return printed[0] + printed[1];
    }

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Awaits a child-process pipe read task started by the caller after confirming completion; this host has no SynchronizationContext.")]
    private static async Task<string> DrainPipeAsync(Task<string> read, CancellationToken bound)
    {
        try
        {
            return await read.WaitAsync(bound);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or InvalidOperationException)
        {
            _ = exception;
        }

        if (read.IsCompletedSuccessfully)
        {
            return await read;
        }

        ChildProcess.ObserveLaterFault(read);
        return string.Empty;
    }

    private static string BoundForLog(string text)
    {
        string trimmed = text.Trim();
        if (trimmed.Length <= LoggedOutputLimit)
        {
            return trimmed;
        }

        return trimmed[..LoggedOutputLimit] + TruncationMarker;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Command} exited with code {ExitCode} and printed: {Output}")]
    private partial void LogNonZeroExit(string command, string exitCode, string output);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Command} timed out and was killed; it had printed: {Output}")]
    private partial void LogTimedOut(string command, string output);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Command} did not run for the live folder: {Reason}")]
    private partial void LogNoLiveFolder(string command, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Command} printed no JSON object: {Output}")]
    private partial void LogNoJson(string command, string output);

    private static Result<ClaudeAuthStatus, string> Parse(string output)
    {
        const string noObject = "claude auth status printed no JSON object";
        try
        {
            using var document = JsonDocument.Parse(output.Trim());
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Result<ClaudeAuthStatus, string>.Failure(noObject);
            }

            return Result<ClaudeAuthStatus, string>.Success(new ClaudeAuthStatus(
                LoggedIn: root.TryGetProperty("loggedIn", out JsonElement loggedIn) && loggedIn.ValueKind == JsonValueKind.True,
                Email: Text(root, "email"),
                AuthMethod: Text(root, "authMethod"),
                OrganizationName: Text(root, "orgName"),
                SubscriptionType: Text(root, "subscriptionType"),
                ProjectsDirectory: Text(root, "projectsDirectory")));
        }
        catch (JsonException)
        {
            return Result<ClaudeAuthStatus, string>.Failure(noObject);
        }
    }

    private static string? Text(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
