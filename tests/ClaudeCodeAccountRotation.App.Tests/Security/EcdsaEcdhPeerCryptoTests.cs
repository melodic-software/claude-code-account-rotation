using System.Text;
using System.Text.Json;
using ClaudeCodeAccountRotation.App.Configuration;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Security;

public sealed class EcdsaEcdhPeerCryptoTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "claude-code-account-rotation-tests", Guid.NewGuid().ToString("N"));

    public EcdsaEcdhPeerCryptoTests() => Directory.CreateDirectory(_root);

    private static ReadOnlyMemory<byte> Canonical(
        string method = "POST",
        string path = "/api/peer/import",
        string body = "{\"ok\":true}",
        string target = "laptop-01") =>
        SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = method,
            PathAndQuery = path,
            BodySha256Hex = SignedRequestCanonicalizer.HashBodySha256Hex(Encoding.UTF8.GetBytes(body)),
            TimestampUnixSeconds = 1_760_000_000,
            Nonce = "nonce-1",
            TargetMachine = target,
        }).Value;

    private static bool Verified(EcdsaEcdhPeerCrypto crypto, ReadOnlyMemory<byte> canonical, PeerSignature signature, MachineId signer)
    {
        Result<bool, string> check = crypto.Verify(canonical, signature, signer);
        check.IsSuccess.ShouldBeTrue();
        return check.Value;
    }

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

        ReadOnlyMemory<byte> canonical = Canonical();

        Result<PeerSignature, string> signed = desktopCrypto.Sign(canonical);
        signed.IsSuccess.ShouldBeTrue();
        PeerSignature signature = signed.Value;
        signature.KeyId.ShouldBe(desktopKeys.PublicBundle.KeyId);
        signature.Signature.Length.ShouldBeGreaterThan(0);

        PeerSignature attackerSignature = attackerCrypto.Sign(canonical).Value;
        signature.Signature.ToArray().ShouldNotBe(attackerSignature.Signature.ToArray());

        Verified(laptopCrypto, canonical, signature, desktop).ShouldBeTrue();

        Verified(laptopCrypto, Canonical(body: "{\"ok\":false}"), signature, desktop).ShouldBeFalse();

        Verified(laptopCrypto, Canonical(path: "/api/peer/drain/commit"), signature, desktop).ShouldBeFalse();

        Verified(laptopCrypto, Canonical(method: "GET"), signature, desktop).ShouldBeFalse();

        Verified(laptopCrypto, Canonical(target: "laptop-02"), signature, desktop).ShouldBeFalse();

        Verified(laptopCrypto, canonical, attackerSignature, desktop).ShouldBeFalse();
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
