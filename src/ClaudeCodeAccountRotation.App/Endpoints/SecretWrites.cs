using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static class SecretWrites
{
    public const string RateLimitStop = "not sent, because an earlier write hit GitHub's rate limit";

    public static async Task<SecretWriteBatch<TItem>> SendAsync<TItem>(
        IEnumerable<(TItem Item, SecretTarget Secret, string Value)> writes,
        ICiSecretWriter writer,
        TimeProvider clock,
        Action<TItem, SecretTarget> onSet,
        Action<TItem, SecretTarget> onFailed,
        Func<Task<Result<Unit, GhApiFailure>>>? maySend = null)
    {
        ArgumentNullException.ThrowIfNull(writes);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(onSet);
        ArgumentNullException.ThrowIfNull(onFailed);

        List<(TItem Item, SecretTarget Secret, DateTimeOffset SetAt)> sent = [];
        List<string> failed = [];
        bool rateLimited = false;
        string? stop = null;
        foreach ((TItem item, SecretTarget secret, string value) in writes)
        {
            if (stop is null && maySend is not null && await maySend() is { IsFailure: true } refused)
            {
                stop = refused.Error.Message;
                rateLimited = refused.Error.RateLimited;
            }

            Result<Unit, string> set = stop is null
                ? await writer.SetAsync(secret.Secret, secret.Visibility, secret.Repositories, value, CancellationToken.None)
                : Result<Unit, string>.Failure(stop);
            if (set.IsSuccess)
            {
                onSet(item, secret);
                sent.Add((item, secret, clock.GetUtcNow()));
                continue;
            }

            onFailed(item, secret);
            failed.Add(secret.Secret + ": " + set.Error);
            if (rateLimited || set.Error == GhSecretWriter.RateLimitMessage)
            {
                rateLimited = true;
                stop = RateLimitStop;
            }
        }

        return new SecretWriteBatch<TItem>(sent, failed, rateLimited);
    }

    public static string Describe<TItem>(
        SecretWriteBatch<TItem> batch,
        AccountEmail account,
        string nothingSet)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(nothingSet);

        return (batch.Sent.Count == 0
                ? nothingSet
                : "Set " + string.Join(", ", batch.Sent.Select(static half => half.Secret.Secret.ToString())) + " from " + account.Value + ".")
            + (batch.Failed.Count == 0 ? string.Empty : " Not set: " + string.Join("; ", batch.Failed) + ".");
    }
}

internal sealed record SecretWriteBatch<TItem>(
    IReadOnlyList<(TItem Item, SecretTarget Secret, DateTimeOffset SetAt)> Sent,
    IReadOnlyList<string> Failed,
    bool RateLimited);
