using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Accounts;

/// <summary>Waits one interval between scheduled API key credit checks.</summary>
internal delegate Task ApiKeyAutoRotationDelay(TimeSpan interval, CancellationToken cancellationToken);

/// <summary>
/// Leader-only background timer for opt-in CI Console API key auto-rotation.
/// Keeps polling on <see cref="ApiKeyAutoRotationCoordinator.PollInterval"/>
/// and skips passes while <c>apiKeyAutoRotation.enabled</c> is false so
/// runtime toggles take effect without restarting the host.
/// </summary>
internal sealed partial class ApiKeyAutoRotationSchedule(
    ApiKeyAutoRotationCoordinator coordinator,
    ApiKeyAutoRotationDelay delay,
    ILogger<ApiKeyAutoRotationSchedule> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await delay(coordinator.PollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            if (!coordinator.IsEnabled)
            {
                continue;
            }

            try
            {
                _ = await coordinator.RunPassAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Background timer must not crash the host on an unexpected error.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogPassFailed(logger, exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Scheduled API key auto-rotation pass failed unexpectedly")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
