using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record ImportJournalEntry(
    AccountEmail? Incoming,
    RefreshTokenFingerprint? IncomingFingerprint,
    string? ClaimedPath,
    string ExportPath,
    AccountEmail? Outgoing,
    RefreshTokenFingerprint? OutgoingFingerprint,
    JsonObject? IncomingAccount,
    JsonObject? OutgoingAccount,
    ImportStep StepReached,
    DateTimeOffset StartedAt,
    RefreshTokenFingerprint? RequestedFingerprint = null)
{
    public bool IsRelease => Incoming is null;

    public AccountEmail Subject => (Incoming ?? Outgoing)!.Value;
}

internal sealed record LastImportEntry(
    AccountEmail? Incoming,
    RefreshTokenFingerprint? IncomingFingerprint,
    AccountEmail? Outgoing,
    RefreshTokenFingerprint? OutgoingFingerprint,
    JsonObject? OutgoingAccount,
    DateTimeOffset CompletedAt,
    RefreshTokenFingerprint? RequestedFingerprint = null)
{
    public bool IsRelease => Incoming is null;

    public AccountEmail Subject => (Incoming ?? Outgoing)!.Value;
}

internal class ImportJournal
{
    private readonly JournalFile _journal;
    private readonly JournalFile _lastImport;

    public ImportJournal(string appDataDirectory)
    {
        _journal = new JournalFile(appDataDirectory, "import-journal.json");
        _lastImport = new JournalFile(appDataDirectory, "last-import.json");
    }

    public virtual Task WriteAsync(ImportJournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _journal.WriteAsync(JournalDocument.From(entry), cancellationToken);
    }

    public async Task<ImportJournalEntry?> ReadOpenAsync(CancellationToken cancellationToken) =>
        (await _journal.ReadAsync<JournalDocument>(cancellationToken))?.ToEntry();

    public Task ClearAsync(CancellationToken cancellationToken) => _journal.ClearAsync(cancellationToken);

    public Task WriteLastImportAsync(LastImportEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _lastImport.WriteAsync(LastImportDocument.From(entry), cancellationToken);
    }

    public Task ClearLastImportAsync(CancellationToken cancellationToken) => _lastImport.ClearAsync(cancellationToken);

    public async Task<LastImportEntry?> ReadLastImportAsync(CancellationToken cancellationToken) =>
        (await _lastImport.ReadAsync<LastImportDocument>(cancellationToken))?.ToEntry();

    private sealed record JournalDocument(
        string? Incoming,
        string? IncomingFingerprint,
        string? ClaimedPath,
        string ExportPath,
        string? Outgoing,
        string? OutgoingFingerprint,
        JsonObject? IncomingAccount,
        JsonObject? OutgoingAccount,
        ImportStep StepReached,
        DateTimeOffset StartedAt,
        string? RequestedFingerprint)
    {
        public static JournalDocument From(ImportJournalEntry entry) => new(
            entry.Incoming?.Value,
            entry.IncomingFingerprint?.Sha256Hex,
            entry.ClaimedPath,
            entry.ExportPath,
            entry.Outgoing?.Value,
            entry.OutgoingFingerprint?.Sha256Hex,
            entry.IncomingAccount?.DeepClone().AsObject(),
            entry.OutgoingAccount?.DeepClone().AsObject(),
            entry.StepReached,
            entry.StartedAt,
            entry.RequestedFingerprint?.Sha256Hex);

        public ImportJournalEntry ToEntry() => new(
            Incoming is null ? null : new AccountEmail(Incoming),
            IncomingFingerprint is null ? null : new RefreshTokenFingerprint(IncomingFingerprint),
            ClaimedPath,
            ExportPath,
            Outgoing is null ? null : new AccountEmail(Outgoing),
            OutgoingFingerprint is null ? null : new RefreshTokenFingerprint(OutgoingFingerprint),
            IncomingAccount,
            OutgoingAccount,
            StepReached,
            StartedAt,
            RequestedFingerprint is null ? null : new RefreshTokenFingerprint(RequestedFingerprint));
    }

    private sealed record LastImportDocument(
        string? Incoming,
        string? IncomingFingerprint,
        string? Outgoing,
        string? OutgoingFingerprint,
        JsonObject? OutgoingAccount,
        DateTimeOffset CompletedAt,
        string? RequestedFingerprint)
    {
        public static LastImportDocument From(LastImportEntry entry) => new(
            entry.Incoming?.Value,
            entry.IncomingFingerprint?.Sha256Hex,
            entry.Outgoing?.Value,
            entry.OutgoingFingerprint?.Sha256Hex,
            entry.OutgoingAccount?.DeepClone().AsObject(),
            entry.CompletedAt,
            entry.RequestedFingerprint?.Sha256Hex);

        public LastImportEntry ToEntry() => new(
            Incoming is null ? null : new AccountEmail(Incoming),
            IncomingFingerprint is null ? null : new RefreshTokenFingerprint(IncomingFingerprint),
            Outgoing is null ? null : new AccountEmail(Outgoing),
            OutgoingFingerprint is null ? null : new RefreshTokenFingerprint(OutgoingFingerprint),
            OutgoingAccount,
            CompletedAt,
            RequestedFingerprint is null ? null : new RefreshTokenFingerprint(RequestedFingerprint));
    }
}
