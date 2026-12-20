using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>Components bound into a signed peer-v2 request's canonical bytes.</summary>
public sealed record CanonicalRequestInput
{
    public required string Method { get; init; }

    public required string PathAndQuery { get; init; }

    public required string BodySha256Hex { get; init; }

    public required long TimestampUnixSeconds { get; init; }

    public required string Nonce { get; init; }

    public required string TargetMachine { get; init; }
}

/// <summary>
/// Deterministic canonical request byte builder and clock-skew guard for
/// authenticated peer-to-peer HTTP requests.
/// </summary>
public static class SignedRequestCanonicalizer
{
    private const int Sha256HexLength = 64;
    private const int MaximumNonceLength = 128;

    public static readonly TimeSpan MaxSkew = TimeSpan.FromSeconds(120);

    public static string HashBodySha256Hex(ReadOnlySpan<byte> body)
    {
        byte[] digest = SHA256.HashData(body);
        return Convert.ToHexStringLower(digest);
    }

    public static Result<ReadOnlyMemory<byte>, string> Build(CanonicalRequestInput request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Method);
        ArgumentNullException.ThrowIfNull(request.PathAndQuery);
        ArgumentNullException.ThrowIfNull(request.BodySha256Hex);
        ArgumentNullException.ThrowIfNull(request.Nonce);
        ArgumentNullException.ThrowIfNull(request.TargetMachine);

        if (request.Method.Length == 0 || !request.Method.All(char.IsAsciiLetter))
        {
            return Failure("HTTP method must contain ASCII letters only");
        }

        if (request.PathAndQuery.Length == 0 || !request.PathAndQuery.StartsWith('/'))
        {
            return Failure("path and query must start with /");
        }

        if (HasUnsafeWhitespaceOrControl(request.PathAndQuery))
        {
            return Failure("path and query must not contain whitespace or control characters");
        }

        if (request.BodySha256Hex.Length != Sha256HexLength || !request.BodySha256Hex.All(char.IsAsciiHexDigit))
        {
            return Failure("body SHA-256 digest must be 64 hexadecimal characters");
        }

        if (request.TimestampUnixSeconds < 0)
        {
            return Failure("timestamp must be non-negative Unix seconds");
        }

        if (request.Nonce.Length == 0 || request.Nonce.Length > MaximumNonceLength || HasUnsafeWhitespaceOrControl(request.Nonce))
        {
            return Failure("nonce must be 1 to 128 non-whitespace printable characters");
        }

        Result<MachineId, string> target = MachineId.Parse(request.TargetMachine);
        if (target.IsFailure)
        {
            return Failure("target machine id: " + target.Error);
        }

        string canonical = string.Create(
            CultureInfo.InvariantCulture,
            $"{request.Method.ToUpperInvariant()}\n{request.PathAndQuery}\n{request.BodySha256Hex.ToLowerInvariant()}\n{request.TimestampUnixSeconds}\n{request.Nonce}\n{target.Value.Value}");
        return Result<ReadOnlyMemory<byte>, string>.Success(Encoding.UTF8.GetBytes(canonical));
    }

    public static bool IsWithinClockSkew(DateTimeOffset requestTime, DateTimeOffset now, TimeSpan? maxSkew = null)
    {
        TimeSpan skew = maxSkew ?? MaxSkew;
        if (skew < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSkew), skew, "Clock skew tolerance must be non-negative.");
        }

        TimeSpan difference = requestTime >= now ? requestTime - now : now - requestTime;
        return difference <= skew;
    }

    private static bool HasUnsafeWhitespaceOrControl(string value) =>
        value.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character));

    private static Result<ReadOnlyMemory<byte>, string> Failure(string reason) =>
        Result<ReadOnlyMemory<byte>, string>.Failure(reason);
}
