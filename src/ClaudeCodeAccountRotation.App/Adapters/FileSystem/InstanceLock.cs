using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed class InstanceLock : IDisposable
{
    public const string FileName = "instance.lock";
    public const string UrlFileName = "instance.url";

    private readonly FileStream _stream;
    private readonly byte[] _tokenBytes;

    private InstanceLock(FileStream stream, string urlFilePath, byte[] tokenBytes, string token)
    {
        _stream = stream;
        _tokenBytes = tokenBytes;
        UrlFilePath = urlFilePath;
        Token = token;
    }

    public string UrlFilePath { get; }

    public string Token { get; }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Ownership of the lock transfers to the caller through the result; disposing it releases the file.")]
    public static Result<InstanceLock, string> TryAcquire(string appDataDirectory, string listenUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(listenUrl);
        Directory.CreateDirectory(appDataDirectory);
        string lockFilePath = Path.Combine(appDataDirectory, FileName);
        string urlFilePath = Path.Combine(appDataDirectory, UrlFileName);
        byte[] tokenBytes = RandomNumberGenerator.GetBytes(32);
        string token = Base64Url.EncodeToString(tokenBytes);

        // FileShare.None is exclusive on Unix too: .NET takes an advisory flock(LOCK_EX) for it.
        // https://github.com/dotnet/runtime/blob/660464d237935d0608d6a59dd21538467744a48e/src/libraries/System.Private.CoreLib/src/Microsoft/Win32/SafeHandles/SafeFileHandle.Unix.cs
        FileStreamOptions options = new()
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        FileStream? stream = null;
        try
        {
            try
            {
                stream = new FileStream(lockFilePath, options);
            }
            catch (IOException)
            {
                return Result<InstanceLock, string>.Failure("another instance is running at " + (ReadInstanceFile(urlFilePath)?.Url ?? "an unknown address") + " (lock file " + lockFilePath + ")");
            }

            WriteInstanceFile(urlFilePath, listenUrl, token);

            InstanceLock acquired = new(stream, urlFilePath, tokenBytes, token);
            stream = null;
            return Result<InstanceLock, string>.Success(acquired);
        }
        finally
        {
            stream?.Dispose();
        }
    }

    public void PublishListenUrl(string listenUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(listenUrl);
        WriteInstanceFile(UrlFilePath, listenUrl, Token);
    }

    public bool MatchesPresented(string presented)
    {
        ArgumentNullException.ThrowIfNull(presented);
        Span<byte> decoded = stackalloc byte[32];
        byte[] candidate = TryDecodeToken(presented, decoded) ? decoded.ToArray() : new byte[32];
        return CryptographicOperations.FixedTimeEquals(candidate, _tokenBytes);
    }

    public void Dispose()
    {
        try
        {
            File.Delete(UrlFilePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }

        _stream.Dispose();
    }

    private static void WriteInstanceFile(string path, string listenUrl, string token)
    {
        string document = listenUrl + "\n" + token + "\n";
        AtomicBytesFile.WriteOwnerOnly(path, Encoding.UTF8.GetBytes(document));
    }

    private static bool TryDecodeToken(string presented, Span<byte> destination)
    {
        OperationStatus status = Base64Url.DecodeFromChars(presented, destination, out int charsConsumed, out int bytesWritten);
        return status == OperationStatus.Done && bytesWritten == destination.Length && charsConsumed == presented.Length;
    }

    public static (string Url, string Token)? ReadLeader(
        ClaudeCodeAccountRotationConfiguration configuration,
        Func<string, string?> environment)
    {
        string? path = environment("CCAR_INSTANCE_FILE");
        if (string.IsNullOrWhiteSpace(path))
        {
            path = configuration.LeaderInstanceFile;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return ReadRunning(configuration.AppDataDirectory);
        }

        return ReadInstanceFile(path.Trim()) is { Token.Length: > 0 } leader ? leader : null;
    }

    public static (string Url, string Token)? ReadRunning(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        return ReadInstanceFile(Path.Combine(appDataDirectory, UrlFileName)) is { Token.Length: > 0 } running ? running : null;
    }

    private static (string Url, string Token)? ReadInstanceFile(string path)
    {
        try
        {
            string[] lines = File.ReadAllText(path).Split('\n');
            string url = lines[0].Trim('\r', ' ', '\t');
            string token = lines.Length > 1 ? lines[1].Trim('\r', ' ', '\t') : string.Empty;
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttp ? (url, token) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
