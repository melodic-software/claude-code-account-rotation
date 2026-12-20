using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Security;

/// <summary>
/// Public signing and key-agreement bundle for a peer machine, with a
/// deterministic SHA-256 key identifier derived from both SPKI keys.
/// </summary>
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

/// <summary>
/// Per-machine NIST P-256 signing and ECDH private keys. Private key bytes
/// are never logged and are cleared when disposed.
/// </summary>
internal sealed class PeerKeyMaterial : IDisposable
{
    private readonly ECDsa _signing;
    private readonly ECDiffieHellman _encryption;
    private bool _disposed;

    private PeerKeyMaterial(ECDsa signing, ECDiffieHellman encryption)
    {
        _signing = signing;
        _encryption = encryption;
        PublicBundle = PeerPublicKeyBundle.FromSpkiBytes(
            signing.ExportSubjectPublicKeyInfo(),
            encryption.ExportSubjectPublicKeyInfo());
    }

    public PeerPublicKeyBundle PublicBundle { get; }

    public static PeerKeyMaterial Generate()
    {
        var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var encryption = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            return new PeerKeyMaterial(signing, encryption);
        }
        catch
        {
            signing.Dispose();
            throw;
        }
    }

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership of PeerKeyMaterial is transferred to the caller on Success; signing and encryption are disposed on every failure path.")]
    public static Result<PeerKeyMaterial, string> FromPkcs8(ReadOnlySpan<byte> signingPkcs8, ReadOnlySpan<byte> encryptionPkcs8)
    {
        ECDsa? signing = null;
        ECDiffieHellman? encryption = null;
        try
        {
            signing = ECDsa.Create();
            signing.ImportPkcs8PrivateKey(signingPkcs8, out int signingRead);
            if (signingRead != signingPkcs8.Length || !PeerPublicKeyBundle.IsNistP256(signing.ExportParameters(includePrivateParameters: false).Curve))
            {
                return Result<PeerKeyMaterial, string>.Failure("signing private key must be NIST P-256 PKCS#8");
            }

            encryption = ECDiffieHellman.Create();
            encryption.ImportPkcs8PrivateKey(encryptionPkcs8, out int encryptionRead);
            if (encryptionRead != encryptionPkcs8.Length || !PeerPublicKeyBundle.IsNistP256(encryption.ExportParameters(includePrivateParameters: false).Curve))
            {
                return Result<PeerKeyMaterial, string>.Failure("encryption private key must be NIST P-256 PKCS#8");
            }

            PeerKeyMaterial owned = new(signing, encryption);
            signing = null;
            encryption = null;
            return Result<PeerKeyMaterial, string>.Success(owned);
        }
        catch (CryptographicException)
        {
            return Result<PeerKeyMaterial, string>.Failure("peer private key material could not be parsed");
        }
        finally
        {
            signing?.Dispose();
            encryption?.Dispose();
        }
    }

    public byte[] SignData(ReadOnlySpan<byte> message)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _signing.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public byte[] DeriveSharedSecret(ECDiffieHellmanPublicKey peerEphemeralPublicKey)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _encryption.DeriveRawSecretAgreement(peerEphemeralPublicKey);
    }

    public (byte[] SigningPkcs8, byte[] EncryptionPkcs8) ExportPkcs8()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return (_signing.ExportPkcs8PrivateKey(), _encryption.ExportPkcs8PrivateKey());
    }

    public X509Certificate2 CreateSelfSignedTlsCertificate(
        IPAddress? address,
        string? hostName,
        DateTimeOffset now)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CertificateRequest request = new("CN=ccar-mesh-peer", _signing, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")],
            critical: false));

        SubjectAlternativeNameBuilder san = new();
        if (address is not null)
        {
            san.AddIpAddress(address);
        }
        else if (!string.IsNullOrWhiteSpace(hostName))
        {
            san.AddDnsName(hostName);
        }
        else
        {
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
        }

        request.CertificateExtensions.Add(san.Build());

        using X509Certificate2 ephemeral = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(2));
        byte[] pfx = ephemeral.Export(X509ContentType.Pfx);
        try
        {
            X509KeyStorageFlags storageFlags = OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.DefaultKeySet
                : X509KeyStorageFlags.EphemeralKeySet;
            return X509CertificateLoader.LoadPkcs12(pfx, password: null, storageFlags);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _signing.Dispose();
        _encryption.Dispose();
    }
}
