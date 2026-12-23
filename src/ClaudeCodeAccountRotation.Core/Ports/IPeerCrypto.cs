using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Ports;

public sealed record PeerSignature(string KeyId, ReadOnlyMemory<byte> Signature);

public sealed record SealedPeerPayload(
    string KeyId,
    ReadOnlyMemory<byte> Nonce,
    ReadOnlyMemory<byte> Ciphertext,
    ReadOnlyMemory<byte> Tag);

public interface IPeerCrypto
{
    Result<PeerSignature, string> Sign(ReadOnlyMemory<byte> message);

    Result<bool, string> Verify(
        ReadOnlyMemory<byte> message,
        PeerSignature signature,
        MachineId expectedSigner);

    Result<SealedPeerPayload, string> Seal(
        ReadOnlyMemory<byte> plaintext,
        MachineId recipient,
        ReadOnlyMemory<byte> associatedData);

    Result<ReadOnlyMemory<byte>, string> Unseal(
        SealedPeerPayload payload,
        MachineId expectedSender,
        ReadOnlyMemory<byte> associatedData);
}
