using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>Slot details for one half (incoming or outgoing) of a remote hand-off.</summary>
internal sealed record RemoteSwitchSlotRef(
    AccountEmail Email,
    RefreshTokenFingerprint Fingerprint,
    string FolderPath,
    JsonObject? AccountBlock = null);

/// <summary>
/// Leader journal entry for an in-flight network hand-off to a remote machine
/// and side. Stores fingerprints and slot references, never raw tokens.
/// </summary>
internal sealed record RemoteSwitchJournalEntry(
    TargetId Target,
    RemoteSwitchSlotRef Incoming,
    RemoteSwitchSlotRef? Outgoing,
    WslSwitchStep StepReached,
    DateTimeOffset StartedAt);

/// <summary>Persists <see cref="RemoteSwitchJournalEntry"/> at <c>&lt;appdata&gt;/state/remote-switch-journal.json</c>.</summary>
internal sealed class RemoteSwitchJournal
{
    private readonly JournalFile _file;

    public RemoteSwitchJournal(string appDataDirectory) =>
        _file = new JournalFile(appDataDirectory, "remote-switch-journal.json");

    public Task WriteAsync(RemoteSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _file.WriteAsync(Document.From(entry), cancellationToken);
    }

    public async Task<RemoteSwitchJournalEntry?> ReadOpenAsync(CancellationToken cancellationToken) =>
        (await _file.ReadAsync<Document>(cancellationToken))?.ToEntry();

    public Task ClearAsync(CancellationToken cancellationToken) => _file.ClearAsync(cancellationToken);

    private sealed class Document
    {
        public string Machine { get; set; } = string.Empty;

        public string Side { get; set; } = string.Empty;

        public SlotDocument Incoming { get; set; } = new();

        public SlotDocument? Outgoing { get; set; }

        public WslSwitchStep StepReached { get; set; }

        public DateTimeOffset StartedAt { get; set; }

        public static Document From(RemoteSwitchJournalEntry entry) => new()
        {
            Machine = entry.Target.Machine.Value,
            Side = entry.Target.Side.Value,
            Incoming = SlotDocument.From(entry.Incoming),
            Outgoing = entry.Outgoing is null ? null : SlotDocument.From(entry.Outgoing),
            StepReached = entry.StepReached,
            StartedAt = entry.StartedAt,
        };

        public RemoteSwitchJournalEntry ToEntry() => new(
            new TargetId(MachineId.Parse(Machine).Value, new SideName(Side)),
            Incoming.ToSlotRef(),
            Outgoing?.ToSlotRef(),
            StepReached,
            StartedAt);
    }

    private sealed class SlotDocument
    {
        public string Email { get; set; } = string.Empty;

        public string Fingerprint { get; set; } = string.Empty;

        public string FolderPath { get; set; } = string.Empty;

        public JsonObject? AccountBlock { get; set; }

        public static SlotDocument From(RemoteSwitchSlotRef slot) => new()
        {
            Email = slot.Email.Value,
            Fingerprint = slot.Fingerprint.Sha256Hex,
            FolderPath = slot.FolderPath,
            AccountBlock = slot.AccountBlock?.DeepClone().AsObject(),
        };

        public RemoteSwitchSlotRef ToSlotRef() => new(
            new AccountEmail(Email),
            new RefreshTokenFingerprint(Fingerprint),
            FolderPath,
            AccountBlock);
    }
}
