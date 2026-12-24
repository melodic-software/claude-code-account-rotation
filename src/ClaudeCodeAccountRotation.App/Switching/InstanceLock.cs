using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed class InstanceLock : IDisposable
{
    public const string FileName = "instance.lock";
    public const string UrlFileName = "instance.url";

    private readonly FileStream _stream;
    private readonly string _urlFilePath;
    private readonly byte[] _tokenBytes;

    private InstanceLock(FileStream stream, string lockFilePath, string urlFilePath, byte[] tokenBytes, string token)
    {
        _stream = stream;
        _urlFilePath = urlFilePath;
        _tokenBytes = tokenBytes;
        LockFilePath = lockFilePath;
        UrlFilePath = urlFilePath;
        Token = token;
    }

    public string LockFilePath { get; }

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
                return Result<InstanceLock, string>.Failure("another instance is running at " + ReadRunningUrl(urlFilePath) + " (lock file " + lockFilePath + ")");
            }

            WriteInstanceFile(urlFilePath, listenUrl, token);

            InstanceLock acquired = new(stream, lockFilePath, urlFilePath, tokenBytes, token);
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
        WriteInstanceFile(_urlFilePath, listenUrl, Token);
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
            File.Delete(_urlFilePath);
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

    public static (string Url, string Token)? ReadRunning(string appDataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        try
        {
            string[] lines = File.ReadAllText(Path.Combine(appDataDirectory, UrlFileName)).Split('\n');
            string url = lines[0].Trim('\r', ' ', '\t');
            string token = lines.Length > 1 ? lines[1].Trim('\r', ' ', '\t') : string.Empty;
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttp && token.Length > 0 ? (url, token) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ReadRunningUrl(string urlFilePath)
    {
        try
        {
            string line = FirstLine(File.ReadAllText(urlFilePath));
            if (Uri.TryCreate(line, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttp)
            {
                return line;
            }

            return "an unknown address";
        }
        catch (IOException)
        {
            return "an unknown address";
        }
        catch (UnauthorizedAccessException)
        {
            return "an unknown address";
        }
    }

    private static string FirstLine(string text)
    {
        int newline = text.IndexOf('\n', StringComparison.Ordinal);
        string line = newline < 0 ? text : text[..newline];
        return line.Trim('\r', ' ', '\t');
    }
}
