using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Security;

internal sealed class EcdsaEcdhPeerCrypto : IPeerCrypto
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int MaxSpkiLength = 256;

    private readonly Lazy<PeerKeyMaterial> _keys;
    private readonly RemotePeerRegistry? _registry;
    private readonly Dictionary<MachineId, PeerPublicKeyBundle>? _staticPinnedPeers;

    public EcdsaEcdhPeerCrypto(
        PeerKeyMaterial localKeys,
        IReadOnlyDictionary<MachineId, PeerPublicKeyBundle> pinnedPeers)
    {
        ArgumentNullException.ThrowIfNull(localKeys);
        ArgumentNullException.ThrowIfNull(pinnedPeers);
        _keys = new Lazy<PeerKeyMaterial>(localKeys);
        _staticPinnedPeers = new Dictionary<MachineId, PeerPublicKeyBundle>(pinnedPeers);
    }

    public EcdsaEcdhPeerCrypto(
        PeerKeyMaterial localKeys,
        RemotePeerRegistry registry)
        : this(new Lazy<PeerKeyMaterial>(localKeys), registry)
    {
        ArgumentNullException.ThrowIfNull(localKeys);
    }

    internal EcdsaEcdhPeerCrypto(Lazy<PeerKeyMaterial> localKeys, RemotePeerRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(localKeys);
        ArgumentNullException.ThrowIfNull(registry);
        _keys = localKeys;
        _registry = registry;
    }

    public PeerPublicKeyBundle LocalPublicKey => LocalKeys.PublicBundle;

    private PeerKeyMaterial LocalKeys => _keys.Value;

    private bool TryGetPinnedBundle(MachineId machine, out PeerPublicKeyBundle? bundle)
    {
        if (_registry is not null)
        {
            return _registry.TryGetBundle(machine, out bundle);
        }

        return _staticPinnedPeers!.TryGetValue(machine, out bundle);
    }

    public Result<PeerSignature, string> Sign(ReadOnlyMemory<byte> message)
    {
        byte[] signature = LocalKeys.SignData(message.Span);
        return Result<PeerSignature, string>.Success(new PeerSignature(LocalKeys.PublicBundle.KeyId, signature));
    }

    public Result<bool, string> Verify(
        ReadOnlyMemory<byte> message,
        PeerSignature signature,
        MachineId expectedSigner)
    {
        ArgumentNullException.ThrowIfNull(signature);
        if (!TryGetPinnedBundle(expectedSigner, out PeerPublicKeyBundle? bundle) || bundle is null)
        {
            return Result<bool, string>.Failure("no pinned public key for peer " + expectedSigner.Value);
        }

        if (!KeyIdEquals(signature.KeyId, bundle.KeyId))
        {
            return Result<bool, string>.Success(false);
        }

        byte[] signingSpki = Convert.FromBase64String(bundle.SigningSpkiBase64);
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(signingSpki, out _);
        bool valid = verifier.VerifyData(
            message.Span,
            signature.Signature.Span,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Result<bool, string>.Success(valid);
    }

    public Result<SealedPeerPayload, string> Seal(
        ReadOnlyMemory<byte> plaintext,
        MachineId recipient,
        ReadOnlyMemory<byte> associatedData)
    {
        if (!TryGetPinnedBundle(recipient, out PeerPublicKeyBundle? recipientBundle) || recipientBundle is null)
        {
            return Result<SealedPeerPayload, string>.Failure("no pinned public key for recipient " + recipient.Value);
        }

        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var recipientPublic = ECDiffieHellman.Create();
        recipientPublic.ImportSubjectPublicKeyInfo(Convert.FromBase64String(recipientBundle.EncryptionSpkiBase64), out _);

        byte[] ephemeralSpki = ephemeral.ExportSubjectPublicKeyInfo();
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] sharedSecret = ephemeral.DeriveRawSecretAgreement(recipientPublic.PublicKey);
        byte[] aesKey = new byte[KeySize];
        try
        {
            byte[] info = BuildHkdfInfo(LocalKeys.PublicBundle.KeyId, recipientBundle.KeyId);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, aesKey, salt: nonce, info: info);

            byte[] ciphertext = new byte[plaintext.Length];
            byte[] tag = new byte[TagSize];
            byte[] aad = BuildAad(LocalKeys.PublicBundle.KeyId, recipientBundle.KeyId, ephemeralSpki, associatedData.Span);
            using AesGcm aes = new(aesKey, TagSize);
            aes.Encrypt(nonce, plaintext.Span, ciphertext, tag, aad);

            byte[] packed = PackEnvelope(ephemeralSpki, ciphertext);
            return Result<SealedPeerPayload, string>.Success(
                new SealedPeerPayload(LocalKeys.PublicBundle.KeyId, nonce, packed, tag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    public Result<ReadOnlyMemory<byte>, string> Unseal(
        SealedPeerPayload payload,
        MachineId expectedSender,
        ReadOnlyMemory<byte> associatedData)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!TryGetPinnedBundle(expectedSender, out PeerPublicKeyBundle? senderBundle) || senderBundle is null)
        {
            return Result<ReadOnlyMemory<byte>, string>.Failure("no pinned public key for sender " + expectedSender.Value);
        }

        if (!KeyIdEquals(payload.KeyId, senderBundle.KeyId))
        {
            return Result<ReadOnlyMemory<byte>, string>.Failure("payload key id does not match pinned sender");
        }

        if (payload.Nonce.Length != NonceSize || payload.Tag.Length != TagSize)
        {
            return Result<ReadOnlyMemory<byte>, string>.Failure("sealed payload nonce or authentication tag has invalid length");
        }

        if (!TryUnpackEnvelope(payload.Ciphertext.Span, out ReadOnlySpan<byte> ephemeralSpki, out ReadOnlySpan<byte> ciphertext))
        {
            return Result<ReadOnlyMemory<byte>, string>.Failure("sealed payload envelope is malformed");
        }

        byte[]? sharedSecret = null;
        byte[] aesKey = new byte[KeySize];
        try
        {
            using var ephemeralPublic = ECDiffieHellman.Create();
            ephemeralPublic.ImportSubjectPublicKeyInfo(ephemeralSpki, out int read);
            if (read != ephemeralSpki.Length || !PeerPublicKeyBundle.IsNistP256(ephemeralPublic.ExportParameters(includePrivateParameters: false).Curve))
            {
                return Result<ReadOnlyMemory<byte>, string>.Failure("ephemeral key is not a valid NIST P-256 public key");
            }

            sharedSecret = LocalKeys.DeriveSharedSecret(ephemeralPublic.PublicKey);
            byte[] info = BuildHkdfInfo(senderBundle.KeyId, LocalKeys.PublicBundle.KeyId);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, aesKey, salt: payload.Nonce.Span, info: info);

            byte[] plaintext = new byte[ciphertext.Length];
            byte[] aad = BuildAad(senderBundle.KeyId, LocalKeys.PublicBundle.KeyId, ephemeralSpki, associatedData.Span);
            using AesGcm aes = new(aesKey, TagSize);
            aes.Decrypt(payload.Nonce.Span, ciphertext, payload.Tag.Span, plaintext, aad);
            return Result<ReadOnlyMemory<byte>, string>.Success(plaintext);
        }
        catch (CryptographicException)
        {
            return Result<ReadOnlyMemory<byte>, string>.Failure("sealed payload authentication failed");
        }
        finally
        {
            if (sharedSecret is not null)
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
            }

            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    private static bool KeyIdEquals(string? actual, string expected)
    {
        if (string.IsNullOrEmpty(actual))
        {
            return false;
        }

        byte[] left = Encoding.UTF8.GetBytes(actual);
        byte[] right = Encoding.UTF8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static byte[] BuildHkdfInfo(string senderKeyId, string recipientKeyId) =>
        Encoding.UTF8.GetBytes("ccar-peer-v2:" + senderKeyId + ":" + recipientKeyId);

    private static byte[] BuildAad(
        string senderKeyId,
        string recipientKeyId,
        ReadOnlySpan<byte> ephemeralSpki,
        ReadOnlySpan<byte> callerAad)
    {
        byte[] header = Encoding.UTF8.GetBytes(senderKeyId + ":" + recipientKeyId + ":");
        byte[] aad = new byte[header.Length + 2 + ephemeralSpki.Length + callerAad.Length];
        header.CopyTo(aad, 0);
        BinaryPrimitives.WriteUInt16BigEndian(aad.AsSpan(header.Length, 2), checked((ushort)ephemeralSpki.Length));
        ephemeralSpki.CopyTo(aad.AsSpan(header.Length + 2));
        callerAad.CopyTo(aad.AsSpan(header.Length + 2 + ephemeralSpki.Length));
        return aad;
    }

    private static byte[] PackEnvelope(ReadOnlySpan<byte> ephemeralSpki, ReadOnlySpan<byte> ciphertext)
    {
        byte[] packed = new byte[2 + ephemeralSpki.Length + ciphertext.Length];
        BinaryPrimitives.WriteUInt16BigEndian(packed.AsSpan(0, 2), checked((ushort)ephemeralSpki.Length));
        ephemeralSpki.CopyTo(packed.AsSpan(2));
        ciphertext.CopyTo(packed.AsSpan(2 + ephemeralSpki.Length));
        return packed;
    }

    private static bool TryUnpackEnvelope(
        ReadOnlySpan<byte> packed,
        out ReadOnlySpan<byte> ephemeralSpki,
        out ReadOnlySpan<byte> ciphertext)
    {
        ephemeralSpki = default;
        ciphertext = default;
        if (packed.Length < 2)
        {
            return false;
        }

        int spkiLength = BinaryPrimitives.ReadUInt16BigEndian(packed[..2]);
        if (spkiLength == 0 || spkiLength > MaxSpkiLength || packed.Length < 2 + spkiLength)
        {
            return false;
        }

        ephemeralSpki = packed.Slice(2, spkiLength);
        ciphertext = packed[(2 + spkiLength)..];
        return true;
    }
}
