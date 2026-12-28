using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed record AppEvent(
    long Sequence,
    string Type,
    DateTimeOffset Timestamp,
    JsonObject Payload)
{
    public const string StatuslineSource = "statusline";

    public JsonObject ToJson() => new()
    {
        ["id"] = Sequence,
        ["type"] = Type,
        ["timestamp"] = Timestamp.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["payload"] = Payload.DeepClone(),
    };
}

internal static class AppEventTypes
{
    public const string BurnNow = "burn_now";
    public const string CiThresholdHit = "ci_threshold_hit";
    public const string CiExhausted = "ci_exhausted";
    public const string LocalThresholdHit = "local_threshold_hit";
    public const string LocalRotationFailed = "local_rotation_failed";
    public const string CiRotationFailed = "ci_rotation_failed";
    public const string OverlapFallbackUsed = "overlap_fallback_used";
    public const string FleetExhausted = "fleet_exhausted";
    public const string RefreshFailed = "refresh_failed";
    public const string PeerOffline = "peer_offline";
    public const string CiRotated = "ci_rotated";
    public const string AccountSwitched = "account_switched";

    public const string RosterChanged = "roster_changed";
    public const string QuotaUpdated = "quota_updated";
    public const string QuotaMerged = "quota_merged";
    public const string RefreshState = "refresh_state";
    public const string AlertsChanged = "alerts_changed";
    public const string PeerSynced = "peer_synced";
    public const string PeerOnline = "peer_online";
    public const string SideChanged = "side_changed";
    public const string SettingsChanged = "settings_changed";
    public const string CredentialsChanged = "credentials_changed";
    public const string ResyncRequired = "resync_required";

    private static readonly HashSet<string> _webhookAllowed = new(StringComparer.Ordinal)
    {
        BurnNow,
        CiThresholdHit,
        CiExhausted,
        LocalThresholdHit,
        LocalRotationFailed,
        CiRotationFailed,
        OverlapFallbackUsed,
        FleetExhausted,
        RefreshFailed,
        PeerOffline,
        CiRotated,
        AccountSwitched,
    };

    public static bool IsWebhookAllowed(string type) => _webhookAllowed.Contains(type);
}

internal sealed partial class AppEventBus : IAppEventPublisher, IDisposable
{
    void IAppEventPublisher.PublishRosterChanged(JsonObject payload) =>
        _ = Publish(AppEventTypes.RosterChanged, payload);
    public void PublishSwitch(string? trigger, JsonObject payload)
    {
        if (trigger is not null)
        {
            payload["trigger"] = trigger;
        }

        _ = Publish(AppEventTypes.AccountSwitched, payload);
    }

    public const string WebhookEnvVariable = "CCAR_WEBHOOK_URL";

    private const int HistoryCapacity = 100;
    private const int SubscriberChannelCapacity = 64;
    private const int DispatchChannelCapacity = 1024;
    private static readonly TimeSpan _webhookTimeout = TimeSpan.FromSeconds(5);

    private static readonly string[] _emailPayloadKeys =
    [
        "account",
        "targetAccount",
        "nextCiPick",
        "previousAccount",
        "email",
    ];

    private readonly Lock _historyLock = new();
    private readonly Lock _handlersLock = new();
    private readonly AppEvent[] _history = new AppEvent[HistoryCapacity];
    private readonly ConcurrentDictionary<Guid, Channel<AppEvent>> _subscribers = new();
    private readonly List<Func<AppEvent, CancellationToken, Task>> _handlers = [];
    private readonly Channel<AppEvent> _handlerChannel = CreateDropOldestChannel<AppEvent>(DispatchChannelCapacity);
    private readonly Channel<(Uri Target, AppEvent Event)> _webhookChannel = CreateDropOldestChannel<(Uri Target, AppEvent Event)>(DispatchChannelCapacity);
    private readonly TimeProvider _clock;
    private readonly ILogger<AppEventBus> _logger;
    private readonly Func<Uri?> _webhookUrlResolver;
    private readonly Func<HttpClient> _httpClientFactory;
    private readonly Func<bool> _hashWebhookEmailsResolver;
    private readonly SocketsHttpHandler _defaultHandler = new() { AllowAutoRedirect = false };
    private readonly CancellationTokenSource _shutdown = new();
    private long _nextSequence;
    private int _historyHead;
    private int _historyCount;
    private int _disposed;

