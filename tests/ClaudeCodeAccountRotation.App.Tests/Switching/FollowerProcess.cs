using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal sealed class FollowerProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _configPath;
    private readonly StringBuilder _output = new();

    private FollowerProcess(Process process, int port, string configPath)
    {
        _process = process;
        _configPath = configPath;
        Port = port;
    }

    public int Port { get; }

    private Uri LoopbackAddress => new("http://127.0.0.1:" + Port.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    public string Output => _output.ToString();

    public static string ExecutablePath
    {
        get
        {
            string directory = AppContext.BaseDirectory;
            string name = OperatingSystem.IsWindows() ? "claude-code-account-rotation.exe" : "claude-code-account-rotation";
            return Path.Combine(directory, name);
        }
    }

    public static async Task<FollowerProcess> StartAsync(string configPath, string? failAfterStep, CancellationToken cancellationToken)
    {
        int port = FreePort();
        ProcessStartInfo start = new(ExecutablePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(configPath);
        start.ArgumentList.Add("--port");
        start.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.Environment[CrashInjection.EnvironmentVariableName] = failAfterStep ?? string.Empty;
        start.Environment["CLAUDE_CONFIG_DIR"] = Path.GetDirectoryName(configPath)!;

        Process process = Process.Start(start) ?? throw new InvalidOperationException("the follower did not start");
        FollowerProcess follower = new(process, port, configPath);
        process.OutputDataReceived += follower.Collect;
        process.ErrorDataReceived += follower.Collect;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await follower.WaitUntilServingAsync(cancellationToken);
        return follower;
    }

    public static async Task<bool> RunUntilTheCrashAsync(string configPath, string injection, JsonObject request, CancellationToken cancellationToken)
    {
        await using FollowerProcess follower = await StartAsync(configPath, injection, cancellationToken);
        using HttpClient client = follower.Client();
        using HttpResponseMessage? prepared = await PostOrDieAsync(client, "/api/import", request, cancellationToken);
        if (!follower.HasExited && prepared is not null)
        {
            prepared.IsSuccessStatusCode.ShouldBeTrue(await prepared.Content.ReadAsStringAsync(cancellationToken));
            JsonObject commit = new() { ["email"] = request["email"]!.DeepClone() };
            using HttpResponseMessage? committed = await PostOrDieAsync(client, "/api/import/commit", commit, cancellationToken);
            _ = committed;
        }

        return await follower.WaitForExitAsync(TimeSpan.FromSeconds(20), cancellationToken) && follower.ExitCode != 0;
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public HttpClient Client()
    {
        HttpClient client = new() { BaseAddress = LoopbackAddress, Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Add(SameOriginMutationFilter.HeaderName, "1");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ReadInstanceToken());
        return client;
    }

    private string ReadInstanceToken()
    {
        var node = JsonNode.Parse(File.ReadAllText(_configPath));
        string? appData = node?["appDataDirectory"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(appData))
        {
            throw new InvalidOperationException("the follower configuration has no app data directory");
        }

        string[] lines = File.ReadAllLines(Path.Combine(appData, InstanceLock.UrlFileName));
        if (lines.Length < 2 || string.IsNullOrWhiteSpace(lines[1]))
        {
            throw new InvalidOperationException("the follower instance file has no token line");
        }

        return lines[1].Trim();
    }

    private static async Task<HttpResponseMessage?> PostOrDieAsync(HttpClient client, string route, JsonObject body, CancellationToken cancellationToken)
    {
        using StringContent content = new(body.ToJsonString(), Encoding.UTF8, "application/json");
        try
        {
            return await client.PostAsync(new Uri(route, UriKind.Relative), content, cancellationToken);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<bool> WaitForExitAsync(TimeSpan bound, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(bound);
        try
        {
            await _process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void Collect(object sender, DataReceivedEventArgs eventArgs)
    {
        if (eventArgs.Data is string line)
        {
            lock (_output)
            {
                _output.AppendLine(line);
            }
        }
    }

    private async Task WaitUntilServingAsync(CancellationToken cancellationToken)
    {
        using HttpClient client = new() { BaseAddress = LoopbackAddress, Timeout = TimeSpan.FromSeconds(5) };
        DateTimeOffset deadline = TimeProvider.System.GetUtcNow().AddSeconds(45);
        while (TimeProvider.System.GetUtcNow() < deadline)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException("the follower exited before it served: " + Output);
            }

            try
            {
                using HttpResponseMessage response = await client.GetAsync(new Uri("/healthz", UriKind.Relative), cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                _ = exception;
            }

            await Task.Delay(50, cancellationToken);
        }

        throw new TimeoutException("the follower never answered /healthz: " + Output);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(CancellationToken.None);
        }

        _process.Dispose();
    }
}
