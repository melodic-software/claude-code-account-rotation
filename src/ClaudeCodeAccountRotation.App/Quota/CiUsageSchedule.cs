using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Quota;

/// <summary>Waits one interval between scheduled reads. Its own type, so a test's instant pacing delay is never taken for it.</summary>
internal delegate Task ScheduleDelay(TimeSpan interval, CancellationToken cancellationToken);

/// <summary>
/// The fifteen-minute usage read of every unpaused account that backs a CI
/// role. Before polling Anthropic it checks <see cref="QuotaState.LatestFor"/>
/// so accounts already refreshed within <see cref="FreshSkipWindow"/> (for
/// example, synced recently from an online peer) are skipped without causing a
/// self-inflicted 30-minute double-skip on consecutive ticks, while offline
/// peers still poll normally. It starts the same pass the refresh routes start,
/// through <see cref="QuotaRefreshWorker.TryStart"/>, so the per-account budget,
/// the endpoint lockouts and the one-pass-at-a-time rule all still hold.
/// </summary>
internal sealed partial class CiUsageSchedule(
    QuotaRefreshWorker worker,
    QuotaState state,
    RosterFile rosterFile,
    TimeProvider timeProvider,
    ScheduleDelay delay,
    ILogger<CiUsageSchedule>? logger = null) : BackgroundService
{
    /// <summary>Basis: the owner's decision on the usage alerts, "a background usage read every 15 minutes".</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Freshness window within which a recent snapshot (e.g., peer-synced) skips
    /// redundant polling without causing a tick's own <c>T + δ</c> write to make
    /// the next <c>T + 15m</c> tick skip until <c>T + 30m</c>.
    /// </summary>
    public static readonly TimeSpan FreshSkipWindow = Interval / 2;

    private readonly ILogger<CiUsageSchedule> _logger = logger ?? NullLogger<CiUsageSchedule>.Instance;

    /// <summary>
    /// Returns the unpaused CI-role accounts whose latest snapshot is absent or
    /// at least <see cref="FreshSkipWindow"/> old at <paramref name="now"/>.
    /// </summary>
    internal static IReadOnlyList<AccountEmail> SelectStaleCiRoleAccounts(
        Roster roster,
        QuotaState state,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(state);

        List<AccountEmail> stale = [];
        foreach (RosterEntry entry in roster.Entries)
        {
            if (!entry.BacksCiRole || entry.Paused)
            {
                continue;
            }

            UsageSnapshot? latest = state.LatestFor(entry.Email);
            if (latest is null || now - latest.CapturedAt >= FreshSkipWindow)
            {
                stale.Add(entry.Email);
            }
        }

        return stale;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                DateTimeOffset now = timeProvider.GetUtcNow();
                if (state.LockedUntil(now) is not null)
                {
                    continue;
                }

                Roster roster = await rosterFile.ReadAsync(stoppingToken);
                IReadOnlyList<AccountEmail> stale = SelectStaleCiRoleAccounts(roster, state, now);
                if (stale.Count > 0)
                {
                    worker.TryStart(RefreshRequest.Named(stale));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogTickFailed(exception.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "scheduled CI usage tick could not read roster ({Failure}); will retry next tick")]
    private partial void LogTickFailed(string failure);
}