    public AppEventBus(
        TimeProvider clock,
        ILogger<AppEventBus> logger,
        Func<Uri?>? webhookUrlResolver = null,
        Func<HttpClient>? httpClientFactory = null,
        Func<bool>? hashWebhookEmailsResolver = null,
        string? epoch = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(logger);
        _clock = clock;
        _logger = logger;
        _webhookUrlResolver = webhookUrlResolver ?? ResolveWebhookFromEnvironment;
        _httpClientFactory = httpClientFactory ?? CreateDefaultClient;
        _hashWebhookEmailsResolver = hashWebhookEmailsResolver ?? (static () => true);
        Epoch = !string.IsNullOrWhiteSpace(epoch)
            ? epoch.Trim()
            : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        _ = Task.Run(() => RunHandlerDispatcherAsync(_shutdown.Token), CancellationToken.None);
        _ = Task.Run(() => RunWebhookDispatcherAsync(_shutdown.Token), CancellationToken.None);
    }

    public string Epoch { get; }

    public string FormatEventId(long sequence) =>
        Epoch + "-" + sequence.ToString(CultureInfo.InvariantCulture);

    internal Uri? ResolvedWebhookEndpoint => _webhookUrlResolver();

    public AppEvent Publish(string type, JsonObject payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentNullException.ThrowIfNull(payload);

        JsonObject clonedPayload = payload.DeepClone().AsObject();
        AppEvent evt;
        lock (_historyLock)
        {
            long sequence = ++_nextSequence;
            evt = new AppEvent(sequence, type, _clock.GetUtcNow(), clonedPayload);
            _history[_historyHead] = evt;
            _historyHead = (_historyHead + 1) % _history.Length;
            if (_historyCount < _history.Length)
            {
                _historyCount++;
            }

            foreach (Channel<AppEvent> channel in _subscribers.Values)
            {
                _ = channel.Writer.TryWrite(evt);
            }
        }

        DispatchBackgroundHandlers(evt);
        return evt;
    }

    public IReadOnlyList<AppEvent> Recent(int limit = 25)
    {
        lock (_historyLock)
        {
            int take = Math.Clamp(limit, 0, _historyCount);
            var result = new AppEvent[take];
            int start = (_historyHead - take + _history.Length) % _history.Length;
            for (int index = 0; index < take; index++)
            {
                result[index] = _history[(start + index) % _history.Length];
            }

            return result;
        }
    }

    public EventReplayResult Since(long lastSequence, string? epoch = null)
    {
        lock (_historyLock)
        {
            long latestSequence = _nextSequence;
            if (epoch is not null && !string.Equals(epoch, Epoch, StringComparison.OrdinalIgnoreCase))
            {
                return new EventReplayResult([], ResyncRequired: true, latestSequence, Reason: "epoch_mismatch");
            }

            if (lastSequence > latestSequence)
            {
                return new EventReplayResult([], ResyncRequired: true, latestSequence, Reason: "sequence_reset");
            }

            if (_historyCount == 0)
            {
                return new EventReplayResult([], ResyncRequired: false, latestSequence);
            }

            int oldestIndex = (_historyHead - _historyCount + _history.Length) % _history.Length;
            long oldestSequence = _history[oldestIndex].Sequence;
            if (lastSequence < oldestSequence - 1)
            {
                return new EventReplayResult([], ResyncRequired: true, latestSequence, Reason: "event_buffer_overflow");
            }

            List<AppEvent> missed = [];
            for (int offset = 0; offset < _historyCount; offset++)
            {
                AppEvent candidate = _history[(oldestIndex + offset) % _history.Length];
                if (candidate.Sequence > lastSequence)
                {
                    missed.Add(candidate);
                }
            }

            return new EventReplayResult(missed, ResyncRequired: false, latestSequence);
        }
    }

