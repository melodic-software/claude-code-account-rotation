using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class AtomicJsonFile
{
    public static Task WriteAsync(string path, JsonNode content, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(content);
        return AtomicBytesFile.WriteAsync(path, bytes, cancellationToken);
    }
}
