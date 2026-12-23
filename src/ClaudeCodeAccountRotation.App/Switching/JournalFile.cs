using System.Text.Json;
using System.Text.Json.Serialization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>
/// One JSON document at <c>&lt;appdata&gt;/state/&lt;fileName&gt;</c>, present only
/// while the transaction it records is open.
/// </summary>
internal sealed class JournalFile
{
    private static readonly JsonSerializerOptions _serializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;

    public JournalFile(string appDataDirectory, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), "state", fileName);
    }

    public bool Exists => File.Exists(_path);

    public async Task WriteAsync<TDocument>(TDocument document, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, _serializerOptions);
        await AtomicBytesFile.WriteAsync(_path, bytes, cancellationToken);
    }

    public async Task<TDocument?> ReadAsync<TDocument>(CancellationToken cancellationToken)
        where TDocument : class
    {
        if (!Exists)
        {
            return null;
        }

        byte[] bytes = await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken);
        return JsonSerializer.Deserialize<TDocument>(bytes, _serializerOptions);
    }

    public async Task ClearAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Exists)
        {
            await AtomicBytesFile.DeleteWithRetryAsync(_path, cancellationToken);
        }
    }
}
