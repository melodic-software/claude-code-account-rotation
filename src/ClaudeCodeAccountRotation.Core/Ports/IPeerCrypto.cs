using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Ports;

/// <summary>Detached signature authenticating a peer request or response.</summary>
public sealed record PeerSignature(string KeyId, ReadOnlyMemory<byte> Signature);

/// <summary>End-to-end authenticated ciphertext envelope for sensitive peer payloads.</summary>
public sealed record SealedPeerPayload(
    string KeyId,
    ReadOnlyMemory<byte> Nonce,
    ReadOnlyMemory<byte> Ciphertext,
    ReadOnlyMemory<byte> Tag);

/// <summary>
/// Pure cryptographic boundary for authenticating peer messages and sealing
/// end-to-end credential payloads across untrusted transports.
/// </summary>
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
