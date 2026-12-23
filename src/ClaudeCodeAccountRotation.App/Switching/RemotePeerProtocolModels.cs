using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>Wire DTOs and AAD builders for <c>/api/peer/v2/*</c> protocol exchanges.</summary>
internal static class PeerV2Protocol
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] ImportAad(string email, string side, string fingerprint) =>
        Encoding.UTF8.GetBytes("peer-v2-import:" + email + ":" + side + ":" + fingerprint);

    public static byte[] ExportAad(string email, string side, string fingerprint) =>
        Encoding.UTF8.GetBytes("peer-v2-export:" + email + ":" + side + ":" + fingerprint);

    /// <summary>The account an optional wire field names, or null when it is blank or not an address.</summary>
    public static AccountEmail? EmailOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : AccountEmail.Parse(value).Match(static parsed => (AccountEmail?)parsed, static _ => null);

    /// <summary>A copy of <paramref name="block"/> when it names <paramref name="expectedEmail"/>, otherwise null.</summary>
    public static JsonObject? AccountBlockNaming(JsonObject? block, AccountEmail? expectedEmail)
    {
        if (block is null || expectedEmail is null)
        {
            return null;
        }

        try
        {
            return OAuthAccountBlock.FromJson(block).Email == expectedEmail
                ? block.DeepClone().AsObject()
                : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public static SealedPayloadWire ToWire(SealedPeerPayload payload) => new(
        payload.KeyId,
        Convert.ToBase64String(payload.Nonce.Span),
        Convert.ToBase64String(payload.Ciphertext.Span),
        Convert.ToBase64String(payload.Tag.Span));

    public static Result<SealedPeerPayload, string> FromWire(SealedPayloadWire? wire)
    {
        if (wire is null
            || string.IsNullOrWhiteSpace(wire.KeyId)
            || string.IsNullOrWhiteSpace(wire.Nonce)
            || string.IsNullOrWhiteSpace(wire.Ciphertext)
            || string.IsNullOrWhiteSpace(wire.Tag))
        {
            return Result<SealedPeerPayload, string>.Failure("sealed payload is missing required fields");
        }

        try
        {
            return Result<SealedPeerPayload, string>.Success(new SealedPeerPayload(
                wire.KeyId,
                Convert.FromBase64String(wire.Nonce),
                Convert.FromBase64String(wire.Ciphertext),
                Convert.FromBase64String(wire.Tag)));
        }
        catch (FormatException)
        {
            return Result<SealedPeerPayload, string>.Failure("sealed payload contains invalid Base64");
        }
    }

    internal sealed record SealedPayloadWire(string KeyId, string Nonce, string Ciphertext, string Tag);

    internal sealed class PeerV2DashboardView
    {
        public int ProtocolVersion { get; set; }

        public string AppVersion { get; set; } = string.Empty;

        public string MachineId { get; set; } = string.Empty;

        public string MachineLabel { get; set; } = string.Empty;

        public string MachineRole { get; set; } = string.Empty;

        public IReadOnlyList<PeerV2SideView> Sides { get; set; } = [];
    }

    internal sealed class PeerV2SideView
    {
        public string Side { get; set; } = string.Empty;

        public bool Online { get; set; }

        public string? LiveAccount { get; set; }

        public string? LiveFingerprint { get; set; }

        public JsonObject? LiveAccountBlock { get; set; }

        public string? Detail { get; set; }
    }

    internal sealed class PeerV2ImportRequestBody
    {
        public string? Email { get; set; }

        public string? TargetSide { get; set; }

        public string? Fingerprint { get; set; }

        public JsonObject? Account { get; set; }

        public SealedPayloadWire? SealedCredentials { get; set; }
    }

    internal sealed class PeerV2ImportAnswerView
    {
        public string? Outgoing { get; set; }

        public string? ExportedFingerprint { get; set; }

        public JsonObject? OutgoingAccount { get; set; }

        public SealedPayloadWire? SealedExport { get; set; }

        public bool AlreadyImported { get; set; }
    }

    internal sealed class PeerV2CommitBody
    {
        public string? Email { get; set; }

        public string? TargetSide { get; set; }
    }

    internal sealed class PeerV2CommitResultView
    {
        public string? Outgoing { get; set; }

        public string? OutgoingFingerprint { get; set; }

        public JsonObject? OutgoingAccount { get; set; }

        public bool AlreadyImported { get; set; }
    }

    internal sealed class PeerV2ImportStatusView
    {
        public bool Imported { get; set; }

        public string? JournalStep { get; set; }

        public string? LiveFingerprint { get; set; }

        public JsonObject? LiveAccountBlock { get; set; }

        public string Detail { get; set; } = string.Empty;
    }

    internal sealed class PeerV2DrainTokenBody
    {
        public string? Token { get; set; }
    }
}
