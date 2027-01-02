using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Routing;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed partial class ApiKeyAutoRotator
{
    private async Task<ApiKeyAutoRotationPassResult> ExecutePassAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = ci.Clock.GetUtcNow();
        int accountsCleared = await ClearResetAccountsAsync(now, cancellationToken);

        Result<Func<CiRole, bool>, string> keyedRead = await ci.LaneCatalog.KeyedForWriteAsync(cancellationToken);
        if (keyedRead.IsFailure)
        {
            LogCatalogUnavailable(logger, keyedRead.Error);
            await marks.RecordOutcomeAsync(now, "Skipped: lane catalog unreadable.", keyedRead.Error);
            return new ApiKeyAutoRotationPassResult(false, false, accountsCleared, 0, 0, 0, 0, "Skipped: lane catalog unreadable.", keyedRead.Error);
        }

        Roster roster = await ci.RosterFile.ReadCompleteAsync(cancellationToken);
        Dictionary<string, List<CiRole>> rolesByOrg = KeyedRolesByOrganization(roster, keyedRead.Value);
        if (rolesByOrg.Count == 0)
        {
            string emptySummary = accountsCleared > 0
                ? $"Cleared {accountsCleared} reset account(s); no keyed organization roles configured."
                : "No keyed organization roles to check.";
            await marks.RecordOutcomeAsync(now, emptySummary, error: null);
            return new ApiKeyAutoRotationPassResult(false, false, accountsCleared, 0, 0, 0, 0, emptySummary, Error: null);
        }

        RotationPass pass = new(now, keyedRead.Value) { AccountsCleared = accountsCleared };
        foreach ((string organization, List<CiRole> orgRoles) in rolesByOrg.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            await CheckOrganizationAsync(pass, organization, orgRoles, cancellationToken);
            if (pass.RateLimited)
            {
                break;
            }
        }

        if (!pass.RateLimited)
        {
            await marks.ForgetFailedStopsAsync(rolesByOrg.Keys.Except(pass.FailedStops));
        }

        ApiKeyAutoRotationPassResult result = pass.ToResult();
        await marks.RecordOutcomeAsync(now, result.Summary, result.Error);
        return result;
    }

    private async Task CheckOrganizationAsync(RotationPass pass, string organization, List<CiRole> roles, CancellationToken cancellationToken)
    {
        Result<string?, GhApiFailure> costGateRead = await ReadCostGateAsync(organization, pass.Errors, cancellationToken);
        if (costGateRead.IsFailure)
        {
            pass.RateLimited = costGateRead.Error.RateLimited;
            if (!pass.RateLimited && marks.Snapshot.FailedStopPassesFor(organization) > 0)
            {
                await RecordFailedStopAsync(pass, organization);
            }

            return;
        }

        OrganizationCheck check = new(organization, roles, costGateRead.Value);
        await ReviewGateMarksAsync(pass, check);
        if (check.GateValue is null)
        {
            await ForgetAutoDisabledAsync(pass, organization);
            pass.Notes.Add($"Skipped API key rotation in {organization}: {CostGate.Name} is unset (fail-closed).");
            LogCostGateUnset(logger, organization, CostGate.Name);
            return;
        }

        if (check.HasUnexpectedValue || CostGate.IsRunning(check.GateValue))
        {
            await ForgetAutoDisabledAsync(pass, organization);
            await ReplaceExhaustedKeysAsync(pass, check, cancellationToken);
        }
        else if (marks.Snapshot.IsAutoDisabled(organization))
        {
            await ReenableAsync(pass, check, cancellationToken);
        }
    }

    private async Task ReviewGateMarksAsync(RotationPass pass, OrganizationCheck check)
    {
        string organization = check.Organization;
        if (check.HasUnexpectedValue)
        {
            pass.Errors.Add($"{organization}: {CostGate.Name} holds an unexpected value; use lowercase true or false.");
        }
        else if (marks.Snapshot.IsUnexpectedValueNotified(organization))
        {
            await marks.TryUpdateAsync(snapshot => snapshot.WithUnexpectedValueNotified(organization, notified: false));
        }

        bool recordUnusable = marks.Snapshot.IsRecordDropped(organization)
            || (check.HasUnexpectedValue && marks.Snapshot.IsAutoDisabled(organization));
        if (!recordUnusable)
        {
            return;
        }

        await marks.TryUpdateAsync(snapshot => snapshot.WithoutAutoDisabled(organization));
        if (check.HasUnexpectedValue || check.GateValue == CostGate.StoppedValueText)
        {
            string note = $"{organization}: the record of an earlier disable can't be used, so the tool will not turn API keys back on. If they should be on once credit is available, do it by hand.";
            pass.Notes.Add(note);
            await marks.NotifyBestEffortAsync("API keys need a manual start", note);
        }
    }

    private async Task ForgetAutoDisabledAsync(RotationPass pass, string organization)
    {
        if (marks.Snapshot.IsAutoDisabled(organization))
        {
            _ = await TrySetAutoDisabledAsync(organization, disabled: false, pass.Errors);
        }
    }

    private async Task ReplaceExhaustedKeysAsync(RotationPass pass, OrganizationCheck check, CancellationToken cancellationToken)
    {
        string organization = check.Organization;
        (int detected, pass.RateLimited) = await DetectCreditStopsAsync(organization, pass.IsKeyed, pass.Now, pass.Errors, cancellationToken);
        pass.AccountsExhausted += detected;
        if (pass.RateLimited)
        {
            return;
        }

        Roster roster = await ci.RosterFile.ReadCompleteAsync(cancellationToken);
        List<CiRole> exhaustedRoles = [.. check.Roles.Where(role => roster.HolderOf(role, keyHalf: true) is RosterEntry holder && ApiCreditPool.IsExhausted(holder, pass.Now))];
        if (exhaustedRoles.Count == 0)
        {
            return;
        }

        (RosterEntry Account, string ApiKey)? spare = await SelectTopSpareAsync(roster, pass.IsKeyed, pass.Now, cancellationToken);
        if (check.HasUnexpectedValue && spare is not null)
        {
            pass.Notes.Add($"Did not rotate {exhaustedRoles.Count} exhausted role(s) in {organization}: {CostGate.Name} holds an unexpected value.");
            await marks.NotifyUnexpectedValueOnceAsync(organization);
        }
        else if (spare is (RosterEntry account, string apiKey))
        {
            await SendSpareAsync(pass, check, new KeyTransfer(organization, exhaustedRoles, account, apiKey, StampSynchronously: false), cancellationToken);
        }
        else if (check.Roles.Any(role => roster.HolderOf(role, keyHalf: true) is RosterEntry holder && !ApiCreditPool.IsExhausted(holder, pass.Now)))
        {
            pass.Notes.Add($"No eligible spare API key available in {organization}; {exhaustedRoles.Count} role(s) remain exhausted while other role(s) still hold credit.");
        }
        else
        {
            await DisableAsync(pass, check, cancellationToken);
        }
    }

    private async Task SendSpareAsync(RotationPass pass, OrganizationCheck check, KeyTransfer transfer, CancellationToken cancellationToken)
    {
        (int sent, pass.RateLimited) = await RotateRolesAsync(
            transfer,
            () => StillAsReadAsync(check.Organization, check.GateValue, ownsDisable: false, pass.Errors),
            pass.Errors,
            cancellationToken);
        pass.RolesRotated += sent;
        if (sent > 0)
        {
            string account = transfer.Account.Email.Value;
            string note = $"Rotated {sent} keyed role(s) in {check.Organization} to {account}.";
            pass.Notes.Add(note);
            LogRotated(logger, sent, check.Organization, account);
            await marks.NotifyBestEffortAsync("API key rotated", note);
        }
    }

    private async Task DisableAsync(RotationPass pass, OrganizationCheck check, CancellationToken cancellationToken)
    {
        string organization = check.Organization;
        CostGateWrite write = await TrySetCostGateAsync(organization, check.GateValue, running: false, pass.Errors, cancellationToken);
        switch (write)
        {
            case CostGateWrite.Written or CostGateWrite.WrittenWithoutRecord:
                pass.OrganizationsDisabled++;
                string updatedText = $"{CostGate.Name}={CostGate.StoppedValueText}";
                string note = $"All eligible promo API keys exhausted; set {updatedText} in {organization}."
                    + (write == CostGateWrite.Written ? string.Empty : ManualStart);
                pass.Notes.Add(note);
                LogDisabledAllExhausted(logger, organization, updatedText);
                await marks.NotifyBestEffortAsync("API keys disabled", note);
                break;
            case CostGateWrite.NotWritten:
                pass.Notes.Add($"Did not disable API keys in {organization}: see the error. The next check tries again.");
                await RecordFailedStopAsync(pass, organization);
                break;
            default:
                pass.RateLimited = true;
                break;
        }
    }

    private async Task ReenableAsync(RotationPass pass, OrganizationCheck check, CancellationToken cancellationToken)
    {
        Roster roster = await ci.RosterFile.ReadCompleteAsync(cancellationToken);
        if (await SelectTopSpareAsync(roster, pass.IsKeyed, pass.Now, cancellationToken) is not (RosterEntry account, string apiKey))
        {
            return;
        }

        List<CiRole> unheldRoles = [.. check.Roles.Where(role => roster.HolderOf(role, keyHalf: true) is null)];
        if (unheldRoles.Count > 0)
        {
            string missing = string.Join(", ", unheldRoles.Select(static role => role.Name));
            pass.Notes.Add($"Did not re-enable {CostGate.Name} in {check.Organization}: keyed role(s) without a recorded key holder ({missing}) must be assigned manually.");
            return;
        }

        List<CiRole> rolesToPush = [.. check.Roles.Where(role => roster.HolderOf(role, keyHalf: true)!.Email != account.Email)];
        bool everyRoleHoldsTheKey = await PushFreshKeyAsync(
            pass,
            check,
            new KeyTransfer(check.Organization, rolesToPush, account, apiKey, StampSynchronously: true),
            cancellationToken);
        if (!everyRoleHoldsTheKey)
        {
            return;
        }

        CostGateWrite write = await TrySetCostGateAsync(check.Organization, check.GateValue, running: true, pass.Errors, cancellationToken);
        pass.RateLimited = write == CostGateWrite.RateLimited;
        if (write == CostGateWrite.Written)
        {
            pass.OrganizationsReenabled++;
            string updatedText = $"{CostGate.Name}={CostGate.RunningValueText}";
            string note = $"Promo API credit available on {account.Email.Value}; set {updatedText} in {check.Organization}.";
            pass.Notes.Add(note);
            LogReenabled(logger, check.Organization, account.Email.Value, updatedText);
            await marks.NotifyBestEffortAsync("API keys re-enabled", note);
        }
    }

    private async Task<bool> PushFreshKeyAsync(RotationPass pass, OrganizationCheck check, KeyTransfer transfer, CancellationToken cancellationToken)
    {
        if (transfer.Roles.Count == 0)
        {
            pass.RateLimited = await KeyCreditReset.MarkAsync([check.Organization], ci.Reader, variableWriter, ci.Clock, logger);
            return !pass.RateLimited;
        }

        (int sent, pass.RateLimited) = await RotateRolesAsync(
            transfer,
            () => StillAsReadAsync(check.Organization, check.GateValue, ownsDisable: true, pass.Errors),
            pass.Errors,
            cancellationToken);
        pass.RolesRotated += sent;
        return !pass.RateLimited && sent == transfer.Roles.Count;
    }

    private async Task RecordFailedStopAsync(RotationPass pass, string organization)
    {
        pass.FailedStops.Add(organization);
        await marks.CountFailedStopAsync(organization);
    }

    private sealed record OrganizationCheck(string Organization, List<CiRole> Roles, string? GateValue)
    {
        public bool HasUnexpectedValue => IsUnexpected(GateValue);
    }

    private sealed class RotationPass(DateTimeOffset now, Func<CiRole, bool> isKeyed)
    {
        public DateTimeOffset Now => now;

        public Func<CiRole, bool> IsKeyed => isKeyed;

        public int AccountsCleared { get; init; }

        public int AccountsExhausted { get; set; }

        public int RolesRotated { get; set; }

        public int OrganizationsDisabled { get; set; }

        public int OrganizationsReenabled { get; set; }

        public bool RateLimited { get; set; }

        public List<string> Notes { get; } = [];

        public List<string> Errors { get; } = [];

        public HashSet<string> FailedStops { get; } = [with(StringComparer.OrdinalIgnoreCase)];

        public ApiKeyAutoRotationPassResult ToResult() => new(
            Skipped: false,
            RateLimited,
            AccountsCleared,
            AccountsExhausted,
            RolesRotated,
            OrganizationsDisabled,
            OrganizationsReenabled,
            Summary(),
            Errors.Count == 0 ? null : string.Join(" ", Errors));

        private string Summary()
        {
            if (RateLimited)
            {
                return "Stopped early on GitHub API rate limit.";
            }

            if (Notes.Count > 0)
            {
                return string.Join(" ", Notes);
            }

            (int Count, string Done)[] steps =
            [
                (AccountsCleared, $"cleared {AccountsCleared} reset account(s)"),
                (AccountsExhausted, $"marked {AccountsExhausted} exhausted account(s)"),
                (RolesRotated, $"rotated {RolesRotated} role(s)"),
                (OrganizationsDisabled, $"disabled API keys in {OrganizationsDisabled} org(s)"),
                (OrganizationsReenabled, $"re-enabled API keys in {OrganizationsReenabled} org(s)"),
            ];
            string joined = string.Join("; ", steps.Where(static step => step.Count > 0).Select(static step => step.Done));
            return joined.Length == 0
                ? "Checked API key credits; no rotation needed."
                : char.ToUpperInvariant(joined[0]) + joined[1..] + ".";
        }
    }
}
