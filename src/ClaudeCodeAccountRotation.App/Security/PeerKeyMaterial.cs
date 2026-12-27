using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Security;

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
        else if (string.IsNullOrWhiteSpace(hostName))
        {
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
        }
        else
        {
            san.AddDnsName(hostName);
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
