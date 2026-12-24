using System.Globalization;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class KeyCreditReset
{
    public const string Name = "KEY_CREDIT_RESET_AT";

    public static string Stamp(DateTimeOffset now) =>
        now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static async Task<bool> MarkAsync(
        IEnumerable<string> organizations,
        IGhApiReader reader,
        IGhVariableWriter writer,
        TimeProvider clock,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(organizations);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(clock);
        foreach (string organization in organizations.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Result<VariableVisibility, GhApiFailure> visibility = await reader.GetOrganizationVariableVisibilityAsync(organization, Name, CancellationToken.None);
            if (visibility.IsFailure)
            {
                LogUnread(logger, organization, visibility.Error);
                if (visibility.Error.RateLimited)
                {
                    return true;
                }

                continue;
            }

            string stamp = Stamp(clock.GetUtcNow());
            Result<Unit, GhApiFailure> set = await writer.SetOrganizationVariableAsync(organization, Name, stamp, visibility.Value, CancellationToken.None);
            if (set.IsFailure)
            {
                LogNotSet(logger, Name, organization, set.Error.Message);
                if (set.Error.RateLimited)
                {
                    return true;
                }

                continue;
            }

            LogSet(logger, Name, organization, stamp);
        }

        return false;
    }

    private static void LogUnread(ILogger logger, string organization, GhApiFailure failure)
    {
        if (failure.Status == 404 && !failure.RateLimited)
        {
            LogAbsent(logger, Name, organization);
        }
        else
        {
            LogNotSet(logger, Name, organization, failure.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Name} in org {Organization} set to {Stamp}")]
    private static partial void LogSet(ILogger logger, string name, string organization, string stamp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Name} is not set in org {Organization} or not visible to this sign-in, so the key-credit backoff was not reset; the tool never creates it")]
    private static partial void LogAbsent(ILogger logger, string name, string organization);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Name} in org {Organization} not reset: {Reason}")]
    private static partial void LogNotSet(ILogger logger, string name, string organization, string reason);
}
