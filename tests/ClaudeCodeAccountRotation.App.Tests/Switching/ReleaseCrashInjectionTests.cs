using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;
using Shouldly;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

[Collection(OutOfProcessFollowers.Name)]
public sealed class ReleaseCrashInjectionTests
{
    private const string HeldEmail = "a@example.com";

    public static IEnumerable<object[]> Cases => ImportCrashInjectionTests.Cases;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void EveryImportStepHasBothInjectionCasesInTheReleaseDirection()
    {
        Cases.Count().ShouldBe(Enum.GetValues<ImportStep>().Length * 2);
        Enum.GetValues<ImportStep>().Length.ShouldBe(6);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ACrashAtEachStepOfAReleaseReconcilesToItsDocumentedOutcome(string injection)
    {
        using FollowerRoots roots = new();
        RefreshTokenFingerprint fa = await roots.WriteLiveAsync(HeldEmail, "refresh-a", Token);
        string configPath = ImportCrashInjectionTests.WriteFollowerConfig(roots);

        bool killed = await RunUntilTheCrashAsync(roots, configPath, FollowerProcess.FreePort(), injection, fa);
        killed.ShouldBeTrue("the injected step never killed the process");

        await using FollowerProcess restarted = await FollowerProcess.StartAsync(configPath, FollowerProcess.FreePort(), failAfterStep: null, Token);
        using HttpClient client = restarted.Client();
        using HttpResponseMessage status = await client.GetAsync(new Uri("/api/import-status", UriKind.Relative), Token);
        status.IsSuccessStatusCode.ShouldBeTrue();
        JsonNode reported = JsonNode.Parse(await status.Content.ReadAsStringAsync(Token))!;

        bool removalLanded = RemovalHadLanded(injection);
        reported["imported"]!.GetValue<bool>().ShouldBe(removalLanded, injection);

        if (removalLanded)
        {
            File.Exists(roots.LivePath).ShouldBeFalse(injection);
            (await FollowerRoots.FingerprintOfAsync(roots.ExportPath(HeldEmail), Token)).ShouldBe(fa, injection);
            reported["liveAccountBlock"]?["emailAddress"].ShouldBeNull(injection);
        }
        else
        {
            (await FollowerRoots.FingerprintOfAsync(roots.LivePath, Token)).ShouldBe(fa, injection);
            File.Exists(roots.ExportPath(HeldEmail)).ShouldBeFalse(injection);
        }

        File.Exists(roots.StagingPath).ShouldBeFalse(injection);
        (await roots.Journal().ReadOpenAsync(Token)).ShouldBeNull(injection);
        (await roots.NonStagingFilesHoldingAsync(fa, Token)).Count.ShouldBe(1, injection);
    }

    private static bool RemovalHadLanded(string injection) => ImportCrashInjectionTests.SwapHadLanded(injection);

    private static async Task<bool> RunUntilTheCrashAsync(
        FollowerRoots roots,
        string configPath,
        int port,
        string injection,
        RefreshTokenFingerprint held)
    {
        await using FollowerProcess follower = await FollowerProcess.StartAsync(configPath, port, injection, Token);
        using HttpClient client = follower.Client();
        JsonObject request = new()
        {
            ["email"] = HeldEmail,
            ["fingerprint"] = held.Sha256Hex,
            ["exportPath"] = roots.ExportPath(HeldEmail),
        };

        using HttpResponseMessage? exported = await FollowerProcess.PostOrDieAsync(client, "/api/import", request, Token);
        if (follower.HasExited || exported is null)
        {
            return await follower.WaitForExitAsync(TimeSpan.FromSeconds(20), Token) && follower.ExitCode != 0;
        }

        exported.IsSuccessStatusCode.ShouldBeTrue(await exported.Content.ReadAsStringAsync(Token));
        using HttpResponseMessage? committed = await FollowerProcess.PostOrDieAsync(
            client,
            "/api/import/commit",
            new JsonObject { ["email"] = HeldEmail },
            Token);
        _ = committed;
        return await follower.WaitForExitAsync(TimeSpan.FromSeconds(20), Token) && follower.ExitCode != 0;
    }
}
