using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Security;

/// <summary>
/// Persists this machine's P-256 peer identity keypair in an owner-only JSON
/// file under app data. Private keys are never logged.
/// </summary>
internal static class PeerKeyStore
{
    public const string FileName = "peer-identity.json";

    public static string KeyPath(string appDataDirectory) =>
        Path.Combine(Path.GetFullPath(appDataDirectory), "keys", FileName);

    public static Result<PeerKeyMaterial, string> LoadOrCreate(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        string path = KeyPath(appDataDirectory);
        if (File.Exists(path))
        {
            return Load(path);
        }

        PeerKeyMaterial? generated = null;
        try
        {
            generated = PeerKeyMaterial.Generate();
            Save(path, generated);
            PeerKeyMaterial owned = generated;
            generated = null;
            return Result<PeerKeyMaterial, string>.Success(owned);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<PeerKeyMaterial, string>.Failure("could not write peer identity file: " + exception.Message);
        }
        finally
        {
            generated?.Dispose();
        }
    }

    private static Result<PeerKeyMaterial, string> Load(string path)
    {
        byte[] rawBytes;
        try
        {
            rawBytes = File.ReadAllBytes(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Result<PeerKeyMaterial, string>.Failure("could not read peer identity file: " + exception.Message);
        }

        byte[]? signing = null;
        byte[]? encryption = null;
        try
        {
            if (JsonNode.Parse(rawBytes) is not JsonObject obj
                || obj["signingPkcs8"] is not JsonValue signingVal
                || !signingVal.TryGetValue(out string? signingText)
                || obj["encryptionPkcs8"] is not JsonValue encryptionVal
                || !encryptionVal.TryGetValue(out string? encryptionText))
            {
                return Result<PeerKeyMaterial, string>.Failure("peer identity file is missing key fields");
            }

            signing = Convert.FromBase64String(signingText);
            encryption = Convert.FromBase64String(encryptionText);
            return PeerKeyMaterial.FromPkcs8(signing, encryption);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return Result<PeerKeyMaterial, string>.Failure("peer identity file is malformed");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rawBytes);
            if (signing is not null)
            {
                CryptographicOperations.ZeroMemory(signing);
            }

            if (encryption is not null)
            {
                CryptographicOperations.ZeroMemory(encryption);
            }
        }
    }

    private static void Save(string path, PeerKeyMaterial material)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        (byte[] signing, byte[] encryption) = material.ExportPkcs8();
        byte[]? jsonBytes = null;
        try
        {
            JsonObject doc = new()
            {
                ["version"] = 1,
                ["keyId"] = material.PublicBundle.KeyId,
                ["signingPkcs8"] = Convert.ToBase64String(signing),
                ["encryptionPkcs8"] = Convert.ToBase64String(encryption),
            };
            jsonBytes = Encoding.UTF8.GetBytes(doc.ToJsonString());
            AtomicBytesFile.WriteOwnerOnly(path, jsonBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(signing);
            CryptographicOperations.ZeroMemory(encryption);
            if (jsonBytes is not null)
            {
                CryptographicOperations.ZeroMemory(jsonBytes);
            }
        }
    }
}