    public EventSubscription Subscribe()
    {
        var id = Guid.NewGuid();
        Channel<AppEvent> channel = CreateDropOldestChannel<AppEvent>(SubscriberChannelCapacity);
        long startSequence;
        lock (_historyLock)
        {
            startSequence = _nextSequence;
            _subscribers[id] = channel;
        }

        return new EventSubscription(this, id, channel.Reader, startSequence);
    }

    private static Channel<T> CreateDropOldestChannel<T>(int capacity) =>
        Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

    public void RegisterHandler(Func<AppEvent, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        lock (_handlersLock)
        {
            _handlers.Add(handler);
        }
    }

    internal Func<AppEvent, CancellationToken, Task>[] SnapshotHandlers()
    {
        lock (_handlersLock)
        {
            return [.. _handlers];
        }
    }

    internal static Uri? ParseWebhookUrl(string? raw) =>
        CiAutomationOptions.TryParseWebhookUrl(raw, out Uri? uri) ? uri : null;

    internal static (Uri? Endpoint, string? Source) ResolveWebhookWithSource(
        CiAutomationOptions? options,
        Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!string.IsNullOrWhiteSpace(options?.WebhookEndpoint))
        {
            return CiAutomationOptions.TryParseWebhookUrl(options.WebhookEndpoint, out Uri? configured)
                ? (configured, "config")
                : (null, null);
        }

        string? envRaw = environment(WebhookEnvVariable);
        if (!string.IsNullOrWhiteSpace(envRaw)
            && CiAutomationOptions.TryParseWebhookUrl(envRaw, out Uri? fromEnv))
        {
            return (fromEnv, "env:" + WebhookEnvVariable);
        }

