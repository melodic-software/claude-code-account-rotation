using System.Text;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Security;

public sealed class EcdsaEcdhPeerCryptoTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    public EcdsaEcdhPeerCryptoTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void PeerKeyStoreGeneratesOwnerOnlyIdentityAndReloadsSameBundle()
    {
        Result<PeerKeyMaterial, string> first = PeerKeyStore.LoadOrCreate(_root);
        first.IsSuccess.ShouldBeTrue(first.IsFailure ? first.Error : null);
        using PeerKeyMaterial created = first.Value;

        Result<PeerKeyMaterial, string> second = PeerKeyStore.LoadOrCreate(_root);
        second.IsSuccess.ShouldBeTrue(second.IsFailure ? second.Error : null);
        using PeerKeyMaterial reloaded = second.Value;

        reloaded.PublicBundle.ShouldBe(created.PublicBundle);
        PeerPublicKeyBundle.ParsePinned(created.PublicBundle.ToPinnedString()).Value.ShouldBe(created.PublicBundle);
    }

    [Fact]
    public void SignAndVerifySucceedOverCanonicalRequestAndRejectTamperingOrWrongPeer()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        using var attackerKeys = PeerKeyMaterial.Generate();
        MachineId desktop = MachineId.Parse("desktop-01").Value;
        MachineId laptop = MachineId.Parse("laptop-01").Value;

        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [laptop] = laptopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [desktop] = desktopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto attackerCrypto = new(attackerKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [desktop] = desktopKeys.PublicBundle });

        string bodyHash = SignedRequestCanonicalizer.HashBodySha256Hex("{\"ok\":true}"u8);
        ReadOnlyMemory<byte> canonical = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "POST",
            PathAndQuery = "/api/peer/v2/import",
            BodySha256Hex = bodyHash,
            TimestampUnixSeconds = 1_760_000_000,
            Nonce = "nonce-1",
            TargetMachine = laptop.Value,
        }).Value;

        Result<PeerSignature, string> signed = desktopCrypto.Sign(canonical);
        signed.IsSuccess.ShouldBeTrue();
        PeerSignature signature = signed.Value;
        signature.KeyId.ShouldBe(desktopKeys.PublicBundle.KeyId);
        signature.Signature.Length.ShouldBeGreaterThan(0);

        PeerSignature attackerSignature = attackerCrypto.Sign(canonical).Value;
        signature.Signature.ToArray().ShouldNotBe(attackerSignature.Signature.ToArray());

        Result<bool, string> valid = laptopCrypto.Verify(canonical, signature, desktop);
        valid.IsSuccess.ShouldBeTrue();
        valid.Value.ShouldBeTrue();

        ReadOnlyMemory<byte> tamperedBody = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "POST",
            PathAndQuery = "/api/peer/v2/import",
            BodySha256Hex = SignedRequestCanonicalizer.HashBodySha256Hex("{\"ok\":false}"u8),
            TimestampUnixSeconds = 1_760_000_000,
            Nonce = "nonce-1",
            TargetMachine = laptop.Value,
        }).Value;
        Result<bool, string> bodyCheck = laptopCrypto.Verify(tamperedBody, signature, desktop);
        bodyCheck.IsSuccess.ShouldBeTrue();
        bodyCheck.Value.ShouldBeFalse();

        ReadOnlyMemory<byte> tamperedPath = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "POST",
            PathAndQuery = "/api/peer/v2/drain/commit",
            BodySha256Hex = bodyHash,
            TimestampUnixSeconds = 1_760_000_000,
            Nonce = "nonce-1",
            TargetMachine = laptop.Value,
        }).Value;
        Result<bool, string> pathCheck = laptopCrypto.Verify(tamperedPath, signature, desktop);
        pathCheck.IsSuccess.ShouldBeTrue();
        pathCheck.Value.ShouldBeFalse();

        ReadOnlyMemory<byte> tamperedMethod = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "GET",
            PathAndQuery = "/api/peer/v2/import",
            BodySha256Hex = bodyHash,
            TimestampUnixSeconds = 1_760_000_000,
            Nonce = "nonce-1",
            TargetMachine = laptop.Value,
        }).Value;
        Result<bool, string> methodCheck = laptopCrypto.Verify(tamperedMethod, signature, desktop);
        methodCheck.IsSuccess.ShouldBeTrue();
        methodCheck.Value.ShouldBeFalse();

        ReadOnlyMemory<byte> tamperedTarget = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "POST",
            PathAndQuery = "/api/peer/v2/import",
            BodySha256Hex = bodyHash,
            TimestampUnixSeconds = 1_760_000_000,
            Nonce = "nonce-1",
            TargetMachine = "laptop-02",
        }).Value;
        Result<bool, string> targetCheck = laptopCrypto.Verify(tamperedTarget, signature, desktop);
        targetCheck.IsSuccess.ShouldBeTrue();
        targetCheck.Value.ShouldBeFalse();

        Result<bool, string> attackerCheck = laptopCrypto.Verify(canonical, attackerSignature, desktop);
        attackerCheck.IsSuccess.ShouldBeTrue();
        attackerCheck.Value.ShouldBeFalse();
    }

    [Fact]
    public void SealAndUnsealRoundTripWithForwardSecrecyAndRejectAnyTampering()
    {
        using var desktopKeys = PeerKeyMaterial.Generate();
        using var laptopKeys = PeerKeyMaterial.Generate();
        MachineId desktop = MachineId.Parse("desktop-01").Value;
        MachineId laptop = MachineId.Parse("laptop-01").Value;

        EcdsaEcdhPeerCrypto desktopCrypto = new(desktopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [laptop] = laptopKeys.PublicBundle });
        EcdsaEcdhPeerCrypto laptopCrypto = new(laptopKeys, new Dictionary<MachineId, PeerPublicKeyBundle> { [desktop] = desktopKeys.PublicBundle });

        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(new
        {
            claudeAiOauth = new { refreshToken = "fixture-refresh-alpha-1" },
        });
        byte[] aad = Encoding.UTF8.GetBytes("peer-v2-import:a@example.com:windows:abc");

        SealedPeerPayload first = desktopCrypto.Seal(plaintext, laptop, aad).Value;
        SealedPeerPayload second = desktopCrypto.Seal(plaintext, laptop, aad).Value;
        first.Ciphertext.ToArray().ShouldNotBe(second.Ciphertext.ToArray());
        first.Nonce.ToArray().ShouldNotBe(second.Nonce.ToArray());

        Result<ReadOnlyMemory<byte>, string> unsealed = laptopCrypto.Unseal(first, desktop, aad);
        unsealed.IsSuccess.ShouldBeTrue(unsealed.IsFailure ? unsealed.Error : null);
        unsealed.Value.ToArray().ShouldBe(plaintext);

        byte[] mutatedCiphertext = first.Ciphertext.ToArray();
        mutatedCiphertext[^1] ^= 0xFF;
        laptopCrypto.Unseal(first with { Ciphertext = mutatedCiphertext }, desktop, aad).IsFailure.ShouldBeTrue();

        byte[] mutatedTag = first.Tag.ToArray();
        mutatedTag[0] ^= 0x01;
        laptopCrypto.Unseal(first with { Tag = mutatedTag }, desktop, aad).IsFailure.ShouldBeTrue();

        byte[] wrongAad = Encoding.UTF8.GetBytes("peer-v2-import:b@example.com:windows:abc");
        laptopCrypto.Unseal(first, desktop, wrongAad).IsFailure.ShouldBeTrue();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
