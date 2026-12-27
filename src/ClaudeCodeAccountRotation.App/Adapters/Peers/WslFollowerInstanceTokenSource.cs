using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

internal sealed class WslFollowerInstanceTokenSource(PeerConfiguration peer) : IFollowerInstanceTokenReader
{
    internal const string UnavailableReason = "the follower instance token is unavailable";

    internal const string UnreadableReason = "the follower instance token could not be read";

    private static readonly TimeSpan _bound = TimeSpan.FromSeconds(8);

    public async Task<Result<string, string>> ReadAsync(CancellationToken cancellationToken)
    {
        if (peer.FollowerIdentity is not PeerFollowerIdentity identity)
        {
            return Result<string, string>.Failure(UnavailableReason);
        }

        Result<string, string> directory = await AppDataDirectoryAsync(identity, cancellationToken);
        if (directory.IsFailure)
        {
            return directory;
        }

        Result<CommandOutput, string> file = await RunAsync(
            CatArguments(identity.Distribution, identity.User, InstanceUrlPath(directory.Value)),
            cancellationToken);
        if (file.IsFailure || file.Value.ExitCode != 0)
        {
            return Result<string, string>.Failure(UnreadableReason);
        }

        string? token = SecondLine(file.Value.Stdout);
        return string.IsNullOrWhiteSpace(token)
            ? Result<string, string>.Failure(UnreadableReason)
            : Result<string, string>.Success(token);
    }

    internal static IReadOnlyList<string> CatArguments(string distribution, string user, string linuxPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(linuxPath);
        return
        [
            "-d", distribution,
            "-u", user,
            "--exec", "cat",
            "--", linuxPath,
        ];
    }

    internal static IReadOnlyList<string> PrintEnvArguments(string distribution, string user, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(user);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return
        [
            "-d", distribution,
            "-u", user,
            "--exec", "printenv",
            "--", name,
        ];
    }

    internal static string InstanceUrlPath(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        return TrimTrailingSlash(appDataDirectory) + "/" + InstanceLock.UrlFileName;
    }

    internal static string DefaultConfigPath(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        return TrimTrailingSlash(appDataDirectory) + "/config.json";
    }

    internal static string DefaultAppDataDirectory(string? xdgDataHome, string home)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(home);
        if (!string.IsNullOrEmpty(xdgDataHome) && xdgDataHome[0] == '/')
        {
            return TrimTrailingSlash(xdgDataHome) + "/" + ConfigurationDefaults.ProductToken;
        }

