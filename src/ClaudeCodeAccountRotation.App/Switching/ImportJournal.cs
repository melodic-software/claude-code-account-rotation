using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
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

internal sealed class ImportJournal
{
    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _journalPath;
    private readonly string _lastImportPath;

    public ImportJournal(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        string state = Path.Combine(Path.GetFullPath(appDataDirectory), "state");
        _journalPath = Path.Combine(state, "import-journal.json");
        _lastImportPath = Path.Combine(state, "last-import.json");
    }

    public async Task WriteAsync(ImportJournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(_journalPath)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(JournalDocument.From(entry), _serializerOptions);
        await AtomicBytesFile.WriteAsync(_journalPath, bytes, cancellationToken);
    }

    public async Task<ImportJournalEntry?> ReadOpenAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_journalPath))
        {
            return null;
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_journalPath, cancellationToken);
        return JsonSerializer.Deserialize<JournalDocument>(bytes, _serializerOptions)?.ToEntry();
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_journalPath))
        {
            await AtomicBytesFile.DeleteWithRetryAsync(_journalPath, cancellationToken);
        }
    }

    public async Task WriteLastImportAsync(LastImportEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(_lastImportPath)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(LastImportDocument.From(entry), _serializerOptions);
        await AtomicBytesFile.WriteAsync(_lastImportPath, bytes, cancellationToken);
    }

    public async Task ClearLastImportAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_lastImportPath))
        {
            await AtomicBytesFile.DeleteWithRetryAsync(_lastImportPath, cancellationToken);
        }
    }

    public async Task<LastImportEntry?> ReadLastImportAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_lastImportPath))
        {
            return null;
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_lastImportPath, cancellationToken);
        return JsonSerializer.Deserialize<LastImportDocument>(bytes, _serializerOptions)?.ToEntry();
    }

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
