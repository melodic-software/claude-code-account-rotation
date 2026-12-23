using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.App.Tests.Adapters;
using ClaudeCodeAccountRotation.App.Tests.Quota;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class SwitchEndpointTests
{
    private static Uri SwitchUri(string email) => new("/api/accounts/" + Uri.EscapeDataString(email) + "/switch", UriKind.Relative);

    private static async Task<AppFactory> LiveOnAWithParkedBAsync(CancellationToken cancellationToken)
    {
        AppFactory factory = new();
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-a", cancellationToken);
        await factory.WriteStateFileAsync("a@example.com", cancellationToken);
        await factory.ParkedProfileAsync("b@example.com", "refresh-b", cancellationToken);
        factory.Cli.Email = "b@example.com";
        return factory;
    }

    [Fact]
    public async Task ASwitchMovesThePairsAndReportsTheOutcome()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["now"]!.GetValue<string>().ShouldBe("b@example.com");
        body["parkedAs"]!.GetValue<string>().ShouldBe("a@example.com");
        body["identityMismatchWarning"]!.GetValue<bool>().ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task ASwitchAfterWhichTheCliReportsNoLoginSaysSo()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.Cli.LoggedIn = false;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["cliEmail"].ShouldBeNull();
        body["cliError"]!.GetValue<string>().ShouldBe("claude auth status reports no login");
    }

    [Fact]
    public async Task ASwitchAfterWhichTheCliNamesNoAccountSaysSo()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.Cli.Email = null;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["cliError"]!.GetValue<string>().ShouldBe("claude auth status names no account");
    }

    [Fact]
    public async Task ActiveSessionsEndpointReportsRunningSessionsAndProbeErrors()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.ActiveSessions.Sessions = [new ActiveClaudeSession(4242, "claude")];
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/api/active-sessions", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["count"]!.GetValue<int>().ShouldBe(1);
        JsonArray sessions = body["sessions"]!.AsArray();
        sessions.Count.ShouldBe(1);
        sessions[0]!["processId"]!.GetValue<int>().ShouldBe(4242);
        sessions[0]!["processName"]!.GetValue<string>().ShouldBe("claude");
        body["probeError"].ShouldBeNull();
    }

    [Fact]
    public async Task ASwitchRefusesWithConflictWhenActiveClaudeSessionsAreRunning()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.ActiveSessions.Sessions =
        [
            new ActiveClaudeSession(1001, "claude"),
            new ActiveClaudeSession(1002, "claude"),
        ];
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["refusal"]!.GetValue<string>().ShouldBe(nameof(SwitchRefusal.ActiveSessionsRunning));
        body["message"]!.GetValue<string>().ShouldContain("2 active Claude Code sessions");
        body["activeSessions"]!.AsArray().Count.ShouldBe(2);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
    }

    [Fact]
    public async Task AForcedSwitchProceedsEvenWhenActiveClaudeSessionsAreRunning()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.ActiveSessions.Sessions = [new ActiveClaudeSession(1001, "claude")];
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(
            new Uri("/api/accounts/" + Uri.EscapeDataString("b@example.com") + "/switch?force=true", UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.ActiveSessions.DetectCalls.ShouldBe(0);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task ASwitchFailsOpenWhenActiveSessionProbeReportsAnError()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.ActiveSessions.ProbeError = "cannot read /proc";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task ASwitchRestartsARunningRemoteControlTask()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.Running = true;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeTrue();
        body["remoteControlWarning"].ShouldBeNull();
        factory.RemoteControl.Restarts.ShouldBe(1);
        factory.RemoteControl.LastStartIfStopped.ShouldBe(true);
    }

    [Fact]
    public async Task ASwitchDuringAnotherSwitchRestartIsRefusedAndMovesNothing()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.Running = true;
        factory.RemoteControl.HoldRestart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using HttpClient client = factory.CreateMutatingClient();

        Task<HttpResponseMessage> first = client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);
        try
        {
            await factory.RemoteControl.RestartEntered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            factory.Cli.Email = "a@example.com";

            using HttpResponseMessage second = await client.PostAsync(SwitchUri("a@example.com"), content: null, TestContext.Current.CancellationToken);

            second.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await second.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("MutationInProgress");
            (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        }
        finally
        {
            factory.RemoteControl.HoldRestart.TrySetResult();
        }

        using HttpResponseMessage firstResponse = await first;
        firstResponse.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.RemoteControl.Restarts.ShouldBe(1);
    }

    [Fact]
    public async Task AStateThatCannotBeReadBeforeTheSwitchStillGoesThroughTheRestart()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.RunningError = "schtasks.exe did not finish within 20 s";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.RemoteControl.Restarts.ShouldBe(1);
        factory.RemoteControl.LastStartIfStopped.ShouldBe(false);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["remoteControlRestarted"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task AStoppedTaskWhoseEarlierStateWasUnknownIsNotStartedByTheSwitch()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        ScheduledTaskRemoteControlTests.Script script = new ScheduledTaskRemoteControlTests.Script()
            .Answer("/Query", Result<(int, string), string>.Failure("powershell.exe did not finish within 20 s"))
            .Answer("/Query", 0, "3")
            .Answer("/XML", 0, ScheduledTaskRemoteControlTests.TaskXml)
            .Answer("/End", 0)
            .Answer("/Run", 0);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask>(new ScheduledTaskRemoteControl(
            "claude-remote-control",
            script.RunAsync,
            script.RunAsync,
            _ => Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Success([new ProcessEntry(4, 0, "svchost.exe", null)])),
            new ScheduledTaskRemoteControlTests.Killer().KillAsync,
            TimeProvider.System,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            NullLogger<ScheduledTaskRemoteControl>.Instance,
            ScheduledTaskRemoteControlTests.Expand)));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeFalse();
        body["remoteControlWarning"]!.GetValue<string>().ShouldContain("was not started");
        script.Calls.ShouldNotContain(static call => call.StartsWith("/Run", StringComparison.Ordinal) || call.StartsWith("/End", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnreadableStateWhoseProcessesCannotBeIdentifiedIsAWarningNotASilentSkip()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        ScheduledTaskRemoteControlTests.Script script = new ScheduledTaskRemoteControlTests.Script()
            .Answer("/Query", Result<(int, string), string>.Failure("schtasks.exe did not finish within 20 s"))
            .Answer("/XML", 0, ScheduledTaskRemoteControlTests.TaskXml)
            .Answer("/End", 0)
            .Answer("/Run", 0);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask>(new ScheduledTaskRemoteControl(
            "claude-remote-control",
            script.RunAsync,
            script.RunAsync,
            _ => Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Success([new ProcessEntry(4, 0, "svchost.exe", null)])),
            new ScheduledTaskRemoteControlTests.Killer().KillAsync,
            TimeProvider.System,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            NullLogger<ScheduledTaskRemoteControl>.Instance,
            ScheduledTaskRemoteControlTests.Expand)));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeFalse();
        body["remoteControlWarning"]!.GetValue<string>().ShouldContain("could not be read");
        script.Calls.ShouldNotContain(static call => call.StartsWith("/End", StringComparison.Ordinal) || call.StartsWith("/Run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheRemoteControlRouteSaysWhenTheStateCannotBeRead()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.RunningError = "schtasks.exe did not finish within 20 s";
        using HttpClient client = factory.CreateClient();

        JsonObject view = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/remote-control", UriKind.Relative), TestContext.Current.CancellationToken))!;

        view["running"].ShouldBeNull();
        view["error"]!.GetValue<string>().ShouldContain("did not finish");
    }

    [Fact]
    public async Task ASwitchLeavesARemoteControlTaskThatWasNotRunningAlone()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeFalse();
        body["remoteControlWarning"].ShouldBeNull();
        factory.RemoteControl.Restarts.ShouldBe(0);
    }

    [Fact]
    public async Task ARestartThatFailsIsAWarningWithTheManualCommandsAndTheSwitchStands()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.Running = true;
        factory.RemoteControl.RestartError = "schtasks /End exited with code 1: ERROR: Access is denied.";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["now"]!.GetValue<string>().ShouldBe("b@example.com");
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeFalse();
        string warning = body["remoteControlWarning"]!.GetValue<string>();
        warning.ShouldContain("Access is denied");
        warning.ShouldContain("Stop-ScheduledTask claude-remote-control");
        warning.ShouldContain("Start-ScheduledTask claude-remote-control");
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task RemoteControlIsNotRestartedWhenTheCliReportsAnotherAccount()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.Running = true;
        factory.Cli.Email = "a@example.com";
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["identityMismatchWarning"]!.GetValue<bool>().ShouldBeTrue();
        body["remoteControlWarning"]!.GetValue<string>().ShouldContain("Start-ScheduledTask claude-remote-control");
        factory.RemoteControl.Restarts.ShouldBe(0);
    }

    [Fact]
    public async Task AStoppedTaskWhoseServerOutlivedItsShellIsRestartedAndTheOrphanEnded()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        ScheduledTaskRemoteControlTests.Script script = new ScheduledTaskRemoteControlTests.Script()
            .Answer("/Query", 0, "3")
            .Answer("/XML", 0, ScheduledTaskRemoteControlTests.TaskXml)
            .Answer("/End", 0)
            .Answer("/Run", 0);
        ScheduledTaskRemoteControlTests.Killer killer = new() { Log = script };
        IReadOnlyList<ProcessEntry> table = [.. ScheduledTaskRemoteControlTests.Machine.Where(static process => process.Id is not (10 or 20))];
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask>(StoppedTask(script, killer, table)));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeTrue();
        killer.Killed.ShouldBe([30]);
        script.Calls.IndexOf("Kill 30").ShouldBeLessThan(script.Calls.IndexOf("/Run /TN claude-remote-control"));
        script.Calls.ShouldNotContain(static call => call.StartsWith("/End", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStoppedTaskWithNoServerLeftIsNotStartedByTheSwitch()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        ScheduledTaskRemoteControlTests.Script script = new ScheduledTaskRemoteControlTests.Script()
            .Answer("/Query", 0, "3")
            .Answer("/XML", 0, ScheduledTaskRemoteControlTests.TaskXml)
            .Answer("/End", 0)
            .Answer("/Run", 0);
        ScheduledTaskRemoteControlTests.Killer killer = new();
        IReadOnlyList<ProcessEntry> table = [.. ScheduledTaskRemoteControlTests.Machine.Where(static process => process.Id is not (10 or 20 or 30))];
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask>(StoppedTask(script, killer, table)));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["remoteControlRestarted"]!.GetValue<bool>().ShouldBeFalse();
        killer.Killed.ShouldBeEmpty();
        script.Calls.ShouldNotContain(static call => call.StartsWith("/Run", StringComparison.Ordinal) || call.StartsWith("/End", StringComparison.Ordinal));
    }

    private static ScheduledTaskRemoteControl StoppedTask(ScheduledTaskRemoteControlTests.Script script, ScheduledTaskRemoteControlTests.Killer killer, IReadOnlyList<ProcessEntry> table) =>
        new(
            "claude-remote-control",
            script.RunAsync,
            script.RunAsync,
            _ => Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Success(table)),
            killer.KillAsync,
            TimeProvider.System,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            NullLogger<ScheduledTaskRemoteControl>.Instance,
            ScheduledTaskRemoteControlTests.Expand);

    [Fact]
    public async Task AnOrphanedServerThatCannotBeEndedIsAWarningAndTheSwitchStands()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        ScheduledTaskRemoteControlTests.Script script = new ScheduledTaskRemoteControlTests.Script()
            .Answer("/Query", 0, "4")
            .Answer("/XML", 0, ScheduledTaskRemoteControlTests.TaskXml)
            .Answer("/End", 0)
            .Answer("/Run", 0);
        ScheduledTaskRemoteControlTests.Killer killer = new() { Refuse = 30 };
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask>(new ScheduledTaskRemoteControl(
            "claude-remote-control",
            script.RunAsync,
            script.RunAsync,
            _ => Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Success(ScheduledTaskRemoteControlTests.Machine)),
            killer.KillAsync,
            TimeProvider.System,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            NullLogger<ScheduledTaskRemoteControl>.Instance,
            ScheduledTaskRemoteControlTests.Expand)));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["now"]!.GetValue<string>().ShouldBe("b@example.com");
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeFalse();
        body["remoteControlWarning"]!.GetValue<string>().ShouldContain("claude.exe (process 30)");
        killer.Killed.ShouldNotContain(120);
        script.Calls.ShouldNotContain(static call => call.StartsWith("/Run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARunningTaskWhoseProcessesCannotBeIdentifiedIsAWarningAndTheSwitchStands()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        ScheduledTaskRemoteControlTests.Script script = new ScheduledTaskRemoteControlTests.Script()
            .Answer("/Query", 0, "4")
            .Answer("/XML", 0, ScheduledTaskRemoteControlTests.TaskXml)
            .Answer("/End", 0)
            .Answer("/Run", 0);
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<IRemoteControlTask>(new ScheduledTaskRemoteControl(
            "claude-remote-control",
            script.RunAsync,
            script.RunAsync,
            _ => Task.FromResult(Result<IReadOnlyList<ProcessEntry>, string>.Success([new ProcessEntry(4, 0, "svchost.exe", null)])),
            new ScheduledTaskRemoteControlTests.Killer().KillAsync,
            TimeProvider.System,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            NullLogger<ScheduledTaskRemoteControl>.Instance,
            ScheduledTaskRemoteControlTests.Expand)));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["now"]!.GetValue<string>().ShouldBe("b@example.com");
        string warning = body["remoteControlWarning"]!.GetValue<string>();
        warning.ShouldContain("running but its processes could not be identified");
        warning.ShouldContain("Start-ScheduledTask claude-remote-control");
        script.Calls.ShouldNotContain(static call => call.StartsWith("/End", StringComparison.Ordinal) || call.StartsWith("/Run", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemoteControlIsNotRestartedWhenTheCliReportsNoAccount()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.Running = true;
        factory.Cli.Email = null;
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeFalse();
        body["remoteControlWarning"]!.GetValue<string>().ShouldContain("did not report a login for b@example.com");
        factory.RemoteControl.Restarts.ShouldBe(0);
    }

    [Fact]
    public async Task RemoteControlIsNotRestartedWhenTheCliNamesTheAccountButReportsNoLogin()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.Running = true;
        factory.Overrides = static services => services.Replace(ServiceDescriptor.Singleton<IClaudeCliAuthStatus>(new LoggedOutAs("b@example.com")));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        JsonObject body = (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
        body["cliError"]!.GetValue<string>().ShouldBe("claude auth status reports no login");
        body["remoteControlRestarted"]!.GetValue<bool>().ShouldBeFalse();
        body["remoteControlWarning"]!.GetValue<string>().ShouldContain("was not restarted");
        factory.RemoteControl.Restarts.ShouldBe(0);
    }

    private sealed class LoggedOutAs(string email) : IClaudeCliAuthStatus
    {
        public Task<Result<ClaudeAuthStatus, string>> ReadAsync(string? configDirectory, CancellationToken cancellationToken) =>
            Task.FromResult(Result<ClaudeAuthStatus, string>.Success(new ClaudeAuthStatus(false, email, "none", null, null, null)));
    }

    [Fact]
    public async Task TheRemoteControlRouteReportsWhetherTheTaskIsRunning()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        factory.RemoteControl.Running = true;
        using HttpClient client = factory.CreateClient();

        JsonObject view = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/remote-control", UriKind.Relative), TestContext.Current.CancellationToken))!;

        view["task"]!.GetValue<string>().ShouldBe("claude-remote-control");
        view["running"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task TheDashboardShowsTheLiveAccountAndEveryParkedProfile()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateClient();

        JsonObject dashboard = (await client.GetFromJsonAsync<JsonObject>(new Uri("/api/dashboard", UriKind.Relative), TestContext.Current.CancellationToken))!;

        dashboard["liveAccount"]!["email"]!.GetValue<string>().ShouldBe("a@example.com");
        dashboard["liveAccount"]!["hasCredentials"]!.GetValue<bool>().ShouldBeTrue();
        JsonArray cards = dashboard["accounts"]!.AsArray();
        cards.Count.ShouldBe(2);
        cards.Select(static card => card!["email"]!.GetValue<string>()).ShouldBe(["a@example.com", "b@example.com"]);
        cards.Single(static card => card!["email"]!.GetValue<string>() == "a@example.com")!["isLive"]!.GetValue<bool>().ShouldBeTrue();
        cards.Single(static card => card!["email"]!.GetValue<string>() == "b@example.com")!["hasCredentials"]!.GetValue<bool>().ShouldBeTrue();
        dashboard.ToJsonString().ShouldNotContain("refresh-");
        dashboard.ToJsonString().ShouldNotContain("access-");
    }

    [Fact]
    public async Task AMutationWithoutTheCustomHeaderIsForbidden()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
    }

    [Fact]
    public async Task ACrossSiteOriginIsForbidden()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        client.DefaultRequestHeaders.Add("Origin", "https://evil.example");

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TheOriginIsMeasuredAgainstTheConfiguredListenAddressAndNotAgainstTheRequestsOwnHost()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        int port = factory.Services.GetRequiredService<ClaudeCodeAccountRotationConfiguration>().ListenPort;
        using HttpClient client = factory.CreateMutatingClient();
        client.DefaultRequestHeaders.Add("Origin", "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ALoopbackOriginOnAnotherPortIsForbidden()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        int port = factory.Services.GetRequiredService<ClaudeCodeAccountRotationConfiguration>().ListenPort;
        using HttpClient client = factory.CreateMutatingClient();
        client.DefaultRequestHeaders.Add("Origin", "http://localhost:" + (port + 1).ToString(CultureInfo.InvariantCulture));

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ANonLoopbackHostIsRejected()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();
        client.DefaultRequestHeaders.Host = "rotation.evil.example";

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task AFreshRefreshLockYieldsAConflict()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(factory.LiveDirectory, OAuthRefreshLock.DirectoryName));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("RefreshLockPresent");
    }

    /// <summary>
    /// A paused login (the lapsing mark a run of unexplained 400s leaves) is
    /// retried once before the switch; a rotated pair clears the mark and the
    /// switch moves the rotated pair live.
    /// </summary>
    [Fact]
    public async Task ASwitchToAPausedLoginRetriesItFirstAndProceedsOnSuccess()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        ScriptedTokens tokens = new();
        tokens.Answers.Enqueue(ScriptedTokens.Rotated("b2", factory.Clock.GetUtcNow().AddHours(8), factory.Clock.GetUtcNow().AddDays(28)));
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<Func<ITokenRefreshClient>>(() => tokens));
        using HttpClient client = factory.CreateMutatingClient();
        QuotaState quota = factory.Services.GetRequiredService<QuotaState>();
        AccountEmail paused = AccountEmail.Parse("b@example.com").Value;
        RefreshTokenFingerprint marked = CredentialFiles.Pair("refresh-b").Fingerprint;
        quota.RecordLoginDead(paused, marked, factory.Clock.GetUtcNow().AddHours(6));

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        tokens.RefreshTokens.ShouldBe(["refresh-b"]);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken))
            .ShouldBe(CredentialFiles.Pair("refresh-b2").Fingerprint);
        quota.IsLoginDead(paused, marked, factory.Clock.GetUtcNow()).ShouldBeFalse();
    }

    [Fact]
    public async Task ASwitchToALoginRejectedOutrightIsRefusedWithoutARequest()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        ScriptedTokens tokens = new();
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<Func<ITokenRefreshClient>>(() => tokens));
        using HttpClient client = factory.CreateMutatingClient();
        factory.Services.GetRequiredService<QuotaState>().RecordLoginDead(
            AccountEmail.Parse("b@example.com").Value,
            CredentialFiles.Pair("refresh-b").Fingerprint);

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("TargetLoginExpired");
        tokens.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task AnExpiredParkedLoginYieldsAConflict()
    {
        using AppFactory factory = new();
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await factory.WriteStateFileAsync("a@example.com", TestContext.Current.CancellationToken);
        await factory.ParkedProfileAsync("b@example.com", "refresh-b", TestContext.Current.CancellationToken, loginExpiresAt: factory.Clock.GetUtcNow().AddDays(-1));
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("TargetLoginExpired");
    }

    [Fact]
    public async Task AnExpiredParkedAccessTokenStillSwitchesAndThisToolSendsNothing()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(factory.ProfilesRoot, "b@example.com", CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-b", factory.Clock.GetUtcNow().AddHours(-1), factory.Clock.GetUtcNow().AddDays(28)).ToJsonString(),
            TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        factory.Outbound.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASwitchToAStrandedFolderIsRefused()
    {
        using AppFactory factory = new();
        await CredentialFiles.WriteAsync(factory.LiveDirectory, "refresh-a", TestContext.Current.CancellationToken);
        await factory.WriteStateFileAsync("a@example.com", TestContext.Current.CancellationToken);
        string folder = await factory.ParkedProfileAsync("b@example.com", "refresh-b", TestContext.Current.CancellationToken);
        (await factory.Services.GetRequiredService<RecoveryFiles>().WriteAsync(
            folder,
            CredentialFiles.Pair("refresh-b").Fingerprint,
            CredentialFiles.Pair("refresh-rotated"),
            TestContext.Current.CancellationToken)).ShouldBeTrue();
        using HttpClient client = factory.CreateMutatingClient();

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("TargetStrandedInRecovery");
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
    }

    [Fact]
    public async Task ASwitchEndsARefreshPassInFlightAndGoesThrough()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        TaskCompletionSource never = new();
        factory.Outbound.Hold = never.Task;
        using HttpClient client = factory.CreateMutatingClient();
        (await client.PostAsync(new Uri("/api/accounts/b%40example.com/refresh", UriKind.Relative), content: null, TestContext.Current.CancellationToken)).Dispose();
        while (factory.Outbound.Requests.Count == 0)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        using HttpResponseMessage response = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.Services.GetRequiredService<QuotaState>().InProgress.ShouldBeFalse();
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task ASwitchDuringATokenRequestLetsTheRotatedPairLandFirst()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(factory.ProfilesRoot, "b@example.com", CredentialFiles.FileName),
            CredentialFiles.Shape("refresh-b", factory.Clock.GetUtcNow().AddHours(-1), factory.Clock.GetUtcNow().AddDays(28)).ToJsonString(),
            TestContext.Current.CancellationToken);
        TaskCompletionSource answer = new();
        factory.Outbound.Hold = answer.Task;
