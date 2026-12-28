using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Switching;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class ShutdownEndpointTests
{
    private static readonly Uri _shutdown = new("/api/shutdown", UriKind.Relative);
    private static readonly Uri _stop = new("/api/stop", UriKind.Relative);
    private static readonly RefreshTokenFingerprint _outgoing = new("1111111111111111111111111111111111111111111111111111111111111111");
    private static readonly RefreshTokenFingerprint _incoming = new("2222222222222222222222222222222222222222222222222222222222222222");
    private static readonly AccountEmail _outgoingAccount = new("a@example.com");
    private static readonly AccountEmail _incomingAccount = new("b@example.com");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnIdleLeaderStopsAndSignalsApplicationStopping()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, Lifetime(factory.Services), Token);

        status.ShouldBe(HttpStatusCode.OK);
        stopping.ShouldBeTrue();
        JsonNode.Parse(body)!["stopped"]!.GetValue<bool>().ShouldBeTrue();
    }

    public static bool OnLinux => OperatingSystem.IsLinux();

    [Fact(SkipUnless = nameof(OnLinux), Skip = "The child reports its process ID through /bin/sh")]
    public async Task AStoppingLeaderEndsTheSideProcessItStarted()
    {
        await using AppFactory factory = new();
        string pidFile = Path.Combine(factory.Root, "side.pid");
        ProcessStartInfo child = new("/bin/sh") { UseShellExecute = false };
        child.ArgumentList.Add("-c");
        child.ArgumentList.Add("echo $$ >\"$1.new\" && mv \"$1.new\" \"$1\" && exec sleep 60");
        child.ArgumentList.Add("side");
        child.ArgumentList.Add(pidFile);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton(provider => new PeerRegistry(
        [
            new Peer(
                new FakePeerRotationInstance(factory.Root) { DashboardError = "offline" },
                new WslDistributionPeerHost(
                    SideName.Wsl,
                    new PeerLaunch("Some-Distribution", "someone", "/opt/rotation/claude-code-account-rotation", 48212),
                    () => child,
                    provider.GetRequiredService<ILogger<WslDistributionPeerHost>>()),
                "/mnt/c/store"),
        ])));
        using HttpClient client = factory.CreateMutatingClient();
        IHostApplicationLifetime lifetime = Lifetime(factory.Services);
        (await WithinAsync(() => File.Exists(pidFile))).ShouldBeTrue("the leader starts the side");
        int pid = int.Parse(await File.ReadAllTextAsync(pidFile, Token), CultureInfo.InvariantCulture);
        IsRunning(pid).ShouldBeTrue();

        (HttpStatusCode status, _, bool stopping) = await PostAsync(client, lifetime, Token);

        status.ShouldBe(HttpStatusCode.OK);
        stopping.ShouldBeTrue();
        (await WithinAsync(() => !IsRunning(pid))).ShouldBeTrue("the side's process ends with the leader");
    }

    private static async Task<bool> WithinAsync(Func<bool> condition)
    {
        long started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(15))
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), Token);
        }

        return true;
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public async Task AnOpenSwitchJournalRefusesShutdownAndLeavesTheJournal()
    {
        await using AppFactory factory = new();
        IHostApplicationLifetime lifetime = Lifetime(factory.Services);
        string path = Path.Combine(factory.AppData, "state", "switch-journal.json");
        await WriteOpenSwitchJournalAsync(factory);
        byte[] before = await File.ReadAllBytesAsync(path, Token);
        using HttpClient client = factory.CreateMutatingClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, lifetime, Token);

        status.ShouldBe(HttpStatusCode.Conflict);
        stopping.ShouldBeFalse();
        JsonNode.Parse(body)!["error"]!.GetValue<string>().ShouldBe("a switch or import is in flight");
        File.Exists(path).ShouldBeTrue();
        (await File.ReadAllBytesAsync(path, Token)).ShouldBe(before);
    }

    [Fact]
    public async Task AnOpenWslSwitchJournalRefusesShutdownAndLeavesTheJournal()
    {
        await using AppFactory factory = new();
        IHostApplicationLifetime lifetime = Lifetime(factory.Services);
        string path = Path.Combine(factory.AppData, "state", "wsl-switch-journal.json");
        await new WslSwitchJournal(factory.AppData).WriteAsync(
            new WslSwitchJournalEntry(
                SideName.Wsl,
                _incomingAccount,
                _incoming,
                Path.Combine(factory.ProfilesRoot, "b@example.com"),
                _outgoingAccount,
                _outgoing,
                Path.Combine(factory.ProfilesRoot, "a@example.com"),
                WslSwitchStep.Claimed,
                DateTimeOffset.UnixEpoch),
            Token);
        byte[] before = await File.ReadAllBytesAsync(path, Token);
        using HttpClient client = factory.CreateMutatingClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, lifetime, Token);

        status.ShouldBe(HttpStatusCode.Conflict);
        stopping.ShouldBeFalse();
        JsonNode.Parse(body)!["error"]!.GetValue<string>().ShouldBe("a switch or import is in flight");
        File.Exists(path).ShouldBeTrue();
        (await File.ReadAllBytesAsync(path, Token)).ShouldBe(before);
    }

    [Fact]
    public async Task AnIdleFollowerStopsAndSignalsApplicationStopping()
    {
        await using FollowerAppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, Lifetime(factory.Services), Token);

        status.ShouldBe(HttpStatusCode.OK);
        stopping.ShouldBeTrue();
        JsonNode.Parse(body)!["stopped"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task AnOpenImportJournalRefusesShutdownAndLeavesTheJournal()
    {
        await using FollowerAppFactory factory = new();
        IHostApplicationLifetime lifetime = Lifetime(factory.Services);
        string path = Path.Combine(factory.Roots.AppData, "state", "import-journal.json");
        await WriteOpenImportJournalAsync(factory.Roots);
        byte[] before = await File.ReadAllBytesAsync(path, Token);
        using HttpClient client = factory.CreateMutatingClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, lifetime, Token);

        status.ShouldBe(HttpStatusCode.Conflict);
        stopping.ShouldBeFalse();
        JsonNode.Parse(body)!["error"]!.GetValue<string>().ShouldBe("a switch or import is in flight");
        File.Exists(path).ShouldBeTrue();
        (await File.ReadAllBytesAsync(path, Token)).ShouldBe(before);
    }

    [Fact]
    public async Task AShutdownWithoutTheMutationHeaderIsForbiddenAndTheHostKeepsRunning()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, Lifetime(factory.Services), Token);

        status.ShouldBe(HttpStatusCode.Forbidden);
        stopping.ShouldBeFalse();
        body.ShouldNotContain("stopped");
    }

    [Fact]
    public async Task ACrossOriginShutdownIsForbiddenAndTheHostKeepsRunning()
    {
        await using AppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();
        client.DefaultRequestHeaders.Add("Origin", "https://evil.example");

        (HttpStatusCode status, _, bool stopping) = await PostAsync(client, Lifetime(factory.Services), Token);

        status.ShouldBe(HttpStatusCode.Forbidden);
        stopping.ShouldBeFalse();
    }

    [Fact]
    public async Task AShutdownWhileAnotherCredentialChangeHoldsTheGateIsRefused()
    {
        await using AppFactory factory = new();
        IHostApplicationLifetime lifetime = Lifetime(factory.Services);
        using HttpClient client = factory.CreateMutatingClient();
        using IDisposable permit = await factory.Services.GetRequiredService<CredentialMutationGate>().AcquireAsync(TimeSpan.Zero, Token);

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, lifetime, Token);

        status.ShouldBe(HttpStatusCode.Conflict);
        stopping.ShouldBeFalse();
        JsonNode.Parse(body)!["error"]!.GetValue<string>().ShouldBe("another credential change is in progress");
        permit.ShouldNotBeNull();
    }

    [Fact]
    public async Task StopAsksTheFollowerFirstThenStopsTheLeader()
    {
        await using FollowerAppFactory follower = new();
        SideEndpointTests.PeerLink link = new();
        await using AppFactory leader = SideEndpointTests.LeaderOver(follower, link);
        using HttpClient client = leader.CreateMutatingClient();
        IHostApplicationLifetime leaderLifetime = Lifetime(leader.Services);
        IHostApplicationLifetime followerLifetime = Lifetime(follower.Services);
        TaskCompletionSource<bool> followerAskedFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration onStopping = leaderLifetime.ApplicationStopping.Register(
            () => followerAskedFirst.TrySetResult(link.Sent.Any(sent => sent.Route == "/api/shutdown" && sent.Status == HttpStatusCode.OK)));

        using HttpResponseMessage response = await client.PostAsync(_stop, content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await followerAskedFirst.Task.WaitAsync(_applicationStoppingGrace, Token)).ShouldBeTrue();
        (await StoppingAsync(followerLifetime, Token)).ShouldBeTrue();
        JsonNode side = JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!["sides"]![0]!;
        side["side"]!.GetValue<string>().ShouldBe("wsl");
        side["detail"]!.GetValue<string>().ShouldBe("stopped");
    }

    [Fact]
    public async Task AFollowerRefusalStopsNothingAndReleasesTheLeadersGate()
    {
        await using FollowerAppFactory follower = new();
        SideEndpointTests.PeerLink link = new();
        await using AppFactory leader = SideEndpointTests.LeaderOver(follower, link);
        using HttpClient client = leader.CreateMutatingClient();
        IHostApplicationLifetime followerLifetime = Lifetime(follower.Services);
        await WriteOpenImportJournalAsync(follower.Roots);

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, Lifetime(leader.Services), Token, _stop);

        status.ShouldBe(HttpStatusCode.Conflict);
        stopping.ShouldBeFalse();
        followerLifetime.ApplicationStopping.IsCancellationRequested.ShouldBeFalse();
        JsonNode.Parse(body)!["error"]!.GetValue<string>().ShouldBe("the wsl side refused to stop: a switch or import is in flight");
        using IDisposable permit = await leader.Services.GetRequiredService<CredentialMutationGate>().AcquireAsync(TimeSpan.Zero, Token);
    }

    [Fact]
    public async Task AFollowerThatDoesNotAnswerLeavesTheLeaderToStop()
    {
        await using FollowerAppFactory follower = new();
        SideEndpointTests.PeerLink link = new() { Offline = true };
        await using AppFactory leader = SideEndpointTests.LeaderOver(follower, link);
        using HttpClient client = leader.CreateMutatingClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, Lifetime(leader.Services), Token, _stop);

        status.ShouldBe(HttpStatusCode.OK);
        stopping.ShouldBeTrue();
        JsonNode.Parse(body)!["sides"]![0]!["detail"]!.GetValue<string>().ShouldStartWith("not running: ");
    }

    [Fact]
    public async Task AnOpenLeaderJournalRefusesStopWithoutAskingTheFollower()
    {
        await using FollowerAppFactory follower = new();
        SideEndpointTests.PeerLink link = new();
        await using AppFactory leader = SideEndpointTests.LeaderOver(follower, link);
        using HttpClient client = leader.CreateMutatingClient();
        IHostApplicationLifetime lifetime = Lifetime(leader.Services);
        await WriteOpenSwitchJournalAsync(leader);

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, lifetime, Token, _stop);

        status.ShouldBe(HttpStatusCode.Conflict);
        stopping.ShouldBeFalse();
        JsonNode.Parse(body)!["error"]!.GetValue<string>().ShouldBe("a switch or import is in flight");
        link.Sent.ShouldNotContain(sent => sent.Route == "/api/shutdown");
        Lifetime(follower.Services).ApplicationStopping.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public async Task ShutdownOnTheLeaderLeavesTheFollowerRunning()
    {
        await using FollowerAppFactory follower = new();
        SideEndpointTests.PeerLink link = new();
        await using AppFactory leader = SideEndpointTests.LeaderOver(follower, link);
        using HttpClient client = leader.CreateMutatingClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, Lifetime(leader.Services), Token);

        status.ShouldBe(HttpStatusCode.OK);
        stopping.ShouldBeTrue();
        body.ShouldNotContain("sides");
        link.Sent.ShouldNotContain(sent => sent.Route == "/api/shutdown");
    }

    [Fact]
    public async Task StopWithMoreThanOneSideRefusesBeforeAskingAny()
    {
        await using FollowerAppFactory follower = new();
        SideEndpointTests.PeerLink link = new();
        await using AppFactory leader = SideEndpointTests.LeaderOver(follower, link);
        HttpClient toFollower = follower.CreateDefaultClient(link);
        leader.Overrides = services => services.Replace(ServiceDescriptor.Singleton(new PeerRegistry(
        [
            new Peer(new HttpPeerRotationInstance(SideName.Wsl, toFollower), null, follower.Roots.Store),
            new Peer(new HttpPeerRotationInstance(new SideName("other"), toFollower), null, follower.Roots.Store),
        ])));
        using HttpClient client = leader.CreateMutatingClient();

        (HttpStatusCode status, string body, bool stopping) = await PostAsync(client, Lifetime(leader.Services), Token, _stop);

        status.ShouldBe(HttpStatusCode.Conflict);
        stopping.ShouldBeFalse();
        JsonNode.Parse(body)!["error"]!.GetValue<string>().ShouldStartWith("more than one side is configured");
        link.Sent.ShouldNotContain(sent => sent.Route == "/api/shutdown");
        using IDisposable permit = await leader.Services.GetRequiredService<CredentialMutationGate>().AcquireAsync(TimeSpan.Zero, Token);
    }

    [Fact]
    public async Task TheFollowerHasNoStopRoute()
    {
        await using FollowerAppFactory factory = new();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(_stop, content: null, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static Task WriteOpenSwitchJournalAsync(AppFactory factory) =>
        new SwitchJournal(factory.AppData).WriteAsync(
            new SwitchJournalEntry(
                _outgoingAccount,
                _outgoing,
                Path.Combine(factory.ProfilesRoot, "a@example.com"),
                _incomingAccount,
                _incoming,
                Path.Combine(factory.ProfilesRoot, "b@example.com"),
                SwitchStep.Parked,
                DateTimeOffset.UnixEpoch),
            Token);

    private static Task WriteOpenImportJournalAsync(FollowerRoots roots) =>
        roots.Journal().WriteAsync(
            new ImportJournalEntry(
                _incomingAccount,
                _incoming,
                roots.ClaimedPath("b@example.com"),
                roots.ExportPath("a@example.com"),
                _outgoingAccount,
                _outgoing,
                IncomingAccount: null,
                OutgoingAccount: null,
                ImportStep.Exported,
                roots.Clock.GetUtcNow()),
            Token);

    private static IHostApplicationLifetime Lifetime(IServiceProvider services) =>
        services.GetRequiredService<IHostApplicationLifetime>();

    private static readonly TimeSpan _applicationStoppingGrace = TimeSpan.FromSeconds(5);

    private static async Task<(HttpStatusCode Status, string Body, bool Stopping)> PostAsync(
        HttpClient client,
        IHostApplicationLifetime lifetime,
        CancellationToken cancellationToken,
        Uri? route = null)
    {
        using HttpResponseMessage response = await client.PostAsync(route ?? _shutdown, content: null, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);
        bool stopping = response.StatusCode == HttpStatusCode.OK
            ? await StoppingAsync(lifetime, cancellationToken)
            : lifetime.ApplicationStopping.IsCancellationRequested;
        return (response.StatusCode, body, stopping);
    }

    private static async Task<bool> StoppingAsync(IHostApplicationLifetime lifetime, CancellationToken cancellationToken)
    {
        if (!lifetime.ApplicationStopping.IsCancellationRequested)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                lifetime.ApplicationStopping);
            try
            {
                await Task.Delay(_applicationStoppingGrace, wait.Token);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                _ = exception;
            }
        }

        return lifetime.ApplicationStopping.IsCancellationRequested;
    }
}
