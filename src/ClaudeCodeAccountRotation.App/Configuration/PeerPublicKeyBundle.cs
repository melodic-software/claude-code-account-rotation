using System.Security.Cryptography;
using System.Text;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Configuration;

internal sealed record PeerPublicKeyBundle(
    string SigningSpkiBase64,
    string EncryptionSpkiBase64,
    string KeyId)
{
    private const string WirePrefix = "v1:";

    public string ToPinnedString() => WirePrefix + SigningSpkiBase64 + "." + EncryptionSpkiBase64;

    public static PeerPublicKeyBundle FromSpkiBytes(ReadOnlySpan<byte> signingSpki, ReadOnlySpan<byte> encryptionSpki)
    {
        string signing = Convert.ToBase64String(signingSpki);
        string encryption = Convert.ToBase64String(encryptionSpki);
        return new PeerPublicKeyBundle(signing, encryption, ComputeKeyId(signing, encryption));
    }

    public static Result<PeerPublicKeyBundle, string> ParsePinned(string? pinned)
    {
        if (string.IsNullOrWhiteSpace(pinned))
        {
            return Result<PeerPublicKeyBundle, string>.Failure("pinnedPublicKey is required");
        }

        string trimmed = pinned.Trim();
        if (!trimmed.StartsWith(WirePrefix, StringComparison.Ordinal))
        {
            return Result<PeerPublicKeyBundle, string>.Failure("pinnedPublicKey must start with v1:");
        }

        string payload = trimmed[WirePrefix.Length..];
        int dot = payload.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0 || dot >= payload.Length - 1 || payload.IndexOf('.', dot + 1) >= 0)
        {
            return Result<PeerPublicKeyBundle, string>.Failure("pinnedPublicKey must contain signing and encryption SPKI keys separated by '.'");
        }

        string signingText = payload[..dot];
        string encryptionText = payload[(dot + 1)..];
        Result<byte[], string> signingBytes = DecodeBase64(signingText, "signing");
        if (signingBytes.IsFailure)
        {
            return Result<PeerPublicKeyBundle, string>.Failure(signingBytes.Error);
        }

        Result<byte[], string> encryptionBytes = DecodeBase64(encryptionText, "encryption");
        if (encryptionBytes.IsFailure)
        {
            return Result<PeerPublicKeyBundle, string>.Failure(encryptionBytes.Error);
        }

        Result<Unit, string> validated = ValidatePublicKeys(signingBytes.Value, encryptionBytes.Value);
        if (validated.IsFailure)
        {
            return Result<PeerPublicKeyBundle, string>.Failure(validated.Error);
        }

        return Result<PeerPublicKeyBundle, string>.Success(FromSpkiBytes(signingBytes.Value, encryptionBytes.Value));
    }

    internal static string ComputeKeyId(string signingSpkiBase64, string encryptionSpkiBase64)
    {
        byte[] input = Encoding.UTF8.GetBytes(signingSpkiBase64 + ":" + encryptionSpkiBase64);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static Result<byte[], string> DecodeBase64(string text, string label)
    {
        try
        {
            byte[] decoded = Convert.FromBase64String(text);
            return decoded.Length == 0
                ? Result<byte[], string>.Failure("pinnedPublicKey " + label + " key is empty")
                : Result<byte[], string>.Success(decoded);
        }
        catch (FormatException)
        {
            return Result<byte[], string>.Failure("pinnedPublicKey " + label + " key is not valid Base64");
        }
    }

    private static Result<Unit, string> ValidatePublicKeys(byte[] signingSpki, byte[] encryptionSpki)
    {
        try
        {
            using var signing = ECDsa.Create();
            signing.ImportSubjectPublicKeyInfo(signingSpki, out int signingRead);
            if (signingRead != signingSpki.Length || !IsNistP256(signing.ExportParameters(includePrivateParameters: false).Curve))
            {
                return Result<Unit, string>.Failure("pinnedPublicKey signing key must be a NIST P-256 SPKI key");
            }

            using var encryption = ECDiffieHellman.Create();
            encryption.ImportSubjectPublicKeyInfo(encryptionSpki, out int encryptionRead);
            if (encryptionRead != encryptionSpki.Length || !IsNistP256(encryption.ExportParameters(includePrivateParameters: false).Curve))
            {
                return Result<Unit, string>.Failure("pinnedPublicKey encryption key must be a NIST P-256 SPKI key");
            }

            return Result<Unit, string>.Success(Unit.Value);
        }
        catch (CryptographicException)
        {
            return Result<Unit, string>.Failure("pinnedPublicKey could not be imported as NIST P-256 SPKI keys");
        }
    }

    internal static bool IsNistP256(ECCurve curve) =>
        curve.Oid is not null
        && string.Equals(curve.Oid.Value, ECCurve.NamedCurves.nistP256.Oid.Value, StringComparison.Ordinal);
}
