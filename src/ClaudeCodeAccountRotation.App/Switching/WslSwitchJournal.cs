using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record WslSwitchJournalEntry(
    SideName Side,
    AccountEmail? Incoming,
    RefreshTokenFingerprint? IncomingFingerprint,
    string? IncomingFolderPath,
    AccountEmail? Outgoing,
    RefreshTokenFingerprint? OutgoingFingerprint,
    string? OutgoingFolderPath,
    WslSwitchStep StepReached,
    DateTimeOffset StartedAt,
    JsonObject? OutgoingAccount = null,
    AccountEmail? LoggedOut = null)
{
    public bool IsRelease => Incoming is null;

    public AccountEmail Subject => (Incoming ?? Outgoing ?? LoggedOut)!.Value;
}

internal sealed class WslSwitchJournal
{
    private readonly JournalFile _file;

    public WslSwitchJournal(string appDataDirectory) =>
        _file = new JournalFile(appDataDirectory, "wsl-switch-journal.json");

    public Task WriteAsync(WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _file.WriteAsync(JournalDocument.From(entry), cancellationToken);
    }

    public async Task<WslSwitchJournalEntry?> ReadOpenAsync(CancellationToken cancellationToken) =>
        (await _file.ReadAsync<JournalDocument>(cancellationToken))?.ToEntry();

    public Task ClearAsync(CancellationToken cancellationToken) => _file.ClearAsync(cancellationToken);

    private sealed record JournalDocument(
        string Side,
        string? Incoming,
        string? IncomingFingerprint,
        string? IncomingFolderPath,
        string? Outgoing,
        string? OutgoingFingerprint,
        string? OutgoingFolderPath,
        WslSwitchStep StepReached,
        DateTimeOffset StartedAt,
        JsonObject? OutgoingAccount,
        string? LoggedOut = null)
    {
        public static JournalDocument From(WslSwitchJournalEntry entry) => new(
            entry.Side.Value,
            entry.Incoming?.Value,
            entry.IncomingFingerprint?.Sha256Hex,
            entry.IncomingFolderPath,
            entry.Outgoing?.Value,
            entry.OutgoingFingerprint?.Sha256Hex,
            entry.OutgoingFolderPath,
            entry.StepReached,
            entry.StartedAt,
            entry.OutgoingAccount?.DeepClone().AsObject(),
            entry.LoggedOut?.Value);

        public WslSwitchJournalEntry ToEntry() => new(
            new SideName(Side),
            Incoming is null ? null : new AccountEmail(Incoming),
            IncomingFingerprint is null ? null : new RefreshTokenFingerprint(IncomingFingerprint),
            IncomingFolderPath,
            Outgoing is null ? null : new AccountEmail(Outgoing),
            OutgoingFingerprint is null ? null : new RefreshTokenFingerprint(OutgoingFingerprint),
            OutgoingFolderPath,
            StepReached,
            StartedAt,
            OutgoingAccount,
            LoggedOut is null ? null : new AccountEmail(LoggedOut));
    }
}
