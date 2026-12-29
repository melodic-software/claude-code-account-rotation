using System.Globalization;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.SecretStore;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed partial class ClaudeCliSetupTokenDelivery
{
    private readonly ICiSecretWriter _secrets;
    private readonly ISecretStore _keys;
    private readonly CredentialMutationGate? _gate;
    private readonly KeyCreditMarks? _marks;
    private readonly TimeSpan _gateTimeout;
    private readonly RosterFile _roster;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public ClaudeCliSetupTokenDelivery(CiTokenDelivery delivery, TimeProvider clock, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _secrets = delivery.Secrets;
        _roster = delivery.Roster;
        _clock = clock;
        _logger = logger;
        StoredKeyAccess? storedKeys = delivery.StoredKeys;
        _keys = storedKeys?.Keys ?? new UnavailableSecretStore("no OS store was given to read the key from");
        _gate = storedKeys?.Gate;
        _gateTimeout = storedKeys?.GateTimeout ?? TimeSpan.FromSeconds(10);
        _marks = storedKeys?.Marks;
    }

    public async Task DeliverAsync(CiTokenRequest request, string token, Action<LoginSessionState, string> settle)
    {
        string? previous = await _keys.ReadAsync(SecretKind.CiToken, request.Email, CancellationToken.None) is { IsSuccess: true, Value: string stored } ? stored : null;
        Result<Unit, string> kept = await _keys.WriteAsync(SecretKind.CiToken, request.Email, token, CancellationToken.None);
        if (kept.IsFailure)
        {
            LogTokenNotKept(request.Email.Value);
        }

        HalfWrites writes = await WriteHalvesAsync(request, token);
        _marks?.Start(writes.Set.Where(static half => half.IsKey).Select(static half => half.Role.Key!.Secret), writes.RateLimited);

        using IDisposable? permit = kept.IsSuccess ? await TryHoldGateAsync() : null;
        KeptToken keptToken = await JudgeKeptAsync(request.Email, token, kept, previous);
        var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
        if (writes.Set.Count == 0)
        {
            await SettleNothingSetAsync(request.Email, writes, keptToken, today, settle);
            return;
        }

        await RecordDeliveryAsync(request.Email, writes, keptToken, today, settle);
    }

    private async Task<HalfWrites> WriteHalvesAsync(CiTokenRequest request, string token)
    {
        (string? key, string? keyError) = request.Roles.Any(static role => role.Key is not null)
            ? await ReadKeyAsync(request.Email)
            : (null, null);

        List<(RoleTarget Role, bool IsKey, DateTimeOffset SetAt)> set = [];
        List<(RoleTarget Role, bool IsKey, string Error)> failed = [];
        string? stop = null;
        foreach ((RoleTarget role, bool isKey, SecretTarget target) in request.Roles.SelectMany(static role => role.Key is SecretTarget keyTarget
            ? new[] { (role, false, role.Token), (role, true, keyTarget) }
            : [(role, false, role.Token)]))
        {
            string? error = stop ?? (isKey ? keyError : null) ?? await WriteSecretAsync(target, isKey ? key! : token);
            if (error is null)
            {
                LogSecretSet(request.Email.Value, target.Secret.Name);
                set.Add((role, isKey, _clock.GetUtcNow()));
                continue;
            }

            LogSecretFailed(request.Email.Value, target.Secret.Name);
            failed.Add((role, isKey, error));
            if (error == ICiSecretWriter.RateLimitMessage)
            {
                stop = SecretWrites.RateLimitStop;
            }
        }

        return new HalfWrites(set, failed, RateLimited: stop is not null);
    }

    private async Task<string?> WriteSecretAsync(SecretTarget target, string value)
    {
        Result<Unit, string> written = await _secrets.SetAsync(target.Secret, target.Visibility, target.Repositories, value, CancellationToken.None);
        return written.IsSuccess ? null : written.Error;
    }

    private async Task<KeptToken> JudgeKeptAsync(AccountEmail email, string token, Result<Unit, string> kept, string? previous)
    {
        if (kept.IsFailure)
        {
            return new KeptToken(StillStored: false, previous, " The token could not be kept in the OS store (" + kept.Error.TrimEnd('.') + "), so Assign to role cannot send it again.");
        }

        bool stillStored = await _keys.ReadAsync(SecretKind.CiToken, email, CancellationToken.None) is { IsSuccess: true, Value: string held }
            && string.Equals(held, token, StringComparison.Ordinal);
        return new KeptToken(stillStored, previous, stillStored ? string.Empty : " The stored CI token was replaced or deleted while this ran, so this one is not kept.");
    }

    private async Task SettleNothingSetAsync(
        AccountEmail email,
        HalfWrites writes,
        KeptToken kept,
        DateOnly today,
        Action<LoginSessionState, string> settle)
    {
        bool recorded = kept.StillStored && await RecordKeptAsync(email, today, kept.Previous);
        string reason = writes.Failed.Count == 1 ? writes.Failed[0].Error : NotSet(writes.Failed, holders: null);
        settle(
            LoginSessionState.Failed,
            "The token was made but could not be stored: " + reason.TrimEnd('.')
            + (recorded
                ? ". It is kept in this machine's OS store; send it with Assign to role once that is fixed."
                : ". The token was not kept anywhere, so it can never be used; start again once that is fixed."));
    }

    private async Task RecordDeliveryAsync(
        AccountEmail email,
        HalfWrites writes,
        KeptToken kept,
        DateOnly today,
        Action<LoginSessionState, string> settle)
    {
        Dictionary<(RoleTarget, bool), string> holders = [];
        bool removed = false;
        try
        {
            await _roster.UpdateAsync(
                roster =>
                {
                    RosterEntry? found = roster.Find(email);
                    removed = found is null;
                    AddOtherHolders(holders, roster, email, writes.Failed);
                    RosterEntry entry = WithHalves(found ?? new RosterEntry(email), writes.Set, today);
                    if (kept.StillStored)
                    {
                        entry = entry with { CiTokenStoredOn = today };
                    }

                    return removed ? roster.With(entry).Without(email) : roster.With(entry);
                },
                CancellationToken.None,
                via: LaneVia.Assign);
        }
#pragma warning disable CA1031 // The secrets are already set, so any roster failure must still end in a message that says so; it is logged here.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogRosterNotUpdated(email.Value, exception.GetType().Name, exception);
            await SettleRosterNotUpdatedAsync(email, writes, kept, today, settle);
            return;
        }

        string keptNote = kept.Note;
        if (removed && kept.StillStored)
        {
            _ = await _keys.DeleteAsync(SecretKind.CiToken, email, CancellationToken.None);
            keptNote = string.Empty;
        }

        string expires = " The token expires around " + today.AddDays((int)ClaudeCliSetupTokenRunner.TokenLifetime.TotalDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".";
        string outcome = removed
            ? "Set " + writes.SetNames + " from " + email.Value + ", but the roster was not updated because that account was removed while this ran; no account on the roster backs those halves now."
            : "Set " + writes.SetNames + " from " + email.Value + ".";
        string notSet = writes.Failed.Count == 0 ? string.Empty : " " + NotSet(writes.Failed, holders, email.Value);
        settle(writes.Outcome, outcome + notSet + expires + keptNote);
    }

    private async Task SettleRosterNotUpdatedAsync(
        AccountEmail email,
        HalfWrites writes,
        KeptToken kept,
        DateOnly today,
        Action<LoginSessionState, string> settle)
    {
        string keptNote = kept.Note;
        if (kept.StillStored)
        {
            await RestoreAsync(email, kept.Previous);
            keptNote = kept.Previous is null ? " The token was not kept in the OS store." : " The token was not kept in the OS store; the one stored before it still is.";
        }

        string tokenNames = string.Join("; ", writes.Set.Where(static half => !half.IsKey).Select(static half => half.Role.Token.Secret.ToString()));
        string byHand = tokenNames.Length == 0
            ? string.Empty
            : " On this card open Edit, set \"CI token generated on\" to " + today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                + " and the CI secret name and where to each of these in turn, saving each: " + tokenNames + ".";
        string notSet = writes.Failed.Count == 0 ? string.Empty : " " + NotSet(writes.Failed, holders: null);
        settle(
            writes.Outcome,
            "Set " + writes.SetNames + ", but the roster could not be updated, so the card does not show it yet." + byHand + notSet + keptNote);
    }

    private static void AddOtherHolders(
        Dictionary<(RoleTarget, bool), string> holders,
        Roster roster,
        AccountEmail email,
        IEnumerable<(RoleTarget Role, bool IsKey, string Error)> halves)
    {
        foreach ((RoleTarget role, bool isKey, _) in halves)
        {
            if (roster.Entries.FirstOrDefault(other => other.Email != email && other.CiRoles.Any(held => held.Role.Equals(role.Role) && (isKey ? held.HasKey : held.HasToken))) is RosterEntry holder)
            {
                holders[(role, isKey)] = holder.Email.Value;
            }
        }
    }

    private static RosterEntry WithHalves(RosterEntry entry, IEnumerable<(RoleTarget Role, bool IsKey, DateTimeOffset SetAt)> halves, DateOnly today)
    {
        RosterEntry claiming = entry;
        foreach ((RoleTarget role, bool isKey, DateTimeOffset setAt) in halves)
        {
            claiming = isKey ? claiming.ClaimingKey(role.Role, today, setAt) : claiming.ClaimingToken(role.Role, today, setAt);
        }

        return claiming;
    }

    private async Task<IDisposable?> TryHoldGateAsync() =>
        _gate is null ? null : await _gate.TryAcquireAsync(_gateTimeout, CancellationToken.None);

    private async Task<bool> RecordKeptAsync(AccountEmail email, DateOnly today, string? previous)
    {
        bool recorded = false;
        bool gone = false;
        try
        {
            await _roster.UpdateAsync(
                roster =>
                {
                    if (roster.Find(email) is not RosterEntry entry)
                    {
                        gone = true;
                        return roster;
                    }

                    recorded = true;
                    return roster.With(entry with { CiTokenStoredOn = today });
                },
                CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            recorded = false;
        }

        if (!recorded)
        {
            await RestoreAsync(email, gone ? null : previous);
        }

        return recorded;
    }

    private async Task RestoreAsync(AccountEmail email, string? previous) =>
        _ = previous is null
            ? await _keys.DeleteAsync(SecretKind.CiToken, email, CancellationToken.None)
            : await _keys.WriteAsync(SecretKind.CiToken, email, previous, CancellationToken.None);

    private async Task<(string? Key, string? Error)> ReadKeyAsync(AccountEmail email)
    {
        Result<string?, string> read = await _keys.ReadAsync(SecretKind.ConsoleApiKey, email, CancellationToken.None);
        if (read.IsFailure)
        {
            return (null, "the OS store could not read this account's Console key: " + read.Error);
        }

        return read.Value is null
            ? (null, "this account has no Console key in the OS store; paste it with Set API key")
            : (read.Value, null);
    }

    private static CiTokenSecret Secret(RoleTarget role, bool isKey) => isKey ? role.Key!.Secret : role.Token.Secret;

    private static string NotSet(List<(RoleTarget Role, bool IsKey, string Error)> failed, Dictionary<(RoleTarget, bool), string>? holders, string? email = null) =>
        "Not set: " + string.Join("; ", failed.Select(half =>
        {
            string line = half.Role.Role.Name + " " + (half.IsKey ? "key" : "token") + " (" + Secret(half.Role, half.IsKey) + "): " + half.Error.TrimEnd('.');
            bool split = half.Role.Key is not null && !failed.Any(other => other.Role == half.Role && other.IsKey != half.IsKey);
            if (!split || email is null)
            {
                return line;
            }

            string other = holders is not null && holders.TryGetValue((half.Role, half.IsKey), out string? holder) ? "from " + holder : "not from any account on the roster";
            return line + ". The role is split: " + (half.IsKey ? "token from " + email + ", key " + other : "token " + other + ", key from " + email)
                + "; " + (half.IsKey ? "re-send the key with Push API key" : "re-send the token with Generate CI token");
        })) + ".";

    [LoggerMessage(Level = LogLevel.Information, Message = "CI token for {Account} set as secret {Secret}")]
    private partial void LogSecretSet(string account, string secret);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CI token for {Account} could not be stored as secret {Secret}")]
    private partial void LogSecretFailed(string account, string secret);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CI token for {Account} could not be kept in the OS store")]
    private partial void LogTokenNotKept(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CI token for {Account} was set but the roster could not be updated ({Failure})")]
    private partial void LogRosterNotUpdated(string account, string failure, Exception exception);

    private sealed record KeptToken(bool StillStored, string? Previous, string Note);

    private sealed record HalfWrites(
        List<(RoleTarget Role, bool IsKey, DateTimeOffset SetAt)> Set,
        List<(RoleTarget Role, bool IsKey, string Error)> Failed,
        bool RateLimited)
    {
        public string SetNames => string.Join(", ", Set.Select(static half => Secret(half.Role, half.IsKey).ToString()));

        public LoginSessionState Outcome => Failed.Count == 0 ? LoginSessionState.Completed : LoginSessionState.Failed;
    }
}
