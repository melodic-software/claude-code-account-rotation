using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>
/// Post-swap state-file reconciliation record held until
/// <c>oauthAccount</c> and <c>hasCompletedOnboarding</c> have been written.
/// Contains fingerprints and account metadata only, never raw tokens.
/// </summary>
internal sealed record PeerV2PendingPatch(
    AccountEmail Email,
    SideName Side,
    RefreshTokenFingerprint IncomingFingerprint,
    JsonObject IncomingAccount,
    AccountEmail? Outgoing)
{
    public MachineId Caller { get; init; }

    public RefreshTokenFingerprint? OutgoingFingerprint { get; init; }

    public JsonObject? OutgoingAccount { get; init; }

    public bool Swapped { get; init; }
}

/// <summary>
/// Persists <see cref="PeerV2PendingPatch"/> at
/// <c>&lt;appdata&gt;/state/peer-v2-pending-patch.json</c> so a post-swap
/// state-file patch survives transient I/O failures and process restarts.
/// </summary>
internal sealed class PeerV2PendingPatchStore
{
    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;

    public PeerV2PendingPatchStore(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), "state", "peer-v2-pending-patch.json");
    }

    public bool Exists => File.Exists(_path);

    public async Task WriteAsync(PeerV2PendingPatch pending, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pending);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(Document.From(pending), _serializerOptions);
        await AtomicBytesFile.WriteAsync(_path, bytes, cancellationToken);
    }

    public async Task<PeerV2PendingPatch?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return null;
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
        return JsonSerializer.Deserialize<Document>(bytes, _serializerOptions)?.ToPending();
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_path))
        {
            await AtomicBytesFile.DeleteWithRetryAsync(_path, cancellationToken);
        }
    }

    private sealed class Document
    {
        public string? Caller { get; set; }

        public string Email { get; set; } = string.Empty;

        public string Side { get; set; } = string.Empty;

        public string IncomingFingerprint { get; set; } = string.Empty;

        public JsonObject IncomingAccount { get; set; } = [];

        public string? Outgoing { get; set; }

        public string? OutgoingFingerprint { get; set; }

        public JsonObject? OutgoingAccount { get; set; }

        public bool Swapped { get; set; }

        public static Document From(PeerV2PendingPatch pending) => new()
        {
            Caller = string.IsNullOrWhiteSpace(pending.Caller.Value) ? null : pending.Caller.Value,
            Email = pending.Email.Value,
            Side = pending.Side.Value,
            IncomingFingerprint = pending.IncomingFingerprint.Sha256Hex,
            IncomingAccount = pending.IncomingAccount.DeepClone().AsObject(),
            Outgoing = pending.Outgoing?.Value,
            OutgoingFingerprint = pending.OutgoingFingerprint?.Sha256Hex,
            OutgoingAccount = pending.OutgoingAccount?.DeepClone().AsObject(),
            Swapped = pending.Swapped,
        };

        public PeerV2PendingPatch ToPending() => new(
            new AccountEmail(Email),
            new SideName(Side),
            new RefreshTokenFingerprint(IncomingFingerprint),
            IncomingAccount.DeepClone().AsObject(),
            Outgoing is null ? null : new AccountEmail(Outgoing))
        {
            Caller = string.IsNullOrWhiteSpace(Caller)
                ? default
                : MachineId.Parse(Caller).Match(static parsed => parsed, static _ => default),
            OutgoingFingerprint = OutgoingFingerprint is null ? null : new RefreshTokenFingerprint(OutgoingFingerprint),
            OutgoingAccount = OutgoingAccount?.DeepClone().AsObject(),
            Swapped = Swapped,
        };
    }
}

/// <summary>
/// Durable completion receipt for a committed peer-v2 credential import.
/// Contains fingerprints and account metadata only, never raw tokens.
/// </summary>
internal sealed record PeerV2ImportReceipt(
    MachineId Caller,
    AccountEmail Email,
    SideName Side,
    RefreshTokenFingerprint IncomingFingerprint,
    AccountEmail? Outgoing,
    RefreshTokenFingerprint? OutgoingFingerprint,
    JsonObject? OutgoingAccount,
    DateTimeOffset CompletedAt);

