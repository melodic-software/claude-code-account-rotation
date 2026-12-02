using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core.Accounts;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Endpoints;

/// <summary>
/// Starts <see cref="KeyCreditReset"/> for each organization a key secret was
/// set in, and returns without waiting for it: the mark only logs, so no answer
/// waits on its read and PATCH, and the PATCH still goes through the gh write
/// gate. Nothing starts after a rate limit, or for a repository secret, which
/// no organization variable covers.
/// </summary>
internal sealed partial class KeyCreditMarks(IGhApiReader github, IGhVariableWriter variables, TimeProvider clock, ILogger<KeyCreditMarks> logger)
{
    public void Start(IEnumerable<CiTokenSecret> set, bool rateLimited)
    {
        ArgumentNullException.ThrowIfNull(set);
        string[] organizations = rateLimited
            ? []
            : [.. set.Where(static secret => secret.Scope == CiSecretScope.Organization).Select(static secret => secret.Owner)];
        if (organizations.Length == 0)
        {
            return;
        }

        _ = KeyCreditReset.MarkAsync(organizations, github, variables, clock, logger).ContinueWith(
            static (mark, state) => LogMarkFailed((ILogger)state!, mark.Exception!.GetBaseException()),
            logger,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "the KEY_CREDIT_RESET_AT mark stopped on an unexpected error")]
    private static partial void LogMarkFailed(ILogger logger, Exception exception);
}
