using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed class ImportCrashInjectionTests : IDisposable
{
    private const string OutgoingEmail = "a@example.com";
    private const string IncomingEmail = "b@example.com";

    private readonly FollowerRoots _roots = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static MatrixTheoryData<ImportStep, bool, bool> Checkpoints =>
        new(Enum.GetValues<ImportStep>(), [false, true], [false, true]);

    public void Dispose() => _roots.Dispose();

    [Theory]
    [MemberData(nameof(Checkpoints))]
    public async Task RestartAtEachJournalBoundaryPreservesBothSides(ImportStep step, bool beforeWrite, bool release)
    {
        (ImportRequest request, RefreshTokenFingerprint outgoing) = await SeedAsync(release);

        async Task RestartAsync()
        {
            using CredentialMutationGate gate = new();
            using FollowerImport restarted = _roots.Follower(gate: gate);
            ImportStatus status = await restarted.StatusAsync(Token);
            await VerifyRecoveryAsync(request, outgoing, step, status.Imported, status.LiveAccount?.Email?.Value);
        }

        var journal = new InterruptedJournal(_roots.AppData, step, beforeWrite, RestartAsync);
        using FollowerImport follower = _roots.Follower(journal: journal);
        InvalidOperationException stopped = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            (await follower.ImportAsync(request, Token)).IsSuccess.ShouldBeTrue();
            await follower.CommitAsync(request.Email, Token);
        });
        stopped.ShouldBeSameAs(journal.Interruption);
    }

    [Theory]
    [InlineData(ImportStep.Exported, false)]
    [InlineData(ImportStep.Exported, true)]
    [InlineData(ImportStep.Swapped, false)]
    [InlineData(ImportStep.Swapped, true)]
    public async Task KilledFollowerRecoversAcrossTheSwap(ImportStep step, bool release)
    {
        (ImportRequest request, RefreshTokenFingerprint outgoing) = await SeedAsync(release);
        string config = _roots.WriteConfig();
        string injection = step == ImportStep.Swapped ? step + ":before-journal" : step.ToString();
        JsonObject body = new()
        {
            ["email"] = request.Email.Value,
            ["fingerprint"] = request.Fingerprint.Sha256Hex,
            ["exportPath"] = request.ExportPath,
            ["claimedPath"] = request.ClaimedPath,
            ["account"] = request.Account,
        };
        (await FollowerProcess.RunUntilTheCrashAsync(config, injection, body, Token)).ShouldBeTrue(injection);

        await using FollowerProcess restarted = await FollowerProcess.StartAsync(config, failAfterStep: null, Token);
        using HttpClient client = restarted.Client();
        string json = await client.GetStringAsync(new Uri("/api/import-status", UriKind.Relative), Token);
        JsonNode status = JsonNode.Parse(json)!;
        await VerifyRecoveryAsync(request, outgoing, step, status["imported"]!.GetValue<bool>(),
            status["liveAccountBlock"]?["emailAddress"]?.GetValue<string>());
    }

    private async Task<(ImportRequest Request, RefreshTokenFingerprint Outgoing)> SeedAsync(bool release)
    {
        RefreshTokenFingerprint outgoing = await _roots.WriteLiveAsync(OutgoingEmail, "refresh-a", Token);
        ImportRequest request = release
            ? _roots.ReleaseRequest(OutgoingEmail, outgoing)
            : _roots.Request(IncomingEmail, await _roots.WriteClaimedAsync(IncomingEmail, "refresh-b", Token), OutgoingEmail);
        return (request, outgoing);
    }

    private async Task VerifyRecoveryAsync(
        ImportRequest request, RefreshTokenFingerprint outgoing, ImportStep step, bool imported, string? liveEmail)
    {
        bool swapped = step is ImportStep.Swapped or ImportStep.Released or ImportStep.Patched;
        imported.ShouldBe(swapped);
        if (swapped)
        {
            (await FollowerRoots.FingerprintOfAsync(request.ExportPath, Token)).ShouldBe(outgoing);
            if (request.IsRelease)
            {
                File.Exists(_roots.LivePath).ShouldBeFalse();
                liveEmail.ShouldBeNull();
            }
            else
            {
                File.Exists(request.ClaimedPath).ShouldBeFalse();
                liveEmail.ShouldBe(IncomingEmail);
            }
        }
        else
        {
            (await FollowerRoots.FingerprintOfAsync(_roots.LivePath, Token)).ShouldBe(outgoing);
            File.Exists(request.ExportPath).ShouldBeFalse();
            liveEmail.ShouldBe(OutgoingEmail);
        }

        if (request.ClaimedPath is string claimed)
        {
            (await FollowerRoots.FingerprintOfAsync(swapped ? _roots.LivePath : claimed, Token)).ShouldBe(request.Fingerprint);
            (await _roots.NonStagingFilesHoldingAsync(request.Fingerprint, Token)).ShouldHaveSingleItem();
        }

        File.Exists(_roots.StagingPath).ShouldBeFalse();
        (await _roots.Journal().ReadOpenAsync(Token)).ShouldBeNull();
        (await _roots.NonStagingFilesHoldingAsync(outgoing, Token)).ShouldHaveSingleItem();
    }

    private sealed class InterruptedJournal(string directory, ImportStep step, bool beforeWrite, Func<Task> restart)
        : ImportJournal(directory)
    {
        public InvalidOperationException Interruption { get; } = new("Interrupted at the journal boundary");

        public override async Task WriteAsync(ImportJournalEntry entry, CancellationToken cancellationToken)
        {
            if (entry.StepReached != step || !beforeWrite)
            {
                await base.WriteAsync(entry, cancellationToken);
            }

            if (entry.StepReached == step)
            {
                await restart();
                throw Interruption;
            }
        }
    }
}
