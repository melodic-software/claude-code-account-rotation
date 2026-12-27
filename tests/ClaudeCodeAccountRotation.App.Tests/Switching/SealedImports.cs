using System.Text;
using ClaudeCodeAccountRotation.App.Adapters.Peers;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal static class SealedImports
{
    public static PeerV2Protocol.PeerV2ImportRequestBody Body(
        EcdsaEcdhPeerCrypto sender,
        MachineId recipient,
        string email,
        SideName side,
        string refreshToken)
    {
        string fingerprint = CredentialFiles.Pair(refreshToken).Fingerprint.Sha256Hex;
        byte[] credentials = Encoding.UTF8.GetBytes(CredentialFiles.Shape(refreshToken).ToJsonString());
        byte[] aad = PeerV2Protocol.ImportAad(email, side.Value, fingerprint);
        return new PeerV2Protocol.PeerV2ImportRequestBody
        {
            Email = email,
            TargetSide = side.Value,
            Fingerprint = fingerprint,
            Account = AppFactory.AccountJson(email),
            SealedCredentials = PeerV2Protocol.ToWire(sender.Seal(credentials, recipient, aad).Value),
        };
    }
}
