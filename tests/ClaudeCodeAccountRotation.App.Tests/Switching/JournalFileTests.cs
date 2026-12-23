using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

/// <summary>The exact name and text of every file an open transaction leaves for the next start, which may be another version.</summary>
public sealed class JournalFileTests : IDisposable
{
    private const string At = "2026-12-01T10:00:00+00:00";
    private static readonly string _a = new('a', 64);
    private static readonly string _b = new('b', 64);
    private readonly string _appData = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_appData))
        {
            Directory.Delete(_appData, recursive: true);
        }
    }

    [Fact]
    public async Task EveryJournalKeepsItsFileNameAndText()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        AccountEmail incoming = new("in@example.com");
        AccountEmail outgoing = new("out@example.com");
        RefreshTokenFingerprint a = new(_a);
        RefreshTokenFingerprint b = new(_b);
        var at = DateTimeOffset.Parse(At, System.Globalization.CultureInfo.InvariantCulture);
        JsonObject block = new() { ["emailAddress"] = "out@example.com" };

        SwitchJournal local = new(_appData);
        await local.WriteAsync(new SwitchJournalEntry(null, null, null, incoming, a, "/p/in", SwitchStep.Parked, at), token);
        WslSwitchJournal wsl = new(_appData);
        await wsl.WriteAsync(new WslSwitchJournalEntry(SideName.Wsl, null, null, null, outgoing, b, "/p/out", WslSwitchStep.Claimed, at, block), token);
        RemoteSwitchJournal remote = new(_appData);
        await remote.WriteAsync(
            new RemoteSwitchJournalEntry(new TargetId(MachineId.Parse("desktop-01").Value, SideName.Windows), new RemoteSwitchSlotRef(incoming, a, "/p/in"), null, WslSwitchStep.Claimed, at),
            token);
        ImportJournal import = new(_appData);
        await import.WriteAsync(new ImportJournalEntry(incoming, a, "/m/in", "/m/out", outgoing, b, null, block, ImportStep.Swapped, at), token);
        await import.WriteLastImportAsync(new LastImportEntry(incoming, a, null, null, null, at), token);
        PeerV2PendingPatchStore pending = new(_appData);
        await pending.WriteAsync(new PeerV2PendingPatch(incoming, SideName.Windows, a, [], null), token);

        (await FilesAsync(token)).ShouldBe(
        [
            $$"""import-journal.json {"Incoming":"in@example.com","IncomingFingerprint":"{{_a}}","ClaimedPath":"/m/in","ExportPath":"/m/out","Outgoing":"out@example.com","OutgoingFingerprint":"{{_b}}","OutgoingAccount":{"emailAddress":"out@example.com"},"StepReached":"Swapped","StartedAt":"{{At}}"}""",
            $$"""last-import.json {"Incoming":"in@example.com","IncomingFingerprint":"{{_a}}","CompletedAt":"{{At}}"}""",
            $$"""peer-v2-pending-patch.json {"Email":"in@example.com","Side":"windows","IncomingFingerprint":"{{_a}}","IncomingAccount":{},"Swapped":false}""",
            $$"""remote-switch-journal.json {"Machine":"desktop-01","Side":"windows","Incoming":{"Email":"in@example.com","Fingerprint":"{{_a}}","FolderPath":"/p/in"},"StepReached":"Claimed","StartedAt":"{{At}}"}""",
            $$"""switch-journal.json {"Incoming":"in@example.com","IncomingFingerprint":"{{_a}}","IncomingFolderPath":"/p/in","StepReached":"Parked","StartedAt":"{{At}}"}""",
            $$$"""wsl-switch-journal.json {"Side":"wsl","Outgoing":"out@example.com","OutgoingFingerprint":"{{{_b}}}","OutgoingFolderPath":"/p/out","StepReached":"Claimed","StartedAt":"{{{At}}}","OutgoingAccount":{"emailAddress":"out@example.com"}}""",
        ]);

        await local.ClearAsync(token);
        await wsl.ClearAsync(token);
        await remote.ClearAsync(token);
        await import.ClearAsync(token);
        await import.ClearLastImportAsync(token);
        await pending.ClearAsync(token);
        (await FilesAsync(token)).ShouldBeEmpty();
    }

    private async Task<string[]> FilesAsync(CancellationToken cancellationToken)
    {
        List<string> files = [];
        foreach (string path in Directory.GetFiles(Path.Combine(_appData, "state")).Order(StringComparer.Ordinal))
        {
            files.Add(Path.GetFileName(path) + " " + await File.ReadAllTextAsync(path, cancellationToken));
        }

        return [.. files];
    }
}