        return TrimTrailingSlash(home) + "/.local/share/" + ConfigurationDefaults.ProductToken;
    }

    private static async Task<Result<string, string>> AppDataDirectoryAsync(PeerFollowerIdentity identity, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(identity.ConfigPath))
        {
            Result<string, string> configured = await ReadNamedDirectoryAsync(identity, identity.ConfigPath, cancellationToken);
            if (configured.IsFailure)
            {
                return configured;
            }

            return configured.Value.Length == 0
                ? await DefaultDirectoryAsync(identity, cancellationToken)
                : configured;
        }

        Result<string, string> fallback = await DefaultDirectoryAsync(identity, cancellationToken);
        if (fallback.IsFailure)
        {
            return fallback;
        }

        Result<string, string> fromDefaultFile = await ReadNamedDirectoryAsync(identity, DefaultConfigPath(fallback.Value), cancellationToken);
        return fromDefaultFile.IsSuccess && fromDefaultFile.Value.Length > 0
            ? fromDefaultFile
            : fallback;
    }

    private static async Task<Result<string, string>> ReadNamedDirectoryAsync(PeerFollowerIdentity identity, string configPath, CancellationToken cancellationToken)
    {
        Result<CommandOutput, string> config = await RunAsync(
            CatArguments(identity.Distribution, identity.User, configPath),
            cancellationToken);
        if (config.IsFailure || config.Value.ExitCode != 0)
        {
            return Result<string, string>.Failure(UnreadableReason);
        }

        if (!TryReadAppDataDirectory(config.Value.Stdout, out string? configured))
        {
            return Result<string, string>.Failure(UnreadableReason);
        }

        return Result<string, string>.Success(configured ?? string.Empty);
    }

    private static async Task<Result<string, string>> DefaultDirectoryAsync(PeerFollowerIdentity identity, CancellationToken cancellationToken)
    {
        Result<string, string> home = await PrintEnvAsync(identity, "HOME", required: true, cancellationToken);
        if (home.IsFailure)
        {
            return home;
        }

        Result<string, string> xdg = await PrintEnvAsync(identity, "XDG_DATA_HOME", required: false, cancellationToken);
        if (xdg.IsFailure)
        {
            return xdg;
        }

        return Result<string, string>.Success(DefaultAppDataDirectory(xdg.Value, home.Value));
    }

    private static async Task<Result<string, string>> PrintEnvAsync(PeerFollowerIdentity identity, string name, bool required, CancellationToken cancellationToken)
    {
        Result<CommandOutput, string> printed = await RunAsync(PrintEnvArguments(identity.Distribution, identity.User, name), cancellationToken);
        if (printed.IsFailure)
        {
            return Result<string, string>.Failure(UnreadableReason);
        }

        string value = FirstLine(printed.Value.Stdout);
        if (printed.Value.ExitCode != 0 || value.Length == 0)
        {
            return required
                ? Result<string, string>.Failure(UnreadableReason)
                : Result<string, string>.Success(string.Empty);
        }

        return Result<string, string>.Success(value);
    }

    internal static bool TryReadAppDataDirectory(string json, out string? directory)
    {
        ArgumentNullException.ThrowIfNull(json);
        directory = null;
        try
        {
            var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (node is not JsonObject raw)
            {
                return false;
            }

            if (raw["appDataDirectory"] is JsonValue value
                && value.TryGetValue(out string? text)
                && !string.IsNullOrWhiteSpace(text))
            {
                directory = text;
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string? SecondLine(string document)
    {
        ArgumentNullException.ThrowIfNull(document);
        string[] lines = document.Split('\n');
        if (lines.Length < 2)
        {
            return null;
        }

        string token = lines[1].Trim('\r', ' ', '\t');
        return token.Length == 0 ? null : token;
    }

    private static async Task<Result<CommandOutput, string>> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using System.Diagnostics.Process process = new();
        process.StartInfo = new System.Diagnostics.ProcessStartInfo(WslDistributionPeerHost.WslExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        try
        {
            if (!process.Start())
            {
                return Result<CommandOutput, string>.Failure(UnreadableReason);
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return Result<CommandOutput, string>.Failure(UnreadableReason);
        }

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(_bound);
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(bounded.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(bounded.Token);
        try
        {
            await process.WaitForExitAsync(bounded.Token);
            string output = await stdout;
            _ = await stderr;
            return Result<CommandOutput, string>.Success(new CommandOutput(process.ExitCode, output));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKill(process);
            await DrainAsync(stdout, stderr);
            return Result<CommandOutput, string>.Failure(UnreadableReason);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await DrainAsync(stdout, stderr);
            throw;
        }
        catch (IOException)
        {
            TryKill(process);
            await DrainAsync(stdout, stderr);
            return Result<CommandOutput, string>.Failure(UnreadableReason);
        }
    }

    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Drains child-process stdout/stderr read tasks started by the caller after killing the process; this host has no SynchronizationContext.")]
    private static async Task DrainAsync(Task<string> stdout, Task<string> stderr)
    {
        try
        {
            await stdout;
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            _ = exception;
        }

        try
        {
            await stderr;
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            _ = exception;
        }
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
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            _ = exception;
        }
    }

    private static string TrimTrailingSlash(string path) => path.TrimEnd('/');

    private static string FirstLine(string text)
    {
        int newline = text.IndexOf('\n', StringComparison.Ordinal);
        string line = newline < 0 ? text : text[..newline];
        return line.Trim('\r', ' ', '\t');
    }

    private readonly record struct CommandOutput(int ExitCode, string Stdout);
}
