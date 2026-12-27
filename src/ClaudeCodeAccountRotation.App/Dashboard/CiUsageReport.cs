using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Dashboard;

internal sealed record CiUsageReport(
    bool Finished,
    IReadOnlyList<CiUsageRow> Accounts,
    long? ElapsedMs = null,
    int? WaitLimitSeconds = null)
{
    public static CiUsageReport For(
        bool finished,
        Roster roster,
        QuotaState quota,
        DateTimeOffset capturedAt,
        bool allAccounts = false,
        long? elapsedMs = null,
        int? waitLimitSeconds = null)
    {
        ArgumentNullException.ThrowIfNull(roster);
        ArgumentNullException.ThrowIfNull(quota);
        return new CiUsageReport(
            finished,
            [.. roster.Entries
                .Select(static (entry, index) => (entry, index))
                .Where(row => allAccounts || row.entry.BacksCiRole)
                .Select(row => new CiUsageRow(
                    row.index,
                    [.. row.entry.CiRoles.Select(static assignment => assignment.Role.Name)],
                    row.entry.Email.Value,
                    DashboardAssembler.Refresh(quota.OutcomeFor(row.entry.Email)),
                    DashboardAssembler.Usage(quota.MergedFor(row.entry.Email), capturedAt)))],
            elapsedMs,
            waitLimitSeconds);
    }
}

internal sealed record CiUsageRow(int Index, IReadOnlyList<string> Roles, string Email, RefreshStateView Refresh, UsageView Usage);
