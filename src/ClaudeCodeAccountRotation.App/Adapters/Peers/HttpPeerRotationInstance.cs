using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.Http;
using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.App.Observability;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Quota;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Adapters.Peers;

internal sealed class HttpPeerRotationInstance : IPeerRotationInstance
{
    private readonly HttpClient _client;

    public HttpPeerRotationInstance(SideName side, HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        Side = side;
        _client = client;
        if (!_client.DefaultRequestHeaders.Contains(SameOriginMutationFilter.HeaderName))
        {
            _client.DefaultRequestHeaders.Add(SameOriginMutationFilter.HeaderName, "1");
        }
    }

    public SideName Side { get; }

    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public Task<Result<PeerDashboard, string>> ReadDashboardAsync(CancellationToken cancellationToken) =>
        GetAsync<ImportEndpoints.FollowerDashboardView, PeerDashboard>(
            "/api/dashboard",
            view => new PeerDashboard(
                new SideName(view.Side),
                Email(view.LiveAccount),
                Fingerprint(view.LiveFingerprint),
                Step(view.ImportJournalStep),
                view.Version,
                view.LiveAccountBlock,
                Tee(view.Tee),
                view.LoginExpiresAt,
                view.LiveLoginDead)
            {
                ProtocolVersion = view.ProtocolVersion,
            },
            cancellationToken);

    private static StatuslineSnapshot? Tee(ImportEndpoints.TeeView? view) => view is null
        ? null
        : new StatuslineSnapshot(
            view.CapturedAt,
            SessionId: null,
            Email(view.Account),
            view.FiveHourPercent,
            view.FiveHourResetsAt,
            view.SevenDayPercent,
            view.SevenDayResetsAt);

    public Task<Result<ImportAnswer, string>> ImportAsync(ImportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostAsync<ImportEndpoints.ImportRequestBody, ImportEndpoints.ImportAnswerView, ImportAnswer>(
            "/api/import",
            new ImportEndpoints.ImportRequestBody(
                request.Email.Value,
                request.ClaimedPath,
                request.Fingerprint.Sha256Hex,
                request.Account,
                request.ExportPath),
            view => new ImportAnswer(
                Fingerprint(view.ExportedFingerprint),
                Email(view.Outgoing),
                view.AlreadyImported,
                Result(view.Result)),
            cancellationToken);
    }

    public Task<Result<ImportResult, string>> CommitImportAsync(AccountEmail email, CancellationToken cancellationToken) =>
        PostAsync<ImportEndpoints.ImportCommitBody, ImportEndpoints.ImportResultView, ImportResult>(
            "/api/import/commit",
            new ImportEndpoints.ImportCommitBody(email.Value),
            view => Result(view)!,
            cancellationToken);

    public Task<Result<Unit, string>> AbortImportAsync(AccountEmail email, CancellationToken cancellationToken) =>
        PostAsync<ImportEndpoints.ImportCommitBody, JsonObject, Unit>(
            "/api/import/abort",
            new ImportEndpoints.ImportCommitBody(email.Value),
            static _ => Unit.Value,
            cancellationToken);

    public Task<Result<LogOutAnswer, string>> LogOutAsync(AccountEmail email, CancellationToken cancellationToken) =>
        PostAsync<ImportEndpoints.ImportCommitBody, ImportEndpoints.LogOutView, LogOutAnswer>(
            "/api/logout",
            new ImportEndpoints.ImportCommitBody(email.Value),
            static view => new LogOutAnswer(view.LoggedOut, view.Detail),
            cancellationToken);

    public TimeSpan UsageReadTimeout { get; init; } =
        ClaudeCliUsageReader.Bound + AnthropicEndpoints.RequestTimeout + TimeSpan.FromSeconds(10);

    public async Task<Result<PeerUsageRead, string>> ReadUsageAsync(AccountEmail email, RefreshTokenFingerprint? expected, CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(UsageReadTimeout);
        Result<PeerUsageRead, string> answer = await PostAsync<ImportEndpoints.UsageReadBody, ImportEndpoints.UsageReadView, PeerUsageRead>(
            "/api/usage/read",
            new ImportEndpoints.UsageReadBody(email.Value, expected?.Sha256Hex),
            static view => new PeerUsageRead(
                Enum.TryParse(view.Outcome, ignoreCase: false, out PeerUsageOutcome outcome) ? outcome : PeerUsageOutcome.Failed,
                view.Body,
                view.RetryAfterSeconds is double seconds ? TimeSpan.FromSeconds(seconds) : null,
                view.Detail,
                view.CapturedAt),
            bounded.Token);
        cancellationToken.ThrowIfCancellationRequested();
        return answer;
    }

