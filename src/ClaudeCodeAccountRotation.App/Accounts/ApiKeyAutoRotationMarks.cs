using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed partial class ApiKeyAutoRotationMarks(
    ApiKeyAutoRotationStateFile stateFile,
    IDesktopNotifier notifier,
    ILogger<ApiKeyAutoRotationMarks> logger)
{
    private const int FailedStopPassesBeforeNotifying = 2;

    public ApiKeyAutoRotationSnapshot Snapshot => stateFile.Snapshot;

    public async Task NotifyUnexpectedValueOnceAsync(string organization)
    {
        if (stateFile.Snapshot.IsUnexpectedValueNotified(organization))
        {
            return;
        }

        await TryUpdateAsync(snapshot => snapshot.WithUnexpectedValueNotified(organization, notified: true));
        await NotifyBestEffortAsync("API key switch needs fixing", $"{organization}: exhausted keys were not rotated. Set {ConfigurationSwitchCatalog.Default.CostGate.Name} to lowercase true or false.");
    }

    public async Task CountFailedStopAsync(string organization)
    {
        int passes = stateFile.Snapshot.FailedStopPassesFor(organization) + 1;
        if (passes > FailedStopPassesBeforeNotifying)
        {
            return;
        }

        await TryUpdateAsync(snapshot => snapshot.WithFailedStopPasses(organization, passes));
        if (passes == FailedStopPassesBeforeNotifying)
        {
            await NotifyBestEffortAsync("API keys not disabled", $"{organization}: no credit was left, but {ConfigurationSwitchCatalog.Default.CostGate.Name} could not be turned off in two checks in a row. The tool keeps trying. If there is still no credit, set it to lowercase {ConfigurationSwitchCatalog.Default.CostGate.StoppedValueText} by hand.");
        }
    }

    public async Task ForgetFailedStopsAsync(IEnumerable<string> organizations)
    {
        foreach (string organization in organizations.Where(name => stateFile.Snapshot.FailedStopPassesFor(name) > 0))
        {
            await TryUpdateAsync(snapshot => snapshot.WithFailedStopPasses(organization, passes: 0));
        }
    }

    public async Task RecordOutcomeAsync(DateTimeOffset checkedAt, string summary, string? error) =>
        await TryUpdateAsync(snapshot => snapshot with
        {
            LastCheckedAt = checkedAt,
            LastSummary = summary,
            LastError = error,
        });

    public async Task<string?> TryUpdateAsync(Func<ApiKeyAutoRotationSnapshot, ApiKeyAutoRotationSnapshot> change)
    {
        try
        {
            await stateFile.UpdateAsync(change, CancellationToken.None);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            string failure = exception.GetType().Name;
            LogStateWriteFailed(logger, failure);
            return failure;
        }
    }

    public async Task NotifyBestEffortAsync(string title, string body)
    {
        Result<Unit, string> shown = await notifier.ShowAsync(title, body, CancellationToken.None);
        if (shown.IsFailure)
        {
            LogNotificationFailed(logger, shown.Error);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not persist api-key-auto-rotation.json: {ExceptionType}")]
    private static partial void LogStateWriteFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Desktop notification for API key auto-rotation failed: {Reason}")]
    private static partial void LogNotificationFailed(ILogger logger, string reason);
}
