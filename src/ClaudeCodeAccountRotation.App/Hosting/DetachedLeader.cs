using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Hosting;

internal delegate Task<bool> LeaderProbe(string url, string token, CancellationToken cancellationToken);

internal sealed record LeaderProcess(LeaderChildFactory Start, LeaderProbe Probe);

internal static class DetachedLeader
{
    public static readonly TimeSpan StartBound = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan _pollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _stopWait = TimeSpan.FromSeconds(5);

    public static bool Applies(bool open, bool isWindows, RotationRole role) => open && isWindows && role == RotationRole.Leader;

    public static IReadOnlyList<string> ChildArguments(IReadOnlyList<string> arguments) =>
        [.. arguments.Where(static argument => argument != "--open")];

    public static string? PortInUse(int port)
    {
        if (port == 0)
        {
            return null;
        }

        TcpListener listener = new(IPAddress.Loopback, port);
        try
        {
            listener.Start();
            return null;
        }
        catch (SocketException)
        {
            return "port " + port.ToString(CultureInfo.InvariantCulture) + " is in use; free it, or pass --port with another number";
        }
        finally
        {
            listener.Stop();
            listener.Dispose();
        }
    }

    public static async Task<Result<(string Url, string Token), string>> StartAsync(
        LeaderProcess process,
        IReadOnlyList<string> arguments,
        string appDataDirectory,
        TimeSpan bound,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(process);
        (LeaderChildFactory start, LeaderProbe probe) = process;
        Result<ILeaderChild, string> started = start(ChildArguments(arguments));
        if (started.IsFailure)
        {
            return Result<(string, string), string>.Failure(started.Error);
        }

        using ILeaderChild child = started.Value;
        using CancellationTokenSource timeout = new(bound);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            while (true)
            {
                int? exitCode = child.ExitCode;
                if (InstanceLock.ReadRunning(appDataDirectory) is var (url, token) && await probe(url, token, linked.Token))
                {
                    return Result<(string, string), string>.Success((url, token));
                }

                if (exitCode is int code)
                {
                    return Result<(string, string), string>.Failure(
                        "the leader exited with code " + code.ToString(CultureInfo.InvariantCulture) + " before it was listening; run without --open to see why");
                }

                await Task.Delay(_pollInterval, linked.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            string outcome = child.TryStop(_stopWait)
                ? "was stopped"
                : "is still running as process " + child.Id.ToString(CultureInfo.InvariantCulture);
            return Result<(string, string), string>.Failure(
                "the leader did not start listening within " + bound.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " s and " + outcome + "; run without --open to see its output");
        }
    }

    public static async Task<bool> ProbeAsync(string url, string token, CancellationToken cancellationToken)
    {
        using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(5) };
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(url + "/api/browser-profiles"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException)
        {
            return false;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
