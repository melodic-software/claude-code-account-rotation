using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Hosting;
using ClaudeCodeAccountRotation.Core.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Observability;

internal sealed partial class OtlpJsonExporter : BackgroundService
{
    public const string EnvironmentVariableName = "CCAR_OTLP_ENDPOINT";

    private const int MaxBufferedSpans = 1024;
    private const int MaxBufferedMetrics = 512;
    private const int MaxBufferedLogs = 512;
    private const int AggregationTemporalityCumulative = 2;
    private const int SeverityTrace = 1;
    private const int SeverityDebug = 5;
    private const int SeverityInfo = 9;
    private const int SeverityWarn = 13;
    private const int SeverityError = 17;
    private const int SeverityFatal = 21;

    private static readonly TimeSpan _flushInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _exportTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _shutdownFlushTimeout = TimeSpan.FromSeconds(2);

    private static readonly double[] _histogramBounds =
    [
        0.0, 5.0, 10.0, 25.0, 50.0, 75.0, 100.0, 250.0, 500.0, 750.0, 1000.0, 2500.0, 5000.0, 7500.0, 10000.0,
    ];

    private static readonly string[] _sensitiveKeyFragments =
    [
        "authorization",
        "cookie",
        "token",
        "secret",
        "password",
        "apikey",
        "api_key",
        "credential",
    ];

    private readonly Uri? _baseEndpoint;
    private readonly string? _endpointSource;
    private readonly bool _hashAccountEmails;
    private readonly ILogger<OtlpJsonExporter> _logger;
    private readonly Func<HttpClient> _clientFactory;
    private readonly TimeProvider _clock;
    private readonly SocketsHttpHandler _defaultHandler = new() { AllowAutoRedirect = false };
    private readonly ConcurrentQueue<JsonObject> _spans = new();
    private readonly ConcurrentQueue<JsonObject> _logs = new();
    private readonly Lock _metricLock = new();
    private readonly Dictionary<SeriesKey, SumSeries> _sums = [];
    private readonly Dictionary<SeriesKey, HistogramSeries> _histograms = [];
    private readonly Dictionary<SeriesKey, GaugeSeries> _gauges = [];
    private ActivityListener? _activityListener;
    private MeterListener? _meterListener;
    private int _loggedFirstNonSuccessStatus;

    public OtlpJsonExporter(
        ObservabilityOptions? options,
        ILogger<OtlpJsonExporter> logger,
        Func<string, string?>? environment = null,
        Func<HttpClient>? clientFactory = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        ObservabilityOptions effective = options ?? ObservabilityOptions.Default;
        _hashAccountEmails = effective.HashAccountEmailsInMetrics;
        (_baseEndpoint, _endpointSource) = ResolveEndpointWithSource(effective, environment ?? Environment.GetEnvironmentVariable);
        _clientFactory = clientFactory ?? CreateDefaultClient;
        _clock = clock ?? TimeProvider.System;
    }

    public Uri? Endpoint => _baseEndpoint;

    public string? EndpointSource => _endpointSource;

    public bool IsEnabled => _baseEndpoint is not null;

    public static Uri? ResolveEndpoint(ObservabilityOptions? options, Func<string, string?> environment) =>
        ResolveEndpointWithSource(options, environment).Endpoint;

    public static (Uri? Endpoint, string? Source) ResolveEndpointWithSource(
        ObservabilityOptions? options,
        Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (!string.IsNullOrWhiteSpace(options?.OtlpEndpoint))
        {
            return ObservabilityOptions.TryParseOtlpEndpoint(options.OtlpEndpoint, out Uri? configured)
                ? (configured, "config")
                : (null, null);
        }

        string? envRaw = environment(EnvironmentVariableName);
        if (!string.IsNullOrWhiteSpace(envRaw)
            && ObservabilityOptions.TryParseOtlpEndpoint(envRaw, out Uri? fromEnv))
        {
            return (fromEnv, "env:" + EnvironmentVariableName);
        }

        return (null, null);
    }

