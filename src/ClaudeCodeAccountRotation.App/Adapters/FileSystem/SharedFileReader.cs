using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class SharedFileReader
{
    public static async Task<byte[]> ReadAllBytesAsync(string path, CancellationToken cancellationToken)
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            // With less sharing, Claude Code's own write to or rename over this file fails on Windows while it is open here:
            // https://learn.microsoft.com/en-us/dotnet/api/system.io.fileshare
            Share = FileShare.ReadWrite | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        };
        FileStream stream = new(path, options);
        await using (stream)
        {
            using MemoryStream buffer = new(stream.CanSeek && stream.Length <= int.MaxValue ? (int)stream.Length : 0);
            await stream.CopyToAsync(buffer, cancellationToken);
            return buffer.ToArray();
        }
    }

    public static async Task<JsonObject?> TryReadJsonObjectAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            byte[] bytes = await ReadAllBytesAsync(path, cancellationToken);
            return JsonNode.Parse(bytes) as JsonObject;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
