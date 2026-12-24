using System.Security.Cryptography;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed class StagedImportCredentialPairStore
{
    public const string StagingFileName = ".credentials.json.incoming";

    private readonly TimeProvider _timeProvider;

    public StagedImportCredentialPairStore(string liveConfigDirectory, TimeProvider timeProvider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveConfigDirectory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        LiveConfigDirectory = Path.GetFullPath(liveConfigDirectory);
        LivePath = Path.Combine(LiveConfigDirectory, FileSystemCredentialPairStore.FileName);
        StagingPath = Path.Combine(LiveConfigDirectory, StagingFileName);
        _timeProvider = timeProvider;
    }

    public string LiveConfigDirectory { get; }

    public string LivePath { get; }

    public string StagingPath { get; }

    public Task<CredentialPair?> ReadLiveAsync(CancellationToken cancellationToken) =>
        ReadFreshAsync(LivePath, cancellationToken);

    public async Task<bool> LiveIsLoggedOutAsync(CancellationToken cancellationToken) =>
        await ReadObjectAsync(LivePath, cancellationToken) is JsonObject raw && CredentialPair.IsLoggedOut(raw);

    public async Task RemoveLoggedOutLoginAsync(CancellationToken cancellationToken)
    {
        if (await ReadObjectAsync(LivePath, cancellationToken) is not JsonObject raw || !CredentialPair.IsLoggedOut(raw))
        {
            return;
        }

        if (raw.Remove("claudeAiOauth") && raw.Count > 0)
        {
            await AtomicJsonFile.WriteAsync(LivePath, raw, cancellationToken);
        }
        else if (raw.Count == 0)
        {
            File.Delete(LivePath);
        }
    }

    public Task<CredentialPair?> ReadStagedAsync(CancellationToken cancellationToken) =>
        ReadFreshAsync(StagingPath, cancellationToken);

    public Task<Result<Unit, string>> StageAsync(string claimedPath, RefreshTokenFingerprint expected, CancellationToken cancellationToken) =>
        CopyVerifiedAsync(claimedPath, StagingPath, expected, "stage", cancellationToken);

    public Task<Result<Unit, string>> ExportAsync(string exportPath, RefreshTokenFingerprint expected, CancellationToken cancellationToken) =>
        CopyVerifiedAsync(LivePath, exportPath, expected, "export", cancellationToken);

    public Result<Unit, string> Swap()
    {
        if (!File.Exists(StagingPath))
        {
            return Result<Unit, string>.Failure("nothing is staged at " + StagingPath + "; the swap has nothing to promote");
        }

        File.Move(StagingPath, LivePath, overwrite: true);
        File.SetLastWriteTimeUtc(LivePath, _timeProvider.GetUtcNow().UtcDateTime);
        return Result<Unit, string>.Success(Unit.Value);
    }

    public Result<Unit, string> RemoveLive()
    {
        if (!File.Exists(LivePath))
        {
            return Result<Unit, string>.Failure("there is no live pair at " + LivePath + "; a release has nothing to give up");
        }

        File.Delete(LivePath);
        return Result<Unit, string>.Success(Unit.Value);
    }

    public static void Release(string claimedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(claimedPath);
        DeleteIfPresent(claimedPath);
    }

    public void DeleteStaging() => DeleteIfPresent(StagingPath);

    public static async Task QuarantineAsync(string source, string destination, CancellationToken cancellationToken)
    {
        if (!File.Exists(destination))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (SameVolume.MoveByRename(source, destination, rename: null) == 0)
            {
                return;
            }

            byte[] content = await SharedFileReader.ReadAllBytesAsync(source, cancellationToken);
            try
            {
                AtomicBytesFile.WriteOwnerOnly(destination, content);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(content);
            }
        }

        DeleteIfPresent(source);
    }

    public static void DeleteIfPresent(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public static async Task<CredentialPair?> ReadFreshAsync(string path, CancellationToken cancellationToken)
    {
        if (await ReadObjectAsync(path, cancellationToken) is not JsonObject raw)
        {
            return null;
        }

        try
        {
            return CredentialPair.FromJson(raw).Match(static pair => pair, static _ => (CredentialPair?)null);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<JsonObject?> ReadObjectAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(bytes);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        return node as JsonObject;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1849:Call async methods when in an async method", Justification = "FlushAsync does not reach the device; Flush(flushToDisk: true) is the fsync this step exists for and has no asynchronous form.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD103:Call async methods when in an async method", Justification = "FlushAsync does not reach the device; Flush(flushToDisk: true) is the fsync this step exists for and has no asynchronous form.")]
    private static async Task<Result<Unit, string>> CopyVerifiedAsync(
        string sourcePath,
        string destinationPath,
        RefreshTokenFingerprint expected,
        string what,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (!File.Exists(sourcePath))
        {
            return Result<Unit, string>.Failure("cannot " + what + ": no credential file at " + sourcePath);
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(sourcePath, cancellationToken);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        DeleteIfPresent(destinationPath);
        await using (FileStream destination = AtomicBytesFile.CreateOwnerOnly(destinationPath))
        {
            await destination.WriteAsync(bytes, cancellationToken);
            destination.Flush(flushToDisk: true);
        }

        CredentialPair? readBack = await ReadFreshAsync(destinationPath, cancellationToken);
        if (readBack is null)
        {
            DeleteIfPresent(destinationPath);
            return Result<Unit, string>.Failure("the " + what + " at " + destinationPath + " read back as no credential pair; nothing was promoted");
        }

        if (readBack.Fingerprint != expected)
        {
            DeleteIfPresent(destinationPath);
            return Result<Unit, string>.Failure(
                "the " + what + " at " + destinationPath + " read back as " + readBack.Fingerprint.Sha256Hex[..12]
                + ", not the expected " + expected.Sha256Hex[..12] + "; nothing was promoted");
        }

        return Result<Unit, string>.Success(Unit.Value);
    }
}