/// <summary>
/// Persists a bounded log of committed peer-v2 imports at
/// <c>&lt;appdata&gt;/state/peer-v2-import-receipts.json</c> so reconciliation
/// still sees a completed hand-off after the target switches away or restarts.
/// </summary>
internal sealed class PeerV2ImportReceiptStore
{
    private const int MaxReceiptsPerCaller = 16;
    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;

    public PeerV2ImportReceiptStore(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), "state", "peer-v2-import-receipts.json");
    }

    public async Task RecordAsync(PeerV2ImportReceipt receipt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        Core.Result<List<PeerV2ImportReceipt>, string> loaded = await ReadAllAsync(cancellationToken);
        if (loaded.IsFailure)
        {
            throw new IOException(loaded.Error);
        }

        List<PeerV2ImportReceipt> receipts = loaded.Value;
        receipts.RemoveAll(existing =>
            existing.Caller == receipt.Caller
            && existing.Email == receipt.Email
            && existing.Side == receipt.Side
            && existing.IncomingFingerprint == receipt.IncomingFingerprint);
        receipts.Add(receipt);

        int callerCount = receipts.Count(existing => existing.Caller == receipt.Caller);
        if (callerCount > MaxReceiptsPerCaller)
        {
            int toDrop = callerCount - MaxReceiptsPerCaller;
            for (int index = 0; index < receipts.Count && toDrop > 0;)
            {
                if (receipts[index].Caller == receipt.Caller)
                {
                    receipts.RemoveAt(index);
                    toDrop--;
                }
                else
                {
                    index++;
                }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new ReceiptListDocument { Receipts = [.. receipts.Select(ReceiptDocument.From)] },
            _serializerOptions);
        await AtomicBytesFile.WriteAsync(_path, bytes, cancellationToken);
    }

    public async Task<Core.Result<Core.Unit, string>> RemoveAsync(
        MachineId caller,
        AccountEmail email,
        SideName side,
        RefreshTokenFingerprint fingerprint,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return Core.Result<Core.Unit, string>.Success(Core.Unit.Value);
        }

        Core.Result<List<PeerV2ImportReceipt>, string> loaded = await ReadAllAsync(cancellationToken);
        if (loaded.IsFailure)
        {
            return Core.Result<Core.Unit, string>.Failure(loaded.Error);
        }

        List<PeerV2ImportReceipt> receipts = loaded.Value;
        int removed = receipts.RemoveAll(existing =>
            existing.Caller == caller
            && existing.Email == email
            && existing.Side == side
            && existing.IncomingFingerprint == fingerprint);
        if (removed == 0)
        {
            return Core.Result<Core.Unit, string>.Success(Core.Unit.Value);
        }

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(
            new ReceiptListDocument { Receipts = [.. receipts.Select(ReceiptDocument.From)] },
            _serializerOptions);
        await AtomicBytesFile.WriteAsync(_path, bytes, cancellationToken);
        return Core.Result<Core.Unit, string>.Success(Core.Unit.Value);
    }

    public async Task<Core.Result<PeerV2ImportReceipt?, string>> FindAsync(
        MachineId caller,
        AccountEmail email,
        SideName side,
        RefreshTokenFingerprint? fingerprint,
        CancellationToken cancellationToken)
    {
        Core.Result<List<PeerV2ImportReceipt>, string> loaded = await ReadAllAsync(cancellationToken);
        if (loaded.IsFailure)
        {
            return Core.Result<PeerV2ImportReceipt?, string>.Failure(loaded.Error);
        }

        List<PeerV2ImportReceipt> receipts = loaded.Value;
        if (fingerprint is RefreshTokenFingerprint wantedFp)
        {
            for (int index = receipts.Count - 1; index >= 0; index--)
            {
                PeerV2ImportReceipt item = receipts[index];
                if (item.Caller == caller
                    && item.Email == email
                    && item.Side == side
                    && item.IncomingFingerprint == wantedFp)
                {
                    return Core.Result<PeerV2ImportReceipt?, string>.Success(item);
                }
            }

            return Core.Result<PeerV2ImportReceipt?, string>.Success(null);
        }

        for (int index = receipts.Count - 1; index >= 0; index--)
        {
            PeerV2ImportReceipt item = receipts[index];
            if (item.Caller == caller && item.Side == side)
            {
                return Core.Result<PeerV2ImportReceipt?, string>.Success(item.Email == email ? item : null);
            }
        }

        return Core.Result<PeerV2ImportReceipt?, string>.Success(null);
    }

    internal async Task<Core.Result<List<PeerV2ImportReceipt>, string>> ReadAllAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
        {
            return Core.Result<List<PeerV2ImportReceipt>, string>.Success([]);
        }

        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
            ReceiptListDocument? doc = JsonSerializer.Deserialize<ReceiptListDocument>(bytes, _serializerOptions);
            if (doc?.Receipts is null)
            {
                return Core.Result<List<PeerV2ImportReceipt>, string>.Failure("peer-v2 import receipt file is malformed");
            }

            List<PeerV2ImportReceipt> parsed = [];
            foreach (ReceiptDocument item in doc.Receipts)
            {
                if (item.TryToReceipt() is not PeerV2ImportReceipt receipt)
                {
                    return Core.Result<List<PeerV2ImportReceipt>, string>.Failure("peer-v2 import receipt file contains a malformed entry");
                }

                parsed.Add(receipt);
            }

            return Core.Result<List<PeerV2ImportReceipt>, string>.Success(parsed);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return Core.Result<List<PeerV2ImportReceipt>, string>.Failure("could not read peer-v2 import receipts: " + exception.Message);
        }
    }

    private sealed class ReceiptListDocument
    {
        public List<ReceiptDocument> Receipts { get; set; } = [];
    }

    private sealed class ReceiptDocument
    {
        public string Caller { get; set; } = string.Empty;

        public string Email { get; set; } = string.Empty;

        public string Side { get; set; } = string.Empty;

        public string IncomingFingerprint { get; set; } = string.Empty;

        public string? Outgoing { get; set; }

        public string? OutgoingFingerprint { get; set; }

        public JsonObject? OutgoingAccount { get; set; }

        public DateTimeOffset CompletedAt { get; set; }

        public static ReceiptDocument From(PeerV2ImportReceipt receipt) => new()
        {
            Caller = receipt.Caller.Value,
            Email = receipt.Email.Value,
            Side = receipt.Side.Value,
            IncomingFingerprint = receipt.IncomingFingerprint.Sha256Hex,
            Outgoing = receipt.Outgoing?.Value,
            OutgoingFingerprint = receipt.OutgoingFingerprint?.Sha256Hex,
            OutgoingAccount = receipt.OutgoingAccount?.DeepClone().AsObject(),
            CompletedAt = receipt.CompletedAt,
        };

        public PeerV2ImportReceipt? TryToReceipt()
        {
            Core.Result<MachineId, string> caller = MachineId.Parse(Caller);
            Core.Result<AccountEmail, string> email = AccountEmail.Parse(Email);
            if (caller.IsFailure || email.IsFailure || string.IsNullOrWhiteSpace(Side) || string.IsNullOrWhiteSpace(IncomingFingerprint))
            {
                return null;
            }

            AccountEmail? outgoing = string.IsNullOrWhiteSpace(Outgoing)
                ? null
                : AccountEmail.Parse(Outgoing).Match(static ok => (AccountEmail?)ok, static _ => null);
            return new PeerV2ImportReceipt(
                caller.Value,
                email.Value,
                new SideName(Side),
                new RefreshTokenFingerprint(IncomingFingerprint),
                outgoing,
                string.IsNullOrWhiteSpace(OutgoingFingerprint) ? null : new RefreshTokenFingerprint(OutgoingFingerprint),
                OutgoingAccount?.DeepClone().AsObject(),
                CompletedAt);
        }
    }
}
