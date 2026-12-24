using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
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
    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;

    public WslSwitchJournal(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), "state", "wsl-switch-journal.json");
    }

    public async Task WriteAsync(WslSwitchJournalEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(JournalDocument.From(entry), _serializerOptions);
        await AtomicBytesFile.WriteAsync(_path, bytes, cancellationToken);
    }

    public async Task<WslSwitchJournalEntry?> ReadOpenAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
        return JsonSerializer.Deserialize<JournalDocument>(bytes, _serializerOptions)?.ToEntry();
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_path))
        {
            await AtomicBytesFile.DeleteWithRetryAsync(_path, cancellationToken);
        }
    }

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