#pragma warning disable CA2000 // The handler hands the response to the adapter, which disposes it.
        factory.Outbound.Enqueue(RecordingHandler.Json(
            HttpStatusCode.OK,
            """{"access_token":"access-rotated","refresh_token":"refresh-rotated","expires_in":28800,"refresh_token_expires_in":2419200}"""));
#pragma warning restore CA2000
        using HttpClient client = factory.CreateMutatingClient();
        (await client.PostAsync(new Uri("/api/accounts/b%40example.com/refresh", UriKind.Relative), content: null, TestContext.Current.CancellationToken)).Dispose();
        while (factory.Outbound.Requests.Count == 0)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Task<HttpResponseMessage> switching = client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        answer.SetResult();
        using HttpResponseMessage response = await switching;

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        factory.Outbound.Requests.Count.ShouldBe(1);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-rotated").Fingerprint);
    }

    [Fact]
    public async Task ASwitchIsRefusedWhileAnotherCredentialChangeHoldsTheGate()
    {
        using AppFactory factory = await LiveOnAWithParkedBAsync(TestContext.Current.CancellationToken);
        using HttpClient client = factory.CreateMutatingClient();

        using (IDisposable permit = await factory.Services
            .GetRequiredService<CredentialMutationGate>()
            .AcquireAsync(TimeSpan.Zero, TestContext.Current.CancellationToken))
        {
            using HttpResponseMessage refused = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await refused.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("MutationInProgress");
            (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
        }

        using HttpResponseMessage allowed = await client.PostAsync(SwitchUri("b@example.com"), content: null, TestContext.Current.CancellationToken);

        allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, TestContext.Current.CancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
    }

    [Fact]
    public async Task TwoConcurrentSwitchesYieldOneSuccessAndOneConflict()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using AppFactory factory = await LiveOnAWithParkedBAsync(cancellationToken);
        TaskCompletionSource<bool> holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HoldTheGateAfterPark(factory, holding, release);
        using HttpClient client = factory.CreateMutatingClient();
        Task<HttpResponseMessage> first = client.PostAsync(SwitchUri("b@example.com"), content: null, cancellationToken);
        try
        {
            Task arrived = await Task.WhenAny(holding.Task, first);
            if (first.IsFaulted)
            {
                await first;
            }

            arrived.ShouldBeSameAs(holding.Task, "the first switch must reach the park while it still holds the gate");

            using HttpResponseMessage refused = await client.PostAsync(SwitchUri("b@example.com"), content: null, cancellationToken);
            refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
            (await refused.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))!["refusal"]!.GetValue<string>().ShouldBe("MutationInProgress");

            release.TrySetResult(true);
            using HttpResponseMessage succeeded = await first;
            succeeded.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, cancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
        }
        finally
        {
            release.TrySetResult(true);
            using HttpResponseMessage finished = await first;
        }
    }

    [Fact]
    public async Task ADashboardPollWhileASwitchHoldsTheGateLeavesDistinctFingerprintsAndNoJournal()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        using AppFactory factory = await LiveOnAWithParkedBAsync(cancellationToken);
        TaskCompletionSource<bool> holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        HoldTheGateAfterPark(factory, holding, release);
        using HttpClient client = factory.CreateMutatingClient();
        string journal = Path.Combine(factory.AppData, "state", "switch-journal.json");
        Task<HttpResponseMessage> switching = client.PostAsync(SwitchUri("b@example.com"), content: null, cancellationToken);
        try
        {
            Task arrived = await Task.WhenAny(holding.Task, switching);
            if (switching.IsFaulted)
            {
                await switching;
            }

            arrived.ShouldBeSameAs(holding.Task, "the poll has to run while the switch is between the park and the unpark");
            File.Exists(journal).ShouldBeTrue();

            using HttpResponseMessage dashboard = await client.GetAsync(new Uri("/api/dashboard", UriKind.Relative), cancellationToken);
            dashboard.StatusCode.ShouldBe(HttpStatusCode.OK);
            JsonObject body = (await dashboard.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))!;
            body.ContainsKey("accounts").ShouldBeTrue();

            release.TrySetResult(true);
            using HttpResponseMessage switched = await switching;
            switched.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await CredentialFiles.FingerprintAsync(factory.LiveDirectory, cancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-b").Fingerprint);
            (await CredentialFiles.FingerprintAsync(Path.Combine(factory.ProfilesRoot, "a@example.com"), cancellationToken)).ShouldBe(CredentialFiles.Pair("refresh-a").Fingerprint);
            (await CredentialFiles.FingerprintAsync(Path.Combine(factory.ProfilesRoot, "b@example.com"), cancellationToken)).ShouldBeNull();
            File.Exists(journal).ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult(true);
            using HttpResponseMessage finished = await switching;
        }
    }

    /// <summary>
    /// The 409 body's <c>refusal</c> field is the enum name, which is the
    /// operator's stable handle on a refusal; its <c>message</c> is the
    /// sentence beside it, and a member nobody wrote one for used to reach the
    /// page as that same bare name. One fact over every member, so the gap is
    /// found when the member is added rather than when an operator meets it.
    /// </summary>
    [Fact]
    public void EveryRefusalCarriesASentenceAndNotItsEnumName()
    {
        foreach (SwitchRefusal refusal in Enum.GetValues<SwitchRefusal>())
        {
            var view = SwitchRefusalView.Of(refusal);

            view.Refusal.ShouldBe(refusal.ToString());
            view.Message.ShouldNotContain(refusal.ToString());
            view.Message.ShouldEndWith(".");
        }
    }

    [Fact]
    public async Task ThePageIsServedFromTheExecutable()
    {
        using AppFactory factory = new();
        using HttpClient client = factory.CreateClient();

        string html = await client.GetStringAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);
        string script = await client.GetStringAsync(new Uri("/app.js", UriKind.Relative), TestContext.Current.CancellationToken);

        html.ShouldContain("claude-code-account-rotation");
        script.ShouldContain("/api/dashboard");
    }

    /// <summary>
    /// Installs a store whose park awaits <paramref name="release"/> after
    /// signaling <paramref name="holding"/>. The park runs only once the switch
    /// holds the mutation gate, so the wait is inside the gate and not before it.
    /// </summary>
    [SuppressMessage("Usage", "VSTHRD003:Avoid awaiting foreign Tasks", Justification = "Test helper awaits an externally controlled TaskCompletionSource inside the mutation gate to hold a switch mid-flight.")]
    private static void HoldTheGateAfterPark(AppFactory factory, TaskCompletionSource<bool> holding, TaskCompletionSource<bool> release)
    {
        factory.Overrides = services => services.Replace(ServiceDescriptor.Singleton<ICredentialPairStore>(provider =>
            new ParkingGate(provider.GetRequiredService<FileSystemCredentialPairStore>())
            {
                AfterParkAsync = async () =>
                {
                    holding.TrySetResult(true);
                    await release.Task;
                },
            }));
    }

    /// <summary>
    /// Forwards to the host's store. <see cref="AfterParkAsync"/> runs after the
    /// park rename and before the unpark, while the switch still holds the gate.
    /// </summary>
    private sealed class ParkingGate(ICredentialPairStore inner) : ICredentialPairStore
    {
        public Func<Task>? AfterParkAsync { get; init; }

        public Task<CredentialPair?> ReadLiveAsync(CancellationToken cancellationToken) => inner.ReadLiveAsync(cancellationToken);

        public Task<CredentialPair?> ReadParkedAsync(string folderPath, CancellationToken cancellationToken) => inner.ReadParkedAsync(folderPath, cancellationToken);

        public async Task MoveLiveToParkedAsync(string folderPath, CancellationToken cancellationToken)
        {
            await inner.MoveLiveToParkedAsync(folderPath, cancellationToken);
            if (AfterParkAsync is not null)
            {
                await AfterParkAsync();
            }
        }

        public Task MoveParkedToLiveAsync(string folderPath, CancellationToken cancellationToken) => inner.MoveParkedToLiveAsync(folderPath, cancellationToken);

        public Task MoveParkedToQuarantineAsync(string folderPath, string destinationDirectory, CancellationToken cancellationToken) => inner.MoveParkedToQuarantineAsync(folderPath, destinationDirectory, cancellationToken);

        public Task<Result<Unit, string>> WriteParkedAsync(string folderPath, CredentialPair pair, RefreshTokenFingerprint expected, CancellationToken cancellationToken) => inner.WriteParkedAsync(folderPath, pair, expected, cancellationToken);

        public Task<Result<IAsyncDisposable, string>> AcquireRefreshLockAsync(TimeSpan waitBound, CancellationToken cancellationToken) => inner.AcquireRefreshLockAsync(waitBound, cancellationToken);

        public string? FreshLockFileName(TimeSpan maxAge) => inner.FreshLockFileName(maxAge);
    }
}
