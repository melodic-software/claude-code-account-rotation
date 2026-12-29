using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Security;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Quota;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Quota;

internal sealed partial class FollowerStatuslinePusher(
    Func<HttpClient> createClient,
    Func<(string Url, string Token)?> resolveLeader,
    SideName side,
    ILogger<FollowerStatuslinePusher> logger)
{
    private readonly Lock _gate = new();
    private LastPushed? _last;

    public static SideName ResolveSideName(ClaudeCodeAccountRotationConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (!string.IsNullOrWhiteSpace(configuration.Mailbox))
        {
            string trimmed = Path.TrimEndingDirectorySeparator(configuration.Mailbox.Trim());
            string leaf = Path.GetFileName(trimmed);
            if (!string.IsNullOrWhiteSpace(leaf) && SideName.IsValidSegment(leaf))
            {
                return new SideName(leaf);
            }
        }

        return SideName.Wsl;
    }

    public async Task PushAsync(StatuslineSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Account is not AccountEmail account)
        {
            return;
        }

        LastPushed current = new(account, snapshot.CapturedAt, snapshot.FiveHourPercent, snapshot.SevenDayPercent);
        lock (_gate)
        {
            if (_last == current)
            {
                return;
            }
        }

        if (resolveLeader() is not (string url, string token))
        {
            return;
        }

        JsonObject payload = new()
        {
            ["capturedAt"] = snapshot.CapturedAt,
            ["sessionId"] = snapshot.SessionId,
            ["account"] = account.Value,
            ["fiveHourPercent"] = snapshot.FiveHourPercent,
            ["fiveHourResetsAt"] = snapshot.FiveHourResetsAt,
            ["sevenDayPercent"] = snapshot.SevenDayPercent,
            ["sevenDayResetsAt"] = snapshot.SevenDayResetsAt,
        };

        string endpoint = url.TrimEnd('/') + "/api/sides/" + Uri.EscapeDataString(side.Value) + "/usage-observation";
        try
        {
            HttpClient client = createClient();
            using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add(SameOriginMutationFilter.HeaderName, "1");
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                lock (_gate)
                {
                    _last = current;
                }
            }
            else
            {
                LogPushRefused(logger, side.Value, (int)response.StatusCode);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            if (logger.IsEnabled(LogLevel.Debug))
            {
                string failure = exception.GetType().Name;
                LogPushFailed(logger, side.Value, failure);
            }
        }
    }

    private readonly record struct LastPushed(
        AccountEmail Account,
        DateTimeOffset CapturedAt,
        double? FiveHourPercent,
        double? SevenDayPercent);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Leader refused statusline push for side {Side} with HTTP {StatusCode}")]
    private static partial void LogPushRefused(ILogger logger, string side, int statusCode);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Could not push statusline observation for side {Side} to leader ({Failure})")]
    private static partial void LogPushFailed(ILogger logger, string side, string failure);
}
