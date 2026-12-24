using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class UsageAlertNotifier
{
    public const string FileName = "alert-latch.json";

    private readonly string _path;
    private readonly IDesktopNotifier _desktop;
    private readonly ILogger<UsageAlertNotifier> _logger;
    private AlertLatch? _latch;

    public UsageAlertNotifier(string appDataDirectory, IDesktopNotifier desktop, ILogger<UsageAlertNotifier> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDataDirectory);
        _path = Path.Combine(Path.GetFullPath(appDataDirectory), FileName);
        _desktop = desktop;
        _logger = logger;
    }

    public async Task NotifyAsync(
        IReadOnlyList<UsageAlert> alerts,
        Roster roster,
        Func<AccountEmail, IReadOnlyList<UsageLimit>> limits,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        IEnumerable<FleetHolder>? activeHolders = null,
        ConflictPolicy conflictPolicy = ConflictPolicy.AvoidLiveHolders,
        BurnPolicy? burnPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(roster);
        _latch ??= new AlertLatch(await ReadAsync(cancellationToken));
        HashSet<AccountEmail> activeCiAccounts =
        [
            .. roster.Entries.Where(static entry => entry.BacksCiRole).Select(static entry => entry.Email),
        ];
        IReadOnlyList<UsageAlert> fresh = _latch.Admit(alerts, now, activeCiAccounts, out bool changed);
        if (changed)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                await AtomicJsonFile.WriteAsync(_path, ToJson(_latch.Snapshot()), cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogLatchNotWritten(exception.GetType().Name);
            }
        }

        if (fresh.Count == 0)
        {
            return;
        }

        foreach (UsageAlert alert in fresh)
        {
            (string title, string body) = Text(alert, roster, limits, now, activeHolders, conflictPolicy, burnPolicy);
            Result<Unit, string> shown = await _desktop.ShowAsync(title, body, cancellationToken);
            if (shown.IsFailure)
            {
                LogNotShown(shown.Error);
            }
        }
    }

    internal static (string Title, string Body) Text(
        UsageAlert alert,
        Roster roster,
        Func<AccountEmail, IReadOnlyList<UsageLimit>> limits,
        DateTimeOffset now,
        IEnumerable<FleetHolder>? activeHolders = null,
        ConflictPolicy conflictPolicy = ConflictPolicy.AvoidLiveHolders,
        BurnPolicy? burnPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(alert);
        ArgumentNullException.ThrowIfNull(roster);
        RosterEntry? entry = roster.Find(alert.Account);
        string title = Name(entry, alert.Account) + ": " + alert.Window + " usage at " + Percent(alert.Percent);
        StringBuilder body = new();
        IReadOnlyList<string> roles = [.. (entry?.CiRoles ?? []).Select(static assignment => assignment.Role.Name)];
        body.Append(roles.Count == 1 ? "Backs CI role " : "Backs CI roles ").Append(string.Join(", ", roles)).Append(". ");
        body.Append("Past the ").Append(Percent(alert.Threshold)).Append(alert.Level == AlertLevel.Critical ? " critical threshold. " : " warning. ");
        AccountEmail? spare = UsageAlerts.BestSpare(roster, alert.Account, limits, now, activeHolders, conflictPolicy, burnPolicy, requireStoredCiToken: true)
            ?? UsageAlerts.BestSpare(roster, alert.Account, limits, now, activeHolders, conflictPolicy, burnPolicy, requireStoredCiToken: false);
        if (spare is AccountEmail bestSpare)
        {
            double used = UsageAlerts.Open(limits(bestSpare), now).Max(static limit => limit.Percent);
            body.Append("Best spare: ").Append(Name(roster.Find(bestSpare), bestSpare)).Append(" (").Append(Percent((decimal)used)).Append(" used).");
        }
        else
        {
            body.Append("No spare account has headroom.");
        }

        return (title, body.ToString());
    }

    private static string Name(RosterEntry? entry, AccountEmail email) =>
        string.IsNullOrWhiteSpace(entry?.Alias) ? email.Value : entry.Alias;

    private static string Percent(decimal value) =>
        Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";

    private async Task<IReadOnlyList<LatchedAlert>> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (JsonNode.Parse(await SharedFileReader.ReadAllBytesAsync(_path, cancellationToken)) is not JsonArray array)
            {
                return [];
            }

            List<LatchedAlert> entries = [];
            foreach (JsonObject item in array.OfType<JsonObject>())
            {
                if (item["account"]?.GetValue<string>() is string account
                    && AccountEmail.Parse(account) is { IsSuccess: true } email
                    && item["window"]?.GetValue<string>() is string window
                    && Enum.TryParse(item["level"]?.GetValue<string>(), ignoreCase: true, out AlertLevel level))
                {
                    DateTimeOffset? resets = item["resetsAt"]?.GetValue<string>() is string text
                        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset parsed)
                        ? parsed
                        : null;
                    entries.Add(new LatchedAlert(email.Value, window, level, resets));
                }
            }

            return entries;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or FormatException)
        {
            return [];
        }
    }

    private static JsonArray ToJson(IReadOnlyList<LatchedAlert> entries) =>
        [.. entries.Select(static entry => (JsonNode)new JsonObject
        {
            ["account"] = entry.Account.Value,
            ["window"] = entry.Window,
            ["level"] = entry.Level == AlertLevel.Critical ? "critical" : "warning",
            ["resetsAt"] = entry.ResetsAt?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        })];

    [LoggerMessage(Level = LogLevel.Warning, Message = "a usage alert notification was not shown: {Reason}")]
    private partial void LogNotShown(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the usage alert latch could not be written ({Failure})")]
    private partial void LogLatchNotWritten(string failure);
}
