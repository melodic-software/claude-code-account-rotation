using System.Text.Json;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

/// <summary>A live read's answer, and the server's capture time when the CLI gave it.</summary>
internal sealed record LiveRead(Result<JsonDocument, UsageReadFailure> Read, DateTimeOffset? CapturedAt);

/// <summary>
/// One read of the live account's usage, the same on either side: through the
/// CLI first, and through the usage endpoint with the live access token when
/// the CLI gives no fresh answer, with the reason logged. The CLI reads
/// whichever account is live when it runs, so its answer counts only when this
/// side's state file names <c>expected</c> both before and after it ran;
/// otherwise the endpoint is read with the token of the pair the caller already
/// chose, which belongs to that account whatever is live now.
/// <para>
/// The fallback runs under the caller's one budget reservation. A CLI that
/// sent its own request and then failed (a rate limit it does not report, a
/// timeout) makes that turn two requests; every other failure sent nothing.
/// </para>
/// </summary>
internal static partial class LiveUsageRead
{
    public static async Task<LiveRead> ReadAsync(
        ILiveUsageReader? cli,
        IUsageEndpointClient endpoint,
        string accessToken,
        AccountEmail expected,
        Func<CancellationToken, Task<AccountEmail?>> liveAccount,
        ILogger logger,
        CancellationToken cancellationToken,
        bool allowEndpointFallback = true)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(liveAccount);
        string? cliReason = null;
        if (cli is not null)
        {
            Result<LiveRead, string> read = await ReadThroughCliAsync(cli, expected, liveAccount, cancellationToken);
            if (read.IsSuccess)
            {
                return read.Value;
            }

            cliReason = read.Error;
            if (allowEndpointFallback)
            {
                LogFellBack(logger, expected.Value, cliReason);
            }
            else
            {
                LogCliDeclinedNoFallback(logger, expected.Value, cliReason);
            }
        }

        if (!allowEndpointFallback)
        {
            string detail = cliReason ?? "no CLI usage reader is available to refresh the expired live token";
            return new LiveRead(
                Result<JsonDocument, UsageReadFailure>.Failure(new UsageReadFailure(UsageReadFailureKind.Unauthorized, detail)),
                CapturedAt: null);
        }

        return new LiveRead(await endpoint.ReadUsageAsync(accessToken, cancellationToken), CapturedAt: null);
    }

    private static async Task<Result<LiveRead, string>> ReadThroughCliAsync(
        ILiveUsageReader cli,
        AccountEmail expected,
        Func<CancellationToken, Task<AccountEmail?>> liveAccount,
        CancellationToken cancellationToken)
    {
        if (await liveAccount(cancellationToken) != expected)
        {
            return Result<LiveRead, string>.Failure("the live directory no longer holds that account");
        }

        Result<LiveUsageAnswer, string> answer;
        try
        {
            answer = await cli.ReadAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Result<LiveRead, string>.Failure("the CLI read failed unexpectedly (" + exception.GetType().Name + ")");
        }

        if (answer.IsFailure)
        {
            return Result<LiveRead, string>.Failure(answer.Error);
        }

        if (await liveAccount(cancellationToken) != expected)
        {
            return Result<LiveRead, string>.Failure("the live account changed while the CLI ran, so its figures may be another account's");
        }

        return Result<LiveRead, string>.Success(new LiveRead(
            Result<JsonDocument, UsageReadFailure>.Success(JsonSerializer.SerializeToDocument(answer.Value.Body)),
            answer.Value.CapturedAt));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage of the live account {Account} was not read through the CLI: {Reason}; reading the usage endpoint instead")]
    private static partial void LogFellBack(ILogger logger, string account, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "the expired live account {Account} was not read through the CLI ({Reason}); endpoint fallback is disabled for expired live tokens")]
    private static partial void LogCliDeclinedNoFallback(ILogger logger, string account, string reason);
}