    public static bool IsSensitiveAttributeKey(string key) =>
        !string.IsNullOrWhiteSpace(key)
        && _sensitiveKeyFragments.Any(fragment => key.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    public static JsonArray ScrubAttributes(IEnumerable<KeyValuePair<string, object?>> tags, bool hashAccountEmails = true)
    {
        JsonArray result = [];
        foreach ((string key, object? value) in tags)
        {
            if (value is null || IsSensitiveAttributeKey(key))
            {
                continue;
            }

            JsonObject attr = new()
            {
                ["key"] = key,
                ["value"] = ToAnyValue(value, hashAccountEmails),
            };
            result.Add(attr);
        }

        return result;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_baseEndpoint is not null)
        {
            StartListeners();
        }

        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_baseEndpoint is null)
        {
            return;
        }

        StartListeners();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_flushInterval, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                await FlushOnceAsync(stoppingToken);
            }
        }
        finally
        {
            try
            {
                using var shutdownCts = new CancellationTokenSource(_shutdownFlushTimeout);
                await FlushOnceAsync(shutdownCts.Token);
            }
            catch (OperationCanceledException exception)
            {
                _ = exception;
            }
            finally
            {
                StopListeners();
            }
        }
    }

    internal void StartListeners()
    {
        if (_activityListener is not null)
        {
            return;
        }

        _activityListener = new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, AppTelemetry.SourceName, StringComparison.Ordinal)
                || string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = EnqueueSpan,
        };
        ActivitySource.AddActivityListener(_activityListener);

        _meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, AppTelemetry.SourceName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        _meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => RecordMeasurement(instrument, value, isIntegral: true, value, tags));
        _meterListener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => RecordMeasurement(instrument, value, isIntegral: true, value, tags));
        _meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => RecordMeasurement(instrument, 0L, isIntegral: false, value, tags));
        _meterListener.Start();
    }

    internal async Task FlushOnceAsync(CancellationToken cancellationToken)
    {
        if (_baseEndpoint is null)
        {
            return;
        }

        _meterListener?.RecordObservableInstruments();

        List<JsonObject> spans = Drain(_spans, MaxBufferedSpans);
        List<JsonObject> metrics = CollectDirtyMetrics();
        List<JsonObject> logs = Drain(_logs, MaxBufferedLogs);
        if (spans.Count == 0 && metrics.Count == 0 && logs.Count == 0)
        {
            return;
        }

        using HttpClient client = _clientFactory();
        if (spans.Count > 0)
        {
            await PostOtlpAsync(client, BuildSignalUri(_baseEndpoint, "v1/traces"), WrapTracesPayload(spans), cancellationToken);
        }

        if (metrics.Count > 0)
        {
            await PostOtlpAsync(client, BuildSignalUri(_baseEndpoint, "v1/metrics"), WrapMetricsPayload(metrics), cancellationToken);
        }

        if (logs.Count > 0)
        {
            await PostOtlpAsync(client, BuildSignalUri(_baseEndpoint, "v1/logs"), WrapLogsPayload(logs), cancellationToken);
        }
    }

    public override void Dispose()
    {
        StopListeners();
        _defaultHandler.Dispose();
        base.Dispose();
    }

    private void StopListeners()
    {
        _activityListener?.Dispose();
        _activityListener = null;
        _meterListener?.Dispose();
        _meterListener = null;

        lock (_metricLock)
        {
            _sums.Clear();
            _histograms.Clear();
            _gauges.Clear();
        }
    }

    public void EnqueueLog(
        LogLevel level,
        string category,
        string message,
        DateTimeOffset timestamp,
        string? traceId = null,
        string? spanId = null,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null)
    {
        if (_baseEndpoint is null || level == LogLevel.None)
        {
            return;
        }

        while (_logs.Count >= MaxBufferedLogs)
        {
            _logs.TryDequeue(out _);
        }

        Activity? current = Activity.Current;
        string? effectiveTraceId = ResolveActiveTraceId(traceId, current);
        string? effectiveSpanId = ResolveActiveSpanId(spanId, effectiveTraceId, current);

        List<KeyValuePair<string, object?>> combinedAttributes =
        [
            new("log.category", string.IsNullOrWhiteSpace(category) ? "app" : category),
        ];
        if (attributes is not null)
        {
            combinedAttributes.AddRange(attributes);
        }

        (int severityNumber, string severityText) = MapSeverity(level);
        long timeUnixNano = ToUnixTimeNanoseconds(timestamp);
        JsonObject logRecord = new()
        {
            ["timeUnixNano"] = timeUnixNano.ToString(CultureInfo.InvariantCulture),
            ["observedTimeUnixNano"] = ToUnixTimeNanoseconds(_clock.GetUtcNow()).ToString(CultureInfo.InvariantCulture),
            ["severityNumber"] = severityNumber,
            ["severityText"] = severityText,
            ["body"] = new JsonObject
            {
                ["stringValue"] = ScrubText(message ?? string.Empty),
            },
            ["attributes"] = ScrubAttributes(combinedAttributes, _hashAccountEmails),
        };
        if (!string.IsNullOrEmpty(effectiveTraceId))
        {
            logRecord["traceId"] = effectiveTraceId;
        }

        if (!string.IsNullOrEmpty(effectiveSpanId))
        {
            logRecord["spanId"] = effectiveSpanId;
        }

        _logs.Enqueue(logRecord);
    }

    private void EnqueueSpan(Activity activity)
    {
        while (_spans.Count >= MaxBufferedSpans)
        {
            _spans.TryDequeue(out _);
        }

        long startUnixNano = ToUnixTimeNanoseconds(activity.StartTimeUtc);
        long endUnixNano = ToUnixTimeNanoseconds(activity.StartTimeUtc + activity.Duration);
        JsonObject status = new()
        {
            ["code"] = (int)activity.Status,
        };
        if (!string.IsNullOrWhiteSpace(activity.StatusDescription))
        {
            status["message"] = ScrubText(activity.StatusDescription);
        }

        JsonArray events = [];
        foreach (ActivityEvent activityEvent in activity.Events)
        {
            events.Add(new JsonObject
            {
                ["timeUnixNano"] = ToUnixTimeNanoseconds(activityEvent.Timestamp).ToString(CultureInfo.InvariantCulture),
                ["name"] = ScrubText(activityEvent.Name),
                ["attributes"] = ScrubAttributes(activityEvent.Tags, _hashAccountEmails),
            });
        }

        JsonObject span = new()
        {
            ["traceId"] = activity.TraceId.ToString(),
            ["spanId"] = activity.SpanId.ToString(),
            ["name"] = ScrubText(activity.DisplayName),
            ["kind"] = (int)activity.Kind + 1,
            ["startTimeUnixNano"] = startUnixNano.ToString(CultureInfo.InvariantCulture),
            ["endTimeUnixNano"] = endUnixNano.ToString(CultureInfo.InvariantCulture),
            ["attributes"] = ScrubAttributes(activity.TagObjects, _hashAccountEmails),
            ["events"] = events,
            ["status"] = status,
        };
        if (activity.ParentSpanId != default)
        {
            span["parentSpanId"] = activity.ParentSpanId.ToString();
        }

        _spans.Enqueue(span);
    }

    private void RecordMeasurement(
        Instrument instrument,
        long integralValue,
        bool isIntegral,
        double doubleValue,
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        KeyValuePair<string, object?>[] scrubbed = CopyScrubbedTags(tags);
        string tagSignature = BuildTagSignature(scrubbed);
        SeriesKey key = new(instrument.Name, instrument.Unit ?? string.Empty, instrument.Description ?? string.Empty, tagSignature);
        long nowUnixNano = ToUnixTimeNanoseconds(_clock.GetUtcNow());

        lock (_metricLock)
        {
            if (IsCounterInstrument(instrument))
            {
                if (!_sums.TryGetValue(key, out SumSeries? series))
                {
                    if (TotalSeriesCount() >= MaxBufferedMetrics)
                    {
                        return;
                    }

                    series = new SumSeries(scrubbed, isIntegral, nowUnixNano);
                    _sums[key] = series;
                }

                series.Add(integralValue, doubleValue, nowUnixNano);
                return;
            }

            if (IsHistogramInstrument(instrument))
            {
                if (!_histograms.TryGetValue(key, out HistogramSeries? series))
                {
                    if (TotalSeriesCount() >= MaxBufferedMetrics)
                    {
                        return;
                    }

                    series = new HistogramSeries(scrubbed, nowUnixNano);
                    _histograms[key] = series;
                }

                series.Record(doubleValue, nowUnixNano);
                return;
            }

            if (!_gauges.TryGetValue(key, out GaugeSeries? gauge))
            {
                if (TotalSeriesCount() >= MaxBufferedMetrics)
                {
                    return;
                }

                gauge = new GaugeSeries(scrubbed, isIntegral);
                _gauges[key] = gauge;
            }

            gauge.Set(integralValue, doubleValue, nowUnixNano);
        }
    }

    private List<JsonObject> CollectDirtyMetrics()
    {
        List<JsonObject> metrics = [];
        lock (_metricLock)
        {
            AppendGroupedMetrics(
                metrics,
                _sums.Where(static pair => pair.Value.Dirty),
                series => series.ConsumeDataPoint(_hashAccountEmails),
                static (name, description, unit, dataPoints) => BuildSumMetric(name, description, unit, dataPoints));

            AppendGroupedMetrics(
                metrics,
                _histograms.Where(static pair => pair.Value.Dirty),
                series => series.ConsumeDataPoint(_hashAccountEmails),
                static (name, description, unit, dataPoints) => BuildHistogramMetric(name, description, unit, dataPoints));

            AppendGroupedMetrics(
                metrics,
                _gauges.Where(static pair => pair.Value.Dirty),
                series => series.ConsumeDataPoint(_hashAccountEmails),
                static (name, description, unit, dataPoints) => BuildGaugeMetric(name, description, unit, dataPoints));
        }

        return metrics;
    }

    private int TotalSeriesCount() => _sums.Count + _histograms.Count + _gauges.Count;

    private static void AppendGroupedMetrics<TSeries>(
        List<JsonObject> output,
        IEnumerable<KeyValuePair<SeriesKey, TSeries>> dirtySeries,
        Func<TSeries, JsonObject> toDataPoint,
        Func<string, string, string, JsonArray, JsonObject> buildMetric)
    {
        Dictionary<(string Name, string Description, string Unit), JsonArray> grouped = [];
        foreach ((SeriesKey key, TSeries series) in dirtySeries)
        {
            (string Name, string Description, string Unit) metricKey = (key.Name, key.Description, key.Unit);
            if (!grouped.TryGetValue(metricKey, out JsonArray? points))
            {
                points = [];
                grouped[metricKey] = points;
            }

            points.Add(toDataPoint(series));
        }

        foreach (((string name, string description, string unit), JsonArray points) in grouped)
        {
            output.Add(buildMetric(name, description, unit, points));
        }
    }

    private static JsonObject BuildSumMetric(string name, string description, string unit, JsonArray dataPoints) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["unit"] = unit,
        ["sum"] = new JsonObject
        {
            ["dataPoints"] = dataPoints,
            ["aggregationTemporality"] = AggregationTemporalityCumulative,
            ["isMonotonic"] = true,
        },
    };

    private static JsonObject BuildHistogramMetric(string name, string description, string unit, JsonArray dataPoints) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["unit"] = unit,
        ["histogram"] = new JsonObject
        {
            ["dataPoints"] = dataPoints,
            ["aggregationTemporality"] = AggregationTemporalityCumulative,
        },
    };

    private static JsonObject BuildGaugeMetric(string name, string description, string unit, JsonArray dataPoints) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["unit"] = unit,
        ["gauge"] = new JsonObject
        {
            ["dataPoints"] = dataPoints,
        },
    };

    private static bool IsCounterInstrument(Instrument instrument) =>
        instrument is Counter<long> or Counter<int> or Counter<double>;

    private static bool IsHistogramInstrument(Instrument instrument) =>
        instrument is Histogram<double> or Histogram<long> or Histogram<int>;

    private static KeyValuePair<string, object?>[] CopyScrubbedTags(ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        List<KeyValuePair<string, object?>> list = new(tags.Length);
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (tag.Value is not null && !IsSensitiveAttributeKey(tag.Key))
            {
                list.Add(tag);
            }
        }

        list.Sort(static (left, right) => string.CompareOrdinal(left.Key, right.Key));
        return [.. list];
    }

    private static string BuildTagSignature(KeyValuePair<string, object?>[] tags)
    {
        if (tags.Length == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new();
        foreach ((string key, object? value) in tags)
        {
            sb.Append(key);
            sb.Append('=');
            sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
            sb.Append('\u001f');
        }

        return sb.ToString();
    }

    private async Task PostOtlpAsync(HttpClient client, Uri target, JsonObject payload, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_exportTimeout);
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Post, target)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using HttpResponseMessage response = await client.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                if (Interlocked.Exchange(ref _loggedFirstNonSuccessStatus, 1) == 0)
                {
                    LogFirstExportStatusWarning((int)response.StatusCode, target.AbsolutePath);
                }
                else
                {
                    LogExportStatus((int)response.StatusCode, target.AbsolutePath);
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                string path = target.AbsolutePath;
                string exceptionType = exception.GetType().Name;
                LogExportFailed(path, exceptionType);
            }
        }
    }

    private static JsonObject WrapTracesPayload(List<JsonObject> spans) => new()
    {
        ["resourceSpans"] = new JsonArray(new JsonObject
        {
            ["resource"] = ResourceObject(),
            ["scopeSpans"] = new JsonArray(new JsonObject
            {
                ["scope"] = ScopeObject(),
                ["spans"] = new JsonArray([.. spans]),
            }),
        }),
    };

    private static JsonObject WrapMetricsPayload(List<JsonObject> metrics) => new()
    {
        ["resourceMetrics"] = new JsonArray(new JsonObject
        {
            ["resource"] = ResourceObject(),
            ["scopeMetrics"] = new JsonArray(new JsonObject
            {
                ["scope"] = ScopeObject(),
                ["metrics"] = new JsonArray([.. metrics]),
            }),
        }),
    };

    private static JsonObject WrapLogsPayload(List<JsonObject> logs) => new()
    {
        ["resourceLogs"] = new JsonArray(new JsonObject
        {
            ["resource"] = ResourceObject(),
            ["scopeLogs"] = new JsonArray(new JsonObject
            {
                ["scope"] = ScopeObject(),
                ["logRecords"] = new JsonArray([.. logs]),
            }),
        }),
    };

    private static (int Number, string Text) MapSeverity(LogLevel level) => level switch
    {
        LogLevel.Trace => (SeverityTrace, "TRACE"),
        LogLevel.Debug => (SeverityDebug, "DEBUG"),
        LogLevel.Information => (SeverityInfo, "INFO"),
        LogLevel.Warning => (SeverityWarn, "WARN"),
        LogLevel.Error => (SeverityError, "ERROR"),
        LogLevel.Critical => (SeverityFatal, "FATAL"),
        _ => (SeverityInfo, "INFO"),
    };

    private static string? ResolveActiveTraceId(string? supplied, Activity? current)
    {
        if (!string.IsNullOrWhiteSpace(supplied))
        {
            return supplied.Trim();
        }

        return current is not null && current.TraceId != default
            ? current.TraceId.ToString()
            : null;
    }

    private static string? ResolveActiveSpanId(string? supplied, string? effectiveTraceId, Activity? current)
    {
        if (!string.IsNullOrWhiteSpace(supplied))
        {
            return supplied.Trim();
        }

        if (current is null || current.SpanId == default || current.TraceId == default)
        {
            return null;
        }

        return string.Equals(effectiveTraceId, current.TraceId.ToString(), StringComparison.OrdinalIgnoreCase)
            ? current.SpanId.ToString()
            : null;
    }

    private static JsonObject ResourceObject() => new()
    {
        ["attributes"] = new JsonArray(
            new JsonObject
            {
                ["key"] = "service.name",
                ["value"] = new JsonObject { ["stringValue"] = AppTelemetry.SourceName },
            },
            new JsonObject
            {
                ["key"] = "service.version",
                ["value"] = new JsonObject { ["stringValue"] = AppComposition.Version },
            }),
    };

    private static JsonObject ScopeObject() => new()
    {
        ["name"] = AppTelemetry.SourceName,
        ["version"] = AppComposition.Version,
    };

    private static Uri BuildSignalUri(Uri baseUri, string relativeSignalPath)
    {
        string text = baseUri.ToString().TrimEnd('/');
        if (text.EndsWith("/" + relativeSignalPath, StringComparison.OrdinalIgnoreCase))
        {
            return new Uri(text, UriKind.Absolute);
        }

        return new Uri(text + "/" + relativeSignalPath, UriKind.Absolute);
    }

    private string ScrubText(string text) => ScrubText(text, _hashAccountEmails);

    private static string ScrubText(string text, bool hashAccountEmails)
    {
        string redacted = RollingJsonLogProvider.RedactSecrets(text);
        if (!hashAccountEmails)
        {
            return redacted;
        }

        string decoded = AppEventBus.DecodePercentEncoding(redacted);
        if (!string.Equals(decoded, redacted, StringComparison.Ordinal))
        {
            decoded = RollingJsonLogProvider.RedactSecrets(decoded);
        }

        return AppEventBus.HashEmailsInText(decoded);
    }

    private static JsonObject ToAnyValue(object value, bool hashAccountEmails) => value switch
    {
        bool b => new JsonObject { ["boolValue"] = b },
        int i => new JsonObject { ["intValue"] = i.ToString(CultureInfo.InvariantCulture) },
        long l => new JsonObject { ["intValue"] = l.ToString(CultureInfo.InvariantCulture) },
        double d => new JsonObject { ["doubleValue"] = d },
        float f => new JsonObject { ["doubleValue"] = (double)f },
        _ => new JsonObject
        {
            ["stringValue"] = ScrubText(
                Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
                hashAccountEmails),
        },
    };

    private static long ToUnixTimeNanoseconds(DateTimeOffset timestamp) =>
        (timestamp.UtcTicks - DateTime.UnixEpoch.Ticks) * 100L;

    private static List<JsonObject> Drain(ConcurrentQueue<JsonObject> queue, int limit)
    {
        List<JsonObject> batch = [];
        while (batch.Count < limit && queue.TryDequeue(out JsonObject? item))
        {
            batch.Add(item);
        }

        return batch;
    }

    private HttpClient CreateDefaultClient() =>
        new(_defaultHandler, disposeHandler: false)
        {
            Timeout = _exportTimeout,
        };

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "OTLP/HTTP JSON export to {Path} returned HTTP {StatusCode} (subsequent non-success statuses will log at Debug)")]
    private partial void LogFirstExportStatusWarning(int statusCode, string path);

    [LoggerMessage(Level = LogLevel.Debug, Message = "OTLP export to {Path} returned HTTP {StatusCode}")]
    private partial void LogExportStatus(int statusCode, string path);

    [LoggerMessage(Level = LogLevel.Debug, Message = "OTLP export to {Path} failed ({ExceptionType})")]
    private partial void LogExportFailed(string path, string exceptionType);

    private readonly record struct SeriesKey(string Name, string Unit, string Description, string TagSignature);

    private sealed class SumSeries(KeyValuePair<string, object?>[] tags, bool isIntegral, long startUnixNano)
    {
        private readonly long _startUnixNano = startUnixNano;
        private long _intTotal;
        private double _doubleTotal;
        private long _lastUnixNano = startUnixNano;

        public bool Dirty { get; private set; }

        public void Add(long integralValue, double doubleValue, long timestampUnixNano)
        {
            if (isIntegral)
            {
                _intTotal += integralValue;
            }
            else
            {
                _doubleTotal += doubleValue;
            }

            _lastUnixNano = timestampUnixNano;
            Dirty = true;
        }

        public JsonObject ConsumeDataPoint(bool hashAccountEmails)
        {
            Dirty = false;
            JsonObject point = new()
            {
                ["startTimeUnixNano"] = _startUnixNano.ToString(CultureInfo.InvariantCulture),
                ["timeUnixNano"] = _lastUnixNano.ToString(CultureInfo.InvariantCulture),
                ["attributes"] = ScrubAttributes(tags, hashAccountEmails),
            };
            if (isIntegral)
            {
                point["asInt"] = _intTotal.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                point["asDouble"] = _doubleTotal;
            }

            return point;
        }
    }

    private sealed class HistogramSeries(KeyValuePair<string, object?>[] tags, long startUnixNano)
    {
        private readonly long _startUnixNano = startUnixNano;
        private readonly long[] _buckets = new long[_histogramBounds.Length + 1];
        private long _count;
        private double _sum;
        private double _min;
        private double _max;
        private long _lastUnixNano = startUnixNano;

        public bool Dirty { get; private set; }

        public void Record(double value, long timestampUnixNano)
        {
            _count++;
            _sum += value;
            _min = _count == 1 ? value : Math.Min(_min, value);
            _max = _count == 1 ? value : Math.Max(_max, value);

            int bucket = _histogramBounds.Length;
            for (int index = 0; index < _histogramBounds.Length; index++)
            {
                if (value <= _histogramBounds[index])
                {
                    bucket = index;
                    break;
                }
            }

            _buckets[bucket]++;
            _lastUnixNano = timestampUnixNano;
            Dirty = true;
        }

        public JsonObject ConsumeDataPoint(bool hashAccountEmails)
        {
            Dirty = false;
            JsonArray bucketCounts = [];
            foreach (long count in _buckets)
            {
                bucketCounts.Add(count.ToString(CultureInfo.InvariantCulture));
            }

            JsonArray bounds = [];
            foreach (double bound in _histogramBounds)
            {
                bounds.Add(bound);
            }

            return new JsonObject
            {
                ["startTimeUnixNano"] = _startUnixNano.ToString(CultureInfo.InvariantCulture),
                ["timeUnixNano"] = _lastUnixNano.ToString(CultureInfo.InvariantCulture),
                ["count"] = _count.ToString(CultureInfo.InvariantCulture),
                ["sum"] = _sum,
                ["min"] = _min,
                ["max"] = _max,
                ["bucketCounts"] = bucketCounts,
                ["explicitBounds"] = bounds,
                ["attributes"] = ScrubAttributes(tags, hashAccountEmails),
            };
        }
    }

    private sealed class GaugeSeries(KeyValuePair<string, object?>[] tags, bool isIntegral)
    {
        private long _intValue;
        private double _doubleValue;
        private long _timeUnixNano;

        public bool Dirty { get; private set; }

        public void Set(long integralValue, double doubleValue, long timestampUnixNano)
        {
            if (isIntegral)
            {
                _intValue = integralValue;
            }
            else
            {
                _doubleValue = doubleValue;
            }

            _timeUnixNano = timestampUnixNano;
            Dirty = true;
        }

        public JsonObject ConsumeDataPoint(bool hashAccountEmails)
        {
            Dirty = false;
            JsonObject point = new()
            {
                ["timeUnixNano"] = _timeUnixNano.ToString(CultureInfo.InvariantCulture),
                ["attributes"] = ScrubAttributes(tags, hashAccountEmails),
            };
            if (isIntegral)
            {
                point["asInt"] = _intValue.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                point["asDouble"] = _doubleValue;
            }

            return point;
        }
    }
}