    public Task<Result<ImportStatus, string>> ImportStatusAsync(AccountEmail email, CancellationToken cancellationToken) =>
        GetAsync<ImportEndpoints.ImportStatusView, ImportStatus>(
            "/api/import-status?email=" + Uri.EscapeDataString(email.Value),
            static view => new ImportStatus(
                view.Imported,
                Step(view.JournalStep),
                Fingerprint(view.LiveFingerprint),
                Account(view.LiveAccountBlock),
                view.Detail,
                view.LoginExpiresAt),
            cancellationToken);

    public async Task<Result<string, string>> ShutdownAsync(CancellationToken cancellationToken)
    {
        const string route = "/api/shutdown";
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(ReadTimeout);
        try
        {
            using HttpResponseMessage response = await _client.PostAsync(new Uri(route, UriKind.Relative), content: null, bounded.Token);
            Result<Unit, string> answer = await ProjectAsync<JsonObject, Unit>(response, route, static _ => Unit.Value, bounded.Token);
            if (answer.IsSuccess)
            {
                return Result<string, string>.Success("stopped");
            }

            return response.StatusCode == System.Net.HttpStatusCode.Conflict
                ? Result<string, string>.Failure(answer.Error)
                : Result<string, string>.Success("did not stop: " + answer.Error);
        }
        catch (Exception exception) when (Unreachable(exception))
        {
            return Result<string, string>.Success(cancellationToken.IsCancellationRequested || !bounded.IsCancellationRequested
                ? "not running: " + exception.Message
                : "did not answer within " + ReadTimeout.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s");
        }
    }

    private async Task<Result<TOut, string>> GetAsync<TView, TOut>(string route, Func<TView, TOut> project, CancellationToken cancellationToken)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(ReadTimeout);
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Get, new Uri(route, UriKind.Relative));
            AppTelemetry.InjectTraceParent(request);
            using HttpResponseMessage response = await _client.SendAsync(request, bounded.Token);
            return await ProjectAsync(response, route, project, bounded.Token);
        }
        catch (Exception exception) when (Unreachable(exception))
        {
            return Result<TOut, string>.Failure(cancellationToken.IsCancellationRequested || !bounded.IsCancellationRequested
                ? route + ": " + exception.Message
                : route + " did not answer within " + ReadTimeout.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) + " s");
        }
    }

    private async Task<Result<TOut, string>> PostAsync<TBody, TView, TOut>(
        string route,
        TBody body,
        Func<TView, TOut> project,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Post, new Uri(route, UriKind.Relative))
            {
                Content = JsonContent.Create(body),
            };
            AppTelemetry.InjectTraceParent(request);
            using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken);
            return await ProjectAsync(response, route, project, cancellationToken);
        }
        catch (Exception exception) when (Unreachable(exception))
        {
            return Result<TOut, string>.Failure(route + ": " + exception.Message);
        }
    }

    private static async Task<Result<TOut, string>> ProjectAsync<TView, TOut>(
        HttpResponseMessage response,
        string route,
        Func<TView, TOut> project,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            string? reason = null;
            try
            {
                reason = JsonNode.Parse(body) is JsonObject error ? error["error"]?.GetValue<string>() : null;
            }
            catch (JsonException exception)
            {
                _ = exception;
            }

            return Result<TOut, string>.Failure(reason ?? (route + " answered " + (int)response.StatusCode));
        }

        TView? view = await response.Content.ReadFromJsonAsync<TView>(cancellationToken);
        return view is null
            ? Result<TOut, string>.Failure(route + " answered an empty body")
            : Result<TOut, string>.Success(project(view));
    }

    private static bool Unreachable(Exception exception) =>
        exception is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException or InvalidOperationException;

    private static ImportResult? Result(ImportEndpoints.ImportResultView? view) => view is null
        ? null
        : new ImportResult(Email(view.Outgoing), Fingerprint(view.OutgoingFingerprint), view.OutgoingAccount, view.AlreadyImported);

    private static AccountEmail? Email(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : AccountEmail.Parse(value).Match(static parsed => (AccountEmail?)parsed, static _ => null);

    private static RefreshTokenFingerprint? Fingerprint(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : new RefreshTokenFingerprint(value);

    private static OAuthAccountBlock? Account(JsonObject? block)
    {
        if (block is null)
        {
            return null;
        }

        try
        {
            return OAuthAccountBlock.FromJson(block);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static ImportStep? Step(string? value) =>
        Enum.TryParse(value, ignoreCase: true, out ImportStep step) ? step : null;
}
