using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>How far a switch got before the journal was last written.</summary>
internal enum SwitchStep
{
    Planned,
    Parked,
    Unparked,
    Patched,
}

/// <summary>
/// The intent written before the first move: what is leaving, what is arriving,
/// and the step reached. Fingerprints, never tokens.
/// </summary>
internal sealed record SwitchJournalEntry(
    AccountEmail? Outgoing,
    RefreshTokenFingerprint? OutgoingFingerprint,
    string? OutgoingFolderPath,
    AccountEmail Incoming,
    RefreshTokenFingerprint IncomingFingerprint,
    string IncomingFolderPath,
    SwitchStep StepReached,
    DateTimeOffset StartedAt);

/// <summary>
/// <c>&lt;appdata&gt;/state/switch-journal.json</c>: present only while a switch
/// is in flight. A crash between moves leaves it behind, and startup
/// reconciliation reads it to finish or unwind the switch from the
/// fingerprints on disk.
/// </summary>
internal sealed class SwitchJournal
{
    private readonly JournalFile _file;

    public SwitchJournal(string appDataDirectory) =>
        _file = new JournalFile(appDataDirectory, "switch-journal.json");

    public Task WriteAsync(SwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _file.WriteAsync(JournalDocument.From(entry), cancellationToken);
    }

    public async Task<SwitchJournalEntry?> ReadOpenAsync(CancellationToken cancellationToken) =>
        (await _file.ReadAsync<JournalDocument>(cancellationToken))?.ToEntry();

    public Task ClearAsync(CancellationToken cancellationToken) => _file.ClearAsync(cancellationToken);

    /// <summary>The on-disk shape: primitives only, so the value types need no converters.</summary>
    private sealed record JournalDocument(
        string? Outgoing,
        string? OutgoingFingerprint,
        string? OutgoingFolderPath,
        string Incoming,
        string IncomingFingerprint,
        string IncomingFolderPath,
        SwitchStep StepReached,
        DateTimeOffset StartedAt)
    {
        public static JournalDocument From(SwitchJournalEntry entry) => new(
            entry.Outgoing?.Value,
            entry.OutgoingFingerprint?.Sha256Hex,
            entry.OutgoingFolderPath,
            entry.Incoming.Value,
            entry.IncomingFingerprint.Sha256Hex,
            entry.IncomingFolderPath,
            entry.StepReached,
            entry.StartedAt);

        public SwitchJournalEntry ToEntry() => new(
            Outgoing is null ? null : new AccountEmail(Outgoing),
            OutgoingFingerprint is null ? null : new RefreshTokenFingerprint(OutgoingFingerprint),
            OutgoingFolderPath,
            new AccountEmail(Incoming),
            new RefreshTokenFingerprint(IncomingFingerprint),
            IncomingFolderPath,
            StepReached,
            StartedAt);
    }
}
