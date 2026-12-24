using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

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

        JsonObject request = new()
        {
            ["email"] = HeldEmail,
            ["fingerprint"] = fa.Sha256Hex,
            ["exportPath"] = roots.ExportPath(HeldEmail),
        };
        bool killed = await FollowerProcess.CrashDuringImportAsync(configPath, injection, request, Token);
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
}
