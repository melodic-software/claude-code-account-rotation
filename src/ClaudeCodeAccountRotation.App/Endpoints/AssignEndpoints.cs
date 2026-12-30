using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Dashboard;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using static ClaudeCodeAccountRotation.App.Endpoints.EndpointRefusals;

namespace ClaudeCodeAccountRotation.App.Endpoints;

internal static partial class AssignEndpoints
{
    internal const string McpClientHeaderName = AppHeaders.McpClientHeaderName;
    internal const string McpClientHeaderValue = AppHeaders.McpClientHeaderValue;

    private const string RowShape = "{ account, role, halves }";
    private const string UnrecordedStop = "not sent, because the roster could not record an earlier row";

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        RouteGroupBuilder api = routes.MapGroup("/api").AddEndpointFilter<SameOriginMutationFilter>();
        api.MapPost("/accounts/{email}/assign", AssignOrDelegateAsync);
        api.MapPost("/assign", AssignBatchOrDelegateAsync);
        SmartRotateEndpoints.Map(api);
        routes.MapGet("/api/assign/{id}", ReadJobAsync);
    }

    internal static Result<AssignGuardOptions, string> ReadGuardOptions(HttpRequest request, JsonObject body) =>
        SmartRotateEndpoints.ReadGuardOptions(request, body);

    internal static JsonObject WithGuardOptions(JsonObject body, AssignGuardOptions guards) =>
        SmartRotateEndpoints.WithGuardOptions(body, guards);

    private static async Task<IResult> AssignOrDelegateAsync(
        string email,
        JsonObject body,
        HttpContext http,
        [AsParameters] Services services,
        FleetCiDelegator delegation)
    {
        CancellationToken cancellationToken = http.RequestAborted;
        Result<AssignGuardOptions, string> guards = ReadGuardOptions(http.Request, body);
        if (guards.IsFailure)
        {
            return Results.BadRequest(new { error = guards.Error });
        }

        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsSuccess && ParseRow(parsed.Value, body) is { IsSuccess: true } row)
        {
            IResult? delegated = await delegation.TryDelegateSingleAssignAsync(
                (row.Value.Account, row.Value.Token, row.Value.Key),
                WithGuardOptions(body, guards.Value),
                services.LocalAccess,
                cancellationToken);
            if (delegated is not null)
            {
                return delegated;
            }
        }

        return await AssignAsync(email, body, services, cancellationToken, guards.Value);
    }

    private static async Task<IResult> AssignBatchOrDelegateAsync(
        JsonObject body,
        HttpContext http,
        [AsParameters] Services services,
        FleetCiDelegator delegation,
        CancellationToken cancellationToken)
    {
        Result<AssignGuardOptions, string> guards = ReadGuardOptions(http.Request, body);
        if (guards.IsFailure)
        {
            return Results.BadRequest(new { error = guards.Error });
        }

        if (TryExtractBatchDelegationRows(body) is { Count: > 0 } batchRows)
        {
            IResult? delegated = await delegation.TryDelegateBatchAssignAsync(
                batchRows,
                WithGuardOptions(body, guards.Value),
                services.LocalAccess,
                cancellationToken);
            if (delegated is not null)
            {
                return delegated;
            }
        }

        return await AssignBatchAsync(body, services, cancellationToken, guards.Value);
    }

    private static async Task<IResult> ReadJobAsync(
        string id,
        AssignJobs jobs,
        FleetCiDelegator delegation,
        CancellationToken cancellationToken)
    {
        if (jobs.Find(id) is AssignJob job)
        {
            return Results.Ok(job.View());
        }

        return await delegation.TryGetDelegatedAssignJobAsync(id, cancellationToken)
            ?? Results.NotFound(new { error = "no assign job with that id is running or finished in the last 10 minutes" });
    }

    internal static async Task<IResult> AssignAsync(
        string email,
        JsonObject body,
        Services services,
        CancellationToken cancellationToken,
        AssignGuardOptions? guards = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        AssignGuardOptions effectiveGuards = guards ?? AssignGuardOptions.Default;
        Result<AccountEmail, string> parsed = AccountEmail.Parse(email);
        if (parsed.IsFailure)
        {
            return Results.BadRequest(new { error = parsed.Error });
        }

        Result<AssignRow, IResult> row = ParseRow(parsed.Value, body);
        if (row.IsFailure)
        {
            return row.Error;
        }

        if (effectiveGuards.DryRun)
        {
            Result<IReadOnlyList<PreparedRow>, IResult> preview = await PrepareAsync(
                [row.Value],
                _ => ApiKeyEndpoints.CostAnswer(body),
                services,
                effectiveGuards,
                cancellationToken);
            return preview.IsFailure ? preview.Error : SmartRotateEndpoints.DryRunResponse(preview.Value, effectiveGuards);
        }

        Result<IResult, AssignRefusal> answered = await services.Jobs.HoldingAsync(
            row.Value.Role,
            () => AssignHeldAsync(row.Value, body, services, effectiveGuards, cancellationToken));
        return answered.IsFailure ? Refused(answered.Error.Code, answered.Error.Message) : answered.Value;
    }

    private static async Task<IResult> AssignHeldAsync(
        AssignRow row,
        JsonObject body,
        Services services,
        AssignGuardOptions guards,
        CancellationToken cancellationToken)
    {
        Result<IReadOnlyList<PreparedRow>, IResult> prepared = await PrepareAsync(
            [row],
            _ => ApiKeyEndpoints.CostAnswer(body),
            services,
            guards,
            cancellationToken);
        if (prepared.IsFailure)
        {
            return prepared.Error;
        }

        PreparedRow only = prepared.Value[0];
        SentRow sent = await SendRowAsync(only, services);
        services.Marks.Start(sent.KeySet ? [only.Role.KeySecret!] : [], sent.RateLimited);
        if (sent.Unrecorded)
        {
            return Results.Json(new { error = sent.Message }, statusCode: StatusCodes.Status500InternalServerError);
        }

        return Results.Ok(new AssignView(DashboardAssembler.View(sent.Updated, services.LaneCatalog.IsKeyedNow, services.Clock.GetUtcNow()), sent.Message, sent.Failed));
    }

    internal static async Task<IResult> AssignBatchAsync(
        JsonObject body,
        Services services,
        CancellationToken cancellationToken,
        AssignGuardOptions? guards = null)
    {
        ArgumentNullException.ThrowIfNull(body);
        AssignGuardOptions effectiveGuards = guards ?? AssignGuardOptions.Default;
        if (body["rows"] is not JsonArray items || items.Count == 0)
        {
            return Results.BadRequest(new { error = "rows is a list of one or more " + RowShape });
        }

        Result<IReadOnlyList<AssignRow>, IResult> rows = ParseBatchRows(items);
        if (rows.IsFailure)
        {
            return rows.Error;
        }

        Dictionary<AccountEmail, JsonObject> costSettings = CostSettingsByAccount(body["costSettings"] as JsonObject);
        Result<IReadOnlyList<PreparedRow>, IResult> prepared = await PrepareAsync(
            rows.Value,
            account => ApiKeyEndpoints.CostAnswerFromSettings(costSettings.GetValueOrDefault(account)),
            services,
            effectiveGuards,
            cancellationToken);
        if (prepared.IsFailure)
        {
            return prepared.Error;
        }

        if (effectiveGuards.DryRun)
        {
            return SmartRotateEndpoints.DryRunResponse(prepared.Value, effectiveGuards);
        }

        IReadOnlyList<PreparedRow> toSend = prepared.Value;
        Result<AssignJobView, AssignRefusal> accepted = services.Jobs.Start(
            [.. toSend.Select(static row => (row.Account.Value, row.Role))],
            started => SendJobAsync(started, toSend, services));
        return accepted.IsFailure
            ? Refused(accepted.Error.Code, accepted.Error.Message)
            : Results.Accepted("/api/assign/" + accepted.Value.Id, new AssignAcceptedView(accepted.Value.Id, accepted.Value.Rows));
    }

    private static Result<IReadOnlyList<AssignRow>, IResult> ParseBatchRows(JsonArray items)
    {
        static Result<IReadOnlyList<AssignRow>, IResult> Refuse(string error) =>
            Result<IReadOnlyList<AssignRow>, IResult>.Failure(Results.BadRequest(new { error }));

        List<AssignRow> rows = [];
        HashSet<CiRole> roles = [];
        foreach (JsonNode? item in items)
        {
            if (item is not JsonObject rowBody)
            {
                return Refuse("each row is " + RowShape);
            }

            Result<AccountEmail, string> account = rowBody["account"] is JsonValue value && value.TryGetValue(out string? text)
                ? AccountEmail.Parse(text)
                : Result<AccountEmail, string>.Failure("each row names its account");
            if (account.IsFailure)
            {
                return Refuse(account.Error);
            }

            Result<AssignRow, IResult> row = ParseRow(account.Value, rowBody);
            if (row.IsFailure)
            {
                return Result<IReadOnlyList<AssignRow>, IResult>.Failure(row.Error);
            }

            if (!roles.Add(row.Value.Role))
            {
                return Refuse("role: " + row.Value.Role + " is in more than one row");
            }

            rows.Add(row.Value);
        }

        return Result<IReadOnlyList<AssignRow>, IResult>.Success(rows);
    }

    private static Dictionary<AccountEmail, JsonObject> CostSettingsByAccount(JsonObject? settings)
    {
        Dictionary<AccountEmail, JsonObject> byAccount = [];
        foreach ((string key, JsonNode? value) in settings ?? [])
        {
            Result<AccountEmail, string> account = AccountEmail.Parse(key);
            if (account.IsSuccess && value is JsonObject answer)
            {
                byAccount[account.Value] = answer;
            }
        }

        return byAccount;
    }

    private static List<(AccountEmail Account, bool WantToken, bool WantKey)>? TryExtractBatchDelegationRows(JsonObject? body)
    {
        if (body?["rows"] is not JsonArray items || items.Count == 0)
        {
            return null;
        }

        List<(AccountEmail, bool, bool)> extracted = [];
        foreach (JsonNode? item in items)
        {
            if (item is not JsonObject rowBody
                || rowBody["account"] is not JsonValue accVal
                || !accVal.TryGetValue(out string? accText)
                || AccountEmail.Parse(accText) is not { IsSuccess: true } account
                || ParseRow(account.Value, rowBody) is not { IsSuccess: true } parsed)
            {
                return null;
            }

            extracted.Add((parsed.Value.Account, parsed.Value.Token, parsed.Value.Key));
        }

        return extracted;
    }

    private static Result<AssignRow, IResult> ParseRow(AccountEmail account, JsonObject body)
    {
        (bool token, bool key)? halves = body["halves"] is JsonValue value && value.TryGetValue(out string? text)
            ? text switch
            {
                "token" => (true, false),
                "key" => (false, true),
                "both" => (true, true),
                _ => null,
            }
            : null;
        if (halves is not (bool wantToken, bool wantKey))
        {
            return Result<AssignRow, IResult>.Failure(Results.BadRequest(new { error = "halves is token, key, or both" }));
        }

        Result<IReadOnlyList<CiRole>?, string> named = body["role"] is JsonNode role
            ? CiTokenEndpoints.ParseRoles(new JsonObject { ["roles"] = new JsonArray(role.DeepClone()) })
            : Result<IReadOnlyList<CiRole>?, string>.Failure("role is one role, as Generate CI token names one");
        bool hasExpectedCurrent = body.ContainsKey("expectedCurrentAccount");
        string? expectedCurrent = body["expectedCurrentAccount"] is JsonValue expectedVal && expectedVal.TryGetValue(out string? expectedText)
            ? expectedText
            : null;
        return named.IsFailure
            ? Result<AssignRow, IResult>.Failure(Results.BadRequest(new { error = named.Error }))
            : Result<AssignRow, IResult>.Success(new AssignRow(account, named.Value![0], wantToken, wantKey, hasExpectedCurrent, expectedCurrent));
    }

    private static async Task<Result<IReadOnlyList<PreparedRow>, IResult>> PrepareAsync(
        IReadOnlyList<AssignRow> rows,
        Func<AccountEmail, CostSettingsAnswer> costAnswer,
        Services services,
        AssignGuardOptions guards,
        CancellationToken cancellationToken)
    {
        Roster roster = await services.RosterFile.ReadForUpdateAsync(cancellationToken);
        if (await SmartRotateEndpoints.CheckGuardsAsync(rows, roster, guards, services, cancellationToken) is IResult guardRefusal)
        {
            return Result<IReadOnlyList<PreparedRow>, IResult>.Failure(guardRefusal);
        }

        Result<WriteKeying, string> keying = await services.LaneCatalog.KeyingForWriteAsync(cancellationToken);
        if (keying.IsFailure)
        {
            return Result<IReadOnlyList<PreparedRow>, IResult>.Failure(Refused("CatalogUnreadable", keying.Error));
        }

        LaneCatalog? catalog = services.LaneCatalog.Snapshot.Catalog;
        RowChecks checks = new(roster, keying.Value, catalog, costAnswer);
        List<PreparedRow> prepared = [];
        foreach (AssignRow row in rows)
        {
            Result<PreparedRow, IResult> one = await PrepareRowAsync(row, checks, services, cancellationToken);
            if (one.IsFailure)
            {
                return Result<IReadOnlyList<PreparedRow>, IResult>.Failure(one.Error);
            }

            prepared.Add(one.Value);
        }

        return Result<IReadOnlyList<PreparedRow>, IResult>.Success(prepared);
    }

    private static async Task<Result<PreparedRow, IResult>> PrepareRowAsync(
        AssignRow row,
        RowChecks checks,
        Services services,
        CancellationToken cancellationToken)
    {
        static Result<PreparedRow, IResult> Refuse(IResult refusal) => Result<PreparedRow, IResult>.Failure(refusal);

        AccountEmail account = row.Account;
        RosterEntry? entry = checks.Roster.Find(account);
        if (entry is null)
        {
            return Refuse(NotOnRoster(account));
        }

        if (RoleRefusal(row, checks, services) is IResult roleRefusal)
        {
            return Refuse(roleRefusal);
        }

        List<(bool IsKey, CiTokenSecret Secret, string Value)> halves = [];
        if (row.Token)
        {
            Result<string, IResult> token = await ReadStoredAsync(entry, SecretKind.CiToken, services, cancellationToken);
            if (token.IsFailure)
            {
                return Refuse(token.Error);
            }

            halves.Add((false, row.Role.TokenSecret, token.Value));
        }

        if (row.Key)
        {
            Result<string, IResult> key = await ReadStoredAsync(entry, SecretKind.ConsoleApiKey, services, cancellationToken);
            if (key.IsFailure)
            {
                return Refuse(key.Error);
            }

            if (checks.FirstKeyRowOf(account)
                && await ApiKeyEndpoints.CostGateAsync(account, checks.CostAnswer(account), new(services.RosterFile, services.Quota, services.Clock), cancellationToken) is IResult gate)
            {
                return Refuse(gate);
            }

            halves.Add((true, row.Role.KeySecret!, key.Value));
        }

        List<(bool IsKey, SecretTarget Secret, string Value)> writes = [];
        foreach ((bool isKey, CiTokenSecret secret, string value) in halves)
        {
            Result<SecretTarget, GhApiFailure> access = await services.GitHub.ReadAccessAsync(secret, cancellationToken);
            if (access.IsFailure)
            {
                return Refuse(Refused("SecretUnreadable", CiTokenEndpoints.Describe(access.Error)));
            }

            writes.Add((isKey, access.Value, value));
        }

        return Result<PreparedRow, IResult>.Success(new PreparedRow(account, row.Role, entry.CiTokenStoredOn, writes));
    }

    private static IResult? RoleRefusal(AssignRow row, RowChecks checks, Services services)
    {
        CiRole role = row.Role;
        if (checks.Catalog is LaneCatalog catalog && !services.LaneCatalog.IsListed(role, catalog))
        {
            return Results.BadRequest(new { error = "role: " + role + " is not in the lane catalog or extraTokenSecrets" });
        }

        if (!row.Key)
        {
            return null;
        }

        if (checks.Keying.KeyHalfRefusal is string unreadable)
        {
            return Refused("CatalogUnreadable", unreadable);
        }

        return checks.Keyed(role) && role.KeySecret is not null
            ? null
            : Refused("NoKeySecret", role + " takes no API key: its lanes read a token only. Assign its token alone.");
    }

    private static async Task<Result<string, IResult>> ReadStoredAsync(
        RosterEntry entry,
        SecretKind kind,
        Services services,
        CancellationToken cancellationToken)
    {
        Result<string?, string> read = await services.Store.ReadRecordedAsync(entry, kind, cancellationToken);
        if (read.IsFailure)
        {
            return Result<string, IResult>.Failure(Refused("KeyStoreUnavailable", read.Error));
        }

        if (read.Value is string stored)
        {
            return Result<string, IResult>.Success(stored);
        }

        return Result<string, IResult>.Failure(kind == SecretKind.CiToken
            ? Refused("NoStoredToken", "No CI token is stored for " + entry.Email.Value + " on this machine. Generate CI token, or paste one with Store CI token.")
            : Refused("NoConsoleKey", "No Console API key is stored for " + entry.Email.Value + " on this machine. Set it first (Set API key)."));
    }

    private static async Task SendJobAsync(AssignJob job, IReadOnlyList<PreparedRow> rows, Services services)
    {
        List<CiTokenSecret> keysSet = [];
        bool rateLimited = false;
        string? stopped = null;
        for (int index = 0; index < rows.Count; index++)
        {
            if (stopped is not null)
            {
                job.NotSent(index, "Nothing was set: " + stopped + ".");
                continue;
            }

            job.Sending(index);
            SentRow sent = await SendRowAsync(rows[index], services);
            if (sent.Failed == 0 && !sent.Unrecorded)
            {
                job.Sent(index, sent.Message);
            }
            else
            {
                job.Failed(index, sent.Message);
            }

            if (sent.KeySet)
            {
                keysSet.Add(rows[index].Role.KeySecret!);
            }

            rateLimited |= sent.RateLimited;
            stopped = (sent.RateLimited, sent.Unrecorded) switch
            {
                (true, _) => SecretWrites.RateLimitStop,
                (false, true) => UnrecordedStop,
                (false, false) => null,
            };
        }

        services.Marks.Start(keysSet, rateLimited);
    }

    private static async Task<SentRow> SendRowAsync(PreparedRow row, Services services)
    {
        SecretWriteBatch<bool> batch = await SecretWrites.SendAsync(
            row.Writes,
            services.Writer,
            services.Clock,
            (isKey, secret, isSet) =>
            {
                string half = isKey ? "key" : "token";
                if (isSet)
                {
                    LogAssigned(services.Logger, half, row.Account.Value, secret.Secret.Name);
                }
                else
                {
                    LogAssignFailed(services.Logger, half, row.Account.Value, secret.Secret.Name);
                }
            });

        return await RecordAsync(row, batch, services);
    }

    private static async Task<SentRow> RecordAsync(PreparedRow row, SecretWriteBatch<bool> batch, Services services)
    {
        (AccountEmail account, CiRole target, DateOnly? storedOn, _) = row;
        var today = DateOnly.FromDateTime(services.Clock.GetLocalNow().DateTime);
        string message = SecretWrites.Describe(batch, account, "Nothing was set.");
        RosterEntry? updated = null;
        bool removed = false;
        bool keySet = batch.Sent.Any(static half => half.Item);
        try
        {
            await services.RosterFile.UpdateAsync(
                roster =>
                {
                    if (batch.Sent.Count == 0)
                    {
                        updated = roster.Find(account);
                        return roster;
                    }

                    RosterEntry? found = roster.Find(account);
                    removed = found is null;
                    RosterEntry entry = found ?? new RosterEntry(account);
                    DateOnly tokenDay = entry.CiTokenStoredOn ?? storedOn ?? today;
                    foreach ((bool isKey, _, DateTimeOffset setAt) in batch.Sent)
                    {
                        entry = isKey ? entry.ClaimingKey(target, today, setAt) : entry.ClaimingToken(target, tokenDay, setAt);
                    }

                    updated = removed ? null : entry;
                    return removed ? roster.With(entry).Without(account) : roster.With(entry);
                },
                CancellationToken.None,
                via: LaneVia.Assign);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogUnrecorded(services.Logger, exception, account.Value, target.ToString());
            return new SentRow(
                message + " The roster could not record it (" + exception.GetType().Name + "), so the card does not show it yet; assign again to record it.",
                batch.Failed.Count,
                null,
                Unrecorded: true,
                batch.RateLimited,
                keySet);
        }

        if (removed)
        {
            message += " " + account.Value + " was removed while this ran, so no account on the roster backs those halves now.";
        }

        return new SentRow(message, batch.Failed.Count, updated, Unrecorded: false, batch.RateLimited, keySet);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "stored {Half} of {Account} assigned to secret {Secret}")]
    private static partial void LogAssigned(ILogger logger, string half, string account, string secret);

    [LoggerMessage(Level = LogLevel.Warning, Message = "stored {Half} of {Account} could not be assigned to secret {Secret}")]
    private static partial void LogAssignFailed(ILogger logger, string half, string account, string secret);

    [LoggerMessage(Level = LogLevel.Warning, Message = "the roster could not record {Account} on role {Role} after assigning")]
    private static partial void LogUnrecorded(ILogger logger, Exception exception, string account, string role);

    internal sealed record AssignRow(
        AccountEmail Account,
        CiRole Role,
        bool Token,
        bool Key,
        bool HasExpectedCurrent = false,
        string? ExpectedCurrentAccount = null);

    internal sealed record PreparedRow(AccountEmail Account, CiRole Role, DateOnly? StoredOn, IReadOnlyList<(bool IsKey, SecretTarget Secret, string Value)> Writes);

    internal sealed record AssignGuardOptions(
        ConflictPolicy ConflictPolicy = ConflictPolicy.AvoidLiveHolders,
        bool DryRun = false,
        bool HasExpectedCurrent = false,
        string? ExpectedCurrentAccount = null)
    {
        public static AssignGuardOptions Default { get; } = new();
    }

    private sealed record SentRow(string Message, int Failed, RosterEntry? Updated, bool Unrecorded, bool RateLimited, bool KeySet);

    private sealed class RowChecks(Roster roster, WriteKeying keying, LaneCatalog? catalog, Func<AccountEmail, CostSettingsAnswer> costAnswer)
    {
        private readonly HashSet<AccountEmail> _gated = [];

        public Roster Roster => roster;

        public WriteKeying Keying => keying;

        public Func<CiRole, bool> Keyed => keying.IsKeyed;

        public LaneCatalog? Catalog => catalog;

        public Func<AccountEmail, CostSettingsAnswer> CostAnswer => costAnswer;

        public bool FirstKeyRowOf(AccountEmail account) => _gated.Add(account);
    }

    internal sealed record Services(
        RosterFile RosterFile,
        ISecretStore Store,
        ICiSecretWriter Writer,
        IGhApiReader GitHub,
        KeyCreditMarks Marks,
        AssignJobs Jobs,
        TimeProvider Clock,
        ILoggerFactory Loggers,
        LaneCatalogStore LaneCatalog,
        QuotaState Quota,
        FleetHolderReader Holders,
        DiagnosticsRingBuffer? Diagnostics = null)
    {
        public ILogger Logger { get; } = Loggers.CreateLogger(typeof(AssignEndpoints).FullName!);

        public LocalCiAccess LocalAccess { get; } = new(RosterFile, Store, Writer, GitHub);
    }
}

internal sealed record AssignView(RosterEntryView? Roster, string Message, int Failed);
