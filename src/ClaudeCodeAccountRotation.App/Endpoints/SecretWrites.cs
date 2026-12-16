using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Sequential writes to GitHub Actions secrets shared by Push API key and
/// Assign to role / Assign roles. Secrets are written one at a time; a failed
/// write leaves the rest to run, except a rate limit or a refusal by
/// <c>maySend</c>, asked before each write, which marks every later write not
/// sent without calling <see cref="ICiSecretWriter"/> again.
/// </summary>
internal static class SecretWrites
{
    public const string RateLimitStop = "not sent, because an earlier write hit GitHub's rate limit";

    public static async Task<SecretWriteBatch<TItem>> SendAsync<TItem>(
        IEnumerable<(TItem Item, SecretTarget Secret, string Value)> writes,
        ICiSecretWriter writer,
        TimeProvider clock,
        Action<TItem, SecretTarget> onSet,
        Action<TItem, SecretTarget> onFailed,
        Func<Task<Result<Unit, string>>>? maySend = null)
    {
        ArgumentNullException.ThrowIfNull(writes);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(onSet);
        ArgumentNullException.ThrowIfNull(onFailed);

        List<(TItem Item, SecretTarget Secret, DateTimeOffset SetAt)> sent = [];
        List<string> failed = [];
        bool rateLimited = false;
        string? refusal = null;
        foreach ((TItem item, SecretTarget secret, string value) in writes)
        {
            if (maySend is not null && !rateLimited && refusal is null && await maySend() is { IsFailure: true } refused)
            {
                refusal = refused.Error;
            }

            Result<Unit, string> set;
            if (rateLimited)
            {
                set = Result<Unit, string>.Failure(RateLimitStop);
            }
            else if (refusal is not null)
            {
                set = Result<Unit, string>.Failure(refusal);
            }
            else
            {
                set = await writer.SetAsync(secret.Secret, secret.Visibility, secret.Repositories, value, CancellationToken.None);
            }
            if (set.IsSuccess)
            {
                onSet(item, secret);
                sent.Add((item, secret, clock.GetUtcNow()));
                continue;
            }

            onFailed(item, secret);
            failed.Add(secret.Secret + ": " + set.Error);
            rateLimited |= set.Error == GhSecretWriter.RateLimitMessage;
        }

        return new SecretWriteBatch<TItem>(sent, failed, rateLimited);
    }

    /// <summary>
    /// Formats what was set and what was not, in the phrasing the endpoints
    /// return to the page.
    /// </summary>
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

/// <summary>
/// One batch of sequential secret writes: each write that succeeded with its
/// UTC instant, each failure message, and whether any write hit GitHub's rate
/// limit.
/// </summary>
internal sealed record SecretWriteBatch<TItem>(
    IReadOnlyList<(TItem Item, SecretTarget Secret, DateTimeOffset SetAt)> Sent,
    IReadOnlyList<string> Failed,
    bool RateLimited);
