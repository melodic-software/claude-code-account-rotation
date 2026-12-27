using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace ClaudeCodeAccountRotation.Core.Ports;

public interface ILoginChild : IDisposable
{
    Task<string?> ReadAsync(CancellationToken cancellationToken);

    Task WriteCodeAsync(string code, CancellationToken cancellationToken);

    void Kill();
}

public delegate Result<ILoginChild, string> LoginChildFactory(IReadOnlyList<string> arguments, string configDirectory);

public static partial class LoginChildExtensions
{
    public static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(2);

    private const int MaximumCodeLength = 256;

    public static async Task<string?> ReadOrEndAsync(this ChannelReader<string> output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        try
        {
            return await output.ReadAsync(cancellationToken);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
    }

    public static Result<string, string> ParseCode(string? code, string noun)
    {
        string trimmed = (code ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return Result<string, string>.Failure("paste the code from the browser first");
        }

        if (trimmed.Length > MaximumCodeLength)
        {
            return Result<string, string>.Failure("that is longer than any " + noun + "; paste just the code");
        }

        if (trimmed.Any(char.IsControl))
        {
            return Result<string, string>.Failure("a " + noun + " holds no line breaks or control characters");
        }

        if (EmailVerificationCodePattern().IsMatch(trimmed))
        {
            return Result<string, string>.Failure(
                "that looks like the 6-digit email verification code; enter it in the browser first, then paste the longer code#state shown after you sign in");
        }

        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return Result<string, string>.Failure(
                "that looks like a web address, not a " + noun + "; open it in the browser and paste the code#state shown after you sign in");
        }

        if (trimmed.Any(char.IsWhiteSpace))
        {
            return Result<string, string>.Failure("a " + noun + " contains no spaces; paste just the code#state from the browser");
        }

        int separator = trimmed.IndexOf('#', StringComparison.Ordinal);
        if (separator <= 0 || separator == trimmed.Length - 1 || trimmed.IndexOf('#', separator + 1) >= 0)
        {
            return Result<string, string>.Failure(
                "a " + noun + " has two parts separated by # (code#state); copy the whole code from the browser");
        }

        return CodeTokenPattern().IsMatch(trimmed)
            ? Result<string, string>.Success(trimmed)
            : Result<string, string>.Failure(
                "that does not look like a valid " + noun + "; copy just the code#state from the browser");
    }

    public static async Task WaitForReplyAsync(this Task signal, TimeSpan budget, TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(clock);
        using CancellationTokenSource bound = new(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, bound.Token);
        try
        {
            await signal.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }
    }

    public static async Task WaitForSignalAsync(CancellationTokenSource signal, TimeSpan budget, TimeProvider clock, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(clock);
        CancellationToken signalToken;
        try
        {
            signalToken = signal.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (signalToken.IsCancellationRequested)
        {
            return;
        }

        using CancellationTokenSource bound = new(budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(signalToken, bound.Token, cancellationToken);
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            _ = exception;
        }
    }

    [GeneratedRegex(@"^\d(?:[\s-]?\d){3,7}$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex EmailVerificationCodePattern();

    [GeneratedRegex(@"^[A-Za-z0-9._~+/=-]+#[A-Za-z0-9._~+/=-]+$", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CodeTokenPattern();
}
