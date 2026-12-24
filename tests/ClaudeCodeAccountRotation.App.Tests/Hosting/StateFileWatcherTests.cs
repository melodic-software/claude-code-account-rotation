using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.App.Tests.Endpoints;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClaudeCodeAccountRotation.App.Tests.Hosting;

public sealed class StateFileWatcherTests
{
    private static async Task<string?> StateFileEmailAsync(string path, CancellationToken cancellationToken)
    {
        var node = JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(path, cancellationToken));
        return node?["oauthAccount"]?["emailAddress"]?.GetValue<string>();
    }

    [Fact]
    public async Task AStaleBlockWrittenBackAfterASwitchIsRepairedWithoutAnyRequest()
    {
        using AppFactory factory = new(stateFileWatcher: true);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await factory.WriteStateFileAsync("a@example.com", TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync("b@example.com", "refresh-b", TestContext.Current.CancellationToken);
        factory.Cli.Email = "b@example.com";
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage response = await client.PostAsync(new Uri("/api/accounts/b%40example.com/switch", UriKind.Relative), content: null, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await StateFileEmailAsync(factory.StateFilePath, TestContext.Current.CancellationToken)).ShouldBe("b@example.com");

        await factory.WriteStateFileAsync("a@example.com", TestContext.Current.CancellationToken);

        string? email = null;
        for (int attempt = 0; attempt < 40 && email != "b@example.com"; attempt++)
        {
            await Task.Delay(250, TestContext.Current.CancellationToken);
            email = await StateFileEmailAsync(factory.StateFilePath, TestContext.Current.CancellationToken);
        }

        email.ShouldBe("b@example.com", "the watcher repairs the block within seconds of the write-back");
    }

    [Fact]
    public async Task AStateFileReadWhileItIsBeingRewrittenLeavesTheWatcherRunning()
    {
        using AppFactory factory = new(stateFileWatcher: true);
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await factory.WriteStateFileAsync("a@example.com", TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync("b@example.com", "refresh-b", TestContext.Current.CancellationToken);
        factory.Cli.Email = "b@example.com";
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage response = await client.PostAsync(new Uri("/api/accounts/b%40example.com/switch", UriKind.Relative), content: null, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        await File.WriteAllBytesAsync(factory.StateFilePath, [], TestContext.Current.CancellationToken);
        for (int attempt = 0; attempt < 40 && !factory.Logs.Lines.Any(Warned); attempt++)
        {
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }

        factory.Logs.Lines.Any(Warned).ShouldBeTrue("the torn read is logged rather than taken as a reason to stop");

        await factory.WriteStateFileAsync("a@example.com", TestContext.Current.CancellationToken);
        string? email = null;
        for (int attempt = 0; attempt < 40 && email != "b@example.com"; attempt++)
        {
            await Task.Delay(250, TestContext.Current.CancellationToken);
            email = await StateFileEmailAsync(factory.StateFilePath, TestContext.Current.CancellationToken);
        }

        email.ShouldBe("b@example.com", "the watcher survived the torn read and repaired the next write-back");
    }

    [Fact]
    public async Task TheFollowerRepairsAStaleBlockWithoutAnyRequest()
    {
        await using FollowerAppFactory factory = new(stateFileWatcher: true);
        FollowerRoots roots = factory.Roots;
        RefreshTokenFingerprint live = await roots.WriteLiveAsync("a@example.com", "refresh-b", TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(roots.AppData, "state"));
        JsonObject record = new()
        {
            ["fingerprint"] = live.Sha256Hex,
            ["email"] = "b@example.com",
            ["at"] = TimeProvider.System.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["account"] = FollowerRoots.AccountJson("b@example.com"),
        };
        await File.WriteAllTextAsync(Path.Combine(roots.AppData, "state", "live-owner.json"), record.ToJsonString(), TestContext.Current.CancellationToken);

        _ = factory.Services;
        string? email = null;
        for (int attempt = 0; attempt < 40 && email != "b@example.com"; attempt++)
        {
            await Task.Delay(250, TestContext.Current.CancellationToken);
            email = await StateFileEmailAsync(roots.StateFilePath, TestContext.Current.CancellationToken);
        }

        email.ShouldBe("b@example.com", "the follower's own watcher repairs the block at start");
    }

    [Fact]
    public async Task TheTestHostsRunNoWatcherUnlessATestAsksForOne()
    {
        using AppFactory leader = new();
        await using FollowerAppFactory follower = new();
        using AppFactory watched = new(stateFileWatcher: true);

        leader.Services.GetServices<IHostedService>().OfType<StateFileWatcher>().ShouldBeEmpty();
        follower.Services.GetServices<IHostedService>().OfType<StateFileWatcher>().ShouldBeEmpty();
        watched.Services.GetServices<IHostedService>().OfType<StateFileWatcher>().ShouldHaveSingleItem();
    }

    private static bool Warned(string line) => line.Contains("stale identity repair failed", StringComparison.Ordinal);
}
