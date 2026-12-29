using ClaudeCodeAccountRotation.App.Fleet;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal delegate Task ActiveUsageRefreshDelay(TimeSpan interval, CancellationToken cancellationToken);

internal sealed partial class ActiveUsageRefreshLoop(
    FleetRuntimeConfig runtimeConfig,
    RefreshRecords records,
    QuotaRefreshWorker worker,
    TimeProvider clock,
    ActiveUsageRefreshDelay delay,
    ILogger<ActiveUsageRefreshLoop> logger) : BackgroundService
{
    internal static readonly TimeSpan StaleSkewTolerance = TimeSpan.FromSeconds(30);

    private static TimeSpan Interval(AutomationSettings settings)
    {
        int local = settings.Local.ActiveRefreshIntervalMinutes;
        int ci = settings.Ci.ActiveRefreshIntervalMinutes;
        int minutes = (settings.Local.Enabled, settings.Ci.ActiveRefreshEnabled) switch
        {
            (true, false) => local,
            (false, true) => ci,
            _ => Math.Min(local, ci),
        };
        return TimeSpan.FromMinutes(Math.Max(LocalAutomationOptions.MinActiveRefreshIntervalMinutes, minutes));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await delay(Interval(runtimeConfig.Automation), stoppingToken);
                _ = await TryStartAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                LogPassFailed(logger, exception.GetType().Name);
            }
        }
    }

    internal async Task<bool> TryStartAsync(CancellationToken cancellationToken)
    {
        if (!runtimeConfig.Automation.ActiveRefreshEnabled || records.State.InProgress || records.State.LockedUntil(clock.GetUtcNow()) is not null)
        {
            return false;
        }

        IReadOnlyList<FleetHolder> holders = await records.HolderReader.ReadActiveHoldersAsync(cancellationToken);
        Roster roster = await records.RosterFile.ReadAsync(cancellationToken);
        DateTimeOffset now = clock.GetUtcNow();
        AutomationSettings settings = runtimeConfig.Automation;
        TimeSpan interval = Interval(settings);
        TimeSpan tolerance = interval > TimeSpan.FromMinutes(1)
            ? StaleSkewTolerance
            : TimeSpan.FromTicks(interval.Ticks / 2);
        DateTimeOffset staleBefore = now - interval + tolerance;
        IReadOnlySet<AccountEmail> accounts = Candidates(roster, holders, records.State, staleBefore, settings);
        return accounts.Count > 0 && settings.ActiveRefreshEnabled && records.State.LockedUntil(now) is null
            && worker.TryStart(new RefreshRequest(Account: null, ActiveAccounts: accounts, LiveOnly: !settings.Ci.ActiveRefreshEnabled));
    }

    internal static IReadOnlySet<AccountEmail> Candidates(
        Roster roster,
        IReadOnlyList<FleetHolder> holders,
        QuotaState state,
        DateTimeOffset staleBefore,
        AutomationSettings settings)
    {
        HashSet<AccountEmail> accounts = [];
        if (settings.Ci.ActiveRefreshEnabled)
        {
            accounts.UnionWith(roster.Entries
                .Where(static entry => entry.BacksCiRole && !entry.IsRotationExcluded)
                .Select(static entry => entry.Email));
        }

        if (!settings.Local.Enabled)
        {
            return accounts;
        }

        foreach (AccountEmail email in BurnOrderPlanner.OnlineLiveHolderAccounts(holders))
        {
            if (roster.Find(email) is not ({ IsRotationExcluded: true } or { HasTokenHalf: true })
                && !(state.LatestFor(email)?.CapturedAt >= staleBefore || state.ObservedFor(email)?.CapturedAt >= staleBefore))
            {
                accounts.Add(email);
            }
        }

        return accounts;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled active usage refresh could not start ({Failure})")]
    private static partial void LogPassFailed(ILogger logger, string failure);
}