        return (null, null);
    }

    internal static JsonObject FormatWebhookPayload(AppEvent evt, bool hashAccountEmails)
    {
        JsonObject root = evt.ToJson();
        if (!hashAccountEmails || root["payload"] is not JsonObject payload)
        {
            return root;
        }

        foreach (string key in _emailPayloadKeys)
        {
            if (payload[key] is JsonValue val && val.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text))
            {
                payload[key] = AppTelemetry.FormatAccountTag(text, hashAccountEmails: true);
            }
        }

        HashEmailsRecursively(payload);
        return root;
    }

    internal static string DecodePercentEncoding(string text, int maxPasses = 2)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('%', StringComparison.Ordinal))
        {
            return text;
        }

        string current = text;
        for (int pass = 0; pass < maxPasses; pass++)
        {
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(current);
            }
            catch (UriFormatException)
            {
                break;
            }

            if (string.Equals(decoded, current, StringComparison.Ordinal))
            {
                break;
            }

            current = decoded;
            if (!current.Contains('%', StringComparison.Ordinal))
            {
                break;
            }
        }

        return current;
    }

    internal static string HashEmailsInText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string decoded = DecodePercentEncoding(text);
        return EmailAddressPattern().Replace(
            decoded,
            static match =>
            {
                string raw = match.Value.Replace("%40", "@", StringComparison.OrdinalIgnoreCase);
                return AppTelemetry.FormatAccountTag(raw, hashAccountEmails: true);
            });
    }

    private static void HashEmailsRecursively(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (string key in obj.Select(static property => property.Key).ToList())
            {
                HashEmailsIn(obj[key], hashed => obj[key] = hashed);
            }
        }
        else if (node is JsonArray array)
        {
            for (int index = 0; index < array.Count; index++)
            {
                int position = index;
                HashEmailsIn(array[position], hashed => array[position] = hashed);
            }
        }
    }

    private static void HashEmailsIn(JsonNode? child, Action<string> replace)
    {
        if (child is JsonObject or JsonArray)
        {
            HashEmailsRecursively(child);
            return;
        }

        if (child is not JsonValue value || !value.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        string hashed = HashEmailsInText(text);
        if (!string.Equals(hashed, text, StringComparison.Ordinal))
        {
            replace(hashed);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _ = _handlerChannel.Writer.TryComplete();
        _ = _webhookChannel.Writer.TryComplete();
        _shutdown.Cancel();
        foreach (Channel<AppEvent> channel in _subscribers.Values)
        {
            _ = channel.Writer.TryComplete();
        }

        _subscribers.Clear();
        _defaultHandler.Dispose();
        _shutdown.Dispose();
    }

    private void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out Channel<AppEvent>? channel))
        {
            _ = channel.Writer.TryComplete();
        }
    }

    private void DispatchBackgroundHandlers(AppEvent evt)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        bool hasHandlers;
        lock (_handlersLock)
        {
            hasHandlers = _handlers.Count > 0;
        }

        if (hasHandlers)
        {
            _ = _handlerChannel.Writer.TryWrite(evt);
        }

        if (AppEventTypes.IsWebhookAllowed(evt.Type) && _webhookUrlResolver() is Uri webhookUri)
        {
            _ = _webhookChannel.Writer.TryWrite((webhookUri, evt));
        }
    }

    private async Task RunHandlerDispatcherAsync(CancellationToken token)
    {
        try
        {
            await foreach (AppEvent evt in _handlerChannel.Reader.ReadAllAsync(token))
            {
                foreach (Func<AppEvent, CancellationToken, Task> handler in SnapshotHandlers())
                {
                    try
                    {
                        await handler(evt, token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        LogHandlerFailed(evt.Type, exception.GetType().Name);
                    }
                }
            }
        }
        catch (OperationCanceledException exception) when (token.IsCancellationRequested)
        {
            _ = exception;
        }
    }

    private async Task RunWebhookDispatcherAsync(CancellationToken token)
    {
        try
        {
            await foreach ((Uri target, AppEvent evt) in _webhookChannel.Reader.ReadAllAsync(token))
            {
                await DispatchWebhookAsync(target, evt, token);
            }
        }
        catch (OperationCanceledException exception) when (token.IsCancellationRequested)
        {
            _ = exception;
        }
    }

    internal async Task DispatchWebhookAsync(Uri target, AppEvent evt, CancellationToken cancellationToken)
    {
        if (!AppEventTypes.IsWebhookAllowed(evt.Type))
        {
            return;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_webhookTimeout);
        try
        {
            JsonObject sanitized = FormatWebhookPayload(evt, _hashWebhookEmailsResolver());
            using HttpClient client = _httpClientFactory();
            using StringContent content = new(sanitized.ToJsonString(), Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await client.PostAsync(target, content, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                LogWebhookStatus(evt.Type, (int)response.StatusCode);
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException or ObjectDisposedException)
        {
            LogWebhookFailed(evt.Type, exception.GetType().Name);
        }
    }

    private static Uri? ResolveWebhookFromEnvironment() =>
        ParseWebhookUrl(Environment.GetEnvironmentVariable(WebhookEnvVariable));

    private HttpClient CreateDefaultClient() =>
        new(_defaultHandler, disposeHandler: false) { Timeout = _webhookTimeout };

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+(?:@|%40)[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex EmailAddressPattern();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event bus handler failed for {EventType} ({ExceptionType})")]
    private partial void LogHandlerFailed(string eventType, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbound webhook for {EventType} returned HTTP {StatusCode}")]
    private partial void LogWebhookStatus(string eventType, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Outbound webhook for {EventType} failed ({ExceptionType})")]
    private partial void LogWebhookFailed(string eventType, string exceptionType);

    internal sealed record EventReplayResult(
        IReadOnlyList<AppEvent> Events,
        bool ResyncRequired,
        long LatestSequence,
        string? Reason = null);

    internal sealed class EventSubscription(AppEventBus bus, Guid id, ChannelReader<AppEvent> reader, long startSequence) : IDisposable
    {
        public ChannelReader<AppEvent> Reader => reader;

        public long StartSequence => startSequence;

        public void Dispose() => bus.Unsubscribe(id);
    }
}
