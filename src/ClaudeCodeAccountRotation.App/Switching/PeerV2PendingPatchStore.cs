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
